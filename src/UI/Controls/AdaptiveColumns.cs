using System;
using System.Windows;
using System.Windows.Controls;

namespace CodexTray;

internal sealed class AdaptiveColumns : Panel
{
    public bool FirstRowFullWidth { get; set; }
    public UIElement? ExpandingChild { get; set; }
    private double contentHeight;
    private const double Gutter = 8;

    protected override Size MeasureOverride(Size available)
    {
        var measured = Layout(available.Width, false);
        contentHeight = measured.Height;
        return measured;
    }
    protected override Size ArrangeOverride(Size final)
    {
        Layout(final.Width, true, Math.Max(0, final.Height - contentHeight));
        return final;
    }

    private Size Layout(double width, bool arrange, double extraHeight = 0)
    {
        double y = 0, desiredWidth = 0;
        for (int i = 0; i < Children.Count;)
        {
            bool pair = double.IsFinite(width) && width >= 1060 &&
                !(FirstRowFullWidth && i == 0) && i + 1 < Children.Count;
            double cellWidth = pair ? (width - Gutter) / 2 : width;
            int count = pair ? 2 : 1;
            double height = 0;
            for (int col = 0; col < count; col++)
            {
                var child = Children[i + col];
                if (!arrange) child.Measure(new Size(cellWidth, double.PositiveInfinity));
                height = Math.Max(height, child.DesiredSize.Height);
                desiredWidth = Math.Max(desiredWidth, child.DesiredSize.Width);
            }
            if (arrange)
            {
                if (ExpandingChild != null && (Children[i] == ExpandingChild || (pair && Children[i + 1] == ExpandingChild)))
                    height += extraHeight;
                for (int col = 0; col < count; col++)
                    Children[i + col].Arrange(new Rect(col * (cellWidth + Gutter), y, cellWidth, height));
            }
            i += count;
            y += height;
        }
        return new Size(double.IsFinite(width) ? width : desiredWidth, y);
    }
}
