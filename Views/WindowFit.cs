using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace GH3_Sync.Views;

internal static class WindowFit
{
    internal static (double Width, double Height) LogicalArea(int width, int height, DpiScale dpi) =>
        (Math.Floor(width / dpi.DpiScaleX), Math.Floor(height / dpi.DpiScaleY));

    internal static double Scale(double width, double height, double designWidth, double designHeight) =>
        width > 0 && height > 0 ? Math.Min(1, Math.Min(width / designWidth, height / designHeight)) : 1;

    public static void Attach(Window window)
    {
        var root = (FrameworkElement)window.Content;
        double designWidth = window.MinWidth, designHeight = window.MinHeight;
        var transform = new ScaleTransform();
        root.LayoutTransform = transform;

        void ResizeContent()
        {
            if (window.WindowState == WindowState.Minimized) return;
            var scale = Scale(window.ActualWidth, window.ActualHeight, designWidth, designHeight);
            transform.ScaleX = transform.ScaleY = scale;
        }

        void Fit(double width, double height)
        {
            if (width <= 0 || height <= 0) return;
            window.MinWidth = Math.Min(designWidth, width);
            window.MinHeight = Math.Min(designHeight, height);
            if (window.WindowState == WindowState.Normal)
            {
                if (window.Width > width) window.Width = width;
                if (window.Height > height) window.Height = height;
            }
            ResizeContent();
        }

        void MonitorChanged()
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero || window.WindowState == WindowState.Minimized) return;
            var bounds = System.Windows.Forms.Screen.FromHandle(hwnd).WorkingArea;
            var area = LogicalArea(bounds.Width, bounds.Height, VisualTreeHelper.GetDpi(window));
            Fit(area.Width, area.Height);
        }

        // Bound initial dimensions before centering. Recheck after the actual HWND has a monitor.
        var initial = SystemParameters.WorkArea;
        Fit(initial.Width, initial.Height);
        window.SourceInitialized += (_, _) => MonitorChanged();
        window.SizeChanged += (_, _) => ResizeContent();
        window.DpiChanged += (_, _) => window.Dispatcher.InvokeAsync(MonitorChanged);
        window.LocationChanged += (_, _) => MonitorChanged();
        window.StateChanged += (_, _) => MonitorChanged();
    }
}
