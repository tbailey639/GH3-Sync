using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using RadioButton = System.Windows.Controls.RadioButton;
using ComboBox = System.Windows.Controls.ComboBox;
using Button = System.Windows.Controls.Button;

namespace GH3_Sync.Views;

public partial class MainWindow
{
    private readonly DispatcherTimer _menuTimer = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private readonly MenuInput _menuInput = new();
    private bool _menuPolling;
    private string _menuDevice = "";
    private int _menuEpoch;
    private int _songCursor = -1;
    private string? _cursorId;
    private MenuOutline? _outline;
    private AdornerLayer? _outlineLayer;
    private int _comboIndex = -1;
    private ComboBox? _menuCombo;
    private ControllerRange? _editingRange;

    private sealed class MenuOutline(UIElement target) : Adorner(target)
    {
        protected override void OnRender(DrawingContext context)
        {
            if (AdornedElement is RadioButton nav && nav.GroupName == "StageNavigation") return;
            var rect = new Rect(AdornedElement.RenderSize);
            if (rect.Width < 6 || rect.Height < 6) return;
            var cyan = System.Windows.Media.Brushes.DeepSkyBlue;
            if (AdornedElement is System.Windows.Controls.CheckBox)
            {
                context.DrawRoundedRectangle(null, new System.Windows.Media.Pen(cyan, 2), new Rect(-2, rect.Height / 2 - 10, 34, 20), 10, 10);
                return;
            }
            rect.Inflate(-1, -1);
            context.DrawRoundedRectangle(new SolidColorBrush(System.Windows.Media.Color.FromArgb(28, 56, 189, 248)),
                new System.Windows.Media.Pen(cyan, 2), rect, 8, 8);
        }
    }

    private void Outline(UIElement? target)
    {
        if (_outline != null) _outlineLayer?.Remove(_outline);
        _outline = null;
        _outlineLayer = target == null ? null : AdornerLayer.GetAdornerLayer(target);
        if (_outlineLayer == null || target == null) return;
        _outline = new MenuOutline(target) { IsHitTestVisible = false };
        _outlineLayer.Add(_outline);
    }

    internal void EnableDialogPad(Window dialog, Action? back = null, Func<bool>? capturing = null)
    {
        if (dialog.Resources.MergedDictionaries.Count == 0)
        {
            foreach (var dictionary in Resources.MergedDictionaries)
                dialog.Resources.MergedDictionaries.Add(dictionary);
            dialog.FontFamily = FontFamily;
        }
        if (!AppConfig.Current.ControllerMenus) return;
        var input = new MenuInput();
        ScrollViewer? dialogView = null;
        var scroll = new ControllerScroll(dialog, delta =>
            dialogView = ScrollRouting.Dialog(dialog, Keyboard.FocusedElement as Visual, delta, dialogView));
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        bool busy = false;
        int generation = 0;
        dialog.Deactivated += (_, _) => { generation++; input.Reset(); scroll.Stop(); };
        timer.Tick += async (_, _) =>
        {
            if (busy || !dialog.IsActive || !dialog.IsEnabled) return;
            if (capturing?.Invoke() == true)
            {
                input.Reset();
                scroll.Stop();
                return;
            }
            busy = true;
            try
            {
                int started = generation;
                var pad = await Task.Run(() => UnifiedControllerService.Poll(forMenu: true));
                if (capturing?.Invoke() == true || started != generation || !dialog.IsActive || !dialog.IsEnabled || !timer.IsEnabled) return;
                timer.Interval = TimeSpan.FromMilliseconds(pad.Connected ? 16 : 900);
                scroll.Sample(pad);
                var action = input.Read(pad, Environment.TickCount64);
                if (action == MenuAction.None) return;
                scroll.Stop();
                if (action == MenuAction.Back)
                {
                    if (back == null) dialog.Close();
                    else back();
                    return;
                }
                if (action == MenuAction.Select && Keyboard.FocusedElement is FrameworkElement target &&
                    Window.GetWindow(target) == dialog && TryOpenPadKeyboard(target, dialog)) return;
                if (Keyboard.FocusedElement is ComboBox combo && combo.Items.Count > 0 && action is MenuAction.Select or MenuAction.NextPage or MenuAction.PreviousPage)
                {
                    combo.SelectedIndex = (combo.SelectedIndex + (action == MenuAction.PreviousPage ? -1 : 1) + combo.Items.Count) % combo.Items.Count;
                    return;
                }
                if (action == MenuAction.Select && Keyboard.FocusedElement is ToggleButton toggle && toggle.IsEnabled)
                {
                    toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, toggle is RadioButton || toggle.IsChecked != true);
                    toggle.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, toggle));
                    return;
                }
                if (action == MenuAction.Select && Keyboard.FocusedElement is Button b && b.IsEnabled &&
                    UIElementAutomationPeer.CreatePeerForElement(b)?.GetPattern(PatternInterface.Invoke) is IInvokeProvider invoke)
                    invoke.Invoke();
                else if (action is MenuAction.Up or MenuAction.Down or MenuAction.Left or MenuAction.Right or MenuAction.Select)
                {
                    var direction = action is MenuAction.Up or MenuAction.Left ? FocusNavigationDirection.Previous : FocusNavigationDirection.Next;
                    var focus = Keyboard.FocusedElement as UIElement ?? dialog;
                    var spatial = action switch
                    {
                        MenuAction.Left => FocusNavigationDirection.Left, MenuAction.Right => FocusNavigationDirection.Right,
                        MenuAction.Up => FocusNavigationDirection.Up, MenuAction.Down => FocusNavigationDirection.Down,
                        _ => direction
                    };
                    if (pad.IsGuitarDevice || !pad.EffectiveGamepadMode || !focus.MoveFocus(new TraversalRequest(spatial)))
                        focus.MoveFocus(new TraversalRequest(direction));
                    if (Keyboard.FocusedElement is FrameworkElement element && Window.GetWindow(element) == dialog)
                    {
                        element.BringIntoView();
                        Outline(element);
                    }
                }
            }
            catch (Exception ex) { timer.Stop(); _logger.LogWarn(ex.Message); }
            finally { busy = false; }
        };
        dialog.Closed += (_, _) => { timer.Stop(); scroll.Stop(); Outline(null); };
        timer.Start();
    }

    private ControllerScroll? _pageMotion;

    private ScrollViewer? ControllerViewport(double delta)
    {
        if (CommandPaletteOverlay.IsVisible) return PaletteViewport;
        if (NoticeDrawer.IsVisible) return NoticeViewport;
        if (ScrollRouting.Focused(PageScroll, Keyboard.FocusedElement as Visual, delta) is { } pane &&
            pane.TemplatedParent is not SongList &&
            (delta > 0 ? pane.VerticalOffset < pane.ScrollableHeight : pane.VerticalOffset > 0))
            return pane;
        if (SongsListPanel.IsVisible && ScrollRouting.Find(SongsListPanel) is { } list)
        {
            double top = list.TranslatePoint(new System.Windows.Point(), PageScroll).Y;
            double visible = Math.Min(PageScroll.ActualHeight, top + list.ActualHeight) - Math.Max(0, top);
            if (visible >= Math.Min(PageScroll.ActualHeight, list.ActualHeight) * .75 &&
                (delta > 0 ? list.VerticalOffset < list.ScrollableHeight : list.VerticalOffset > 0))
                return list;
        }
        return PageScroll;
    }

    private void InitializeControllerMenus()
    {
        ControllerMenusOption.IsChecked = AppConfig.Current.ControllerMenus;
        _pageMotion = new ControllerScroll(this, ControllerViewport);
        _menuTimer.Tick += PollMenu;
        Activated += (_, _) => UpdateMenuPolling();
        Deactivated += (_, _) => UpdateMenuPolling();
        Closed += (_, _) => { _menuTimer.Stop(); _pageMotion.Stop(); };
        PreviewMouseDown += (_, _) => LeavePadFocus();
        PreviewKeyDown += (_, _) => LeavePadFocus();
        UpdateMenuPolling();
    }

    private void LeavePadFocus()
    {
        _pageMotion?.Stop();
        _editingRange = null;
        if (_songCursor < 0 && _outline == null && _menuCombo == null) return;
        _songCursor = -1;
        _menuCombo = null;
        Outline(null);
        _menuInput.Reset();
        _menuDevice = "";
    }

    private void ControllerMenus_Click(object sender, RoutedEventArgs e)
    {
        AppConfig.Current.ControllerMenus = ControllerMenusOption.IsChecked == true;
        IndexPadSongs();
        AppConfig.Save();
        UpdateMenuPolling();
    }

    private void UpdateMenuPolling()
    {
        _menuEpoch++;
        LeavePadFocus();
        _menuDevice = "";
        _menuInput.Reset();
        _menuTimer.IsEnabled = AppConfig.Current.ControllerMenus && IsActive;
        PadStrip.Visibility = _menuTimer.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        PadSelection.Text = "Waiting for controller";
        PadHints.Text = "Connect a gamepad or guitar. Turn navigation off in Settings.";
    }

    private async void PollMenu(object? sender, EventArgs e)
    {
        if (_menuPolling || !_menuTimer.IsEnabled) return;
        if (!IsActive || !IsEnabled || !IsVisible)
        {
            _menuInput.Reset();
            return;
        }
        _menuPolling = true;
        int epoch = _menuEpoch;
        try
        {
            var pad = await Task.Run(() => UnifiedControllerService.Poll(forMenu: true));
            if (epoch != _menuEpoch || !IsActive || !IsEnabled || !IsVisible) return;
            _menuTimer.Interval = TimeSpan.FromMilliseconds(pad.Connected ? 16 : 900);
            if (_menuDevice != pad.DeviceName)
            {
                LeavePadFocus();
                _menuInput.Reset();
                _menuDevice = pad.DeviceName;
                PadSelection.Text = pad.DeviceName;
                PadHints.Text = pad.Connected ? MenuHints(pad, false) : "Connect a gamepad or guitar. Turn navigation off in Settings.";
            }
            if (StageCountdownOverlay.IsVisible)
            {
                _pageMotion?.Stop();
                if (_menuInput.Read(pad, Environment.TickCount64) == MenuAction.Back) CancelCountdown();
                return;
            }
            _pageMotion?.Sample(pad);
            if (Math.Abs(pad.RightStickY) > .22 && !pad.IsGuitarDevice) ShelfInteraction();
            var action = _menuInput.Read(pad, Environment.TickCount64);
            if (action == MenuAction.None) return;
            if (CommandPaletteOverlay.IsVisible)
            {
                _pageMotion?.Stop();
                NavigatePalette(action);
                return;
            }
            ShelfInteraction();
            _pageMotion?.Stop();
            HandleMenuAction(action, pad.IsGuitarDevice || !pad.EffectiveGamepadMode);
            PadHints.Text = MenuHints(pad, _songCursor >= 0);
        }
        catch (Exception ex)
        {
            _menuTimer.Stop();
            LeavePadFocus();
            PadSelection.Text = "Controller navigation paused. Toggle it in Settings to retry.";
            _logger.LogWarn($"Controller navigation paused — {ex.Message}");
        }
        finally { _menuPolling = false; }
    }

    private static string MenuHints(UnifiedControllerSnapshot pad, bool songs)
    {
        bool guitar = pad.IsGuitarDevice || !pad.EffectiveGamepadMode;
        var (ok, back, blue, yellow, pages) = guitar
            ? ("Green", "Red", "Blue", "Yellow", "Orange next page")
            : pad.Backend == "XInput" ? ("A", "B", "X", "Y", "LB/RB pages") : ("Cross", "Circle", "Square", "Triangle", "L1/R1 pages");
        var move = guitar ? "↑↓ Move" : "LS Move • RS Scroll";
        return songs ? $"↑↓ Browse   •   {ok} Preview   •   {back} Exit songs   •   {blue} Lobby   •   {yellow} Favorite   •   {pages}" :
            $"{move}   •   {ok} Select   •   {back} Back   •   {blue} Songs   •   {pages}   •   Start Home";
    }

    private void NavigatePalette(MenuAction action)
    {
        if (action == MenuAction.Back)
        {
            CloseCommandPalette();
            return;
        }
        if (action == MenuAction.Select && CommandPaletteSearchBox.IsKeyboardFocused)
        {
            OpenPadKeyboard(CommandPaletteSearchBox, this);
            return;
        }
        var items = CommandPaletteResultsPanel.Children.OfType<Button>().Where(b => b.IsEnabled).ToArray();
        if (items.Length == 0) return;
        int index = Array.FindIndex(items, b => b.IsKeyboardFocusWithin);
        if (index == 0 && action == MenuAction.Up)
        {
            CommandPaletteSearchBox.Focus();
            Outline(CommandPaletteSearchBox);
            return;
        }
        if (action == MenuAction.Select && index >= 0)
        {
            // Dispatch outside the polling tick so dialogs can handle their own input.
            var selected = items[index];
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (selected.IsVisible && selected.IsEnabled && selected.IsKeyboardFocusWithin)
                    selected.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            }));
            return;
        }
        if (action is MenuAction.Up or MenuAction.Left)
            index = index <= 0 ? items.Length - 1 : index - 1;
        else if (action is MenuAction.Down or MenuAction.Right or MenuAction.Select)
            index = (index + 1) % items.Length;
        else return;
        items[index].Focus();
        items[index].BringIntoView();
        Outline(items[index]);
    }

    private void HandleMenuAction(MenuAction action, bool guitar)
    {
        if (HomeBell.IsChecked == true && action == MenuAction.Back)
        {
            CloseNotices(this, new());
            Outline(HomeBell);
            return;
        }
        if (_editingRange is { } edit)
        {
            var dial = edit.Control;
            _editingRange = null;
            if (dial.IsKeyboardFocused && dial.IsEnabled && dial.IsVisible)
            {
                if (action is MenuAction.Up or MenuAction.Down or MenuAction.Left or MenuAction.Right)
                {
                    edit.Step(action switch
                    {
                        MenuAction.Up => Key.Up, MenuAction.Down => Key.Down,
                        MenuAction.Left => Key.PageDown, _ => Key.PageUp
                    });
                    ShowRangeEdit(edit);
                    return;
                }
                if (action is MenuAction.Select or MenuAction.Back)
                {
                    if (action == MenuAction.Select)
                    {
                        edit.Apply();
                        if (dial == PlayerSeekSlider) ApplyPreviewSeek();
                    }
                    PadSelection.Text = MenuLabel(dial);
                    return;
                }
            }
        }
        RadioButton[] pages = [NavHome, NavCustoms, NavCreator, NavAiTools, NavImport, NavFriends, NavP2P, NavAccount, NavSaves, NavSettings];
        int page = Math.Max(0, Array.FindIndex(pages, p => p.IsChecked == true));
        if (NavHome.IsChecked == true && Keyboard.FocusedElement is Button tile &&
            tile.Tag is CustomSongInfo song && RecentTiles.Children.Contains(tile) &&
            action is MenuAction.Left or MenuAction.Right or MenuAction.Favorite)
        {
            int index = RecentTiles.Children.IndexOf(tile);
            if (action == MenuAction.Favorite)
            {
                song.IsFavorite = AppConfig.ToggleFavorite(song.SongId);
                RefreshShelf();
            }
            else
            {
                index += action == MenuAction.Left ? -1 : 1;
                if (index < 0 || index >= RecentTiles.Children.Count)
                {
                    _shelfPage += index < 0 ? -1 : 1;
                    RefreshShelf();
                    index = index < 0 ? RecentTiles.Children.Count - 1 : 0;
                }
            }
            var nextTile = RecentTiles.Children.OfType<Button>().ElementAtOrDefault(index) ?? _shelf ?? ShelfUpdated;
            nextTile.Focus();
            nextTile.BringIntoView();
            Outline(nextTile);
            return;
        }
        if (action is MenuAction.NextPage or MenuAction.PreviousPage or MenuAction.Home)
        {
            _songCursor = -1;
            _menuCombo = null;
            int next = action == MenuAction.Home ? 0 : (page + (action == MenuAction.NextPage ? 1 : -1) + pages.Length) % pages.Length;
            pages[next].IsChecked = true;
            PageScroll.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        }
        else if (_menuCombo != null)
        {
            var box = _menuCombo;
            if (action == MenuAction.Back || !box.IsVisible) _menuCombo = null;
            else if (action == MenuAction.Select)
            {
                _menuCombo = null;
                if (_comboIndex >= 0 && _comboIndex < box.Items.Count) box.SelectedIndex = _comboIndex;
            }
            else if (box.Items.Count > 0)
            {
                _comboIndex = Math.Clamp(_comboIndex + (action is MenuAction.Up or MenuAction.Left ? -1 : 1), 0, box.Items.Count - 1);
                PadSelection.Text = $"Select to apply • {MenuLabel(box.Items[_comboIndex])}";
                return;
            }
        }
        else if (_songCursor >= 0 && NavCustoms.IsChecked == true && action == MenuAction.Back)
        {
            _songCursor = -1;
            PlayerCloseBtn_Click(this, new());
            FilterAllBtn.Focus();
        }
        else if (action == MenuAction.Songs || (_songCursor >= 0 && NavCustoms.IsChecked == true))
        {
            if (_songCursor < 0 || NavCustoms.IsChecked != true)
            {
                NavCustoms.IsChecked = true;
                _songCursor = 0;
                action = MenuAction.None;
            }
            BrowseWithPad(action, guitar);
            return;
        }
        else if (action == MenuAction.Back)
        {
            if (SidebarColumn.Width.Value == 0)
            {
                ToggleNavigation(this, new());
                UpdateLayout();
            }
            pages[page].Focus();
        }
        else if (Keyboard.FocusedElement is not UIElement focused || !focused.IsVisible || !focused.IsEnabled || _outline == null)
            PageScroll.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        else if (action == MenuAction.Select)
        {
            if (focused is FrameworkElement editTarget && TryOpenPadKeyboard(editTarget, this)) return;
            if (focused is ComboBox combo && combo.Items.Count > 0)
            {
                _menuCombo = combo;
                _comboIndex = Math.Max(0, combo.SelectedIndex);
                PadSelection.Text = $"↑↓ Choose • Select to apply • {MenuLabel(combo.Items[_comboIndex])}";
                return;
            }
            if (_outline.AdornedElement != focused) { Outline(focused); return; }
            if (focused is AmpKnobControl or Slider)
            {
                ShowRangeEdit(new ControllerRange((FrameworkElement)focused));
                return;
            }
            if (focused is Expander expander) expander.IsExpanded = !expander.IsExpanded;
            else if (focused is ToggleButton toggle)
            {
                if (toggle is RadioButton) toggle.IsChecked = true;
                else toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, toggle.IsChecked != true);
                toggle.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, toggle));
            }
            else if (focused is Button button && UIElementAutomationPeer.CreatePeerForElement(button)?.GetPattern(PatternInterface.Invoke) is IInvokeProvider invoke)
                invoke.Invoke();
        }
        else if (action is MenuAction.Up or MenuAction.Down or MenuAction.Left or MenuAction.Right)
        {
            var direction = action switch
            {
                MenuAction.Up => FocusNavigationDirection.Up, MenuAction.Down => FocusNavigationDirection.Down,
                MenuAction.Left => FocusNavigationDirection.Left, _ => FocusNavigationDirection.Right
            };
            if (guitar || !focused.MoveFocus(new TraversalRequest(direction)))
                focused.MoveFocus(new TraversalRequest(action is MenuAction.Up or MenuAction.Left ? FocusNavigationDirection.Previous : FocusNavigationDirection.Next));
        }
        if (Keyboard.FocusedElement is FrameworkElement target)
        {
            target.BringIntoView();
            Outline(target);
            PadSelection.Text = MenuLabel(target);
        }
    }

    private readonly List<(CustomSongInfo Song, int Row, int Tile)> _padSongs = [];

    private void IndexPadSongs()
    {
        _padSongs.Clear();
        if (!AppConfig.Current.ControllerMenus) return;
        for (int row = 0; row < SongsListPanel.Items.Count; row++)
        {
            if (SongsListPanel.Items[row] is CustomSongInfo song) _padSongs.Add((song, row, -1));
            else if (SongsListPanel.Items[row] is CustomSongInfo[] albums)
                for (int i = 0; i < albums.Length; i++) _padSongs.Add((albums[i], row, i));
        }
        if (_songCursor >= 0 && NavCustoms.IsChecked == true)
        {
            int previous = _padSongs.FindIndex(entry => entry.Song.SongId == _cursorId);
            if (previous >= 0) _songCursor = previous;
            BrowseWithPad(MenuAction.None);
        }
    }

    private void BrowseWithPad(MenuAction action, bool guitar = false)
    {
        if (_padSongs.Count == 0)
        {
            Outline(null);
            _songCursor = -1;
            PadSelection.Text = "No songs in this view. Check your filters or wait for the scan.";
            return;
        }
        int current = Math.Clamp(_songCursor, 0, _padSongs.Count - 1);
        int step = guitar || _padSongs[current].Tile < 0 ? 1 : 4;
        int delta = action switch
        {
            MenuAction.Up => -step, MenuAction.Down => step,
            MenuAction.Left => -1, MenuAction.Right => 1, _ => 0
        };
        _songCursor = Math.Clamp(current + delta, 0, _padSongs.Count - 1);
        var (song, row, tile) = _padSongs[_songCursor];
        _cursorId = song.SongId;
        string message = "";
        if (action == MenuAction.Favorite)
        {
            AppConfig.ToggleFavorite(song.SongId);
            song.IsFavorite = !song.IsFavorite;
            RenderSongs(false);
            return;
        }
        if (action == MenuAction.Songs)
        {
            var (included, result) = AppConfig.ToggleLobbySetlist(song.SongId);
            song.IsInLobbySetlist = included;
            UpdateLobbyCounters();
            RenderSongs(false);
            if (result.Contains("limit reached", StringComparison.OrdinalIgnoreCase)) PadSelection.Text = result;
            return;
        }
        if (action == MenuAction.Select)
        {
            var audio = Gh3Service.FindSongAudioPath(song);
            if (_previewingSong?.SongId == song.SongId && _isPlayerPlaying) PlayerCloseBtn_Click(this, new());
            else if (audio != null) PlayAudioPreview(audio, song.Title, song);
            else message = " • Audio unavailable";
        }
        SongsListPanel.ScrollIntoView(SongsListPanel.Items[row]);
        SongsListPanel.UpdateLayout();
        if (SongsListPanel.ItemContainerGenerator.ContainerFromIndex(row) is ListBoxItem item)
        {
            FrameworkElement focus = item;
            if (tile >= 0 && item.Content is UniformGrid tiles && tile < tiles.Children.Count)
                focus = (FrameworkElement)tiles.Children[tile];
            focus.Focus();
            focus.BringIntoView();
            Outline(focus);
        }
        PadSelection.Text = $"{_songCursor + 1}/{_padSongs.Count}   {song.Title} — {song.Artist}" +
            (song.IsFavorite ? " ★" : "") + (song.IsInLobbySetlist ? " • Lobby" : "") + message;
    }

    private void ShowRangeEdit(ControllerRange edit)
    {
        _editingRange = edit;
        PadSelection.Text = $"{edit.Description} • ↑↓ Fine • ←→ Coarse • Select applies • Back cancels";
    }

    private static string MenuLabel(object target)
    {
        if (target is AmpKnobControl or Slider) return $"{new ControllerRange((FrameworkElement)target).Description} • Select to adjust";
        if (target is FrameworkElement element)
        {
            var name = AutomationProperties.GetName(element);
            if (!string.IsNullOrWhiteSpace(name)) return name;
            if (element is ContentControl { Content: string text }) return text;
            if (element is ComboBox { SelectedItem: { } item }) return MenuLabel(item);
            return element.Name.Length > 0 ? element.Name : element.GetType().Name;
        }
        return target.ToString() ?? "";
    }
}
