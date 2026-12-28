using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace CodexTray;

public partial class TokenCalendar : UserControl
{
    private static readonly Brush[] Intensity = { Paint(84, 65, 102), Paint(118, 83, 144),
        Paint(157, 107, 182), MonitorPalette.Purple, Paint(230, 183, 248) };
    private DateOnly today;
    private Dictionary<DateOnly, long> days = new();
    private IReadOnlySet<DateOnly> localDays = new HashSet<DateOnly>();
    private sealed record Tile(DateOnly Date, long? Value, string Hint);

    public TokenCalendar()
    {
        InitializeComponent();
        CalendarGrid.SizeChanged += (_, e) => { if (e.WidthChanged) SizeCalendarRows(); };
        foreach (var color in Intensity)
            Legend.Children.Add(new Border { Width = 9, Height = 9, CornerRadius = new CornerRadius(2),
                Margin = new Thickness(1, 0, 1, 0), Background = color });
        ShowUsage(DateOnly.FromDateTime(DateTime.Today), null);
    }

    private static Brush Paint(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    internal void ShowUsage(DateOnly asOf, IReadOnlyDictionary<DateOnly, long>? reported, IReadOnlySet<DateOnly>? fallback = null)
    {
        today = asOf;
        localDays = fallback ?? new HashSet<DateOnly>();
        days = reported?.Where(p => p.Key.Year == asOf.Year && p.Key <= asOf && p.Value >= 0)
            .ToDictionary(p => p.Key, p => p.Value) ?? new();
        RenderCalendar();
    }

    private void ModeChanged(object sender, RoutedEventArgs e)
    {
        if (CalendarGrid != null && today != default) RenderCalendar();
    }

    private void RenderCalendar()
    {
        var start = new DateOnly(today.Year, 1, 1);
        var end = today;
        var monday = start.AddDays(-(((int)start.DayOfWeek + 6) % 7));
        bool weekly = Weekly.IsChecked == true;
        bool cumulative = Cumulative.IsChecked == true;
        Year.Text = today.Year.ToString();
        int localCount = days.Keys.Count(localDays.Contains);
        Coverage.Text = days.Count == 0 ? "本年暂无用量记录" :
            $"账号上报 {days.Count - localCount} 天 · 本机补充 {localCount} 天 · 最新 {days.Keys.Max():MM/dd}";

        var tiles = new List<Tile>();
        long running = 0;
        for (var date = start; date <= end;)
        {
            if (weekly)
            {
                var sunday = date.AddDays((7 - (int)date.DayOfWeek) % 7);
                var weekEnd = sunday < end ? sunday : end;
                int reportedCount = 0;
                long total = 0;
                for (var d = date; d <= weekEnd; d = d.AddDays(1))
                    if (days.TryGetValue(d, out long n)) { reportedCount++; total += n; }
                var message = reportedCount == 0 ? "暂无记录" :
                    $"{total:N0} token（有记录 {reportedCount}/{weekEnd.DayNumber - date.DayNumber + 1} 天）";
                tiles.Add(new Tile(date, reportedCount == 0 ? null : total,
                    $"{date:MM/dd} – {weekEnd:MM/dd}  ·  {message}"));
                date = weekEnd.AddDays(1);
            }
            else
            {
                long? value = null;
                if (days.TryGetValue(date, out long n))
                {
                    running += n;
                    value = cumulative ? running : n;
                }
                string usage = value.HasValue ?
                    (cumulative ? "年内累计 " : localDays.Contains(date) ? "本机记录 " : "账号上报 ") + $"{value:N0} token" : "暂无记录";
                tiles.Add(new Tile(date, value, $"{date:yyyy-MM-dd}  ·  {usage}"));
                date = date.AddDays(1);
            }
        }

        var positive = tiles.Where(t => t.Value > 0).Select(t => t.Value!.Value).Order().ToArray();
        long[] thresholds = positive.Length == 0 ? Array.Empty<long>() :
            Enumerable.Range(1, Intensity.Length).Select(i => positive[(int)Math.Ceiling(i * positive.Length / (double)Intensity.Length) - 1]).ToArray();
        CalendarGrid.Children.Clear();
        CalendarGrid.ColumnDefinitions.Clear();
        CalendarGrid.RowDefinitions.Clear();
        int columns = (end.DayNumber - monday.DayNumber) / 7 + 1;
        for (int col = 0; col < columns; col++) CalendarGrid.ColumnDefinitions.Add(new ColumnDefinition());
        int dateRows = weekly ? 1 : 7;
        for (int row = 0; row < dateRows; row++) CalendarGrid.RowDefinitions.Add(new RowDefinition());
        CalendarGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        SizeCalendarRows();
        foreach (var tile in tiles)
        {
            int offset = tile.Date.DayNumber - monday.DayNumber;
            Brush color = tile.Value switch { null => MonitorPalette.Track, 0 => MonitorPalette.Rule,
                _ when tile.Value == thresholds[^1] => Intensity[^1],
                _ => Intensity[Array.FindLastIndex(thresholds, t => t < tile.Value) + 1] };
            int column = offset / 7;
            var square = new Border { Margin = new Thickness(0,0,column == columns - 1 ? 0 : 2,2),
                CornerRadius = new CornerRadius(1.5), Background = color, ToolTip = tile.Hint };
            ToolTipService.SetInitialShowDelay(square, 80);
            Grid.SetColumn(square, column);
            Grid.SetRow(square, weekly ? 0 : offset % 7);
            CalendarGrid.Children.Add(square);
        }
        for (int month = 1; month <= end.Month; month++)
        {
            var date = new DateOnly(today.Year, month, 1);
            var label = new TextBlock { Text = $"{month}月", FontSize = 11, Foreground = MonitorPalette.Muted };
            int column = (date.DayNumber - monday.DayNumber) / 7;
            int span = Math.Min(3, columns);
            int startColumn = Math.Min(column, columns - span);
            label.HorizontalAlignment = startColumn == column ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            label.Margin = new Thickness(0,3,0,0);
            Grid.SetColumn(label, startColumn);
            Grid.SetColumnSpan(label, span);
            Grid.SetRow(label, dateRows);
            CalendarGrid.Children.Add(label);
        }
    }

    private void SizeCalendarRows()
    {
        int columns = CalendarGrid.ColumnDefinitions.Count;
        if (columns == 0) return;
        var height = new GridLength(Math.Clamp(CalendarGrid.ActualWidth / columns, 10, 32));
        for (int i = 0; i < CalendarGrid.RowDefinitions.Count - 1; i++)
            CalendarGrid.RowDefinitions[i].Height = height;
    }
}
