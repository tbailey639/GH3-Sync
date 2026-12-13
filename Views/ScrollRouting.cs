using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace GH3_Sync.Views;

internal static class ScrollRouting
{
    // Never feed pixel distances to an item-based list.
    private static bool Usable(ScrollViewer view) =>
        view.IsVisible && view.IsEnabled && view.ScrollableHeight > 0 &&
        view.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled &&
        (!view.CanContentScroll || view.TemplatedParent is SongList);

    public static ScrollViewer? Focused(Visual scope, Visual? focus, double delta)
    {
        if (focus == null || !scope.IsAncestorOf(focus)) return null;
        ScrollViewer? nearest = null;
        for (DependencyObject? node = focus; node != null && node != scope; node = VisualTreeHelper.GetParent(node))
        {
            if (node is not ScrollViewer view || !Usable(view)) continue;
            nearest ??= view;
            if (delta > 0 ? view.VerticalOffset < view.ScrollableHeight : view.VerticalOffset > 0)
                return view;
        }
        // At a boundary, keep the stick in this pane instead of moving a sibling.
        return nearest;
    }

    public static ScrollViewer? Dialog(Visual scope, Visual? focus, double delta, ScrollViewer? fallback)
    {
        if (Focused(scope, focus, delta) is { } active) return active;
        return fallback != null && Usable(fallback) && scope.IsAncestorOf(fallback) ? fallback : Find(scope);
    }

    public static ScrollViewer? Find(DependencyObject root)
    {
        if (root is ScrollViewer view && Usable(view)) return view;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is UIElement { IsVisible: true } && Find(child) is { } result) return result;
        }
        return null;
    }
}
