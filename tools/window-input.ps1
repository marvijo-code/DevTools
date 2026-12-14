param(
    [Parameter(Mandatory = $true)][ValidateSet('scroll', 'drag')][string]$Action,
    [int]$Delta = -600,
    [int]$FromX = 0,
    [int]$FromY = 0,
    [int]$ToX = 0,
    [int]$ToY = 0
)

Add-Type -AssemblyName System.Drawing
Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class Msg {
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll", SetLastError=true)] public static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  public struct RECT { public int Left, Top, Right, Bottom; }
  const uint WM_MOUSEWHEEL = 0x020A;
  const uint WM_LBUTTONDOWN = 0x0201;
  const uint WM_LBUTTONUP = 0x0202;
  const uint WM_MOUSEMOVE = 0x0200;
  const uint MK_LBUTTON = 0x0001;

  static IntPtr Pack(int x, int y) { return (IntPtr)((y << 16) | (x & 0xFFFF)); }

  public static void Scroll(IntPtr hwnd, int delta, int x, int y) {
    SetProcessDPIAware();
    RECT r; GetWindowRect(hwnd, out r);
    int clientX = x - r.Left, clientY = y - r.Top;
    int wParam = (delta << 16);
    PostMessage(hwnd, WM_MOUSEWHEEL, (IntPtr)wParam, Pack(clientX, clientY));
  }

  public static void Drag(IntPtr hwnd, int fromX, int fromY, int toX, int toY) {
    SetProcessDPIAware();
    RECT r; GetWindowRect(hwnd, out r);
    PostMessage(hwnd, WM_LBUTTONDOWN, (IntPtr)MK_LBUTTON, Pack(fromX - r.Left, fromY - r.Top));
    int steps = 20;
    for (int i = 1; i <= steps; i++) {
      int x = fromX + (toX - fromX) * i / steps;
      int y = fromY + (toY - fromY) * i / steps;
      PostMessage(hwnd, WM_MOUSEMOVE, (IntPtr)MK_LBUTTON, Pack(x - r.Left, y - r.Top));
      System.Threading.Thread.Sleep(15);
    }
    PostMessage(hwnd, WM_LBUTTONUP, IntPtr.Zero, Pack(toX - r.Left, toY - r.Top));
  }
}
'@

$p = Get-Process DevTools | Sort-Object StartTime -Descending | Select-Object -First 1
if (-not $p) { throw "DevTools is not running." }

if ($Action -eq 'scroll') {
    [Msg]::Scroll($p.MainWindowHandle, $Delta, 700, 600)
}
else {
    [Msg]::Drag($p.MainWindowHandle, $FromX, $FromY, $ToX, $ToY)
}
