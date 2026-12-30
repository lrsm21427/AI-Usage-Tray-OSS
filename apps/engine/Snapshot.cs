using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace CodexTray;

// Only presentation data crosses the child-process pipe. Never serialize the account,
// raw log entries, client configuration, absolute project paths or individual prompts.
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    GenerationMode = JsonSourceGenerationMode.Serialization)]
[JsonSerializable(typeof(Snapshot))]
[JsonSerializable(typeof(Notice))]
[JsonSerializable(typeof(TickEvent))]
internal sealed partial class WireJson : JsonSerializerContext { }

internal sealed record LiveRow(string Id, double? Seconds, double? Tps);
internal sealed record TickEvent(LiveRow[] Rows)
{
    public string Event => "tick";
}

internal sealed record Notice(string Op, bool Ok, string Message)
{
    public string Event => "notice";
}

internal readonly record struct Stats(long Total, long Input, long Cached, long Output, string Cost,
    decimal? Usd, bool Partial, decimal Savings)
{
    public static Stats From(Tokens t, CostEstimate c, decimal savings = 0) =>
        new(t.Total, t.Input, t.Cached, t.Output, c.Display(), c.Priced > 0 ? c.Amount : null, c.Missing > 0, savings);
}

internal sealed record TrendPoint(string Label, long Total, decimal? Usd, bool Partial);
internal sealed record Ranking(Model[] Projects, Model[] Models, TrendPoint[] Trend, long[] Heat);
internal sealed record Rankings(Ranking Today, Ranking Week, Ranking Month, Ranking All);
internal sealed record Periods(Stats Today, Stats Week, Stats Month, Stats All);
internal sealed record Platform(string Name, string Status, Stats Today, Stats Week, Stats Month, Stats All);
internal sealed record Day(string Date, long Tokens, string Source);
internal sealed record Hour(string Time, long Tokens, string Source);
internal sealed record DailyUse(string Date, double Points, bool Partial);
internal sealed record Quota(string Id, string Name, double Remaining, string Reset, double? Pace,
    double? Budget, string Forecast, DailyUse[] Days);

internal sealed class Activity(DateOnly today)
{
    private readonly long[][] heat = [new long[168], new long[168], new long[168], new long[168]];
    private readonly Dictionary<DateOnly, (long Tokens, CostEstimate Cost)> months = new();
    private readonly Dictionary<int, (long Tokens, CostEstimate Cost)> days = new(), hours = new();

    private static void Add<TKey>(Dictionary<TKey, (long Tokens, CostEstimate Cost)> rows, TKey key, UsageEntry row) where TKey : notnull
    {
        var prev = rows.GetValueOrDefault(key);
        rows[key] = (prev.Tokens + row.Tokens.Total, prev.Cost + row.Cost);
    }

    public void Include(UsageEntry entry)
    {
        var date = entry.Date;
        int age = today.DayNumber - date.DayNumber;
        if (age < 0) return;
        int hour = entry.At.LocalDateTime.Hour;
        int slot = ((int)date.DayOfWeek + 6) % 7 * 24 + hour;
        for (int i = Totals.FirstPeriod(age); i < heat.Length; i++) heat[i][slot] += entry.Tokens.Total;
        if (age == 0) Add(hours, hour, entry);
        if (age < 30) Add(days, age, entry);
        Add(months, new DateOnly(date.Year, date.Month, 1), entry);
    }

    public long[] Heat(int period) => heat[period];
    public TrendPoint[] Trend(int period)
    {
        static TrendPoint Point(string label, (long Tokens, CostEstimate Cost) row) =>
            new(label, row.Tokens, row.Cost.Priced > 0 ? row.Cost.Amount : null, row.Cost.Missing > 0);
        if (period == 0) return Enumerable.Range(0, 24).Select(h => Point($"{h:00}:00", hours.GetValueOrDefault(h))).ToArray();
        if (period == 3) return months.OrderBy(m => m.Key)
            .Select(m => Point(m.Key.ToString("yyyy-MM", CultureInfo.InvariantCulture), m.Value)).ToArray();
        return Enumerable.Range(0, period == 1 ? 7 : 30).Reverse()
            .Select(age => Point(today.AddDays(-age).ToString("MM/dd", CultureInfo.InvariantCulture), days.GetValueOrDefault(age))).ToArray();
    }
}
internal sealed record Model(string Name, Stats Usage);
internal sealed record Turn(string Time, string State, long Total, long? Output, double? Seconds,
    double? First, double? Tps, string Cost)
{
    [JsonIgnore] public DateTimeOffset? Started { get; init; }
    public Turn Tick(DateTimeOffset now)
    {
        if (Started is not { } start) return this;
        double elapsed = Math.Max(0, (now - start).TotalSeconds);
        return this with { Seconds = Math.Round(elapsed, 2),
            Tps = elapsed > 0 && Output > 0 ? Math.Round(Output.Value / elapsed, 1) : null };
    }
}

internal sealed record Session(string Id, string Title, string Project, string ProjectKey, string Model,
    string Last, Stats Today, Stats All, string ProjectCost, Turn[] Turns, Model[] Models,
    long? Context, long? Window, long? Reasoning)
{
    private static string Clock(DateTimeOffset at) => at.LocalDateTime.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public static Session From(SessionRow row, DateOnly today)
    {
        var detail = row.Detail!;
        var points = detail.Points;
        bool longSession = ApiPricing.IsLongSession(points);
        var daily = new CostEstimate();
        decimal savings = 0, todaySavings = 0;
        var total = new Tokens(0, 0, 0, 0);
        var models = new Dictionary<string, (Tokens Tokens, CostEstimate Cost, decimal Savings)>();
        var turnCosts = new Dictionary<string, CostEstimate>();
        foreach (var p in points)
        {
            var (cost, saved) = ApiPricing.AnalyzeRequest(p, longSession);
            savings += saved;
            if (DateOnly.FromDateTime(p.At.LocalDateTime) == today) { daily += cost; todaySavings += saved; }
            total += p.Count;
            string name = p.Model ?? "未知模型";
            models[name] = models.TryGetValue(name, out var v) ? (v.Tokens + p.Count, v.Cost + cost, v.Savings + saved) : (p.Count, cost, saved);
            if (p.Turn != null) turnCosts[p.Turn] = turnCosts.GetValueOrDefault(p.Turn) + cost;
        }
        var groups = models.Select(p => new Model(p.Key, Stats.From(p.Value.Tokens, p.Value.Cost, p.Value.Savings)))
            .OrderByDescending(m => m.Usage.Total).ToArray();
        var byTurn = points.Where(p => p.Turn != null).ToLookup(p => p.Turn!);
        var turns = detail.Turns.GroupBy(t => t.Id)
            .Select(g => (Last: g.OrderByDescending(t => t.Type != "task_started").ThenByDescending(t => t.At).First(),
                          Start: g.FirstOrDefault(t => t.Type == "task_started")))
            .OrderByDescending(t => t.Last.At).Select((pair, index) =>
            {
                var t = pair.Last;
                bool active = index == 0 && t.Type == "task_started";
                string state = t.Type switch {
                    "turn_aborted" => "已中断", "task_complete" when t.Error => "出错",
                    "task_complete" => "已完成", _ => active ? "执行中" : "缺少结束记录"
                };
                var samples = byTurn[t.Id];
                long? output = samples.Any() && samples.All(s => s.HasOutput && s.Count.Output >= 0)
                    ? samples.Sum(s => s.Count.Output) : null;
                double? seconds = t.Duration >= 0 ? t.Duration / 1000d : null;
                if (seconds == null && t.Type != "task_started" && pair.Start is { } start && start.At <= t.At)
                    seconds = (t.At - start.At).TotalSeconds;
                double? tps = t.Type == "task_complete" && !t.Error && output.HasValue && seconds > 0
                    ? Math.Round(output.Value / seconds.Value, 1) : null;
                return new Turn(Clock(t.At), state, samples.Sum(p => p.Count.Total), output,
                    seconds.HasValue ? Math.Round(seconds.Value, 2) : null,
                    t.FirstToken >= 0 ? t.FirstToken / 1000d : null, tps, turnCosts.GetValueOrDefault(t.Id).Display())
                    { Started = active ? t.At : null };
            }).ToArray();
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(row.ProjectPath ?? row.Id)))[..16];
        var last = points.LastOrDefault();
        return new(row.Id, detail.Title ?? $"{row.Project} · {row.Id[^Math.Min(6, row.Id.Length)..]}",
            string.IsNullOrWhiteSpace(row.Project) ? "未分类" : row.Project, key,
            row.Models.Length > 0 ? row.Models : last?.Model ?? "—", Clock(row.Last), Stats.From(row.Tokens, daily, todaySavings),
            Stats.From(total, row.SessionCost, savings), row.ProjectCost.Display(), turns, groups,
            last?.HasInput == true ? last.Count.Input : null, detail.LatestWindow,
            points.Any(p => p.Reasoning.HasValue) ? points.Sum(p => p.Reasoning) : null);
    }
}

// Sum raw costs before formatting. A partially priced group retains its lower-bound marker.
internal sealed class Totals(DateOnly today)
{
    private readonly (long Total, long Input, long Cached, long Output, CostEstimate Cost, decimal Savings)[] sums =
        new (long,long,long,long,CostEstimate,decimal)[4];

    public static int FirstPeriod(int age) => age switch { 0 => 0, < 7 => 1, < 30 => 2, _ => 3 };

    public void Add(UsageEntry e)
    {
        int age = today.DayNumber - e.Date.DayNumber;
        if (age < 0) return;
        for (int i = FirstPeriod(age); i < 4; i++)
        {
            ref var sum = ref sums[i];
            sum.Total += e.Tokens.Total;
            sum.Input += e.Tokens.Input;
            sum.Cached += e.Tokens.Cached;
            sum.Output += e.Tokens.Output;
            sum.Cost += e.Cost;
            sum.Savings += e.Savings;
        }
    }
    public Stats Get(int i) => Stats.From(new(sums[i].Input, sums[i].Cached, sums[i].Output, sums[i].Total),
        sums[i].Cost, sums[i].Savings);
    public Periods Periods() => new(Get(0), Get(1), Get(2), Get(3));
    public Platform Platform(string name, string status) => new(name, status, Get(0), Get(1), Get(2), Get(3));
}

internal sealed record Snapshot(int Schema, string Updated, string Status, string Plan, Quota[] Limits,
    long? Lifetime, long? Peak, Stats Today, Day[] Days, Hour[] Hours, Session[] Sessions,
    Platform[] Providers, Periods Overall, Platform[] Reports, SettingsView Settings, BalanceView[] Balances,
    string BalanceError, Rankings Rankings, Stats Subscription)
{
    public bool Tick(DateTimeOffset now)
    {
        bool live = false;
        foreach (var session in Sessions)
        {
            if (session.Turns.Length == 0 || session.Turns[0].Started == null) continue;
            session.Turns[0] = session.Turns[0].Tick(now);
            live = true;
        }
        return live;
    }

    public static Snapshot Create(LocalReport local, Account? account, string status, Quota[] limits,
        Sources sources, BalanceService? balances)
    {
        var today = DateOnly.FromDateTime(local.AsOf.LocalDateTime);
        var overall = new Totals(today);
        var activity = new Activity(today);
        var subscription = new Totals(today);
        var projects = new Dictionary<string, Totals>(StringComparer.OrdinalIgnoreCase);
        var models = new Dictionary<string, Totals>();
        void Include(Dictionary<string, Totals> groups, string key, UsageEntry entry)
        {
            if (!groups.TryGetValue(key, out var totals)) groups[key] = totals = new(today);
            totals.Add(entry);
        }
        Platform Aggregate(string name, string label, IEnumerable<UsageEntry> rows)
        {
            var totals = new Totals(today);
            foreach (var row in rows)
            {
                totals.Add(row);
                if (Sources.IsReference(name)) continue;
                overall.Add(row);
                activity.Include(row);
                if (row.Date.Year == today.Year && row.Date.Month == today.Month) subscription.Add(row);
                Include(projects, row.Project, row);
                Include(models, row.Model, row);
            }
            return totals.Platform(name, label);
        }
        static Model[] Top(Dictionary<string, Totals> totals, int period, bool byProject) =>
            totals.Select(p => new Model(byProject ? Sources.ProjectName(p.Key) : p.Key, p.Value.Get(period)))
                .Where(m => m.Usage.Total > 0).OrderByDescending(m => m.Usage.Total).Take(8).ToArray();
        Ranking Rank(int period) => new(Top(projects, period, true), Top(models, period, false), activity.Trend(period), activity.Heat(period));
        string label = local.Unreadable > 0 ? $"有 {local.Unreadable} 个日志无法读取" : $"本机 · {local.Rows.Count} 个今日会话";
        var codex = Aggregate("Codex", label, local.Ledger);
        var providers = new List<Platform> { codex };
        var reports = new List<Platform>();
        foreach (var source in sources.All)
        {
            var platform = Aggregate(source.Name, source.Status, source.Usage.Select(u => UsageEntry.FromProvider(source.Name, u)));
            if (!Sources.IsReference(source.Name)) providers.Add(platform);
            if (Sources.IsReference(source.Name) || source.Name == "Cursor") reports.Add(platform);
        }
        var days = Enumerable.Range(-364, 365).Select(i =>
        {
            var date = today.AddDays(i);
            string stamp = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (account != null && account.Days.TryGetValue(date, out var n)) return new Day(stamp, n, "账号");
            return local.Days.TryGetValue(date, out var tokens) ? new Day(stamp, tokens, "本机") : new Day(stamp, 0, "");
        }).ToArray();
        var hours = local.Hours.Where(h => h.Start.LocalDateTime.Date >= local.AsOf.LocalDateTime.Date.AddDays(-6))
            .OrderByDescending(h => h.Tokens).Take(5)
            .Select(h => new Hour(h.Start.LocalDateTime.ToString("MM-dd HH:00", CultureInfo.InvariantCulture), h.Tokens, h.MainSource.Name)).ToArray();
        return new(1, local.AsOf.LocalDateTime.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            status, account == null ? "本机用量" : $"ChatGPT · {account.Plan}", limits, account?.Lifetime,
            account?.Peak, codex.Today, days, hours, local.Rows.Select(r => Session.From(r, today)).ToArray(),
            providers.ToArray(), overall.Periods(), reports.ToArray(), sources.View, balances?.Views ?? [],
            balances?.Error ?? "", new(Rank(0), Rank(1), Rank(2), Rank(3)), subscription.Get(3));
    }
}
