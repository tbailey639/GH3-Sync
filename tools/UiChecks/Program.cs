using System.Diagnostics;
using System.Xml.Linq;
using System.Windows.Markup;
using System.Windows;
using System.Windows.Controls;
using GH3_Sync.Views;

internal static class Program
{
    private static void VerifyScrollRouting()
    {
        using var surface = new System.Windows.Interop.HwndSource(
            new System.Windows.Interop.HwndSourceParameters("Controller panes", 800, 600) { WindowStyle = 0 });
        var first = new ScrollViewer { Height = 100, Content = new Border { Height = 600 } };
        var button = new Button { Height = 500 };
        var inner = new ScrollViewer { Height = 100, Content = button };
        var outer = new ScrollViewer { Height = 150, Content = new StackPanel
            { Children = { inner, new Border { Height = 500 } } } };
        var root = new StackPanel { Children = { first, outer } };
        surface.RootVisual = root;
        root.UpdateLayout();
        if (ScrollRouting.Dialog(root, button, 1, first) != inner ||
            ScrollRouting.Focused(first, button, 1) != null)
            throw new Exception("Focused pane or overlay scope ignored");
        inner.ScrollToBottom();
        root.UpdateLayout();
        if (ScrollRouting.Dialog(root, button, 1, first) != outer ||
            ScrollRouting.Dialog(root, button, -1, first) != inner)
            throw new Exception("Nested scroll boundary failed");
        outer.ScrollToBottom();
        root.UpdateLayout();
        if (ScrollRouting.Dialog(root, button, 1, first) == first)
            throw new Exception("Scroll leaked to the other pane");
        outer.Visibility = Visibility.Collapsed;
        root.UpdateLayout();
        if (ScrollRouting.Dialog(root, null, 1, inner) != first)
            throw new Exception("Hidden pane retained");
        Console.WriteLine("PASS controller panel focus, nesting, boundaries and hidden panels");
    }

    private static void ProfileScrolling(SongList list)
    {
        var view = list.Template.FindName("PART_ScrollViewer", list) as ScrollViewer ??
            (System.Windows.Media.VisualTreeHelper.GetChild(list, 0) as Border)?.Child as ScrollViewer
            ?? throw new Exception("Missing song viewport");
        var motion = new GH3_Sync.StickMotion();
        using var process = Process.GetCurrentProcess();
        long start = process.PrivateMemorySize64;
        double[] costs = new double[900];
        motion.Sample(-1);
        for (int frame = 0; frame < costs.Length; frame++)
        {
            var tick = Stopwatch.GetTimestamp();
            view.ScrollToVerticalOffset(view.VerticalOffset + motion.Advance(1d / 60));
            list.UpdateLayout();
            costs[frame] = Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
        }
        process.Refresh();
        Array.Sort(costs);
        if (view.VerticalOffset < 17000 || list.ItemContainerGenerator.ContainerFromIndex(0) != null)
            throw new Exception($"Continuous virtual scrolling stalled at {view.VerticalOffset}");
        Console.WriteLine($"PASS 900 simulated frames, {view.VerticalOffset:F0} px, layout p95 {costs[854]:F2} ms, private memory change {(process.PrivateMemorySize64-start)/1048576d:F1} MiB");
    }

    // Render the checked-in layout without starting the game watchers, network or account services.
    private static void CheckShell(int width, bool contrast = false, int height = 880, double dpi = 1)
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
            if (contrast && source.Value == "DarkTheme.xaml") source.Value = "ContrastTheme.xaml";
            if (source.Value.EndsWith("Theme.xaml")) source.Value = "/UiChecks;component/Themes/" + source.Value;
            else if (source.Value.StartsWith("pack:")) source.Remove();
        }
        var shell = (Window)XamlReader.Parse(xaml.ToString());
        if (width == 1060 && !contrast)
        {
            var cancelLaunch = (Button)shell.FindName("CancelCountdownBtn");
            if (!cancelLaunch.Focusable || !cancelLaunch.IsEnabled ||
                System.Windows.Automation.AutomationProperties.GetName(cancelLaunch) != "Cancel multiplayer launch")
                throw new Exception("Countdown cancellation unavailable");
            Console.WriteLine("PASS countdown cancel control and accessible name");
            var fields = xaml.Descendants().Where(n => n.Name.LocalName is "TextBox" or "PasswordBox" or "ComboBox" or "Slider")
                .Select(n => (string?)n.Attribute(x + "Name")).OfType<string>().ToArray();
            foreach (var id in fields)
            {
                var field = (FrameworkElement)shell.FindName(id);
                var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(field);
                if (string.IsNullOrWhiteSpace(peer?.GetName())) throw new Exception($"Missing accessible name for {id}");
            }
            foreach (var id in new[] { "PlayerSeekSlider", "PlayerVolumeSlider", "SettingsOverlayOpacitySlider" })
            {
                var slider = (Slider)shell.FindName(id);
                slider.Value = slider.Minimum;
                var edit = new ControllerRange(slider);
                edit.Step(System.Windows.Input.Key.Up);
                edit.Step(System.Windows.Input.Key.PageUp);
                if (slider.Value != slider.Minimum ||
                    Math.Abs(edit.Pending - slider.Minimum - slider.SmallChange - slider.LargeChange) > 1e-6)
                    throw new Exception($"Incorrect staged adjustment for {id}");
                edit.Apply();
                if (slider.Value != edit.Pending) throw new Exception($"Adjustment failed for {id}");
                for (int i = 0; i < 30; i++) edit.Step(System.Windows.Input.Key.PageDown);
                if (edit.Pending != slider.Minimum) throw new Exception($"Lower limit failed for {id}");
            }
            Console.WriteLine($"PASS {fields.Length} accessible fields and controller edits on three sliders");
        }
        var root = (FrameworkElement)shell.Content;
        shell.Content = null;
        root.Resources = shell.Resources;
        NameScope.SetNameScope(root, NameScope.GetNameScope(shell));
        var fit = WindowFit.Scale(width, height, shell.MinWidth, shell.MinHeight);
        root.LayoutTransform = new System.Windows.Media.ScaleTransform(fit, fit);
        using var surface = new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("Layout", width, height) { WindowStyle = 0 });
        DpiChecks.VerifyWindow(surface.Handle);
        surface.RootVisual = new Border { Width = width, Height = height, Child = root };
        var pages = new[] { "PageCustoms","PageHome","PageCreator","PageP2P","PageSaves","PageSettings","PageAccount","PageFriends","PageAiTools","PageImport" }
            .Select(name => (FrameworkElement)shell.FindName(name)).ToArray();
        ((Expander)shell.FindName("TourPanel")).IsExpanded = true;
        var bars = (System.Windows.Controls.Primitives.UniformGrid)shell.FindName("TourBars");
        for (int i = 1; i <= 12; i++) bars.Children.Add(new Button { Content = new DateTime(2026, i, 1).ToString("MMM"), Height = 100 });
        var lobby = (Expander)shell.FindName("LobbyNotes");
        lobby.Visibility = Visibility.Visible;
        lobby.IsExpanded = true;
        ((Border)shell.FindName("PadStrip")).Visibility = Visibility.Visible;
        ((TextBlock)shell.FindName("PadHints")).Text = "↑↓ Browse   •   Cross Preview   •   Circle Exit songs   •   Square Lobby   •   Triangle Favorite   •   L1/R1 pages";
        ((Border)shell.FindName("GuideCard")).Visibility = Visibility.Visible;
        ((StackPanel)shell.FindName("SetupPanel")).Visibility = Visibility.Visible;
        ((TextBlock)shell.FindName("SetupInstructions")).Text = "Choose the folder containing GH3.exe. You can skip this step to work on charts without a game installation.";
        var bell = (System.Windows.Controls.Primitives.ToggleButton)shell.FindName("HomeBell");
        ((TextBlock)shell.FindName("HomeTitle")).Text = "Welcome, Player";
        bell.IsChecked = true;
        var notices = (StackPanel)shell.FindName("NoticeRows");
        for (int i = 0; i < 50; i++) notices.Children.Add(new TextBlock { Text = $"Notification {i}", Height = 40, Foreground = System.Windows.Media.Brushes.White });
        ((TextBlock)shell.FindName("PracticeSummary")).Text = "150 / 250 notes  •  100 to go";
        ((TextBlock)shell.FindName("PracticeStreak")).Text = "3 active days  •  1,230 notes hit in Highway Preview";
        foreach (string name in new[] { "TourRecap", "SeasonProgress", "LimitStatus", "SettingsGpuStatusLabel" })
        {
            var text = (TextBlock)shell.FindName(name);
            if (!text.FontFamily.Source.Contains("Bahnschrift") || text.FontSize < 16) throw new Exception("Body typography lost on " + name);
        }
        foreach (string name in new[] { "SettingsDirectInstallChk", "SettingsGpuToggleChk", "PauseDownloads" })
        {
            var box = (CheckBox)shell.FindName(name);
            if (!box.FontFamily.Source.Contains("Bahnschrift") || box.FontSize < 16) throw new Exception("Option typography lost on " + name);
        }
        if (shell.FindName("EmailPrivacyNotice") is not TextBlock notice || !notice.Text.Contains("Privacy")
            || shell.FindName("AccountEmailBox") is not TextBox || shell.FindName("AutoFindCovers") is not CheckBox)
            throw new Exception("Privacy explanation or controls missing.");
        if (shell.FindName("CrStadiumChantsChk") is not CheckBox chant || chant.ToolTip == null)
            throw new Exception("Missing vocal stem guidance.");
        var tiles = (StackPanel)shell.FindName("RecentTiles");
        for (int i = 0; i < 20; i++) tiles.Children.Add(new Button { Width = 164, Height = 190, Content = $"Album {i}" });
        ((TextBlock)shell.FindName("HeaderVersionBadge")).Text = "UI preview";
        foreach (var page in pages)
        {
            ((RadioButton)shell.FindName("Nav" + page.Name[4..])).IsChecked = true;
            foreach (var other in pages) other.Visibility = other == page ? Visibility.Visible : Visibility.Collapsed;
            root.UpdateLayout();
            if (page.Name == "PageHome")
            {
                var drawer = (Border)shell.FindName("NoticeDrawer");
                if (drawer.ActualWidth > 425 || drawer.ActualHeight > 480) throw new Exception("Notification drawer overflow");
                var guide = (CheckBox)shell.FindName("GuideStartup");
                var settings = (CheckBox)shell.FindName("StartAtHome");
                guide.SetCurrentValue(CheckBox.IsCheckedProperty, true);
                if (settings.IsChecked != true) throw new Exception("Guide startup preference disconnected");
                settings.IsChecked = false;
                if (guide.IsChecked != false) throw new Exception("Settings startup preference disconnected");
                if (!((TextBlock)shell.FindName("HomeNotifications")).IsVisible) throw new Exception("Bell did not open notifications");
            }
            if (page.Name == "PageCustoms")
            {
                var sort = (ComboBox)shell.FindName("SongSortCombo");
                if (sort.Template.FindName("frame", sort) == null) throw new Exception("Missing themed song sort template");
            }
            if (page.ActualWidth <= 0) throw new Exception("Empty layout " + page.Name);
            if (page.ActualWidth > width / fit - 227) throw new Exception("Page overflow " + page.Name);
            if (root.ActualWidth * fit > width + 1 || root.ActualHeight * fit > height + 1)
                throw new Exception($"Scaled shell overflow at {dpi:P0} on {page.Name}");
            if (width == 1360 && System.Environment.GetEnvironmentVariable("GH3_LAYOUT_PREVIEW") == "1")
            {
                var scroll = (ScrollViewer)shell.FindName("PageScroll");
                if (page.Name == "PageHome")
                {
                    bell.IsChecked = false;
                    ((Expander)shell.FindName("QueuePreferences")).IsExpanded = true;
                    ((TextBlock)shell.FindName("TourRecap")).Text = "7 songs scored   •   1 full combo   •   95 longest streak";
                    ((TextBlock)shell.FindName("SeasonProgress")).Text = "Highway Preview • 250 notes hit • Next goal 1,000";
                    root.UpdateLayout();
                    scroll.ScrollToBottom();
                    root.UpdateLayout();
                }
                var image = new System.Windows.Media.Imaging.RenderTargetBitmap(width, 880, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                image.Render(root);
                var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
                png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image));
                using var stream = System.IO.File.Create(System.IO.Path.Combine(AppContext.BaseDirectory, page.Name + (contrast ? "-Contrast" : "") + ".png"));
                png.Save(stream);
                scroll.ScrollToTop();
                root.UpdateLayout();
            }
        }
        Console.WriteLine($"PASS {pages.Length} page layouts at {width}x{height}, simulated scale {dpi:P0}, contrast {contrast}");
    }

    [STAThread]
    private static void Main(string[] args)
    {
        _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var styles = new ResourceDictionary { Source = new Uri("/UiChecks;component/Themes/AppTheme.xaml", UriKind.Relative) };
        Application.Current.Resources.MergedDictionaries.Add(styles);
        var toggle = new CheckBox { Content = "Keep Forever", IsThreeState = true };
        toggle.Measure(new Size(200, 40));
        var thumb = (FrameworkElement)toggle.Template.FindName("Thumb", toggle);
        foreach (var (state, position) in new (bool?, HorizontalAlignment)[] {
            (false, HorizontalAlignment.Left), (true, HorizontalAlignment.Right), (null, HorizontalAlignment.Center) })
        {
            toggle.IsChecked = state;
            if (thumb.HorizontalAlignment != position) throw new Exception("Switch state mismatch");
        }
        Console.WriteLine("PASS shared toggle template and three states");
        foreach (var factor in new[] { 1.25, 1.5, 1.75, 2.0 })
        {
            var area = WindowFit.LogicalArea(1920, 1080 - (int)(48 * factor), new DpiScale(factor, factor));
            CheckShell((int)area.Width, false, (int)area.Height, factor);
        }
        DpiChecks.VerifyFit();
        KnobChecks.Verify();
        GH3_Sync.OverlayChecks.Verify();
        VerifyScrollRouting();
        DpiChecks.VerifyHighway();
        LibraryChecks.Run(args.FirstOrDefault());
        foreach (var theme in new[] { "Dark", "Light", "StarPower", "FireFlames", "Synthwave", "Contrast" })
        {
            var colors = new ResourceDictionary { Source = new Uri($"/UiChecks;component/Themes/{theme}Theme.xaml", UriKind.Relative) };
            foreach (var key in new[] { "TextPrimary", "TextSecondary", "AccentFlameText", "BgCard", "CardSuccessTitle", "CardWarnTitle" })
                if (!colors.Contains(key)) throw new Exception($"{theme} lacks {key}");
            if (!ThemeAccent.TryParse(theme == "Light" ? "#000000" : "#FFFFFF", out var accent) ||
                ThemeAccent.Contrast(colors, accent) < 4.5 || ThemeAccent.TryParse("#FFFxyz", out _) ||
                ThemeAccent.Contrast(colors, ((System.Windows.Media.SolidColorBrush)colors["BgStage"]).Color) > 1.01)
                throw new Exception($"Contrast check failed for {theme}");
            Console.WriteLine($"PASS {theme} palette and accent contrast");
        }
        var highway = new Canvas();
        for (int i = 0; i < 5; i++) FretSymbols.Draw(highway, i, i * 24, 10, 16);
        if (highway.Children.OfType<Image>().Select(icon => icon.Source).Distinct().Count() != 5)
            throw new Exception("Expected five distinct fret symbols.");
        Console.WriteLine("PASS five fret symbols");
        foreach (var width in new[] { 1060, 1360, 1904 })
        {
            CheckShell(width);
            CheckShell(width, true);
        }
        foreach (var count in new[] { 100, 500, 1000, 5000 })
        {
            int built = 0;
            var list = new SongList { MaxHeight = 550, DescribeRow = item => $"Track {item}", BuildRow = item =>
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
            if (count == 5000) ProfileScrolling(list);
            watch.Restart();
            foreach (int index in new[] { count - 1, count / 2, 0 })
            {
                list.ScrollIntoView(list.Items[index]);
                list.UpdateLayout();
                if (list.ItemContainerGenerator.ContainerFromIndex(index) is not ListBoxItem row ||
                    System.Windows.Automation.AutomationProperties.GetName(row) != $"Track {index + 1}" ||
                    row.Content is not TextBlock text || text.Text != (index + 1).ToString())
                    throw new Exception($"Wrong row or accessibility label after scrolling to {index + 1}");
            }
            if (built >= count) throw new Exception($"Scroll materialized the entire list at {count} items");
            Console.WriteLine($"PASS recycled labels and rows after three jumps at {count} items in {watch.Elapsed.TotalMilliseconds:F1} ms");
        }
    }
}
