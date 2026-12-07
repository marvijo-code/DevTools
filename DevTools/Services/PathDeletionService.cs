using System.Runtime.InteropServices;
using System.Security.Principal;
using FileAttributes = System.IO.FileAttributes;

namespace DevTools.Services;

/// <summary>How risky it is to delete or empty a path.</summary>
public enum DeleteRisk
{
    /// <summary>A user file or folder: Delete sends it to the Recycle Bin after one confirmation.</summary>
    Normal,

    /// <summary>Windows, Program Files, ProgramData, a drive root, a profile root, or a system file.</summary>
    Protected
}

public enum DeleteOutcome
{
    Deleted,
    MovedToRecycleBin,
    Refused,
    Failed
}

/// <summary>
/// Safety rules for deleting or emptying a file or folder directly from the Storage views.
/// Protected paths are always refused unless the app runs as administrator and the user explicitly
/// confirmed the typed-DELETE prompt.
/// </summary>
public static class PathDeletionService
{
    private static readonly string[] ProtectedFileNames =
    [
        "pagefile.sys", "hiberfil.sys", "swapfile.sys", "bootmgr", "ntldr", "ntdetect.com"
    ];

    private static readonly string[] ProtectedDirectoryNames =
    [
        "$Recycle.Bin", "System Volume Information", "Recovery", "Boot", "Windows.old"
    ];

    public static bool IsElevated
    {
        get
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>Classifies a path as a normal delete or a protected one.</summary>
    public static DeleteRisk Classify(string path)
    {
        var full = Normalize(path);
        if (string.IsNullOrEmpty(full) || full.Length <= 3)
        {
            return DeleteRisk.Protected;
        }

        var root = Path.GetPathRoot(full) ?? string.Empty;
        if (string.Equals(full, Normalize(root), StringComparison.OrdinalIgnoreCase))
        {
            return DeleteRisk.Protected;
        }

        var leafName = Path.GetFileName(full);
        foreach (var directoryName in ProtectedDirectoryNames)
        {
            if (string.Equals(leafName, directoryName, StringComparison.OrdinalIgnoreCase))
            {
                return DeleteRisk.Protected;
            }
        }

        if (ProtectedFileNames.Contains(leafName, StringComparer.OrdinalIgnoreCase))
        {
            return DeleteRisk.Protected;
        }

        foreach (var exactRoot in ProtectedExactDirectories())
        {
            if (string.Equals(full, exactRoot, StringComparison.OrdinalIgnoreCase))
            {
                return DeleteRisk.Protected;
            }
        }

        foreach (var systemRoot in ProtectedSystemTrees())
        {
            if (string.Equals(full, systemRoot, StringComparison.OrdinalIgnoreCase) ||
                full.StartsWith(systemRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return DeleteRisk.Protected;
            }
        }

        return DeleteRisk.Normal;
    }

    /// <summary>
    /// Deletes a file or folder. A normal path moves to the Recycle Bin (unless <paramref name="permanent"/> is true).
    /// A protected path is deleted permanently only when <paramref name="allowProtected"/> is true and the process is elevated.
    /// </summary>
    public static Task<(DeleteOutcome Outcome, string Message)> DeleteAsync(
        string path,
        bool allowProtected,
        CancellationToken cancellationToken,
        bool permanent = false)
    {
        return Task.Run(() =>
        {
            var full = Normalize(path);
            var risk = Classify(full);
            if (risk == DeleteRisk.Protected && (!allowProtected || !IsElevated))
            {
                return (DeleteOutcome.Refused, $"{full} is protected. It needs administrator rights and typed confirmation.");
            }

            try
            {
                if (!Directory.Exists(full) && !File.Exists(full))
                {
                    return (DeleteOutcome.Failed, $"{full} no longer exists.");
                }

                cancellationToken.ThrowIfCancellationRequested();

                if (risk == DeleteRisk.Protected || permanent)
                {
                    var outcome = FastPathDeleter.Delete(full, keepRoot: false, workerCount: 0, cancellationToken);
                    if (!Directory.Exists(full) && !File.Exists(full))
                    {
                        return (DeleteOutcome.Deleted, $"Deleted {full} permanently.");
                    }

                    var detail = outcome.Skipped > 0
                        ? $" ({outcome.Skipped:N0} locked or inaccessible item(s) remained)"
                        : string.Empty;
                    return (DeleteOutcome.Failed, $"Could not completely delete {full}{detail}.");
                }

                if (TrySendToRecycleBin(full, out var errorCode))
                {
                    return (DeleteOutcome.MovedToRecycleBin, $"Moved {full} to the Recycle Bin.");
                }

                return (DeleteOutcome.Failed, $"Could not move {full} to the Recycle Bin (Windows shell error 0x{errorCode:X}).");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return (DeleteOutcome.Failed, $"Could not delete {full}: {ex.Message}");
            }
        }, cancellationToken);
    }

    /// <summary>
    /// Deletes everything inside a directory while keeping the directory itself.
    /// Protected folders are refused unless <paramref name="allowProtected"/> is true and the process is elevated.
    /// </summary>
    public static Task<(DeleteOutcome Outcome, string Message)> EmptyFolderAsync(
        string path,
        bool allowProtected,
        CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            var full = Normalize(path);
            var risk = Classify(full);
            if (risk == DeleteRisk.Protected && (!allowProtected || !IsElevated))
            {
                return (DeleteOutcome.Refused, $"{full} is protected. Emptying it needs administrator rights and typed confirmation.");
            }

            try
            {
                if (!Directory.Exists(full))
                {
                    return (DeleteOutcome.Failed, $"{full} is not an existing folder.");
                }

                cancellationToken.ThrowIfCancellationRequested();
                var outcome = FastPathDeleter.Delete(full, keepRoot: true, workerCount: 0, cancellationToken);
                if (outcome.Skipped > 0 && Directory.EnumerateFileSystemEntries(full).Any())
                {
                    return (
                        DeleteOutcome.Failed,
                        $"Cleared {outcome.FilesDeleted:N0} file(s) in {full}, but {outcome.Skipped:N0} locked item(s) could not be removed.");
                }

                return (
                    DeleteOutcome.Deleted,
                    $"Emptied folder {full} ({outcome.FilesDeleted:N0} file(s), {outcome.DirsDeleted:N0} subfolder(s) removed).");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return (DeleteOutcome.Failed, $"Could not empty {full}: {ex.Message}");
            }
        }, cancellationToken);
    }

    private static IEnumerable<string> ProtectedSystemTrees()
    {
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
        };

        foreach (var root in roots)
        {
            var normalized = Normalize(root);
            if (!string.IsNullOrEmpty(normalized))
            {
                yield return normalized;
            }
        }
    }

    private static IEnumerable<string> ProtectedExactDirectories()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = new[]
        {
            userProfile,
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            string.IsNullOrWhiteSpace(userProfile) ? string.Empty : Path.Combine(userProfile, "AppData"),
            string.IsNullOrWhiteSpace(userProfile) ? string.Empty : Path.Combine(userProfile, "AppData", "LocalLow"),
            Path.GetDirectoryName(userProfile) ?? string.Empty
        };

        foreach (var root in roots)
        {
            var normalized = Normalize(root);
            if (!string.IsNullOrEmpty(normalized))
            {
                yield return normalized;
            }
        }
    }

    private static bool TrySendToRecycleBin(string fullPath, out int errorCode)
    {
        const uint FO_DELETE = 0x0003;
        const ushort FOF_SILENT = 0x0004;
        const ushort FOF_NOCONFIRMATION = 0x0010;
        const ushort FOF_ALLOWUNDO = 0x0040;
        const ushort FOF_NOERRORUI = 0x0400;

        var op = new SHFILEOPSTRUCT
        {
            wFunc = FO_DELETE,
            pFrom = fullPath + "\0\0",
            fFlags = (ushort)(FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI)
        };

        errorCode = SHFileOperation(ref op);
        return errorCode == 0 && !op.fAnyOperationsAborted;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", EntryPoint = "SHFileOperationW", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT FileOp);

    private static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            var full = Path.GetFullPath(path);
            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Length <= 3
                ? full
                : full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path.Trim();
        }
    }
}
