namespace DevTools.Services.FolderSizes;

/// <summary>
/// Classifies Windows OS/system folders and files so the Folder Browser's
/// "Show system files" toggle consistently hides or reveals system items
/// in both live-preview mode and completed-tree mode.
/// </summary>
public static class SystemPathFilter
{
    private static readonly HashSet<string> RootSystemFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows",
        "$Recycle.Bin",
        "System Volume Information",
        "Recovery",
        "Config.Msi",
        "MSOCache",
        "PerfLogs",
        "Documents and Settings",
        "ProgramData",
        "$WinREAgent",
        "$SysReset",
        "$WINDOWS.~BT",
        "$WINDOWS.~WS",
        "OneDriveTemp",
        "Boot",
        "EFI",
        "ESD"
    };

    private static readonly HashSet<string> RootSystemFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "pagefile.sys",
        "hiberfil.sys",
        "swapfile.sys",
        "DumpStack.log.tmp",
        "bootmgr",
        "BOOTNXT"
    };

    private static readonly string? WindowsDirectoryPath = NormalizeTrimmed(
        Environment.GetFolderPath(Environment.SpecialFolder.Windows));

    /// <summary>
    /// Returns true when <paramref name="fullPath"/> is a Windows OS/system folder
    /// that should be hidden while "Show system files" is unchecked.
    /// </summary>
    public static bool IsSystemFolder(string? fullPath, System.IO.FileAttributes? attributes = null)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return false;
        }

        if (attributes is { } attrs && (attrs & System.IO.FileAttributes.System) != 0)
        {
            return true;
        }

        var trimmed = NormalizeTrimmed(fullPath);
        if (string.IsNullOrEmpty(trimmed))
        {
            return false;
        }

        if (WindowsDirectoryPath is not null &&
            trimmed.Equals(WindowsDirectoryPath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var parent = Path.GetDirectoryName(trimmed);
        var root = Path.GetPathRoot(trimmed);
        if (string.IsNullOrEmpty(parent) || string.IsNullOrEmpty(root) ||
            !parent.Equals(root, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var name = Path.GetFileName(trimmed);
        return !string.IsNullOrEmpty(name) && RootSystemFolderNames.Contains(name);
    }

    /// <summary>
    /// Returns true when <paramref name="fullPath"/> is a Windows system file
    /// that should be hidden while "Show system files" is unchecked.
    /// </summary>
    public static bool IsSystemFile(string? fullPath, System.IO.FileAttributes? attributes = null)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return false;
        }

        if (attributes is { } attrs && (attrs & System.IO.FileAttributes.System) != 0)
        {
            return true;
        }

        var trimmed = NormalizeTrimmed(fullPath);
        if (string.IsNullOrEmpty(trimmed))
        {
            return false;
        }

        var parent = Path.GetDirectoryName(trimmed);
        var root = Path.GetPathRoot(trimmed);
        if (string.IsNullOrEmpty(parent) || string.IsNullOrEmpty(root) ||
            !parent.Equals(root, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var name = Path.GetFileName(trimmed);
        return !string.IsNullOrEmpty(name) && RootSystemFileNames.Contains(name);
    }

    private static string? NormalizeTrimmed(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        return Path.TrimEndingDirectorySeparator(path.Trim().Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar));
    }
}
