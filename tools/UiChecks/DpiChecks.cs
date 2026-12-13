using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Xml.Linq;
using GH3_Sync.Views;

internal static class DpiChecks
{
    [DllImport("user32.dll")]
    private static extern IntPtr GetWindowDpiAwarenessContext(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool AreDpiAwarenessContextsEqual(IntPtr first, IntPtr second);

    public static void VerifyWindow(IntPtr hwnd)
    {
        if (!AreDpiAwarenessContextsEqual(GetWindowDpiAwarenessContext(hwnd), new IntPtr(-4)))
            throw new Exception("WPF window did not use per-monitor V2 awareness.");
    }

    public static void VerifyHighway()
    {
        var xaml = XElement.Load(System.IO.Path.Combine(AppContext.BaseDirectory, "Highway.xaml"));
        xaml.Attribute(XName.Get("Class", "http://schemas.microsoft.com/winfx/2006/xaml"))!.Remove();
        string[] events = ["Click","KeyDown","KeyUp","MouseLeftButtonDown","MouseRightButtonDown",
            "PreviewMouseLeftButtonDown","PreviewMouseLeftButtonUp","SelectionChanged","SizeChanged","ValueChanged"];
        xaml.DescendantsAndSelf().Attributes().Where(a => events.Contains(a.Name.LocalName)).Remove();
        foreach (var source in xaml.Descendants().Attributes("Source").Where(a => a.Value.EndsWith("Theme.xaml")))
            source.Value = "/UiChecks;component/Themes/" + source.Value;
        var window = (Window)XamlReader.Parse(xaml.ToString());
        var root = (Grid)window.Content;
        var save = (Button)window.FindName("SaveEditsBtn");
        var canvas = (Canvas)window.FindName("HighwayCanvas");
        ((StackPanel)window.FindName("EditorActionPanel")).Visibility = Visibility.Visible;
        ((TextBlock)window.FindName("LoopStatusText")).Text = "Loop 01:10 → 01:40";
        window.Content = null;
        root.Resources = window.Resources;
        foreach (var size in new[] { new Size(804, 581), new Size(924, 701), new Size(944, 453) })
        {
            var scale = WindowFit.Scale(size.Width + 16, size.Height + 39, window.MinWidth, window.MinHeight);
            root.LayoutTransform = new System.Windows.Media.ScaleTransform(scale, scale);
            root.Measure(size);
            root.Arrange(new Rect(size));
            root.UpdateLayout();
            var edge = save.TranslatePoint(new Point(save.ActualWidth, 0), root).X;
            var editor = (FrameworkElement)save.Parent;
            var slot = System.Windows.Controls.Primitives.LayoutInformation.GetLayoutSlot(editor);
            if (slot.Width < editor.ActualWidth - 1 || (edge + 16) * scale > size.Width + 1 ||
                edge > root.ActualWidth + 1 || save.ActualWidth < 100 || canvas.ActualHeight < 100)
                throw new Exception($"Highway editor clipped at {size}. Save edge {edge}, panel {root.ActualWidth}, stage {canvas.ActualHeight}.");
        }
        Console.WriteLine("PASS Highway editor save action and stage at minimum, default and scaled sizes");
    }

    public static void VerifyFit()
    {
        var work = WindowFit.LogicalArea(1920, 984, new DpiScale(2, 2));
        if (work != (960, 492)) throw new Exception("Work area conversion failed.");
        foreach (var (width, height) in new[] { (1060, 700), (820, 620) })
        {
            var probe = new Window
            {
                Content = new Grid(), Width = 12000, Height = 12000,
                MinWidth = width, MinHeight = height, ShowInTaskbar = false
            };
            WindowFit.Attach(probe);
            try
            {
                var handle = new System.Windows.Interop.WindowInteropHelper(probe).EnsureHandle();
                VerifyWindow(handle);
                var screen = System.Windows.Forms.Screen.FromHandle(handle).WorkingArea;
                var area = WindowFit.LogicalArea(screen.Width, screen.Height, System.Windows.Media.VisualTreeHelper.GetDpi(probe));
                if (probe.Width > area.Width || probe.Height > area.Height || probe.MinWidth > probe.Width || probe.MinHeight > probe.Height)
                    throw new Exception("Initial WPF dimensions exceed the active work area.");
            }
            finally { probe.Close(); }
            var scale = WindowFit.Scale(work.Width, work.Height, width, height);
            if (scale <= 0 || width * scale > work.Width + 0.01 || height * scale > work.Height + 0.01 ||
                WindowFit.Scale(1360, 880, width, height) != 1)
                throw new Exception("Window does not fit or did not return to original scale.");
        }
        Console.WriteLine("PASS per-monitor V2 HWND and main/Highway fit calculations");
    }
}
