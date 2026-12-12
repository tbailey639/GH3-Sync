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

    private sealed class MenuOutline(UIElement target) : Adorner(target)
    {
        protected override void OnRender(DrawingContext context)
        {
            var rect = new Rect(AdornedElement.RenderSize);
            if (rect.Width < 6 || rect.Height < 6) return;
            rect.Inflate(-2, -2);
            context.DrawRoundedRectangle(null, new System.Windows.Media.Pen(System.Windows.Media.Brushes.Black, 5), rect, 5, 5);
            context.DrawRoundedRectangle(null, new System.Windows.Media.Pen(System.Windows.Media.Brushes.Gold, 3), rect, 5, 5);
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

    private void InitializeControllerMenus()
    {
        ControllerMenusOption.IsChecked = AppConfig.Current.ControllerMenus;
        _menuTimer.Tick += PollMenu;
        Activated += (_, _) => UpdateMenuPolling();
        Deactivated += (_, _) => UpdateMenuPolling();
        Closed += (_, _) => _menuTimer.Stop();
        PreviewMouseDown += (_, _) => LeavePadFocus();
        PreviewKeyDown += (_, _) => LeavePadFocus();
        UpdateMenuPolling();
    }

    private void LeavePadFocus()
    {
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
        PadHints.Text = "Connect a gamepad or guitar. Turn navigation off in Home.";
    }

    private async void PollMenu(object? sender, EventArgs e)
    {
        if (_menuPolling || !_menuTimer.IsEnabled) return;
        if (!IsActive || !IsEnabled || !IsVisible || CommandPaletteOverlay.IsVisible)
        {
            _menuInput.Reset();
            return;
        }
        _menuPolling = true;
        int epoch = _menuEpoch;
        try
        {
            var pad = await Task.Run(() => UnifiedControllerService.Poll(forMenu: true));
            if (epoch != _menuEpoch || !IsActive || !IsEnabled || !IsVisible || CommandPaletteOverlay.IsVisible) return;
            _menuTimer.Interval = TimeSpan.FromMilliseconds(pad.Connected ? 40 : 900);
            if (_menuDevice != pad.DeviceName)
            {
                LeavePadFocus();
                _menuInput.Reset();
                _menuDevice = pad.DeviceName;
                PadSelection.Text = pad.DeviceName;
                PadHints.Text = pad.Connected ? MenuHints(pad, false) : "Connect a gamepad or guitar. Turn navigation off in Home.";
            }
            var action = _menuInput.Read(pad, Environment.TickCount64);
            if (action == MenuAction.None) return;
            HandleMenuAction(action, pad.IsGuitarDevice || !pad.EffectiveGamepadMode);
            PadHints.Text = MenuHints(pad, _songCursor >= 0);
        }
        catch (Exception ex)
        {
            _menuTimer.Stop();
            LeavePadFocus();
            PadSelection.Text = "Controller navigation paused. Toggle it in Home to retry.";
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
        return songs ? $"↑↓ Browse   •   {ok} Preview   •   {back} Exit songs   •   {blue} Lobby   •   {yellow} Favorite   •   {pages}" :
            $"↑↓ Move   •   {ok} Select   •   {back} Back   •   {blue} Songs   •   {pages}   •   Start Home";
    }

    private void HandleMenuAction(MenuAction action, bool guitar)
    {
        RadioButton[] pages = [NavHome, NavCustoms, NavCreator, NavAiTools, NavImport, NavFriends, NavP2P, NavAccount, NavSaves, NavSettings];
        int page = Math.Max(0, Array.FindIndex(pages, p => p.IsChecked == true));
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
            if (SidebarColumn.ActualWidth > 0) pages[page].Focus();
            else PageScroll.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        }
        else if (Keyboard.FocusedElement is not UIElement focused || !focused.IsVisible || !focused.IsEnabled || _outline == null)
            PageScroll.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        else if (action == MenuAction.Select)
        {
            if (focused is ComboBox combo && combo.Items.Count > 0)
            {
                _menuCombo = combo;
                _comboIndex = Math.Max(0, combo.SelectedIndex);
                PadSelection.Text = $"↑↓ Choose • Select to apply • {MenuLabel(combo.Items[_comboIndex])}";
                return;
            }
            if (_outline.AdornedElement != focused) { Outline(focused); return; }
            if (focused is ToggleButton toggle)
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

    private static string MenuLabel(object target)
    {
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
