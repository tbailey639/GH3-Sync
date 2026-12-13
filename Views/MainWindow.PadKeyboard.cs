using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Automation;
using Button = System.Windows.Controls.Button;
using TextBox = System.Windows.Controls.TextBox;

namespace GH3_Sync.Views;

public partial class MainWindow
{
    private bool TryOpenPadKeyboard(FrameworkElement target, Window owner)
    {
        if (!target.IsEnabled || target is not (TextBox { IsReadOnly: false } or PasswordBox)) return false;
        OpenPadKeyboard(target, owner);
        return true;
    }

    private void OpenPadKeyboard(FrameworkElement target, Window owner)
    {
        var field = target as TextBox;
        var password = target as PasswordBox;
        int limit = field?.MaxLength ?? password!.MaxLength;
        var keys = new UniformGrid { Columns = 10 };
        var panel = new StackPanel { Margin = new Thickness(18) };
        var title = AutomationProperties.GetName(target);
        var dialog = new Window
        {
            Owner = owner, Title = string.IsNullOrEmpty(title) ? "Controller keyboard" : title,
            Width = 720, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = panel,
            Background = (System.Windows.Media.Brush)FindResource("BgCard")
        };
        var display = new TextBox { Text = field?.Text ?? "", IsReadOnly = true, Focusable = false,
            FontSize = 18, Margin = new Thickness(4, 0, 4, 10), Padding = new Thickness(8),
            MaxHeight = 95, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        // Start empty for password replacement. Never copy an existing password into a text field.
        var masked = new PasswordBox { Focusable = false, MaxLength = limit, FontSize = 18, Margin = display.Margin, Padding = display.Padding };
        if (password != null)
        {
            panel.Children.Add(LabelText("Enter a replacement. Cancel keeps the current password."));
            panel.Children.Add(masked);
        }
        else panel.Children.Add(display);
        string Value() => password == null ? display.Text : masked.Password;
        panel.Children.Add(keys);
        void Refresh(string text)
        {
            if (password != null) { masked.Password = text; return; }
            display.Text = text;
            display.ScrollToEnd();
        }
        void Append(string text)
        {
            var current = Value();
            if (limit == 0 || current.Length + text.Length <= limit) Refresh(current + text);
        }
        var letters = new List<Button>();
        foreach (char key in "1234567890qwertyuiopasdfghjkl-zxcvbnm.,'@_+!?#$%&*()[]=:;/~^")
        {
            var button = new Button { Content = key.ToString(), Style = (Style)FindResource("OutlineButton"), Margin = new Thickness(3), Padding = new Thickness(5, 9, 5, 9) };
            button.Click += (_, _) => Append((string)button.Content);
            if (char.IsLetter(key)) letters.Add(button);
            keys.Children.Add(button);
        }
        var commands = new WrapPanel();
        panel.Children.Add(commands);
        bool upper = false;
        commands.Children.Add(ActionButton("Shift", () =>
        {
            upper = !upper;
            foreach (var letter in letters)
                letter.Content = upper ? letter.Content.ToString()!.ToUpperInvariant() : letter.Content.ToString()!.ToLowerInvariant();
        }));
        commands.Children.Add(ActionButton("Space", () => Append(" ")));
        if (field?.AcceptsReturn == true) commands.Children.Add(ActionButton("New line", () => Append(Environment.NewLine)));
        commands.Children.Add(ActionButton("Delete", () =>
        {
            var current = Value();
            var offsets = System.Globalization.StringInfo.ParseCombiningCharacters(current);
            if (offsets.Length > 0) Refresh(current[..offsets[^1]]);
        }));
        commands.Children.Add(ActionButton("Clear", () => Refresh("")));
        commands.Children.Add(ActionButton("Cancel", dialog.Close));
        var done = ActionButton("Apply", () => dialog.DialogResult = true);
        done.Style = (Style)FindResource("BlueButton");
        commands.Children.Add(done);
        panel.Children.Add(LabelText("Move with the D-pad or strum. Select a key to append. Back cancels."));
        dialog.ContentRendered += (_, _) => { letters[0].Focus(); Outline(letters[0]); };
        EnableDialogPad(dialog);
        if (dialog.ShowDialog() == true)
        {
            if (password != null) password.Password = masked.Password;
            else if (field != null)
            {
                field.SetCurrentValue(TextBox.TextProperty, display.Text);
                field.CaretIndex = field.Text.Length;
            }
        }
        masked.Clear();
        if (target.IsVisible && target.Focus()) Outline(target);
    }
}
