using System;
using System.IO;
using System.Runtime.InteropServices;

namespace DevTools.Infrastructure;

public static unsafe class ShellIdentity
{
    public const string AppId = "Marvijo.DevTools";
    private static readonly Guid PropertySet = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
    private static readonly Guid PropertyStoreIid = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");

    public static void ConfigureProcess()
    {
        if (InstalledLauncher() is not null)
        {
            Marshal.ThrowExceptionForHR(SetCurrentProcessExplicitAppUserModelID(AppId));
        }
    }

    public static void ConfigureWindow(IntPtr window)
    {
        string? launcher = InstalledLauncher();
        if (launcher is null)
        {
            return;
        }

        Guid iid = PropertyStoreIid;
        Marshal.ThrowExceptionForHR(SHGetPropertyStoreForWindow(window, ref iid, out IntPtr store));
        try
        {
            Set(store, 2, "\"" + launcher + "\"");
            Set(store, 3, Path.Combine(Path.GetDirectoryName(launcher) ?? string.Empty, "DevTools.ico") + ",0");
            Set(store, 4, "DevTools");
            Set(store, 5, AppId);
            Commit(store);
        }
        finally
        {
            Release(store);
        }
    }

    public static void RegisterShortcut(string path)
    {
        Guid iid = PropertyStoreIid;
        Marshal.ThrowExceptionForHR(SHGetPropertyStoreFromParsingName(path, IntPtr.Zero, 2, ref iid, out IntPtr store));
        try
        {
            Set(store, 5, AppId);
            Commit(store);
        }
        finally
        {
            Release(store);
        }

        SHChangeNotify(0x00002000, 0x0005, path, IntPtr.Zero);
    }

    public static void NotifyIconChanged(string iconPath)
    {
        if (!string.IsNullOrEmpty(iconPath))
        {
            SHChangeNotify(0x00002000, 0x0005, iconPath, IntPtr.Zero);
        }

        SHChangeNotifyPtr(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero);
    }

    private static string? InstalledLauncher()
    {
        var version = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
        if (version.Parent is null || version.Parent.Name != "versions" || version.Parent.Parent is null)
        {
            return null;
        }

        string launcher = Path.Combine(version.Parent.Parent.FullName, "DevTools.Launcher.exe");
        return File.Exists(launcher) ? launcher : null;
    }

    private static void Set(IntPtr store, uint id, string text)
    {
        var key = new PropertyKey { Format = PropertySet, Id = id };
        var value = new PropVariant { Type = 31, Pointer = Marshal.StringToCoTaskMemUni(text) };
        try
        {
            IntPtr* vtable = *(IntPtr**)store;
            var setValue = (delegate* unmanaged[Stdcall]<IntPtr, PropertyKey*, PropVariant*, int>)vtable[6];
            Marshal.ThrowExceptionForHR(setValue(store, &key, &value));
        }
        finally
        {
            Marshal.FreeCoTaskMem(value.Pointer);
        }
    }

    private static void Commit(IntPtr store)
    {
        IntPtr* vtable = *(IntPtr**)store;
        var commit = (delegate* unmanaged[Stdcall]<IntPtr, int>)vtable[7];
        Marshal.ThrowExceptionForHR(commit(store));
    }

    private static void Release(IntPtr store)
    {
        if (store == IntPtr.Zero)
        {
            return;
        }

        IntPtr* vtable = *(IntPtr**)store;
        var release = (delegate* unmanaged[Stdcall]<IntPtr, uint>)vtable[2];
        release(store);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid Format;
        public uint Id;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Pointer;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    [DllImport("shell32.dll")]
    private static extern int SHGetPropertyStoreForWindow(IntPtr window, ref Guid iid, out IntPtr store);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetPropertyStoreFromParsingName(string path, IntPtr bind, uint flags, ref Guid iid, out IntPtr store);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(uint eventId, uint flags, string item, IntPtr other);

    [DllImport("shell32.dll", EntryPoint = "SHChangeNotify")]
    private static extern void SHChangeNotifyPtr(uint eventId, uint flags, IntPtr item, IntPtr other);
}
