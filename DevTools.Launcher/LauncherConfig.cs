using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace DevTools.Launcher;

public static class LauncherConfig
{
    private const int MaxJsonLength = 2_097_152;

    public static bool TryReadLaunchConfiguration(
        string root,
        bool noElevate,
        bool forceElevation,
        out string? versionDirectory,
        out bool elevate)
    {
        versionDirectory = null;
        elevate = !noElevate;
        try
        {
            if (ReadProperty(Path.Combine(root, "current.json"), "directory") is not string version ||
                string.IsNullOrWhiteSpace(version))
            {
                return false;
            }

            var boundary = Path.GetFullPath(Path.Combine(root, "versions")) + Path.DirectorySeparatorChar;
            var directory = Path.GetFullPath(Path.Combine(root, version));
            if (!directory.StartsWith(boundary, StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(Path.Combine(directory, "DevTools.exe")))
            {
                return false;
            }

            if (!noElevate && !forceElevation)
            {
                var localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? string.Empty;
                var settingsPath = Path.Combine(localAppData, "DevTools", "settings.json");
                if (File.Exists(settingsPath))
                {
                    var preference = ReadProperty(settingsPath, "RunAsAdministrator");
                    if (preference is not null)
                    {
                        if (preference is not bool flag)
                        {
                            return false;
                        }

                        elevate = flag;
                    }
                }
            }

            versionDirectory = directory;
            return true;
        }
        catch (Exception)
        {
            // The startup script handles installation repair and legacy settings.
            return false;
        }
    }

    public static bool ShouldRunUpdater(string root, DateTimeOffset now)
    {
        try
        {
            var checkedAt = ReadProperty(Path.Combine(root, "update-state.json"), "checkedAt") as string;
            // Keep the interval in sync with Update-DevTools.ps1, which also runs directly.
            return !DateTimeOffset.TryParse(checkedAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var previous) ||
                now - previous >= TimeSpan.FromHours(6);
        }
        catch (Exception)
        {
            return true;
        }
    }

    internal static object? ReadProperty(string path, string name)
    {
        var json = File.ReadAllText(path);
        if (json.Length > MaxJsonLength)
        {
            throw new InvalidDataException("The startup configuration is too large.");
        }

        var trimmed = json.Trim();
        if (trimmed == "null")
        {
            return null;
        }

        byte[] utf8 = Encoding.UTF8.GetBytes(trimmed);
        var options = new JsonReaderOptions
        {
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow,
            MaxDepth = 100
        };

        var reader = new Utf8JsonReader(utf8, options);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            throw new InvalidDataException("The startup configuration must contain one JSON object.");
        }

        object? value = null;
        var hasMatch = false;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                break;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new InvalidDataException("Unexpected JSON token in startup configuration.");
            }

            var propertyName = reader.GetString();
            if (!reader.Read())
            {
                throw new InvalidDataException("Truncated JSON property in startup configuration.");
            }

            if (!string.Equals(propertyName, name, StringComparison.OrdinalIgnoreCase))
            {
                reader.Skip();
                continue;
            }

            if (hasMatch)
            {
                throw new InvalidDataException("The startup configuration contains ambiguous property names.");
            }

            hasMatch = true;
            value = reader.TokenType switch
            {
                JsonTokenType.String => reader.GetString(),
                JsonTokenType.True => true,
                JsonTokenType.False => false,
                JsonTokenType.Null => null,
                _ => throw new InvalidDataException("The startup configuration property has an unexpected value type.")
            };
        }

        // Reject any trailing content or second JSON object after the root object.
        if (reader.BytesConsumed < utf8.Length)
        {
            throw new InvalidDataException("The startup configuration must contain one JSON object.");
        }

        return value;
    }
}
