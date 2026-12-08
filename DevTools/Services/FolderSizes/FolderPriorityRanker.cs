using DevTools.Models;

namespace DevTools.Services.FolderSizes;

public enum FolderPriorityTier
{
    High = 0,
    Normal = 1,
    Low = 2
}

public readonly record struct FolderPriorityResult(FolderPriorityTier Tier, int Score);

/// <summary>
/// Ranks folders so frequently accessed, recently modified, and high-value user/dev directories
/// are sized ahead of cold or system-internal trees (WinSxS, $Recycle.Bin, DriverStore, etc.).
/// </summary>
public sealed class FolderPriorityRanker
{
    private const int MaxTrackedFolders = 64;

    private static readonly string[] HighPriorityLeafNames =
    [
        "Users",
        "Downloads",
        "Desktop",
        "Documents",
        "Videos",
        "Pictures",
        "dev",
        "repos",
        "source",
        "projects",
        "workspace",
        "workspaces",
        "ProgramData",
        "Program Files",
        "Program Files (x86)",
        "AppData",
        "Local",
        "Roaming",
        "Temp"
    ];

    private static readonly string[] LowPriorityLeafNames =
    [
        "WinSxS",
        "$Recycle.Bin",
        "System Volume Information",
        "servicing",
        "DriverStore",
        "SoftwareDistribution",
        "Recovery",
        "PerfLogs",
        "MSOCache",
        "Config.Msi",
        "$WINDOWS.~BT",
        "$WinREAgent",
        "Windows.old",
        "Windows"
    ];

    private static readonly string[] LowPriorityPathFragments =
    [
        @"\Windows\WinSxS",
        @"\Windows\servicing",
        @"\Windows\Installer",
        @"\Windows\SoftwareDistribution",
        @"\Windows\System32\DriverStore",
        @"\Windows\assembly",
        @"\$Recycle.Bin",
        @"\System Volume Information"
    ];

    public static FolderPriorityRanker Shared { get; } = CreateDefault();

    private readonly object _sync = new();
    private readonly Dictionary<string, FolderAccessRecord> _accessed = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _boostedAncestors = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _wellKnownHotPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _wellKnownAncestors = new(StringComparer.OrdinalIgnoreCase);

    public FolderPriorityRanker(IEnumerable<string>? wellKnownHotPaths = null)
    {
        if (wellKnownHotPaths is not null)
        {
            foreach (var raw in wellKnownHotPaths)
            {
                AddWellKnownHotPath(raw);
            }
        }
    }

    private static FolderPriorityRanker CreateDefault()
    {
        var hotPaths = new List<string>();
        TryAddPath(hotPaths, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        TryAddPath(hotPaths, Environment.GetFolderPath(Environment.SpecialFolder.Desktop));
        TryAddPath(hotPaths, Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        TryAddPath(hotPaths, Environment.GetFolderPath(Environment.SpecialFolder.MyVideos));
        TryAddPath(hotPaths, Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
        TryAddPath(hotPaths, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        TryAddPath(hotPaths, Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        TryAddPath(hotPaths, Path.GetTempPath());

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            TryAddPath(hotPaths, Path.Combine(userProfile, "Downloads"));
        }

        try
        {
            TryAddPath(hotPaths, RepositoryRootLocator.Resolve());
        }
        catch
        {
            // Repository root discovery is best-effort.
        }

        return new FolderPriorityRanker(hotPaths);
    }

    public void LoadHistory(IEnumerable<FolderAccessRecord>? records)
    {
        if (records is null)
        {
            return;
        }

        lock (_sync)
        {
            _accessed.Clear();
            foreach (var record in records)
            {
                var normalized = NormalizePath(record.Path);
                if (normalized.Length == 0)
                {
                    continue;
                }

                _accessed[normalized] = new FolderAccessRecord
                {
                    Path = normalized,
                    AccessCount = Math.Max(1, record.AccessCount),
                    LastAccessedUtc = record.LastAccessedUtc == default ? DateTimeOffset.UtcNow : record.LastAccessedUtc
                };
            }

            TrimLocked();
            RebuildAncestorsLocked();
        }
    }

    public List<FolderAccessRecord> ExportHistory()
    {
        lock (_sync)
        {
            return _accessed.Values
                .OrderByDescending(item => item.LastAccessedUtc)
                .ThenByDescending(item => item.AccessCount)
                .Take(MaxTrackedFolders)
                .Select(item => new FolderAccessRecord
                {
                    Path = item.Path,
                    AccessCount = item.AccessCount,
                    LastAccessedUtc = item.LastAccessedUtc
                })
                .ToList();
        }
    }

    public void RecordAccess(string folderPath, DateTimeOffset? utcNow = null)
    {
        var normalized = NormalizePath(folderPath);
        if (normalized.Length == 0 || IsDriveRoot(normalized))
        {
            return;
        }

        var now = utcNow ?? DateTimeOffset.UtcNow;
        lock (_sync)
        {
            if (_accessed.TryGetValue(normalized, out var existing))
            {
                existing.AccessCount = Math.Min(existing.AccessCount + 1, 10_000);
                existing.LastAccessedUtc = now;
            }
            else
            {
                _accessed[normalized] = new FolderAccessRecord
                {
                    Path = normalized,
                    AccessCount = 1,
                    LastAccessedUtc = now
                };
            }

            TrimLocked();
            RebuildAncestorsLocked();
        }
    }

    public FolderPriorityResult Classify(
        string folderPath,
        DateTime? lastWriteTimeUtc = null,
        DateTime? lastAccessTimeUtc = null,
        DateTimeOffset? utcNow = null)
    {
        var normalized = NormalizePath(folderPath);
        if (normalized.Length == 0)
        {
            return new FolderPriorityResult(FolderPriorityTier.Normal, 0);
        }

        var now = utcNow ?? DateTimeOffset.UtcNow;
        var score = 0;

        // 1. Explicit user-accessed folder history (strongest signal).
        var matchedUserHistory = false;
        lock (_sync)
        {
            if (_accessed.TryGetValue(normalized, out var record))
            {
                matchedUserHistory = true;
                score += 500 + Math.Min(record.AccessCount * 25, 250);
                var age = now - record.LastAccessedUtc;
                if (age <= TimeSpan.FromHours(24))
                {
                    score += 150;
                }
                else if (age <= TimeSpan.FromDays(7))
                {
                    score += 80;
                }
                else if (age <= TimeSpan.FromDays(30))
                {
                    score += 30;
                }
            }
            else if (_boostedAncestors.Contains(normalized))
            {
                matchedUserHistory = true;
                score += 360;
            }
            else
            {
                var parent = NormalizePath(Path.GetDirectoryName(normalized));
                if (parent.Length > 0 && _accessed.ContainsKey(parent))
                {
                    matchedUserHistory = true;
                    score += 140;
                }
            }
        }

        // 2. Deprioritize cold system-internal trees unless the user explicitly accessed them.
        if (!matchedUserHistory && IsLowPriorityPath(normalized))
        {
            score -= 260;
        }

        // 3. Well-known user & dev hot paths + ancestors.
        if (_wellKnownHotPaths.Contains(normalized))
        {
            score += 220;
        }
        else if (_wellKnownAncestors.Contains(normalized))
        {
            score += 150;
        }

        var leafName = Path.GetFileName(normalized);
        if (leafName.Length > 0)
        {
            if (Array.Exists(HighPriorityLeafNames, candidate => candidate.Equals(leafName, StringComparison.OrdinalIgnoreCase)))
            {
                score += 110;
            }
            else if (!matchedUserHistory &&
                     Array.Exists(LowPriorityLeafNames, candidate => candidate.Equals(leafName, StringComparison.OrdinalIgnoreCase)))
            {
                score -= 180;
            }
        }

        // 4. Live filesystem recency (captured for free during enumeration).
        var freshest = GetFreshestTimestamp(lastWriteTimeUtc, lastAccessTimeUtc);
        if (freshest is DateTime timestamp && timestamp > DateTime.UnixEpoch)
        {
            var age = now.UtcDateTime - DateTime.SpecifyKind(timestamp, DateTimeKind.Utc);
            if (age <= TimeSpan.FromHours(24))
            {
                score += 120;
            }
            else if (age <= TimeSpan.FromDays(7))
            {
                score += 65;
            }
            else if (age <= TimeSpan.FromDays(30))
            {
                score += 25;
            }
        }

        var tier = score >= 100
            ? FolderPriorityTier.High
            : score <= -100
                ? FolderPriorityTier.Low
                : FolderPriorityTier.Normal;
        return new FolderPriorityResult(tier, score);
    }

    public IReadOnlyList<string> OrderChildNames(
        string parentPath,
        IReadOnlyList<string> names,
        IReadOnlyDictionary<string, DateTime>? lastWriteTimesUtc = null,
        DateTimeOffset? utcNow = null)
    {
        if (names.Count <= 1)
        {
            return names;
        }

        var now = utcNow ?? DateTimeOffset.UtcNow;
        var scored = new (string Name, FolderPriorityResult Priority)[names.Count];
        for (var i = 0; i < names.Count; i++)
        {
            var name = names[i];
            DateTime? writeTime = null;
            if (lastWriteTimesUtc is not null && lastWriteTimesUtc.TryGetValue(name, out var timestamp))
            {
                writeTime = timestamp;
            }

            scored[i] = (name, Classify(Path.Join(parentPath, name), writeTime, lastAccessTimeUtc: null, now));
        }

        Array.Sort(scored, static (left, right) =>
        {
            var byTier = left.Priority.Tier.CompareTo(right.Priority.Tier);
            if (byTier != 0)
            {
                return byTier;
            }

            var byScore = right.Priority.Score.CompareTo(left.Priority.Score);
            if (byScore != 0)
            {
                return byScore;
            }

            return StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
        });

        var ordered = new string[scored.Length];
        for (var i = 0; i < scored.Length; i++)
        {
            ordered[i] = scored[i].Name;
        }

        return ordered;
    }

    private void AddWellKnownHotPath(string rawPath)
    {
        var normalized = NormalizePath(rawPath);
        if (normalized.Length == 0 || IsDriveRoot(normalized))
        {
            return;
        }

        _wellKnownHotPaths.Add(normalized);
        foreach (var ancestor in EnumerateAncestors(normalized))
        {
            _wellKnownAncestors.Add(ancestor);
        }
    }

    private void TrimLocked()
    {
        if (_accessed.Count <= MaxTrackedFolders)
        {
            return;
        }

        var victims = _accessed.Values
            .OrderBy(item => item.LastAccessedUtc)
            .ThenBy(item => item.AccessCount)
            .Take(_accessed.Count - MaxTrackedFolders)
            .Select(item => item.Path)
            .ToArray();
        foreach (var victim in victims)
        {
            _accessed.Remove(victim);
        }
    }

    private void RebuildAncestorsLocked()
    {
        _boostedAncestors.Clear();
        foreach (var path in _accessed.Keys)
        {
            foreach (var ancestor in EnumerateAncestors(path))
            {
                _boostedAncestors.Add(ancestor);
            }
        }
    }

    private static bool IsLowPriorityPath(string normalizedPath)
    {
        foreach (var fragment in LowPriorityPathFragments)
        {
            if (normalizedPath.Contains(fragment, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static DateTime? GetFreshestTimestamp(DateTime? first, DateTime? second)
    {
        if (first is null)
        {
            return second;
        }

        if (second is null)
        {
            return first;
        }

        return first.Value >= second.Value ? first : second;
    }

    private static IEnumerable<string> EnumerateAncestors(string normalizedPath)
    {
        var current = Path.GetDirectoryName(normalizedPath);
        while (!string.IsNullOrWhiteSpace(current))
        {
            var ancestor = NormalizePath(current);
            if (ancestor.Length == 0 || IsDriveRoot(ancestor))
            {
                yield break;
            }

            yield return ancestor;
            var parent = Path.GetDirectoryName(ancestor);
            if (string.Equals(parent, ancestor, StringComparison.OrdinalIgnoreCase))
            {
                yield break;
            }

            current = parent;
        }
    }

    private static bool IsDriveRoot(string normalizedPath)
    {
        var root = Path.GetPathRoot(normalizedPath);
        if (string.IsNullOrEmpty(root))
        {
            return false;
        }

        return string.Equals(
            normalizedPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);
    }

    internal static string NormalizePath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return string.Empty;
        }

        var trimmed = rawPath.Trim().Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        return trimmed.Length > 3
            ? trimmed.TrimEnd(Path.DirectorySeparatorChar)
            : trimmed;
    }

    private static void TryAddPath(List<string> list, string? path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            list.Add(path);
        }
    }
}
