param([string]$Out = (Join-Path $env:TEMP "devtools-dev.png"))

Add-Type -AssemblyName System.Drawing
Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Drawing;
public static class CapW {
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
  public struct RECT { public int Left, Top, Right, Bottom; }
  public static string Save(IntPtr hwnd, string path) {
    SetProcessDPIAware();
    RECT r; GetWindowRect(hwnd, out r);
    int w = r.Right - r.Left, hgt = r.Bottom - r.Top;
    using (var bmp = new Bitmap(w, hgt)) {
      using (var g = Graphics.FromImage(bmp)) {
        IntPtr hdc = g.GetHdc();
        PrintWindow(hwnd, hdc, 2);
        g.ReleaseHdc(hdc);
      }
      bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }
    return w + "x" + hgt;
  }
}
'@

$p = Get-Process DevTools | Sort-Object StartTime -Descending | Select-Object -First 1
if (-not $p) { throw "DevTools is not running." }
[CapW]::Save($p.MainWindowHandle, $Out)
