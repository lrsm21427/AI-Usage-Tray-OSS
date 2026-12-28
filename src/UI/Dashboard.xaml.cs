using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Shapes;

namespace CodexTray;

internal sealed record SessionDisplay(SessionRow Source)
{
    public string Label => Source.Detail?.Title ?? ((string.IsNullOrEmpty(Source.Project) ? "会话" : Source.Project) + " · " + Source.Id[^Math.Min(6,Source.Id.Length)..]);
    public string Model => Source.Models;
    public string Total => Source.Tokens.Total.ToString("N0");
    public string SessionUsd => Source.SessionCost.Display();
    public string ProjectUsd => Source.ProjectCost.Display();
    public string ProjectLabel => Source.ProjectPath == null ? "未识别项目" :
        string.IsNullOrWhiteSpace(Source.Project) ? Source.ProjectPath : Source.Project;
    public string Input => Source.Tokens.Input.ToString("N0");
    public string Cached => Source.Tokens.Cached.ToString("N0");
    public string Output => Source.Tokens.Output.ToString("N0");
}

public partial class Dashboard : Window
{
    internal event Action? RefreshRequested;
    internal bool CanClose { get; set; }
    private readonly Dictionary<string, TabItem> sessionPages = new();
    internal HashSet<string> OpenSessionIds => sessionPages.Keys.ToHashSet();
    private const string TabSettings = @"HKEY_CURRENT_USER\Software\CodexUsageTray";
    private sealed record SavedTabs(Dictionary<string,string> Titles, string? Selected);
    private Account? currentAccount;
    private IReadOnlyList<UsageHour>? usageHours;
    private DateTimeOffset hoursAsOf;
    private readonly QuotaPace quotaPace = new();
    private readonly List<(string Name, Dictionary<DateOnly, QuotaDay> Days)> dailyQuota = new();
    private string? quotaError;
    private int quotaPage;
    private readonly List<(TextBlock Label, DateTimeOffset Reset, double Remaining)> countdowns = new();
    private readonly Dictionary<DateOnly, long> days = new();
    private readonly HashSet<DateOnly> localDays = new();
    private DateOnly chartDate = DateOnly.FromDateTime(DateTime.Today);
    public Dashboard()
    {
        InitializeComponent();
        Sources.SourcesChanged += Analysis.SetSources;
        Sources.ViewRequested += name =>
        {
            Analysis.SelectSource(name);
            Pages.SelectedItem = AnalysisPage;
        };
        Analysis.SetSources(Array.Empty<ProviderSnapshot>(), 0, 0);
        var clock = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        clock.Tick += (_, _) => UpdateCountdowns();
        IsVisibleChanged += (_, _) => { if (IsVisible) { UpdateCountdowns(); clock.Start(); } else clock.Stop(); };
        RestoreTabs();
        Pages.SelectionChanged += (_, e) =>
        {
            if (e.OriginalSource != Pages) return;
            UpdateAccountLabel();
            SaveTabs();
        };
        WeekRange.Checked += (_, _) => DrawUsageChart();
        MonthRange.Checked += (_, _) => DrawUsageChart();
        HoursToday.Checked += (_, _) => DrawHourRanking();
        HoursWeek.Checked += (_, _) => DrawHourRanking();
        HoursMonth.Checked += (_, _) => DrawHourRanking();
        SourceInitialized += (_, _) => DarkTitleBar(this);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height - 24);
        Closing += (_, e) => { if (!CanClose) { e.Cancel = true; Hide(); } };
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) Hide(); };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && Pages.SelectedItem != HomePage)
            {
                e.Handled = true;
                Pages.SelectedItem = HomePage;
            }
        };
        Sessions.AddHandler(MouseLeftButtonUpEvent, new MouseButtonEventHandler((_, e) =>
        {
            if (e.OriginalSource is DependencyObject element &&
                ItemsControl.ContainerFromElement(Sessions, element) is DataGridRow { Item: SessionDisplay row })
                ShowSession(row);
        }), true);
        Sessions.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && Sessions.SelectedItem is SessionDisplay row)
            {
                e.Handled = true; ShowSession(row);
            }
        };
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    private static void DarkTitleBar(Window window)
    {
        int enabled = 1;
        DwmSetWindowAttribute(new WindowInteropHelper(window).Handle, 20, ref enabled, sizeof(int));
    }

    private void ShowSession(SessionDisplay session)
    {
        string id = session.Source.Id;
        if (!sessionPages.TryGetValue(id, out var page))
        {
            page = AddSessionTab(id, session.Label);
            DisplayTab(page, session);
        }
        Pages.SelectedItem = page;
    }

    private TabItem AddSessionTab(string id, string title)
    {
        var page = new TabItem { Header = title, HeaderTemplate = (DataTemplate)FindResource("SessionTabHeader"), Tag = id,
            Content = new ScrollViewer { Content = new TextBlock { Text = "正在读取会话记录…", Foreground = MonitorPalette.Muted },
                Padding = new Thickness(12,10,12,4), HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
        sessionPages.Add(id, page);
        Pages.Items.Add(page);
        return page;
    }

    private void DisplayTab(TabItem page, SessionDisplay row)
    {
        var host = (ScrollViewer)page.Content;
        var details = host.Content as SessionDetails ?? new SessionDetails();
        details.Display(row.Source, currentAccount);
        host.Content = details;
        page.Header = row.Label;
    }

    private void SaveTabs()
    {
        var titles = Pages.Items.OfType<TabItem>().Where(p => p.Tag is string)
            .ToDictionary(p => (string)p.Tag, p => (string)p.Header);
        try { Registry.SetValue(TabSettings, "SessionTabs", JsonSerializer.Serialize(new SavedTabs(titles, (Pages.SelectedItem as TabItem)?.Tag as string))); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }

    private void RestoreTabs()
    {
        try
        {
            if (Registry.GetValue(TabSettings, "SessionTabs", null) is not string json ||
                JsonSerializer.Deserialize<SavedTabs>(json) is not { Titles: {} titles } saved) return;
            foreach (var (id, title) in titles) AddSessionTab(id, title);
            if (saved.Selected != null && sessionPages.TryGetValue(saved.Selected, out var page)) Pages.SelectedItem = page;
        }
        catch (Exception ex) when (ex is JsonException or System.IO.IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }

    private void CloseSessionTab(object sender, RoutedEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(Pages, (Button)sender) is not TabItem { Tag: string id } page) return;
        e.Handled = true;
        if (Pages.SelectedItem == page) Pages.SelectedItem = HomePage;
        Pages.Items.Remove(page);
        sessionPages.Remove(id);
        SaveTabs();
    }

    private void SessionsMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // The home page scrolls the full session table.
        e.Handled = true;
        OverviewScroll.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = Mouse.MouseWheelEvent
        });
    }

    internal void Reveal()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void RefreshClick(object sender, RoutedEventArgs e) => RefreshRequested?.Invoke();
    internal void Busy(bool busy)
    {
        RefreshButton.IsEnabled = !busy;
        RefreshButton.Content = busy ? "刷新中…" : "立即刷新";
    }

    internal void ShowAccount(Account? account, string? error)
    {
        if (account?.Identity != currentAccount?.Identity || account == null)
        {
            dailyQuota.Clear();
            quotaPage = 0;
            quotaError = null;
            DrawDailyQuota();
        }
        currentAccount = account;
        UpdateAccountLabel();
        WarningText.Text = error ?? account?.Notice;
        Warning.Visibility = string.IsNullOrEmpty(WarningText.Text) ? Visibility.Collapsed : Visibility.Visible;
        LimitPanel.Children.Clear();
        ForecastPanel.Children.Clear();
        countdowns.Clear();
        if (account == null || account.Limits.Count == 0) LimitPanel.Children.Add(new TextBlock { Text = "暂无额度数据" });
        else foreach (var limit in account.Limits)
        {
            var header = new DockPanel { Margin = new Thickness(0,5,0,3) };
            string reset = limit.Reset is {} resetAt ? resetAt.LocalDateTime.ToString("MM-dd HH:mm") + " 重置" : "重置时间待上报";
            var info = new TextBlock { Text = reset, Foreground = MonitorPalette.Muted, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(info,Dock.Right);
            header.Children.Add(info);
            var accent = limit.Remaining <= 20 ? MonitorPalette.Amber : MonitorPalette.Blue;
            header.Children.Add(new TextBlock { Text = $"{limit.Name}    {limit.Remaining:0.#}% 剩余", FontSize = 16,
                Foreground = accent, FontWeight = FontWeights.SemiBold });
            LimitPanel.Children.Add(header);
            LimitPanel.Children.Add(new ProgressBar { Minimum=0, Maximum=100, Value=limit.Remaining, Height=9,
                Foreground=accent, Background=MonitorPalette.Track,
                BorderThickness = new Thickness(0), Margin=new Thickness(0,0,0,5) });
            if (limit.Reset is {} resetTime)
            {
                var pace = quotaPace.Observe(account.AccountId ?? account.Identity, limit, DateTimeOffset.Now);
                var summary = new TextBlock { FontSize=11, Foreground=MonitorPalette.Muted, TextWrapping=TextWrapping.Wrap,
                    Tag = pace.HasValue ? $"近期消耗 {pace:0.##} 个百分点/小时" : "近期消耗采样中" };
                countdowns.Add((summary, resetTime, limit.Remaining));
                LimitPanel.Children.Add(summary);
            }
        }
        UpdateCountdowns();
        Metric(Lifetime, account?.Lifetime); Metric(Peak, account?.Peak);
    }

    private void UpdateAccountLabel()
    {
        if (Pages.SelectedItem == AnalysisPage) AccountLabel.Text = "跨平台用量与费用";
        else if (Pages.SelectedItem == SourcesPage) AccountLabel.Text = "客户端与账号";
        else AccountLabel.Text = currentAccount == null ? "ChatGPT · 账号数据暂不可用" : $"ChatGPT   /   {currentAccount.Plan}";
    }

    internal void ShowQuotaHistory(QuotaHistory history)
    {
        dailyQuota.Clear();
        ForecastPanel.Children.Clear();
        var now = DateTimeOffset.Now;
        if (currentAccount != null)
            foreach (var limit in currentAccount.Limits)
            {
                var days = history.Daily(limit);
                dailyQuota.Add((limit.Name, days));
                if (QuotaHistory.Forecast(limit, days, now) is not { } forecast) continue;
                ForecastPanel.Children.Add(new TextBlock {
                    Text = forecast.Label, FontSize = 12, Margin = new Thickness(0,5,0,0),
                    Foreground = forecast.Risk ? MonitorPalette.Amber : MonitorPalette.Green,
                    TextWrapping = TextWrapping.Wrap, ToolTip = $"按近 7 天中 {forecast.Count} 个有完整基准的已结束日期估算"
                });
            }
        quotaError = history.Error;
        DrawDailyQuota();
    }

    private void OlderQuotaClick(object sender, RoutedEventArgs e)
    {
        quotaPage++;
        DrawDailyQuota();
    }

    private void NewerQuotaClick(object sender, RoutedEventArgs e)
    {
        quotaPage = Math.Max(0, quotaPage - 1);
        DrawDailyQuota();
    }

    private void DrawDailyQuota()
    {
        DailyQuotaPanel.Children.Clear();
        var today = DateOnly.FromDateTime(DateTime.Today);
        var oldest = dailyQuota.SelectMany(q => q.Days.Keys).DefaultIfEmpty(today).Min();
        quotaPage = Math.Min(quotaPage, (today.DayNumber - oldest.DayNumber) / 7);
        var first = today.AddDays(-6 - quotaPage * 7);
        OlderQuota.IsEnabled = oldest < first;
        NewerQuota.IsEnabled = quotaPage > 0;
        if (quotaError != null)
            DailyQuotaPanel.Children.Add(new TextBlock { Text = quotaError, Foreground = MonitorPalette.Amber });
        if (!dailyQuota.Any(q => q.Days.Count > 0))
        {
            DailyQuotaPanel.Children.Add(new TextBlock { Text = "等待额度快照", Foreground = MonitorPalette.Muted });
            return;
        }
        foreach (var (name, days) in dailyQuota)
        {
            var dates = Enumerable.Range(0, 7).Select(i => first.AddDays(i)).ToList();
            double max = Math.Max(1, dates.Max(date => days.GetValueOrDefault(date)?.Points ?? 0));
            DailyQuotaPanel.Children.Add(new TextBlock { Text = name + "额度", Foreground = MonitorPalette.Muted });
            var chart = new System.Windows.Controls.Primitives.UniformGrid { Rows = 1, Margin = new Thickness(0,4,0,4) };
            foreach (var date in dates)
            {
                var day = days.GetValueOrDefault(date);
                var color = date == today ? MonitorPalette.Cyan : MonitorPalette.Blue;
                var cell = new StackPanel { Margin = new Thickness(2,0,2,0) };
                string value = day == null || (day.Partial && day.Points == 0) ? "—" :
                    (day.Partial ? "≥" : "") + day.Points.ToString("0.##");
                cell.ToolTip = $"{date:yyyy-MM-dd} · {name}额度\n" + (value == "—" ? "快照不足" : $"消耗 {value} 个百分点（按快照估算）");
                cell.Children.Add(new TextBlock { Text = value, TextAlignment = TextAlignment.Center, Foreground = color });
                var bar = new Grid { Height = 54, Margin = new Thickness(0,4,0,3) };
                bar.Children.Add(new Border { Height = 1, Background = MonitorPalette.Rule, VerticalAlignment = VerticalAlignment.Bottom });
                if (day is { Points: > 0 })
                    bar.Children.Add(new Border { Background = color, Height = 54 * day.Points / max,
                        CornerRadius = new CornerRadius(3,3,0,0), VerticalAlignment = VerticalAlignment.Bottom });
                cell.Children.Add(bar);
                cell.Children.Add(new TextBlock { Text = date == today ? "今天" : date.ToString("MM/dd"),
                    FontSize = 11, TextAlignment = TextAlignment.Center, Foreground = MonitorPalette.Muted });
                chart.Children.Add(cell);
            }
            DailyQuotaPanel.Children.Add(chart);
        }
    }

    private void UpdateCountdowns()
    {
        var now = DateTimeOffset.Now;
        foreach (var (label, reset, remaining) in countdowns)
        {
            var left = reset - now;
            if (left <= TimeSpan.Zero) { label.Text = "已到重置时间，等待读取新额度"; continue; }
            var minutes = TimeSpan.FromMinutes(Math.Ceiling(left.TotalMinutes));
            string countdown = (minutes.Days > 0 ? $"{minutes.Days}天 " : "") + $"{minutes.Hours}小时 {minutes.Minutes}分";
            label.Text = $"距重置 {countdown}   ·   {label.Tag}   ·   到重置可用 {remaining / left.TotalHours:0.##} 个百分点/小时";
        }
    }

    private void ShowDailyUsage(LocalReport? report)
    {
        var today = chartDate = DateOnly.FromDateTime(DateTime.Today);
        days.Clear();
        localDays.Clear();
        if (currentAccount != null)
            foreach (var entry in currentAccount.Days) days.Add(entry.Key, entry.Value);
        if (report != null)
            foreach (var entry in report.Days)
                if (days.TryAdd(entry.Key, entry.Value)) localDays.Add(entry.Key);
        Activity.ShowUsage(today, days, localDays);
        TodayLabel.Text = localDays.Contains(today) ? "今日 · 本机记录" : "今日 · 账号上报";
        Metric(Today, days.GetValueOrDefault(today), days.ContainsKey(today));
        DrawUsageChart();
    }

    private void DrawUsageChart()
    {
        bool weekly = WeekRange.IsChecked == true;
        int count = weekly ? 7 : 30;
        var dates = Enumerable.Range(1-count,count).Select(chartDate.AddDays).ToList();
        MonthAxis.Visibility = weekly ? Visibility.Collapsed : Visibility.Visible;
        RangeStart.Text = dates[0].ToString("MM/dd");
        RangeMiddle.Text = dates[count / 2].ToString("MM/dd");
        RangeEnd.Text = chartDate.ToString("MM/dd");
        var peak = dates.Where(days.ContainsKey).Select(d => (long?)days[d]).Max();
        ChartCaption.Text = peak.HasValue ? $"每日用量   ·   峰值 {Short(peak)}" : "每日用量";
        long max = Math.Max(1, peak ?? 0);
        const double plotHeight = 72;
        Chart.Children.Clear();
        foreach (var day in dates)
        {
            long? value = days.TryGetValue(day, out long n) ? n : null;
            var source = localDays.Contains(day) ? "本机记录" : "账号上报";
            var col = new StackPanel { Margin=new Thickness(1,0,1,0), Background=System.Windows.Media.Brushes.Transparent,
                ToolTip=$"{day:yyyy-MM-dd}   " + (value.HasValue ? $"{value:N0} token · {source}" : "暂无记录") };
            if (weekly) col.Children.Add(new TextBlock { Text=Short(value), HorizontalAlignment=HorizontalAlignment.Center, FontSize=11 });
            var area = new Grid { Height=plotHeight, Margin=new Thickness(0,3,0,0) };
            area.Children.Add(new Border { Height=1, VerticalAlignment=VerticalAlignment.Bottom, Background=MonitorPalette.Rule });
            if (value > 0) area.Children.Add(new Rectangle { Height=Math.Max(2,(plotHeight - 2)*value.Value/max),
                VerticalAlignment=VerticalAlignment.Bottom, Fill=MonitorPalette.Purple });
            col.Children.Add(area);
            if (weekly) col.Children.Add(new TextBlock { Text=day.ToString("MM/dd"), FontSize=11, Foreground=MonitorPalette.Muted,
                HorizontalAlignment=HorizontalAlignment.Center, Margin=new Thickness(0,3,0,0) });
            Chart.Children.Add(col);
        }
    }

    private static string Short(long? n) => n switch
    {
        null => "—", >=100000000 => $"{n/100000000d:0.##} 亿", >=10000 => $"{n/10000d:0.##} 万", _ => n.Value.ToString("N0")
    };
    private static void Metric(TextBlock target, long? value, bool available = true)
    {
        target.Text = available ? Short(value) : "—";
        target.ToolTip = available && value.HasValue ? value.Value.ToString("N0") + " token" : "账号暂未上报";
    }

    internal void ShowLocal(LocalReport? report, string? error)
    {
        Analysis.SetCodex(report?.Ledger ?? Array.Empty<UsageEntry>());
        Sources.ShowCodex(report);
        usageHours = report?.Hours;
        hoursAsOf = report?.AsOf ?? DateTimeOffset.Now;
        DrawHourRanking();
        ShowDailyUsage(report);
        RecentPanel.Children.Clear();
        if (report == null || report.Recent.Count == 0)
            RecentPanel.Children.Add(new TextBlock { Text = report == null ? "本机用量暂不可用" : "近 15 分钟暂无用量记录", Foreground = MonitorPalette.Muted });
        else
        {
            long total = report.Recent.Sum(s => s.Tokens);
            foreach (var source in report.Recent.Take(3))
            {
                var line = new DockPanel { Margin = new Thickness(0,2,0,2) };
                var amount = new TextBlock { Text = $"{source.Tokens:N0} token   {100d * source.Tokens / total:0.#}%", Foreground = MonitorPalette.Cyan };
                DockPanel.SetDock(amount,Dock.Right);
                line.Children.Add(amount);
                line.Children.Add(new TextBlock { Text = source.Name, ToolTip = source.Name, Margin = new Thickness(0,0,8,0), TextTrimming = TextTrimming.CharacterEllipsis });
                RecentPanel.Children.Add(line);
            }
        }
        var selectedId = (Sessions.SelectedItem as SessionDisplay)?.Source.Id;
        var rows = report?.Rows.Where(r => r.Last.LocalDateTime.Date == DateTime.Today).Select(r => new SessionDisplay(r)).ToList();
        if (rows == null) Sessions.ItemsSource = null;
        else
        {
            var view = new ListCollectionView(rows);
            view.GroupDescriptions.Add(new PropertyGroupDescription("Source.ProjectPath"));
            Sessions.ItemsSource = view;
        }
        Sessions.SelectedItem = rows?.FirstOrDefault(r => r.Source.Id == selectedId);
        if (report != null)
            foreach (var (id,page) in sessionPages)
            {
                var row = report.Rows.FirstOrDefault(r => r.Id == id);
                if (row != null) DisplayTab(page, new SessionDisplay(row));
                else if (((ScrollViewer)page.Content).Content is TextBlock message) message.Text = "暂未找到本机会话记录";
            }
        Sessions.Visibility = rows?.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (report == null) { LocalSummary.Text = error ?? "暂时无法读取本机日志"; return; }
        LocalSummary.Text = rows!.Count == 0 ? "今天还没有可统计的本机会话。" :
            $"共 {rows.Count} 个会话 · 今日 {rows.Sum(r=>r.Source.Tokens.Total):N0} token · USD 为历史 API 预估费用";
        if (report.Unreadable > 0) LocalSummary.Text += $"   ·   {report.Unreadable} 处日志读取失败";
    }

    private void DrawHourRanking()
    {
        HourRanking.Children.Clear();
        HourRanking.RowDefinitions.Clear();
        int count = HoursMonth.IsChecked == true ? 30 : HoursWeek.IsChecked == true ? 7 : 1;
        var start = hoursAsOf.LocalDateTime.Date.AddDays(1 - count);
        var ranked = usageHours?.Where(h => h.Start.LocalDateTime >= start)
            .OrderByDescending(h => h.Tokens).ThenByDescending(h => h.Start).ToList();
        if (ranked == null || ranked.Count == 0)
        {
            var message = new TextBlock { Text = ranked == null ? "本机用量暂不可用" : "该时段暂无用量记录", Foreground = MonitorPalette.Muted };
            Grid.SetColumnSpan(message, 4);
            HourRanking.Children.Add(message);
            return;
        }
        void Row(bool header, params string[] fields)
        {
            int row = HourRanking.RowDefinitions.Count;
            HourRanking.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int i = 0; i < fields.Length; i++)
            {
                var cell = new TextBlock { Text = fields[i], ToolTip = fields[i], FontSize = 12,
                    Foreground = header ? MonitorPalette.Muted : i == 1 ? MonitorPalette.Cyan : MonitorPalette.Text,
                    TextAlignment = i == 1 || i == 2 ? TextAlignment.Right : TextAlignment.Left,
                    TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0,2,12,2) };
                Grid.SetRow(cell,row); Grid.SetColumn(cell,i); HourRanking.Children.Add(cell);
            }
        }
        Row(true, "时段", "总 token", "期间占比", "主要对话 · 时段内占比");
        long total = ranked.Sum(h => h.Tokens);
        foreach (var hour in ranked.Take(3))
        {
            var end = hour.Start.AddHours(1).ToLocalTime();
            string until = end > hoursAsOf ? "至今" : end.ToString("HH:mm");
            string from = hour.Start.ToString(count == 1 ? "HH:mm" : "MM/dd HH:mm");
            Row(false, $"{from} – {until}", hour.Tokens.ToString("N0"), $"{100d * hour.Tokens / total:0.#}%",
                $"{hour.MainSource.Name} · {100d * hour.MainSource.Tokens / hour.Tokens:0.#}%");
        }
    }
}
