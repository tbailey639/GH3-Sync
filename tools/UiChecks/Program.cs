using System.Diagnostics;
using System.Xml.Linq;
using System.Windows.Markup;
using System.Windows;
using System.Windows.Controls;
using GH3_Sync.Views;

internal static class Program
{
    // Render the checked-in layout without starting the game watchers, network or account services.
    private static void CheckShell(int width)
    {
        var xaml = XElement.Load(System.IO.Path.Combine(AppContext.BaseDirectory, "Shell.xaml"));
        XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        xaml.Attribute(x + "Class")!.Remove();
        xaml.Attribute("Icon")!.Remove();
        string[] events = ["Expanded","Drop","DragOver","PreviewKeyDown","Click","MouseLeftButtonUp","Checked","SelectionChanged","TextChanged",
            "PreviewMouseWheel","KeyDown","Unchecked","MouseLeftButtonDown","ValueChanged","CheckedChanged","RequestNavigate","PasswordChanged","PreviewMouseLeftButtonUp"];
        xaml.DescendantsAndSelf().Attributes().Where(a => events.Contains(a.Name.LocalName)).Remove();
        foreach (var node in xaml.Descendants().Where(n => n.Name.NamespaceName.StartsWith("clr-namespace:")).ToList())
        {
            if (node.Name.LocalName.StartsWith("SongList")) node.Name = wpf + node.Name.LocalName.Replace("SongList", "ListBox");
            else node.ReplaceWith(new XElement(wpf + "Border"));
        }
        foreach (var source in xaml.Descendants().Attributes("Source").ToList())
        {
            if (source.Value.EndsWith("Theme.xaml")) source.Value = "/UiChecks;component/Themes/" + source.Value;
            else if (source.Value.StartsWith("pack:")) source.Remove();
        }
        var shell = (Window)XamlReader.Parse(xaml.ToString());
        var root = (FrameworkElement)shell.Content;
        shell.Content = null;
        root.Resources = shell.Resources;
        using var surface = new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("Layout", width, 880) { WindowStyle = 0 });
        surface.RootVisual = root;
        var pages = new[] { "PageCustoms","PageHome","PageCreator","PageP2P","PageSaves","PageSettings","PageAccount","PageFriends","PageAiTools","PageImport" }
            .Select(name => (FrameworkElement)shell.FindName(name)).ToArray();
        foreach (var page in pages)
        {
            foreach (var other in pages) other.Visibility = other == page ? Visibility.Visible : Visibility.Collapsed;
            root.UpdateLayout();
            if (page.ActualWidth <= 0) throw new Exception("Empty layout " + page.Name);
            if (page.ActualWidth > width - 228) throw new Exception("Page overflow " + page.Name);
            if (width == 1360 && System.Environment.GetEnvironmentVariable("GH3_LAYOUT_PREVIEW") == "1")
            {
                var image = new System.Windows.Media.Imaging.RenderTargetBitmap(850, 550, 60, 60, System.Windows.Media.PixelFormats.Pbgra32);
                image.Render(root);
                var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
                png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image));
                using var stream = System.IO.File.Create(System.IO.Path.Combine(AppContext.BaseDirectory, page.Name + ".png"));
                png.Save(stream);
            }
        }
        Console.WriteLine($"PASS {pages.Length} page layouts at width {width}");
    }

    [STAThread]
    private static void Main()
    {
        _ = new Application();
        foreach (var theme in new[] { "Dark", "Light", "StarPower", "FireFlames", "Synthwave" })
        {
            var colors = new ResourceDictionary { Source = new Uri($"/UiChecks;component/Themes/{theme}Theme.xaml", UriKind.Relative) };
            foreach (var key in new[] { "TextPrimary", "TextSecondary", "AccentFlameText", "BgCard", "CardSuccessTitle", "CardWarnTitle" })
                if (!colors.Contains(key)) throw new Exception($"{theme} lacks {key}");
            Console.WriteLine($"PASS {theme} palette");
        }
        foreach (var width in new[] { 1060, 1360, 1904 }) CheckShell(width);
        foreach (var count in new[] { 100, 500, 1000, 5000 })
        {
            int built = 0;
            var list = new SongList { MaxHeight = 550, BuildRow = item =>
            {
                built++;
                return new TextBlock { Height = 60, Text = item.ToString() };
            }};
            VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);
            VirtualizingPanel.SetScrollUnit(list, ScrollUnit.Pixel);
            ScrollViewer.SetCanContentScroll(list, true);
            using var surface = new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("GH3 layout test", 1024, 550)
            { WindowStyle = 0 });
            surface.RootVisual = new StackPanel { Children = { list } };
            var watch = Stopwatch.StartNew();
            list.ItemsSource = Enumerable.Range(1, count).ToList();
            list.ApplyTemplate();
            list.UpdateLayout();
            if (built == 0 || built >= count || list.ItemContainerGenerator.ContainerFromIndex(0) is not ListBoxItem { Content: TextBlock { Text: "1" } })
                throw new Exception($"Unexpected initial viewport {built}/{count}");
            Console.WriteLine($"PASS {count} rows, {built} visual rows, first layout {watch.ElapsedMilliseconds} ms");
        }
    }
}
