using System.Windows;
using System.Windows.Controls;

namespace GH3_Sync.Views;

// Store lightweight song rows. Construct the original interactive cards only in the viewport.
public sealed class SongList : System.Windows.Controls.ListBox
{
    internal Func<object, FrameworkElement>? BuildRow { get; set; }
    protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
    {
        base.PrepareContainerForItemOverride(element, item);
        if (element is ListBoxItem container && BuildRow != null)
        {
            container.HorizontalContentAlignment = System.Windows.HorizontalAlignment.Stretch;
            container.Padding = new Thickness(0);
            container.Content = BuildRow(item);
        }
    }

    protected override void ClearContainerForItemOverride(DependencyObject element, object item)
    {
        if (element is ListBoxItem container) container.Content = null;
        base.ClearContainerForItemOverride(element, item);
    }
}
