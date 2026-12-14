namespace DevTools.Services;

/// <summary>
/// Finds the folder that holds local git repositories on this machine. Checks <c>REPOS_ROOT</c> first,
/// then common developer layouts under the user profile and system drive, preferring a folder that
/// already contains at least one git checkout.
/// </summary>
internal static class RepositoryRootLocator
{
    public static string Resolve()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        return Resolve(
            Environment.GetEnvironmentVariable,
            userProfile,
            systemRoot,
            Directory.Exists,
            HasRepositories);
    }

    internal static string Resolve(
        Func<string, string?> getEnvironmentVariable,
        string userProfile,
        string systemRoot,
        Func<string, bool> directoryExists,
        Func<string, bool> hasRepositories)
    {
        var configuredPath = getEnvironmentVariable("REPOS_ROOT");
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            return configuredPath.Trim();
        }

        var candidates = new List<string>(5);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            candidates.Add(Path.Combine(userProfile, "source", "repos"));
            candidates.Add(Path.Combine(userProfile, "repos"));
            candidates.Add(Path.Combine(userProfile, "projects"));
            candidates.Add(Path.Combine(userProfile, "dev"));
        }

        if (!string.IsNullOrWhiteSpace(systemRoot))
        {
            candidates.Add(Path.Combine(systemRoot, "dev"));
        }

        foreach (var candidate in candidates)
        {
            if (hasRepositories(candidate))
            {
                return candidate;
            }
        }

        foreach (var candidate in candidates)
        {
            if (directoryExists(candidate))
            {
                return candidate;
            }
        }

        return !string.IsNullOrWhiteSpace(userProfile) ? userProfile : systemRoot;
    }

    /// <summary>True when the folder holds at least one normal checkout (a <c>.git</c> folder).</summary>
    public static bool HasRepositories(string rootPath)
    {
        try
        {
            return Directory.Exists(rootPath) &&
                   Directory.EnumerateDirectories(rootPath).Any(path => Directory.Exists(Path.Combine(path, ".git")));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}