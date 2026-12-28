using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace CodexTray;

public partial class SessionDetails : UserControl
{
    internal string? SessionId { get; private set; }

    private int turnPage;
    private SessionRow? displayedRow;
    private Account? displayedAccount;

    public SessionDetails()
    {
        InitializeComponent();
    }

    internal void Display(SessionRow row, Account? account)
    {
        if (displayedRow?.Detail is { } prior && row.Detail is { } next &&
            ReferenceEquals(displayedAccount, account) && (row with { Detail = prior }) == displayedRow &&
            (next with { Points = prior.Points, Turns = prior.Turns }) == prior &&
            prior.Points.SequenceEqual(next.Points) && prior.Turns.SequenceEqual(next.Turns)) return;
        displayedRow = row;
        displayedAccount = account;
        if (SessionId != row.Id) turnPage = 0;
        SessionId = row.Id;
        var detail = row.Detail;
        Heading.Text = detail?.Title ?? (string.IsNullOrWhiteSpace(row.Project) ? "本机会话" : row.Project);
        Heading.ToolTip = Heading.Text;
        Identity.Text = "会话 ID  " + row.Id;
        var meta = new List<string>();
        if (detail?.Title != null && row.Project.Length > 0) meta.Add(row.Project);
        if (!string.IsNullOrWhiteSpace(detail?.Branch)) meta.Add("分支 " + detail.Branch);
        if (!string.IsNullOrWhiteSpace(detail?.Origin)) meta.Add(detail.Origin);
        if (detail?.Created is {} created) meta.Add($"创建 {created.LocalDateTime:MM-dd HH:mm}");
        Subheading.Text = string.Join("   ·   ", meta);
        Subheading.Visibility = meta.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        Sections.Children.Clear();
        Sections.ExpandingChild = null;
        if (detail == null || detail.Points.Count == 0)
        {
            var summary = Section("本机今日用量");
            summary.Children.Add(Label($"{row.Tokens.Total:N0} token"));
            summary.Children.Add(Label($"对话累计预估 USD　{row.SessionCost.Display()}", MonitorPalette.Cyan));
            if (detail != null) DrawTurns(detail.Turns, detail.Points, 0);
            return;
        }
        var points = detail.Points;
        var last = points[^1];
        var metrics = new UniformGrid { Rows = 1 };
        metrics.SizeChanged += (_, e) => metrics.Rows =
            metrics.Children.Count > 2 && e.NewSize.Width < metrics.Children.Count * 122 ? 2 : 1;
        void Metric(string name, string? value, Brush color)
        {
            if (value == null) return;
            var cell = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
            cell.Children.Add(Label(name, MonitorPalette.Muted, 12));
            var number = Label(value, color, 16, true);
            number.ToolTip = value;
            cell.Children.Add(number);
            metrics.Children.Add(cell);
        }
        long sessionTotal = points.Sum(p => p.Count.Total);
        Metric("总 token", sessionTotal.ToString("N0"), MonitorPalette.Text);
        Metric("对话累计预估 USD", row.SessionCost.Display(), MonitorPalette.Cyan);
        Metric("输入", ReportedSum(points, p => p.HasInput ? p.Count.Input : null), MonitorPalette.Text);
        Metric("输出", ReportedSum(points, p => p.HasOutput ? p.Count.Output : null), MonitorPalette.Purple);
        Metric("推理输出", ReportedSum(points, p => p.Reasoning), MonitorPalette.Muted);
        Metric("缓存写入", ReportedSum(points, p => p.CacheWrite), MonitorPalette.Green);
        Section("本机会话累计", $"最后用量记录 {last.At.LocalDateTime:MM-dd HH:mm:ss}").Children.Add(metrics);

        DrawTurns(detail.Turns, points, sessionTotal);
        DrawComposition(points);
        DrawActivity(points);
        var named = points.Where(p => p.Model != null).ToList();
        if (named.Count > 0)
        {
            var models = DrawGroups("模型统计", "模型用量", named.GroupBy(p => p.Model!), sessionTotal);
            DrawModelSpeeds(models, points, detail.Turns);
        }
        var agents = detail.Turns.Where(t => !string.IsNullOrWhiteSpace(t.Agent))
            .GroupBy(t => t.Id).ToDictionary(g => g.Key, g => g.First().Agent!);
        var attributed = points.Where(p => p.Turn != null && agents.ContainsKey(p.Turn)).ToList();
        if (attributed.Count > 0)
        {
            var now = DateTimeOffset.Now;
            var since = now.AddMinutes(-15);
            long recentTotal = points.Where(p => p.At > since && p.At <= now).Sum(p => p.Count.Total);
            DrawGroups("按发起 Agent", "Agent", attributed.GroupBy(p => agents[p.Turn!]), sessionTotal, now, recentTotal);
        }
        if (detail.LatestWindow is > 0 and long capacity)
        {
            var context = Section("最近请求的上下文", last.Model);
            if (last.HasInput)
            {
                double share = 100d * last.Count.Input / capacity;
                context.Children.Add(Ring("已占用", share, $"{last.Count.Input:N0} / {capacity:N0} token\n剩余 {Math.Max(0, capacity - last.Count.Input):N0} token", MonitorPalette.Cyan));
            }
            else context.Children.Add(Label($"模型上下文上限   {capacity:N0} token"));
        }
        if (account?.Limits.Count > 0)
        {
            var quota = Section("当前账号额度");
            var rings = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center };
            quota.Children.Add(rings);
            foreach (var limit in account.Limits)
            {
                string reset = limit.Reset is {} at ? $"{at.LocalDateTime:MM-dd HH:mm} 重置" : "";
                rings.Children.Add(Ring($"{limit.Name}剩余", limit.Remaining, reset,
                    limit.Remaining <= 20 ? MonitorPalette.Amber : MonitorPalette.Blue));
            }
        }
    }

    private void DrawComposition(IReadOnlyList<UsagePoint> points)
    {
        StackPanel? section = null;
        var pies = new UniformGrid { Rows = 1 };
        bool Breakdown(string basis, string first, string second, Brush firstColor, Brush secondColor,
            Func<UsagePoint, bool> measured, Func<UsagePoint, long> part, Func<UsagePoint, long> whole)
        {
            long numerator = 0, denominator = 0;
            int count = 0;
            foreach (var p in points.Where(measured))
            {
                long n = part(p), total = whole(p);
                if (n < 0 || n > total) continue;
                numerator += n;
                denominator += total;
                count++;
            }
            if (denominator == 0) return false;
            if (section == null)
            {
                section = Section("Token 构成");
                section.Children.Add(pies);
            }
            var chart = new StackPanel { Margin = new Thickness(5,0,5,2) };
            pies.Children.Add(chart);
            var heading = Label(basis, MonitorPalette.Text, 13, true);
            heading.TextAlignment = TextAlignment.Center;
            chart.Children.Add(heading);
            var totalLabel = Label($"{denominator:N0} token", MonitorPalette.Muted, 11);
            totalLabel.TextAlignment = TextAlignment.Center;
            chart.Children.Add(totalLabel);
            var pie = Pie(numerator, denominator, firstColor, secondColor);
            pie.ToolTip = $"{first}  {numerator:N0} token\n{second}  {denominator - numerator:N0} token";
            chart.Children.Add(pie);
            void Share(string name, long amount, Brush color)
            {
                double pct = 100d * amount / denominator;
                var line = new DockPanel { MaxWidth = 210, Margin = new Thickness(0,1,0,0) };
                var value = Label(amount.ToString("N0"), MonitorPalette.Text, 11);
                DockPanel.SetDock(value, Dock.Right);
                line.Children.Add(value);
                var legend = Label($"{name} {pct:0.##}%", color, 11);
                line.Children.Add(legend);
                line.ToolTip = $"{name}   {pct:0.##}%   {amount:N0} token";
                chart.Children.Add(line);
            }
            Share(first, numerator, firstColor);
            Share(second, denominator - numerator, secondColor);
            if (count < points.Count)
                chart.Children.Add(Label($"已知 {count}/{points.Count} 条记录", MonitorPalette.Muted, 11));
            return true;
        }
        Breakdown("总用量构成", "输入", "输出", MonitorPalette.Blue, MonitorPalette.Purple,
            p => p.HasInput && p.HasOutput && p.Count.Input + p.Count.Output == p.Count.Total,
            p => p.Count.Input, p => p.Count.Total);
        bool hasCacheRatio = Breakdown("输入构成", "缓存输入", "未缓存输入", MonitorPalette.Green, MonitorPalette.Blue,
            p => p.HasCache && p.HasInput, p => p.Count.Cached, p => p.Count.Input);
        Breakdown("输出构成", "推理输出", "其他输出", MonitorPalette.Amber, MonitorPalette.Purple,
            p => p.Reasoning.HasValue && p.HasOutput, p => p.Reasoning!.Value, p => p.Count.Output);
        if (!hasCacheRatio && ReportedSum(points, p => p.HasCache ? p.Count.Cached : null) is string cached)
            (section ?? Section("输入缓存")).Children.Add(Label($"缓存输入   {cached} token", MonitorPalette.Green));
    }

    private static Image Pie(long first, long total, Brush firstColor, Brush secondColor)
    {
        const double rx = 48, ry = 36, depth = 7;
        var center = new Point(58, 40);
        var radii = new Size(rx, ry);
        double angle = 2 * Math.PI * ((double)first / total);
        Point Edge(double radians, double offset = 0) =>
            new(center.X + rx * Math.Sin(radians), center.Y - ry * Math.Cos(radians) + offset);
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0,0,116,95));
            var shadow = new RadialGradientBrush(Color.FromArgb(155,0,0,0), Color.FromArgb(0,0,0,0));
            shadow.GradientStops.Add(new GradientStop(Color.FromArgb(95,0,0,0), 0.62));
            dc.DrawEllipse(shadow, null, new Point(center.X + 2, center.Y + depth + 6), rx + 9, ry + 4);

            // Only the front half of the rim is visible from above.
            const double right = Math.PI / 2, left = 3 * Math.PI / 2;
            double split = Math.Clamp(angle, right, left);
            var rimLight = new LinearGradientBrush(Color.FromArgb(58,0,0,0), Color.FromArgb(132,0,0,0), 15);
            void DrawRim(double start, double end, Brush color)
            {
                if (end <= start) return;
                var rim = new StreamGeometry();
                using (var path = rim.Open())
                {
                    path.BeginFigure(Edge(start), true, true);
                    path.ArcTo(Edge(end), radii, 0, false, SweepDirection.Clockwise, true, false);
                    path.LineTo(Edge(end, depth), true, false);
                    path.ArcTo(Edge(start, depth), radii, 0, false, SweepDirection.Counterclockwise, true, false);
                }
                dc.DrawGeometry(color, null, rim);
                dc.DrawGeometry(rimLight, null, rim);
            }
            DrawRim(right, split, firstColor);
            DrawRim(split, left, secondColor);
            dc.DrawEllipse(first == total ? firstColor : secondColor, null, center, rx, ry);
            if (first > 0 && first < total)
            {
                var slice = new StreamGeometry();
                using (var path = slice.Open())
                {
                    path.BeginFigure(center, true, true);
                    path.LineTo(Edge(0), true, false);
                    path.ArcTo(Edge(angle), radii, 0, angle > Math.PI, SweepDirection.Clockwise, true, false);
                }
                dc.DrawGeometry(firstColor, null, slice);
            }
            var light = new LinearGradientBrush { StartPoint = new Point(0.18,0), EndPoint = new Point(0.84,1) };
            light.GradientStops.Add(new GradientStop(Color.FromArgb(77,255,255,255), 0));
            light.GradientStops.Add(new GradientStop(Color.FromArgb(0,255,255,255), 0.52));
            light.GradientStops.Add(new GradientStop(Color.FromArgb(39,0,0,0), 1));
            dc.DrawEllipse(light, new Pen(new SolidColorBrush(Color.FromArgb(48,255,255,255)), 0.75), center, rx, ry);
        }
        var source = new DrawingImage(drawing);
        source.Freeze();
        return new Image { Source = source, Width = 116, Height = 95,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0,2,0,2) };
    }

    private static string? ReportedSum(IEnumerable<UsagePoint> points, Func<UsagePoint,long?> select)
    {
        long sum = 0;
        int present = 0, missing = 0;
        foreach (var point in points)
        {
            if (select(point) is long n) { sum += n; present++; } else missing++;
        }
        return present == 0 ? null : (missing == 0 ? "" : "≥") + sum.ToString("N0");
    }

    private static TextBlock Label(string text, Brush? color = null, double size = 13, bool bold = false) =>
        new() { Text = text, Foreground = color ?? MonitorPalette.Text, FontSize = size,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis };

    private StackPanel Section(string title, string? aside = null)
    {
        var panel = new StackPanel();
        AddSection(title, aside, panel);
        return panel;
    }

    private Border AddSection(string title, string? aside, Panel body)
    {
        var panel = new DockPanel { Margin = new Thickness(12,6,12,6) };
        var head = new DockPanel { Margin = new Thickness(0,0,0,4) };
        var name = Label(title, MonitorPalette.Text, 14, true);
        DockPanel.SetDock(name, Dock.Left);
        head.Children.Add(name);
        if (!string.IsNullOrWhiteSpace(aside))
        {
            var note = Label(aside, MonitorPalette.Muted, 11);
            DockPanel.SetDock(note, Dock.Right); head.Children.Add(note);
        }
        head.Children.Add(new Border { Height = 1, Margin = new Thickness(10,0,10,0),
            VerticalAlignment = VerticalAlignment.Center, Background = MonitorPalette.Rule });
        DockPanel.SetDock(head, Dock.Top);
        panel.Children.Add(head);
        panel.Children.Add(body);
        var card = new Border { Child = panel, Margin = new Thickness(0,0,0,5) };
        card.SetResourceReference(StyleProperty, "CardFrame");
        Sections.Children.Add(card);
        return card;
    }

    private static StackPanel Ring(string caption, double percentage, string detail, Brush color)
    {
        const int size = 124, radius = 55;
        var panel = new StackPanel { Margin = new Thickness(8,2,8,3), HorizontalAlignment = HorizontalAlignment.Center };
        var face = new Grid { Width = size, Height = size, ToolTip = $"{caption} {percentage:0.#}%  {detail}" };
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            var center = new Point(size / 2, size / 2);
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0,0,size,size));
            dc.DrawEllipse(null, new Pen(percentage >= 100 ? color : MonitorPalette.Track, 10), center, radius, radius);
            if (percentage > 0 && percentage < 100)
            {
                double angle = percentage * Math.PI / 50;
                var end = new Point(center.X + radius * Math.Sin(angle), center.Y - radius * Math.Cos(angle));
                var arc = new StreamGeometry();
                using (var path = arc.Open())
                {
                    path.BeginFigure(new Point(center.X, center.Y - radius), false, false);
                    path.ArcTo(end, new Size(radius,radius), 0, percentage > 50, SweepDirection.Clockwise, true, false);
                }
                dc.DrawGeometry(null, new Pen(color, 10), arc);
            }
        }
        drawing.Freeze();
        face.Children.Add(new Image { Source = new DrawingImage(drawing) });
        var centerText = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var value = Label($"{percentage:0.#}%", color, 22, true);
        value.TextAlignment = TextAlignment.Center;
        centerText.Children.Add(value);
        var name = Label(caption, MonitorPalette.Muted, 11);
        name.TextAlignment = TextAlignment.Center;
        centerText.Children.Add(name);
        face.Children.Add(centerText);
        panel.Children.Add(face);
        if (detail.Length > 0) panel.Children.Add(Label(detail, MonitorPalette.Muted, 12));
        return panel;
    }

    private void DrawActivity(IReadOnlyList<UsagePoint> points)
    {
        const int seconds = 30, count = 20;
        long firstSecond = points[^1].At.ToUnixTimeSeconds() - count * seconds + 1;
        var buckets = points.Where(p => p.At.ToUnixTimeSeconds() >= firstSecond)
            .GroupBy(p => (int)((p.At.ToUnixTimeSeconds() - firstSecond) / seconds)).ToDictionary(g => g.Key, g => g.ToList());
        bool showOutput = buckets.Values.SelectMany(b => b).All(p => p.HasOutput);
        long Sum(List<UsagePoint> entries) => entries.Sum(p => showOutput ? p.Count.Output : p.Count.Total);
        long peak = buckets.Values.Max(Sum);
        var panel = new DockPanel();
        Sections.ExpandingChild = AddSection(showOutput ? "输出活动" : "Token 活动",
            $"最后活跃的 10 分钟   ·   每格 30 秒   ·   峰值 {peak:N0}", panel);
        var plot = new UniformGrid { Rows = 1, Columns = count, MinHeight = 112 };
        var start = DateTimeOffset.FromUnixTimeSeconds(firstSecond).LocalDateTime;
        for (int i = 0; i < count; i++)
        {
            var column = new Grid { Background = Brushes.Transparent, Margin = new Thickness(0,0,2,0) };
            var time = start.AddSeconds(i * seconds);
            bool found = buckets.TryGetValue(i, out var entries);
            long n = found ? Sum(entries!) : 0;
            column.ToolTip = $"{time:HH:mm:ss} – {time.AddSeconds(seconds - 1):HH:mm:ss}   " +
                (found ? $"{n:N0} token · {entries!.Count} 条用量记录" : "无用量记录");
            column.Children.Add(new Border { Height=1, VerticalAlignment=VerticalAlignment.Bottom, Background=MonitorPalette.Rule });
            if (n > 0)
            {
                var bar = new Border { Background = MonitorPalette.Purple, MinHeight = 2 };
                column.RowDefinitions.Add(new RowDefinition { Height = new GridLength(peak - n, GridUnitType.Star) });
                column.RowDefinitions.Add(new RowDefinition { Height = new GridLength(n, GridUnitType.Star) });
                Grid.SetRowSpan(column.Children[0], 2);
                Grid.SetRow(bar, 1);
                column.Children.Add(bar);
            }
            plot.Children.Add(column);
        }
        var axis = new DockPanel { Margin=new Thickness(0,3,0,0) };
        var end = Label(start.AddSeconds(count * seconds - 1).ToString("HH:mm:ss"), MonitorPalette.Muted, 11);
        DockPanel.SetDock(end, Dock.Right); axis.Children.Add(end);
        axis.Children.Add(Label(start.ToString("HH:mm:ss"), MonitorPalette.Muted, 11));
        DockPanel.SetDock(axis, Dock.Bottom);
        panel.Children.Add(axis);
        panel.Children.Add(plot);
    }

    private StackPanel DrawGroups(string title, string groupName, IEnumerable<IGrouping<string, UsagePoint>> source,
        long sessionTotal, DateTimeOffset? asOf = null, long recentTotal = 0)
    {
        var groups = source.OrderByDescending(g => g.Sum(p => p.Count.Total)).ToList();
        var columns = new List<string> { groupName, "总 token / 占比" };
        bool input = groups.Any(g => g.Any(p => p.HasInput));
        bool cache = groups.Any(g => g.Any(p => p.HasCache));
        bool output = groups.Any(g => g.Any(p => p.HasOutput));
        if (input) columns.Add("输入");
        if (cache) columns.Add("缓存输入");
        if (output) columns.Add("输出");
        columns.Add(groups.All(g => g.All(p => p.Response != null)) ? "请求数" : "记录数");
        if (recentTotal > 0) columns.Add("近15分占比");
        var rows = new List<string[]>();
        foreach (var g in groups)
        {
            var values = new List<string> { g.Key, AmountAndShare(g.Sum(p=>p.Count.Total), sessionTotal) };
            if (input) values.Add(ReportedSum(g,p=>p.HasInput ? p.Count.Input : null) ?? "—");
            if (cache) values.Add(ReportedSum(g,p=>p.HasCache ? p.Count.Cached : null) ?? "—");
            if (output) values.Add(ReportedSum(g,p=>p.HasOutput ? p.Count.Output : null) ?? "—");
            values.Add(g.Count().ToString("N0"));
            if (recentTotal > 0 && asOf is {} end)
            {
                long recent = g.Where(p => p.At > end.AddMinutes(-15) && p.At <= end).Sum(p => p.Count.Total);
                values.Add($"{100d * recent / recentTotal:0.#}%");
            }
            rows.Add(values.ToArray());
        }
        var panel = Section(title);
        Table(panel, columns, rows);
        return panel;
    }

    private static long? TurnOutput(IEnumerable<UsagePoint> samples) =>
        samples.Any() &&
        samples.All(p => p.HasOutput && p.Count.Output >= 0) ? samples.Sum(p => p.Count.Output) : null;

    private static void DrawModelSpeeds(Panel panel, IReadOnlyList<UsagePoint> points, IReadOnlyList<TurnEvent> events)
    {
        var usage = points.Where(p => p.Turn != null).ToLookup(p => p.Turn!);
        var measured = new List<(string Model, long Output, long Duration, long? First)>();
        foreach (var turn in events.Where(e => e.Type == "task_complete"))
        {
            var samples = usage[turn.Id];
            if (turn.Error || turn.Duration is not > 0 || TurnOutput(samples) is not long output ||
                samples.First().Model is not string model ||
                samples.Any(p => p.Model != model)) continue;
            measured.Add((model, output, turn.Duration!.Value, turn.FirstToken));
        }
        if (measured.Count == 0) return;
        var rows = new List<string[]>();
        foreach (var group in measured.GroupBy(t => t.Model).OrderByDescending(g => g.Count()))
        {
            var first = group.Where(t => t.First >= 0).Select(t => t.First!.Value).Order().ToArray();
            var speeds = group.Select(t => t.Output * 1000d / t.Duration).Order().ToArray();
            string median = first.Length == 0 ? "—" :
                $"{(first[(first.Length - 1) / 2] / 2000d + first[first.Length / 2] / 2000d):0.##} 秒";
            rows.Add(new[]{group.Key, group.Count().ToString("N0"),
                (group.Sum(t => t.Output) * 1000d / group.Sum(t => t.Duration)).ToString("N1"),
                speeds[(int)Math.Ceiling(.95 * speeds.Length) - 1].ToString("N1"),
                speeds[^1].ToString("N1"), median});
        }
        Table(panel, new() { "模型性能", "有效轮次", "平均 TPS", "P95 TPS", "峰值 TPS", "首字中位数" }, rows);
    }

    private static string AmountAndShare(long amount, long total) =>
        $"{amount:N0}\n{100d * amount / total:0.##}%";

    private void DrawTurns(IReadOnlyList<TurnEvent> events, IReadOnlyList<UsagePoint> points, long sessionTotal)
    {
        var starts = events.Where(e => e.Type == "task_started").GroupBy(e => e.Id)
            .ToDictionary(g => g.Key, g => g.Min(e => e.At));
        var turns = events.GroupBy(e => e.Id).Select(g => g.OrderByDescending(e => e.Type != "task_started").ThenByDescending(e => e.At).First())
            .OrderByDescending(e => e.At).ToList();
        if (turns.Count == 0) return;
        const int pageSize = 5;
        int pages = (turns.Count + pageSize - 1) / pageSize;
        turnPage = Math.Min(turnPage, pages - 1);
        var usage = points.Where(p => p.Turn != null).ToLookup(p => p.Turn!);
        int aborted = turns.Count(t => t.Type == "turn_aborted");
        int failed = turns.Count(t => t.Type == "task_complete" && t.Error);
        var panel = Section("对话轮次", $"共 {turns.Count} 轮 · 中断 {aborted} · 出错 {failed}");
        bool longGpt55 = ApiPricing.IsLongSession(points);
        var body = new StackPanel();
        panel.Children.Add(body);
        void ShowPage()
        {
            body.Children.Clear();
            var rows = new List<string[]>();
            RunningTurn? live = null;
            foreach (var turn in turns.Skip(turnPage * pageSize).Take(pageSize))
            {
                var samples = usage[turn.Id];
                string amount = samples.Any() ? AmountAndShare(samples.Sum(p => p.Count.Total), sessionTotal) : "—";
                long? output = TurnOutput(samples);
                bool running = turn.Type == "task_started" && turn.Id == turns[0].Id;
                long? duration = turn.Duration;
                if (running) live = new RunningTurn(rows.Count + 1, turn.At, output);
                else if (turn.Type != "task_started" && duration is not >= 0 &&
                    starts.TryGetValue(turn.Id, out var start) && start <= turn.At)
                    duration = (long)(turn.At - start).TotalMilliseconds;
                string rate = turn.Type == "task_complete" && !turn.Error && output.HasValue && duration > 0
                    ? (output.Value * 1000d / duration.Value).ToString("N1") : "—";
                string state = turn.Type switch { "turn_aborted" => "已中断", "task_complete" when turn.Error => "出错",
                    "task_complete" => "已完成", _ => running ? "执行中" : "缺少结束记录" };
                var cost = new CostEstimate();
                foreach (var sample in samples) cost += ApiPricing.AnalyzeRequest(sample, longGpt55).Cost;
                rows.Add(new[] { $"{turn.At.LocalDateTime:MM-dd HH:mm:ss}\n{state}", rate, amount, cost.Display(),
                    Elapsed(duration), Elapsed(turn.FirstToken) });
            }
            Table(body, new() { "记录时间 / 状态", "TPS", "token / 占比", "预估 USD", "执行时长", "首 token" }, rows, live);
            if (pages == 1) return;
            var nav = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0,5,0,0) };
            Button PageButton(string caption, int offset)
            {
                var button = new Button { Content = caption, IsEnabled = turnPage + offset >= 0 && turnPage + offset < pages };
                button.Click += (_, _) => { turnPage += offset; ShowPage(); };
                return button;
            }
            nav.Children.Add(PageButton("上一页", -1));
            var counter = Label($"{turnPage + 1} / {pages}", MonitorPalette.Muted, 11);
            counter.Margin = new Thickness(9,0,9,0);
            nav.Children.Add(counter);
            nav.Children.Add(PageButton("下一页", 1));
            body.Children.Add(nav);
        }
        ShowPage();
    }

    private static string Elapsed(long? ms) => ms is >= 0 ? (ms.Value / 1000d).ToString("0.##", CultureInfo.CurrentCulture) + " 秒" : "—";

    private sealed record RunningTurn(int Row, DateTimeOffset Start, long? Output);

    private static void Table(Panel parent, List<string> columns, List<string[]> rows, RunningTurn? live = null)
    {
        var grid = new Grid();
        for (int i=0; i<columns.Count; i++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width=new GridLength(i == 0 ? 1.65 : columns[i] == "TPS" ? 0.7 : 1, GridUnitType.Star) });
        void AddRow(IReadOnlyList<string> values, bool header)
        {
            int index = grid.RowDefinitions.Count;
            TextBlock? rateCell = null;
            grid.RowDefinitions.Add(new RowDefinition { Height=GridLength.Auto });
            for (int i=0; i<values.Count; i++)
            {
                var color = header ? MonitorPalette.Muted : columns[i] == "TPS" ? MonitorPalette.Cyan : MonitorPalette.Text;
                var parts = values[i].Split('\n', 2);
                var cell = Label(parts[0], color, header ? 11 : 12, !header && columns[i] == "TPS");
                if (parts.Length == 2)
                {
                    cell.Inlines.Add(new System.Windows.Documents.LineBreak());
                    cell.Inlines.Add(new System.Windows.Documents.Run(parts[1]) { Foreground = MonitorPalette.Muted, FontSize = 11 });
                }
                if (!header) cell.ToolTip = values[i];
                if (columns[i] == "TPS") rateCell = cell;
                if (columns[i] == "执行时长" && live?.Row == index && rateCell != null)
                {
                    var clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                    void Update()
                    {
                        var seconds = Math.Max(0, (DateTimeOffset.UtcNow - live.Start).TotalSeconds);
                        cell.Text = $"{(long)seconds} 秒";
                        rateCell.Text = live.Output is long output && seconds > 0
                            ? $"≈{output / seconds:N1}" : "采样中";
                    }
                    clock.Tick += (_, _) => Update();
                    cell.IsVisibleChanged += (_, _) =>
                    {
                        if (cell.IsVisible) { Update(); clock.Start(); } else clock.Stop();
                    };
                    cell.ToolTip = null;
                    rateCell.ToolTip = "本轮已上报的输出 token / 已执行秒数";
                    Update();
                }
                cell.TextAlignment = i == 0 ? TextAlignment.Left : TextAlignment.Right;
                cell.Margin = new Thickness(0,2,4,2);
                Grid.SetColumn(cell,i); Grid.SetRow(cell,index); grid.Children.Add(cell);
            }
        }
        AddRow(columns,true);
        foreach (var row in rows) AddRow(row,false);
        parent.Children.Add(grid);
    }
}
