using System.Diagnostics;
using DevTools.Infrastructure;

namespace DevTools.Services.DiskCleanup;

/// <summary>
/// Runs an optional user-configured PowerShell cleanup script referenced by
/// <see cref="CleanupScriptEnvironmentVariable"/>. The script is previewed in dry-run mode
/// before execution, and the UI stays hidden when no script is configured.
/// </summary>
public sealed class DiskCleanupService
{
    public const string CleanupScriptEnvironmentVariable = "DEVTOOLS_CLEANUP_SCRIPT";
    public const string CleanupArgsEnvironmentVariable = "DEVTOOLS_CLEANUP_ARGS";

    private static readonly string[] DefaultLaneSwitches = ["-Caches", "-BuildArtifacts", "-GitDebris"];

    private readonly string? _powerShellPath;
    private readonly string? _scriptPath;
    private readonly string[] _laneSwitches;

    public DiskCleanupService(string? powerShellPath = null, string? scriptPath = null)
    {
        _powerShellPath = powerShellPath ?? ResolvePowerShellPath();
        _scriptPath = scriptPath ?? ResolveConfiguredScriptPath();
        _laneSwitches = ResolveLaneSwitches();
    }

    public static string? ResolveConfiguredScriptPath()
    {
        var configured = Environment.GetEnvironmentVariable(CleanupScriptEnvironmentVariable);
        return string.IsNullOrWhiteSpace(configured) ? null : configured.Trim();
    }

    private static string[] ResolveLaneSwitches()
    {
        var configuredArgs = Environment.GetEnvironmentVariable(CleanupArgsEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(configuredArgs))
        {
            return DefaultLaneSwitches;
        }

        var parts = configuredArgs.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length > 0 ? parts : DefaultLaneSwitches;
    }

    /// <summary>Finds PowerShell 7, which the cleanup script needs for its ternary syntax.</summary>
    public static string? ResolvePowerShellPath()
    {
        var candidates = new[]
        {
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "PowerShell", "7", "pwsh.exe"),
            @"C:\Program Files\PowerShell\7\pwsh.exe"
        };

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                continue;
            }

            try
            {
                var candidate = Path.Combine(entry.Trim(), "pwsh.exe");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch (ArgumentException)
            {
                // A malformed PATH entry is not fatal; keep looking.
            }
        }

        return null;
    }

    public string? ScriptPath => _scriptPath;

    public bool IsAvailable => _powerShellPath is not null && !string.IsNullOrWhiteSpace(_scriptPath) && File.Exists(_scriptPath);

    /// <summary>Explains why the button is disabled. Returns null when the cleanup can run.</summary>
    public string? GetUnavailableReason()
    {
        if (_powerShellPath is null)
        {
            return "PowerShell 7 (pwsh.exe) was not found. Install it from https://aka.ms/powershell.";
        }

        if (string.IsNullOrWhiteSpace(_scriptPath))
        {
            return $"No cleanup script configured. Set {CleanupScriptEnvironmentVariable} to enable custom bulk cleanup.";
        }

        if (!File.Exists(_scriptPath))
        {
            return $"Cleanup script not found: {_scriptPath}";
        }

        return null;
    }

    /// <summary>
    /// Runs the cleanup. <paramref name="execute"/> false is a dry run that deletes nothing.
    /// Report lines stream to <paramref name="progress"/> as they arrive.
    /// </summary>
    public async Task<DiskCleanupResult> RunAsync(
        bool execute,
        IProgress<string>? progress,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null)
    {
        var unavailable = GetUnavailableReason();
        if (_powerShellPath is null || unavailable is not null)
        {
            return new DiskCleanupResult(false, false, false, -1, unavailable ?? "Cleanup is unavailable.", DiskCleanupReport.Empty, []);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = _powerShellPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(_scriptPath!);
        foreach (var laneSwitch in _laneSwitches)
        {
            startInfo.ArgumentList.Add(laneSwitch);
        }

        if (execute)
        {
            startInfo.ArgumentList.Add("-Execute");
        }

        var lines = new List<string>();
        var effectiveTimeout = timeout ?? TimeSpan.FromHours(4);
        var timedOut = false;

        AppLog.Info($"Disk cleanup starting. Execute={execute}, script={_scriptPath}.");

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                return new DiskCleanupResult(false, false, false, -1, "Could not start PowerShell.", DiskCleanupReport.Empty, lines);
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Disk cleanup could not start.", ex);
            return new DiskCleanupResult(false, false, false, -1, ex.Message, DiskCleanupReport.Empty, lines);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(effectiveTimeout);

        var stderrTask = ReadLinesAsync(process.StandardError, lines, progress, CancellationToken.None);
        var stdoutTask = ReadLinesAsync(process.StandardOutput, lines, progress, CancellationToken.None);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            timedOut = !cancellationToken.IsCancellationRequested;
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex)
            {
                AppLog.Info($"Disk cleanup kill failed: {ex.Message}");
            }
        }

        await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);

        var exitCode = timedOut || process.HasExited is false ? -1 : process.ExitCode;
        var report = DiskCleanupReport.Parse(lines);
        var succeeded = exitCode == 0 && !timedOut;

        string message;
        if (timedOut)
        {
            message = $"Cleanup stopped after {effectiveTimeout.TotalHours:0.#} hours.";
        }
        else if (cancellationToken.IsCancellationRequested)
        {
            message = "Cleanup canceled.";
        }
        else if (succeeded)
        {
            message = execute
                ? $"Cleanup finished. {FormatSize(report.TotalReclaimedBytes)} reclaimed."
                : $"Preview finished. {FormatSize(report.TotalReclaimableBytes)} reclaimable.";
        }
        else
        {
            message = $"Cleanup failed with exit code {exitCode}.";
        }

        AppLog.Info($"Disk cleanup finished. ExitCode={exitCode}, TimedOut={timedOut}, Lines={lines.Count}.");
        return new DiskCleanupResult(true, succeeded, timedOut, exitCode, message, report, lines);
    }

    private static async Task ReadLinesAsync(
        StreamReader reader,
        List<string> sink,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    return;
                }

                lock (sink)
                {
                    sink.Add(line);
                }

                progress?.Report(line);
            }
        }
        catch (Exception ex)
        {
            AppLog.Info($"Disk cleanup stream ended: {ex.Message}");
        }
    }

    public static string FormatSize(long? bytes)
    {
        return bytes is null ? "an unknown amount" : ByteFormatter.Format(bytes.Value);
    }
}
