using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using DevTools.Infrastructure;

namespace DevTools.Launcher;

internal static class Program
{
    private const string ElevationMessage =
        "DevTools starts with administrator rights and the Windows prompt was declined. Approve the prompt, or open \"DevTools (no admin)\" from the Start menu.";

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args.Length == 2 && args[0] == "--register-shortcut")
            {
                ShellIdentity.RegisterShortcut(Path.GetFullPath(args[1]));
                return 0;
            }

            if (args.Length == 2 && args[0] == "--refresh-icon")
            {
                ShellIdentity.NotifyIconChanged(Path.GetFullPath(args[1]));
                return 0;
            }

            // DevTools starts as administrator by default; the app stores the user's choice in
            // its own settings.json. These flags override that choice for one launch:
            //   --no-admin  the "DevTools (no admin)" shortcut
            //   --admin     force elevation even when the preference says otherwise
            var elevateForOneLaunch = false;
            var noElevateForOneLaunch = false;
            foreach (var argument in args)
            {
                if (string.Equals(argument, "--no-admin", StringComparison.OrdinalIgnoreCase))
                {
                    noElevateForOneLaunch = true;
                }
                else if (string.Equals(argument, "--admin", StringComparison.OrdinalIgnoreCase))
                {
                    elevateForOneLaunch = true;
                }
            }

            string root = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            if (!LauncherConfig.TryReadLaunchConfiguration(
                root,
                noElevateForOneLaunch,
                elevateForOneLaunch,
                out string? versionDirectory,
                out bool elevate) ||
                versionDirectory is null)
            {
                return StartWithPowerShell(root, noElevateForOneLaunch, elevateForOneLaunch);
            }

            // Start the selected release before loading PowerShell for the background update.
            var app = new ProcessStartInfo(Path.Combine(versionDirectory, "DevTools.exe"))
            {
                // The shell is needed only for the RunAs verb.
                UseShellExecute = elevate,
                WorkingDirectory = versionDirectory
            };
            if (elevate)
            {
                app.Verb = "runas";
            }

            try
            {
                using (Process.Start(app)) { }
            }
            catch (Win32Exception error)
            {
                if (elevate)
                {
                    throw new InvalidOperationException(ElevationMessage, error);
                }

                throw;
            }

            if (LauncherConfig.ShouldRunUpdater(root, DateTimeOffset.UtcNow))
            {
                string updater = Path.Combine(versionDirectory, "Update-DevTools.ps1");
                if (!File.Exists(updater))
                {
                    updater = Path.Combine(root, "Update-DevTools.ps1");
                }

                using (StartScript(root, updater, string.Empty)) { }
            }

            return 0;
        }
        catch (Exception error)
        {
            // Only silent registration calls report through a file; a human who
            // launched DevTools gets a dialog instead.
            if (args.Length > 0 && (args[0] == "--register-shortcut" || args[0] == "--refresh-icon"))
            {
                File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "registration-error.txt"), error.ToString());
                return 1;
            }

            ShowErrorDialog(error.Message);
            return 1;
        }
    }

    private static int StartWithPowerShell(string root, bool noElevate, bool forceElevation)
    {
        var arguments = noElevate ? " -NoElevate" : forceElevation ? " -Elevate" : string.Empty;
        using var child = StartScript(root, Path.Combine(root, "Start-DevTools.ps1"), arguments);
        if (child is null)
        {
            throw new InvalidOperationException("DevTools could not start PowerShell.");
        }

        child.WaitForExit();
        if (child.ExitCode == 2)
        {
            throw new InvalidOperationException(ElevationMessage);
        }

        if (child.ExitCode != 0)
        {
            throw new InvalidOperationException("DevTools could not start. Run Install-DevTools.ps1 to repair the installation.");
        }

        return 0;
    }

    private static Process? StartScript(string root, string script, string arguments)
    {
        var shell = File.ReadAllText(Path.Combine(root, "powershell-path.txt")).Trim();
        var command = "-NoProfile -WindowStyle Hidden -File \"" + script + "\" -InstallRoot \"" + root + "\"" + arguments;
        var start = new ProcessStartInfo(shell, command)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = root
        };
        return Process.Start(start);
    }

    private static void ShowErrorDialog(string message)
    {
        const uint mbOk = 0x00000000;
        const uint mbIconError = 0x00000010;
        _ = MessageBoxW(IntPtr.Zero, message, "DevTools", mbOk | mbIconError);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}
