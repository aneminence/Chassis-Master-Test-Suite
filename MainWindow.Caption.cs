using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using Chassis_Master_Test_Suite.Localization;

namespace Chassis_Master_Test_Suite;

public partial class MainWindow
{
    private readonly WindowChrome _chrome = new()
    {
        UseAeroCaptionButtons = false,
        GlassFrameThickness = new Thickness(1)
    };

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    [DllImport("user32.dll")]
    private static extern nint SetCapture(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    private bool _trackingMaximize;
    private bool _maximizeHover;

    private void InitializeWindowCaption()
    {
        RefreshCaptionFrame(VisualTreeHelper.GetDpi(this));
        WindowChrome.SetWindowChrome(this, _chrome);
        var source = (HwndSource)PresentationSource.FromVisual(this);
        source.AddHook(CaptionWindowProc);
        Closed += (_, _) => source.RemoveHook(CaptionWindowProc);
        StateChanged += (_, _) => RefreshCaptionFrame(VisualTreeHelper.GetDpi(this));
        DpiChanged += (_, e) => RefreshCaptionFrame(e.NewDpi);
    }

    private void RefreshCaptionFrame(DpiScale scale)
    {
        if (WindowState == WindowState.Minimized) return;

        // Maximized HWNDs extend beyond the monitor's work area by the invisible
        // resize frame. Inset all four sides, including the shared bottom axis.
        bool maximized = WindowState == WindowState.Maximized;
        uint dpi = (uint)Math.Round(scale.PixelsPerInchX);
        const int smCxSizeFrame = 32, smCySizeFrame = 33, smCxPaddedBorder = 92;
        int pad = GetSystemMetricsForDpi(smCxPaddedBorder, dpi);
        double x = (GetSystemMetricsForDpi(smCxSizeFrame, dpi) + pad) / scale.DpiScaleX;
        double y = (GetSystemMetricsForDpi(smCySizeFrame, dpi) + pad) / scale.DpiScaleY;
        WorkspaceFrame.Margin = maximized ? new Thickness(x, y, x, y) : default;
        _chrome.ResizeBorderThickness = maximized ? default : new Thickness(5);
        _chrome.CaptionHeight = WindowCaption.Height + WorkspaceFrame.Margin.Top - _chrome.ResizeBorderThickness.Top;
        UpdateMaximizeButton();
    }

    private void UpdateMaximizeButton()
    {
        bool maximized = WindowState == WindowState.Maximized;
        WindowMaximize.Content = maximized ? "\uE923" : "\uE922";
        WindowMaximize.ToolTip = Loc.T(maximized ? "Layout.Restore" : "Layout.Maximize");
    }

    // Leave movement, sizing, double click and the caption menu to WindowChrome.
    // The system needs the actual maximize bounds for the Windows 11 snap flyout.
    private nint CaptionWindowProc(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int wmNcHitTest = 0x84, wmNcMouseMove = 0xA0, wmNcMouseLeave = 0x2A2;
        const int wmNcLeftDown = 0xA1, wmMouseMove = 0x200, wmLeftUp = 0x202, wmCaptureChanged = 0x215;
        const int htSysMenu = 3, htMaxButton = 9;
        static Point Unpack(nint value) => new(unchecked((short)value), unchecked((short)(value >> 16)));

        if (message == wmNcHitTest && WindowCaption.IsLoaded)
        {
            var p = WindowCaption.PointFromScreen(Unpack(lParam));
            if (p.Y < 0 || p.Y >= WindowCaption.ActualHeight) return 0;

            // Buttons fill the top edge when maximized. Otherwise retain resize grips.
            if (WindowState == WindowState.Normal && p.X >= WindowCaption.ActualWidth - WindowControls.ActualWidth)
            {
                bool right = p.X >= WindowCaption.ActualWidth - _chrome.ResizeBorderThickness.Right;
                bool top = p.Y < _chrome.ResizeBorderThickness.Top;
                if (right || top)
                {
                    const int htRight = 11, htTop = 12, htTopRight = 14;
                    handled = true;
                    return right ? (top ? htTopRight : htRight) : htTop;
                }
            }
            if (Inside(SystemMenuIcon, p))
            {
                handled = true;
                return htSysMenu;
            }
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) && Inside(WindowMaximize, p))
            {
                handled = true;
                return htMaxButton;
            }
        }
        else if (message == wmNcLeftDown && wParam == htMaxButton)
        {
            // HTMAXBUTTON bypasses WPF Button input. Capture until release so a
            // drag out of the button cancels, just as for a normal button.
            SetCapture(hwnd);
            _trackingMaximize = true;
            handled = true;
        }
        else if (message == wmCaptureChanged)
        {
            _trackingMaximize = false;
            SetMaximizeHover(false);
        }
        else if (_trackingMaximize && message is wmLeftUp or wmMouseMove)
        {
            var target = HwndSource.FromHwnd(hwnd)!.CompositionTarget!;
            var client = target.TransformFromDevice.Transform(Unpack(lParam));
            bool inside = Inside(WindowMaximize, TranslatePoint(client, WindowCaption));
            SetMaximizeHover(inside);
            if (message == wmLeftUp)
            {
                ReleaseCapture();
                handled = true;
                if (inside) ToggleWindowState();
            }
        }
        else if (message is wmNcMouseMove or wmNcMouseLeave or wmMouseMove)
        {
            SetMaximizeHover(message == wmNcMouseMove && wParam == htMaxButton);
        }
        return 0;
    }

    private bool Inside(FrameworkElement element, Point captionPoint) =>
        new Rect(element.RenderSize).Contains(WindowCaption.TranslatePoint(captionPoint, element));

    private void SetMaximizeHover(bool hover)
    {
        if (hover == _maximizeHover) return;
        _maximizeHover = hover;
        if (hover) WindowMaximize.SetResourceReference(Control.BackgroundProperty, "ToolButtonHoverBackground");
        else WindowMaximize.ClearValue(Control.BackgroundProperty);
    }

    private void WindowMinimize_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void WindowClose_Click(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    private void WindowMaximize_Click(object sender, RoutedEventArgs e) => ToggleWindowState();

    private void ToggleWindowState()
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }
}
