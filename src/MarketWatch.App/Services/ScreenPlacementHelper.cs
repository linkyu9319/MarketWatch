using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using WinForms = System.Windows.Forms;

namespace MarketWatch.App.Services;

public static class ScreenPlacementHelper
{
    private static readonly IntPtr HwndTopmost = new(-1);
    private const uint SwpNosize = 0x0001;
    private const uint SwpNomove = 0x0002;
    private const uint SwpNoactivate = 0x0010;
    private const uint SwpShowwindow = 0x0040;
    private const uint FlashwTray = 0x00000002;
    private const uint FlashwTimerNoFg = 0x0000000C;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashWInfo
    {
        public uint cbSize;
        public IntPtr hwnd;
        public uint dwFlags;
        public uint uCount;
        public uint dwTimeout;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);

    [DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FlashWInfo pwfi);

    /// <summary>
    /// Centers a WPF window on the active monitor in physical pixels (Per-Monitor V2 DPI safe)
    /// and explicitly promotes it to the top of the HWND_TOPMOST Z-order above all windows
    /// (including MiniFloatingWindow) without stealing keyboard focus.
    /// </summary>
    public static void CenterAndPromoteTopmost(Window window, Window? preferredOwner = null, bool flashTaskbar = true)
    {
        try
        {
            if (window.WindowState == WindowState.Minimized)
            {
                window.WindowState = WindowState.Normal;
            }

            var screen = ResolveTargetScreen(preferredOwner);
            var workAreaPx = screen.WorkingArea;
            var hwnd = new WindowInteropHelper(window).Handle;

            if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out var rect))
            {
                var winWPx = Math.Max(320, rect.Right - rect.Left);
                var winHPx = Math.Max(220, rect.Bottom - rect.Top);

                var xPx = Math.Clamp(
                    workAreaPx.Left + (workAreaPx.Width - winWPx) / 2,
                    workAreaPx.Left,
                    Math.Max(workAreaPx.Left, workAreaPx.Right - winWPx));
                var yPx = Math.Clamp(
                    workAreaPx.Top + (workAreaPx.Height - winHPx) / 2,
                    workAreaPx.Top,
                    Math.Max(workAreaPx.Top, workAreaPx.Bottom - winHPx));

                // Explicit Win32 SetWindowPos(HWND_TOPMOST) reliably brings ShowActivated=False popups
                // strictly above MiniFloatingWindow and other foreground apps across mixed-DPI screens.
                SetWindowPos(hwnd, HwndTopmost, xPx, yPx, 0, 0, SwpNosize | SwpNoactivate | SwpShowwindow);

                if (flashTaskbar)
                {
                    var fi = new FlashWInfo
                    {
                        cbSize = (uint)Marshal.SizeOf<FlashWInfo>(),
                        hwnd = hwnd,
                        dwFlags = FlashwTray | FlashwTimerNoFg,
                        uCount = 3,
                        dwTimeout = 0
                    };
                    FlashWindowEx(ref fi);
                }
                return;
            }

            CenterOnCurrentWorkArea(window, preferredOwner);
            PromoteTopmostNoActivate(window);
        }
        catch
        {
            CenterOnCurrentWorkArea(window, preferredOwner);
        }
    }

    public static void PromoteTopmostNoActivate(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero)
            {
                SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0, SwpNomove | SwpNosize | SwpNoactivate | SwpShowwindow);
            }
        }
        catch { }
    }

    /// <summary>
    /// Centers a WPF window on the screen containing the cursor (or active owner window),
    /// properly accounting for Per-Monitor V2 DPI scaling.
    /// </summary>
    public static void CenterOnCurrentWorkArea(Window window, Window? preferredOwner = null)
    {
        var screen = ResolveTargetScreen(preferredOwner);
        var workAreaPx = screen.WorkingArea;

        var dpiScaleX = 1.0;
        var dpiScaleY = 1.0;

        var source = PresentationSource.FromVisual(window)
            ?? (preferredOwner is not null ? PresentationSource.FromVisual(preferredOwner) : null);

        if (source?.CompositionTarget is not null)
        {
            dpiScaleX = source.CompositionTarget.TransformToDevice.M11;
            dpiScaleY = source.CompositionTarget.TransformToDevice.M22;
        }

        var workLeft = workAreaPx.Left / dpiScaleX;
        var workTop = workAreaPx.Top / dpiScaleY;
        var workWidth = workAreaPx.Width / dpiScaleX;
        var workHeight = workAreaPx.Height / dpiScaleY;

        var winW = window.ActualWidth > 0 ? window.ActualWidth : window.Width;
        var winH = window.ActualHeight > 0 ? window.ActualHeight : window.Height;

        if (double.IsNaN(winW) || winW <= 0) winW = 460;
        if (double.IsNaN(winH) || winH <= 0) winH = 340;

        window.Left = Math.Max(workLeft, workLeft + (workWidth - winW) / 2.0);
        window.Top = Math.Max(workTop, workTop + (workHeight - winH) / 2.0);
    }

    public static Rect GetCurrentScreenBoundsDip(Window? referenceWindow = null)
    {
        var screen = ResolveTargetScreen(referenceWindow);
        var bounds = screen.Bounds;

        var dpiScaleX = 1.0;
        var dpiScaleY = 1.0;
        var source = referenceWindow is not null ? PresentationSource.FromVisual(referenceWindow) : null;
        if (source?.CompositionTarget is not null)
        {
            dpiScaleX = source.CompositionTarget.TransformToDevice.M11;
            dpiScaleY = source.CompositionTarget.TransformToDevice.M22;
        }

        return new Rect(
            bounds.Left / dpiScaleX,
            bounds.Top / dpiScaleY,
            bounds.Width / dpiScaleX,
            bounds.Height / dpiScaleY);
    }

    public static void PositionMiniWindowDefault(Window window, double? savedLeft, double? savedTop)
    {
        var screen = WinForms.Screen.PrimaryScreen ?? WinForms.Screen.AllScreens.First();
        var workArea = screen.WorkingArea;
        var source = PresentationSource.FromVisual(window);
        var scaleX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        var scaleY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;

        var wLeft = workArea.Left / scaleX;
        var wTop = workArea.Top / scaleY;
        var wWidth = workArea.Width / scaleX;

        if (savedLeft.HasValue && savedTop.HasValue)
        {
            // Ensure saved coordinates are within at least one connected screen
            var ptPx = new System.Drawing.Point((int)(savedLeft.Value * scaleX), (int)(savedTop.Value * scaleY));
            if (WinForms.Screen.AllScreens.Any(s => s.WorkingArea.Contains(ptPx)))
            {
                window.Left = savedLeft.Value;
                window.Top = savedTop.Value;
                return;
            }
        }

        var winW = window.ActualWidth > 0 ? window.ActualWidth : (double.IsNaN(window.Width) ? 310 : window.Width);
        window.Left = Math.Max(wLeft, wLeft + wWidth - winW - 20);
        window.Top = wTop + 20;
    }

    private static WinForms.Screen ResolveTargetScreen(Window? preferredOwner)
    {
        try
        {
            if (preferredOwner is not null && preferredOwner.IsVisible)
            {
                var hwnd = new WindowInteropHelper(preferredOwner).Handle;
                if (hwnd != IntPtr.Zero)
                    return WinForms.Screen.FromHandle(hwnd);
            }
            return WinForms.Screen.FromPoint(WinForms.Cursor.Position);
        }
        catch
        {
            return WinForms.Screen.PrimaryScreen ?? WinForms.Screen.AllScreens.First();
        }
    }
}
