using System;
using System.IO;
using System.Text;
using DevTools.Launcher;
using Xunit;

namespace DiskUsageAnalyzer.Tests;

public sealed class LauncherConfigTests : IDisposable
{
    private readonly string _root;
    private readonly string _versionDir;
    private readonly string _settingsDir;
    private readonly string? _originalLocalAppData;

    public LauncherConfigTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "devtools-launcher-cfg-" + Guid.NewGuid().ToString("N"));
        _versionDir = Path.Combine(_root, "versions", "v1.2.1-test");
        _settingsDir = Path.Combine(_root, "DevTools");
        Directory.CreateDirectory(_versionDir);
        Directory.CreateDirectory(_settingsDir);
        File.WriteAllText(Path.Combine(_versionDir, "DevTools.exe"), string.Empty);
        File.WriteAllText(Path.Combine(_root, "current.json"), "{\"directory\":\"versions\\\\v1.2.1-test\"}");

        _originalLocalAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        Environment.SetEnvironmentVariable("LOCALAPPDATA", _root);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("LOCALAPPDATA", _originalLocalAppData);
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void ReadsEscapedUtf16RunAsAdministratorPreference()
    {
        var settings = Path.Combine(_settingsDir, "settings.json");
        File.WriteAllText(
            settings,
            "{\"ProcessView\":{\"RunAsAdministrator\":true},\"\\u0052unAsAdministrator\":false}",
            Encoding.Unicode);

        var ok = LauncherConfig.TryReadLaunchConfiguration(_root, false, false, out var dir, out var elevate);

        Assert.True(ok);
        Assert.Equal(_versionDir, dir);
        Assert.False(elevate);
    }

    [Fact]
    public void RejectsTrailingSecondJsonObject()
    {
        var settings = Path.Combine(_settingsDir, "settings.json");
        File.WriteAllText(settings, "{\"RunAsAdministrator\":false}{\"extra\":true}");

        var ok = LauncherConfig.TryReadLaunchConfiguration(_root, false, false, out _, out _);

        Assert.False(ok);
    }

    [Fact]
    public void RejectsDuplicateCaseInsensitivePropertyNames()
    {
        var settings = Path.Combine(_settingsDir, "settings.json");
        File.WriteAllText(settings, "{\"RunAsAdministrator\":true,\"runasadministrator\":false}");

        var ok = LauncherConfig.TryReadLaunchConfiguration(_root, false, false, out _, out _);

        Assert.False(ok);
    }

    [Fact]
    public void ShouldRunUpdaterRespectsSixHourWindow()
    {
        var now = DateTimeOffset.UtcNow;
        File.WriteAllText(
            Path.Combine(_root, "update-state.json"),
            "{\"checkedAt\":\"" + now.AddHours(-2).ToString("o") + "\"}");
        Assert.False(LauncherConfig.ShouldRunUpdater(_root, now));

        File.WriteAllText(
            Path.Combine(_root, "update-state.json"),
            "{\"checkedAt\":\"" + now.AddHours(-7).ToString("o") + "\"}");
        Assert.True(LauncherConfig.ShouldRunUpdater(_root, now));
    }
}
