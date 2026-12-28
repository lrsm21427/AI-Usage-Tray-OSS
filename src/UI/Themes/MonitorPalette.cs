using System.Windows.Media;

namespace CodexTray;

public static class MonitorPalette
{
    public static Brush Background { get; } = Solid("#202226");
    public static Brush Panel { get; } = Solid("#272A30");
    public static Brush Track { get; } = Solid("#383D47");
    public static Brush Rule { get; } = Solid("#494F5C");
    public static Brush Text { get; } = Solid("#E7EAF0");
    public static Brush Muted { get; } = Solid("#ACB5C4");
    public static Brush Cyan { get; } = Solid("#71D4D4");
    public static Brush Blue { get; } = Solid("#68B7F2");
    public static Brush Purple { get; } = Solid("#C286DA");
    public static Brush Green { get; } = Solid("#ACD48B");
    public static Brush Amber { get; } = Solid("#F1BA73");

    private static SolidColorBrush Solid(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}
