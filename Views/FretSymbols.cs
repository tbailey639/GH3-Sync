using System.Windows.Controls;
using System.Windows.Media;

namespace GH3_Sync.Views;

internal static class FretSymbols
{
    internal static readonly string[] Labels = ["●", "▲", "■", "◆", "✚"];
    internal static readonly string[] Names = ["Green circle", "Red triangle", "Yellow square", "Blue diamond", "Orange plus"];

    private static readonly DrawingImage[] Icons = new[]
    {
        "M 10,2 A 8,8 0 1 0 10,18 A 8,8 0 1 0 10,2 Z",
        "M10,1 L19,18 1,18 Z",
        "M2,2 L18,2 18,18 2,18 Z",
        "M10,0 L20,10 10,20 0,10 Z",
        "M7,0 H13 V7 H20 V13 H13 V20 H7 V13 H0 V7 H7 Z"
    }.Select(path =>
    {
        var outline = new System.Windows.Media.Pen(System.Windows.Media.Brushes.Black, 2.5) { LineJoin = PenLineJoin.Round };
        var icon = new DrawingImage(new GeometryDrawing(System.Windows.Media.Brushes.White, outline, Geometry.Parse(path)));
        icon.Freeze();
        return icon;
    }).ToArray();

    internal static void Draw(Canvas canvas, int lane, double x, double y, double size)
    {
        if (size < 5) return;
        var image = new System.Windows.Controls.Image { Source = Icons[lane], Width = size, Height = size, IsHitTestVisible = false };
        Canvas.SetLeft(image, x - size / 2);
        Canvas.SetTop(image, y - size / 2);
        canvas.Children.Add(image);
    }
}
