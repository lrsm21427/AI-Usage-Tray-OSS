using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace CodexTray;

public partial class UsageAnalysis : UserControl
{
    private IReadOnlyList<UsageEntry> codex = Array.Empty<UsageEntry>();
    private IReadOnlyList<UsageEntry> clients = Array.Empty<UsageEntry>();
    private readonly HashSet<string> comparisons = new(StringComparer.Ordinal);
    private readonly HashSet<string> summaries = new(StringComparer.Ordinal);
    private List<UsageEntry> visible = new();
    private string? source;
    private decimal exchange, subscription;
    private bool dirty = true;
    private bool exporting;

    public UsageAnalysis()
    {
        InitializeComponent();
        foreach (var filter in new[] { Today, Week, Month, Thirty, AllTime, Usd, Cny })
            filter.Checked += (_, _) => Redraw();
        IsVisibleChanged += (_, _) => { if (IsVisible && dirty) Redraw(); };
        SizeChanged += (_, e) =>
        {
            Stats.Rows = e.NewSize.Width < 740 ? 2 : 1;
            Rankings.Columns = e.NewSize.Width < 740 ? 1 : 2;
        };
    }

    internal void SetCodex(IReadOnlyList<UsageEntry> entries)
    {
        codex = entries;
        Redraw();
    }

    internal void SetSources(IReadOnlyList<ProviderSnapshot> sources, decimal rate, decimal monthly)
    {
        clients = sources.SelectMany(s => s.Usage.Select(e => UsageEntry.FromProvider(s.Name, e))).ToList();
        comparisons.Clear();
        summaries.Clear();
        foreach (var s in sources)
        {
            if (s.Name is "ccusage" or "Tokscale") comparisons.Add(s.Name);
            if (s.Status.Contains("汇总")) summaries.Add(s.Name);
        }
        exchange = rate;
        subscription = monthly;
        if (exchange <= 0) Usd.IsChecked = true;
        Cny.IsEnabled = exchange > 0;
        var names = sources.Where(s => s.Usage.Count > 0).Select(s => s.Name).Prepend("Codex").Distinct().ToList();
        if (source != null && !names.Contains(source)) source = null;
        SourceFilters.Children.Clear();
        foreach (string? name in names.Prepend<string?>(null))
        {
            var filter = new RadioButton { Content = name ?? "全部平台", IsChecked = name == source };
            filter.Checked += (_, _) => { source = name; Redraw(); };
            SourceFilters.Children.Add(filter);
        }
        Redraw();
    }

    internal void SelectSource(string name)
    {
        var filter = SourceFilters.Children.OfType<RadioButton>().FirstOrDefault(r => (string)r.Content == name);
        if (filter != null) filter.IsChecked = true;
    }

    private string Money(decimal amount, bool partial = false)
    {
        bool yuan = Cny.IsChecked == true;
        if (yuan) amount *= exchange;
        string unit = yuan ? "¥" : "$";
        if (partial) amount = decimal.Floor(amount * 100) / 100;
        if (!partial && amount is > 0 and < .01m) return "<" + unit + "0.01";
        return (partial ? "≥" : "") + unit + amount.ToString("N2", CultureInfo.InvariantCulture);
    }

    private string Total(UsageTotals sum) => sum.Priced == 0 ? "—" : Money(sum.Amount, sum.Missing > 0);

    private static TextBlock Text(string text, Brush? color = null, double size = 12) => new()
    {
        Text = text, Foreground = color ?? MonitorPalette.Text, FontSize = size,
        VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = text
    };

    private void Redraw()
    {
        dirty = true;
        if (!IsVisible) return;
        dirty = false;
        var today = DateOnly.FromDateTime(DateTime.Today);
        var data = codex.Concat(clients).Where(e => e.Date <= today &&
            (source == null ? !comparisons.Contains(e.Source) : e.Source == source)).ToList();
        var monthStart = new DateOnly(today.Year, today.Month, 1);
        var start = Today.IsChecked == true ? today : Week.IsChecked == true ? today.AddDays(-6) :
            Thirty.IsChecked == true ? today.AddDays(-29) : Month.IsChecked == true ? monthStart :
            data.Select(e => e.Date).DefaultIfEmpty(today).Min();
        visible = data.Where(e => e.Date >= start).ToList();
        Export.IsEnabled = visible.Count > 0 && !exporting;
        var sum = UsageTotals.Sum(visible);
        Stats.Children.Clear();
        void Metric(string title, string value, Brush color)
        {
            var panel = new StackPanel { Margin = new Thickness(0,2,6,3) };
            panel.Children.Add(Text(title, MonitorPalette.Muted));
            var label = Text(value, color, 20);
            label.FontWeight = FontWeights.SemiBold;
            panel.Children.Add(label);
            Stats.Children.Add(panel);
        }
        Metric(sum.FromSource == 0 ? "预估费用" : "费用合计", Total(sum), MonitorPalette.Cyan);
        Metric("Token 用量", sum.Tokens.ToString("N0"), MonitorPalette.Text);
        Metric("缓存节省 · 预估", sum.Priced > sum.FromSource || sum.Savings > 0 ? Money(sum.Savings, sum.Missing > 0) : "—", MonitorPalette.Green);
        Metric("缓存输入占比", sum.Input > 0 ? $"{100d * sum.Cached / sum.Input:0.##}%" : "—", MonitorPalette.Purple);
        var labels = new List<string>();
        if (sum.Priced > sum.FromSource) labels.Add($"标准价估算 {Money(sum.Estimate)}");
        if (sum.FromSource > 0) labels.Add($"来源上报 {Money(sum.Reported)}");
        if (sum.Missing > 0)
        {
            labels.Add($"{sum.Missing:N0} 条缺少单价或明细");
            Coverage.ToolTip = string.Join("\n",visible.Where(e => e.Cost.Missing > 0).GroupBy(e => e.Model)
                .OrderByDescending(g => g.Count()).Take(12).Select(g => $"{g.Key} · {g.Count():N0} 条"));
        }
        else Coverage.ToolTip = null;
        if (source == null && comparisons.Count > 0) labels.Add("对账报表单独查看");
        if (source != null && comparisons.Contains(source))
            labels.Add(source == "Tokscale" ? "独立对账 · 按会话最后活跃日归集" : "独立对账 · 按日报归集");
        if (Cny.IsChecked == true) labels.Add($"汇率 1 USD = {exchange} CNY");
        Coverage.Text = visible.Count == 0 ? "所选时间段暂无用量" : string.Join("   ·   ", labels);
        var month = UsageTotals.Sum(data.Where(e => e.Date >= monthStart));
        var comparison = new List<string>();
        if (Today.IsChecked != true) comparison.Add("今日 " + Total(UsageTotals.Sum(data.Where(e => e.Date == today))));
        if (Month.IsChecked != true) comparison.Add("本月 " + Total(month));
        if (AllTime.IsChecked != true) comparison.Add("累计 " + Total(UsageTotals.Sum(data)));
        if (subscription > 0 && month.Priced > 0)
            comparison.Add($"本月费用 / 月费 {Money(subscription)} = {(month.Missing > 0 ? "≥" : "")}{month.Amount / subscription:0.##} 倍");
        Comparison.Text = string.Join("   ·   ", comparison);
        DrawTrend(start, today);
        DrawRanking(ProjectRows, e => e.Project);
        DrawRanking(ModelRows, e => e.Model);
        DrawRanking(Platforms, e => e.Source);
        DrawHeat();
    }

    private void DrawTrend(DateOnly start, DateOnly today)
    {
        Trend.Children.Clear();
        int count = today.DayNumber - start.DayNumber + 1;
        bool monthly = count > 62;
        if (monthly)
        {
            start = new DateOnly(start.Year, start.Month, 1);
            count = (today.Year - start.Year) * 12 + today.Month - start.Month + 1;
        }
        var groups = visible.GroupBy(e => monthly ? new DateOnly(e.Date.Year,e.Date.Month,1) : e.Date)
            .ToDictionary(g => g.Key, g => UsageTotals.Sum(g));
        decimal peak = groups.Values.Select(g => g.Amount).DefaultIfEmpty().Max();
        TrendHeading.Content = (monthly ? "每月费用" : "每日费用") + (peak > 0 ? "   ·   峰值 " + Money(peak) : "");
        StartLabel.Text = start.ToString(monthly ? "yyyy/MM" : "MM/dd");
        EndLabel.Text = count == 1 ? "" : today.ToString(monthly ? "yyyy/MM" : "MM/dd");
        for (int i = 0; i < count; i++)
        {
            var day = monthly ? start.AddMonths(i) : start.AddDays(i);
            var item = groups.GetValueOrDefault(day);
            var bar = new Grid { Height = 84, Background = Brushes.Transparent,
                ToolTip = day.ToString(monthly ? "yyyy/MM" : "yyyy/MM/dd") + $"   {Total(item)}\n{item.Tokens:N0} token" };
            var color = i == count-1 ? MonitorPalette.Cyan : MonitorPalette.Blue;
            if (count <= 7)
            {
                var label = Text(Total(item), color, 11);
                label.HorizontalAlignment = HorizontalAlignment.Center;
                label.VerticalAlignment = VerticalAlignment.Top;
                bar.Children.Add(label);
            }
            bar.Children.Add(new Border { Height = item.Amount > 0 ? Math.Max(2, 65 * (double)(item.Amount / peak)) : 1,
                Background = item.Amount > 0 ? color : MonitorPalette.Rule, Margin = new Thickness(1,0,1,0),
                MaxWidth = 156, CornerRadius = new CornerRadius(3,3,0,0), VerticalAlignment = VerticalAlignment.Bottom });
            Trend.Children.Add(bar);
        }
    }

    private void DrawRanking(Panel panel, Func<UsageEntry,string> key)
    {
        panel.Children.Clear();
        var ranking = visible.GroupBy(key).Select(g => (Name:g.Key, Sum:UsageTotals.Sum(g)))
            .OrderByDescending(r => r.Sum.Amount).ThenByDescending(r => r.Sum.Tokens).ToList();
        if (ranking.Count == 0) { panel.Children.Add(Text("暂无记录", MonitorPalette.Muted)); return; }
        void Line(string title, string tokens, string amount, string hint, bool header = false)
        {
            var line = new DockPanel { Margin = new Thickness(0,3,0,3) };
            var price = Text(amount, header ? MonitorPalette.Muted : MonitorPalette.Cyan);
            price.Width = 104;
            price.TextAlignment = TextAlignment.Right;
            DockPanel.SetDock(price,Dock.Right);
            line.Children.Add(price);
            var count = Text(tokens, MonitorPalette.Muted);
            count.TextAlignment = TextAlignment.Right;
            count.Width = 118;
            DockPanel.SetDock(count,Dock.Right);
            line.Children.Add(count);
            var name = Text(string.IsNullOrWhiteSpace(title) ? "未分类" : title, header ? MonitorPalette.Muted : MonitorPalette.Text);
            name.ToolTip = hint;
            line.Children.Add(name);
            panel.Children.Add(line);
        }
        int maxRows = panel == Platforms ? ranking.Count : Math.Min(ranking.Count,6);
        string heading = panel == Platforms ? "平台" : panel == ProjectRows ? "项目" : "模型";
        if (ranking.Count > maxRows) heading += $" · 前 {maxRows} / {ranking.Count}";
        Line(heading, "总 Token", Cny.IsChecked == true ? "费用 CNY" : "费用 USD", heading, true);
        foreach (var row in ranking.Take(maxRows))
        {
            var label = panel == ProjectRows ? Path.GetFileName(row.Name.TrimEnd('/','\\')) : row.Name;
            Line(label, $"{row.Sum.Tokens:N0}", Total(row.Sum), row.Name);
        }
    }

    private void DrawHeat()
    {
        Heat.Children.Clear();
        Heat.ColumnDefinitions.Clear();
        Heat.RowDefinitions.Clear();
        var cells = visible.Where(e => !summaries.Contains(e.Source))
            .GroupBy(e => ((int)(e.At.LocalDateTime.DayOfWeek + 6) % 7, e.At.LocalDateTime.Hour))
            .ToDictionary(g => g.Key, g => g.Sum(e => e.Tokens.Total));
        HeatCard.Visibility = cells.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (cells.Count == 0) return;
        long max = Math.Max(1,cells.Values.Max());
        Heat.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
        for (int i = 0; i < 24; i++) Heat.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i = 0; i <= 7; i++) Heat.RowDefinitions.Add(new RowDefinition { Height = new GridLength(18) });
        void Add(UIElement element,int row,int col)
        {
            Grid.SetColumn(element,col);
            Grid.SetRow(element,row);
            Heat.Children.Add(element);
        }
        for (int hour=0; hour<24; hour+=2) Add(Text(hour.ToString("00"), MonitorPalette.Muted,11), 0,hour+1);
        for (int d=0; d<7; d++)
        {
            string weekday = "周" + "一二三四五六日"[d];
            Add(Text(weekday, MonitorPalette.Muted,11),d+1,0);
            for(int hour=0; hour<24;hour++)
            {
                var tokens = cells.GetValueOrDefault((d,hour));
                Add(new Border { Background = tokens == 0 ? MonitorPalette.Track : MonitorPalette.Purple,
                    Opacity = tokens == 0 ? .6 : .23 + .77 * Math.Sqrt((double)tokens/max),
                    Margin = new Thickness(1.5), CornerRadius = new CornerRadius(2),
                    ToolTip = $"{weekday} {hour:00}:00 – {hour+1:00}:00   {tokens:N0} token" },d+1,hour+1);
            }
        }
    }

    private async void ExportClick(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { FileName = $"AI-Usage-{DateTime.Today:yyyyMMdd}", AddExtension = true,
            Filter = "CSV 表格|*.csv|JSON 数据|*.json|Prometheus 文本|*.prom" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        var rows = visible;
        exporting = true;
        Export.IsEnabled = false;
        try
        {
            var destination = dialog.FileName;
            await Task.Run(() => UsageExport.Write(destination, rows));
            ExportStatus.Text = $"已导出 {rows.Count:N0} 条记录 · {dialog.FileName}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ExportStatus.Text = "导出失败 · " + ex.Message;
        }
        finally
        {
            ExportStatus.Visibility = Visibility.Visible;
            exporting = false;
            Export.IsEnabled = visible.Count > 0;
        }
    }
}
