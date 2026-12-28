using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace CodexTray;

internal sealed record Tokens(long Input, long Cached, long Output, long Total)
{
    public static Tokens Read(JsonElement row) => new(row.Num("input_tokens") ?? 0,
        row.Num("cached_input_tokens") ?? 0, row.Num("output_tokens") ?? 0, row.Num("total_tokens") ?? 0);
    public static Tokens operator +(Tokens a, Tokens b) => new(a.Input+b.Input, a.Cached+b.Cached, a.Output+b.Output, a.Total+b.Total);
    public static Tokens operator -(Tokens a, Tokens b) => new(Math.Max(0,a.Input-b.Input), Math.Max(0,a.Cached-b.Cached),
        Math.Max(0,a.Output-b.Output), Math.Max(0,a.Total-b.Total));
}
internal sealed record UsagePoint(DateTimeOffset At, string? Model, Tokens Count, string? Turn, bool IsRecord,
    string? Response, bool HasInput, bool HasCache, bool HasOutput, long? Reasoning, long? CacheWrite = null,
    bool IsRequestUsage = true);
internal sealed record TurnEvent(DateTimeOffset At, string Id, string Type, long? Duration, long? FirstToken,
    string? Agent, bool Error);
internal sealed record SessionDetail(string? Title, string? Origin, string? Branch, DateTimeOffset? Created,
    IReadOnlyList<UsagePoint> Points, IReadOnlyList<TurnEvent> Turns, long? LatestWindow);
internal sealed record SessionRow(string Id, string Project, string Models, Tokens Tokens, DateTimeOffset Last)
{
    public SessionDetail? Detail { get; init; }
    public string? ProjectPath { get; init; }
    public CostEstimate SessionCost { get; init; }
    public CostEstimate ProjectCost { get; init; }
}
internal sealed record RecentSource(string Name, long Tokens);
internal sealed record UsageHour(DateTimeOffset Start, long Tokens, RecentSource MainSource);
internal sealed record LocalReport(List<SessionRow> Rows, int Unreadable, Dictionary<DateOnly, long> Days)
{
    public List<RecentSource> Recent { get; init; } = new();
    public IReadOnlyList<UsageHour> Hours { get; init; } = Array.Empty<UsageHour>();
    public DateTimeOffset AsOf { get; init; } = DateTimeOffset.Now;
    public IReadOnlyList<QuotaSample> Quotas { get; init; } = Array.Empty<QuotaSample>();
    public IReadOnlyList<UsageEntry> Ledger { get; init; } = Array.Empty<UsageEntry>();
    public string CacheStatus { get; init; } = "";
}

internal sealed partial class LocalUsage
{
    private sealed class Cursor
    {
        public long Offset;
        public DateTime Modified;
        public string? AccountId;
        public string Id = "", Project = "";
        public string? Model, Origin, Branch, ProjectPath;
        public DateTimeOffset? Created;
        public Dictionary<string, (DateTimeOffset At, long Size)> Windows = new();
        public Dictionary<(string, string), TurnEvent> Turns = new();
        public string? Turn;
        public DateTimeOffset? ForkStart;
        public Tokens? Previous;
        public HashSet<string> Responses = new(StringComparer.Ordinal);
        public HashSet<string> RecordedTurns = new(StringComparer.Ordinal);
        public Dictionary<(DateTimeOffset, long?, long, bool), UsagePoint> Samples = new();
        public List<QuotaSample> Quotas = new();
    }

    private readonly Dictionary<string, Cursor> files = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> titles = new();
    private (string Path, long Length, DateTime Modified) titleVersion;
    private const int MaxMetadataBytes = 8 * 1024 * 1024;

    private DateTime lastReportDate;

    public LocalReport? Read(string root, string? accountId, CancellationToken ct,
        IReadOnlySet<string>? openTabs = null, bool onlyChanges = false)
    {
        var now = DateTimeOffset.Now;
        DateTime today = now.LocalDateTime.Date;
        bool changed = today != lastReportDate;
        var since = now.AddMinutes(-15);
        var recent = new List<RecentSource>();
        var hours = new Dictionary<DateTimeOffset, UsageHour>();
        var hourlyStart = today.AddDays(-29);
        var firstDay = new DateTime(today.Year, 1, 1);
        if (today.AddDays(-29) < firstDay) firstDay = today.AddDays(-29);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cache = new ArchiveCache();
        int unreadable = 0;
        foreach (var directory in new[] { "sessions", "archived_sessions" })
        {
            string dir = Path.Combine(root, directory);
            if (!Directory.Exists(dir)) continue;
            try
            {
                foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*.jsonl*", SearchOption.AllDirectories))
                {
                    ct.ThrowIfCancellationRequested();
                    bool compressed = f.Name.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase);
                    if (!compressed && !f.Extension.Equals(".jsonl", StringComparison.OrdinalIgnoreCase)) continue;
                    paths.Add(f.FullName);
                    files.TryGetValue(f.FullName, out var cursor);
                    if (compressed)
                    {
                        if (cursor?.Offset == f.Length && cursor.Modified == f.LastWriteTimeUtc) continue;
                        try
                        {
                            var snapshot = cache.Load(f);
                            if (snapshot == null)
                            {
                                snapshot = new Cursor { Id = f.Name[..^10] };
                                using var file = f.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                                using var decoded = new ZstdSharp.DecompressionStream(file);
                                ReadRecords(decoded, snapshot, ct);
                                cache.Save(f, snapshot);
                            }
                            snapshot.Offset = f.Length;
                            snapshot.Modified = f.LastWriteTimeUtc;
                            files[f.FullName] = snapshot;
                            changed = true;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ZstdSharp.ZstdException or InvalidDataException)
                        { unreadable++; }
                        continue;
                    }
                    if (cursor == null || f.Length < cursor.Offset ||
                        (cursor.Offset == f.Length && cursor.Modified != f.LastWriteTimeUtc))
                    {
                        files[f.FullName] = cursor = new Cursor { Id = Path.GetFileNameWithoutExtension(f.Name) };
                        changed = true;
                    }
                    if (cursor.Offset == f.Length) continue;
                    long offset = cursor.Offset;
                    try { ReadTail(f, cursor, ct); cursor.Modified = f.LastWriteTimeUtc; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { unreadable++; }
                    changed |= cursor.Offset != offset;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { unreadable++; }
        }
        foreach (string old in files.Keys.Except(paths, StringComparer.OrdinalIgnoreCase).ToList())
            changed |= files.Remove(old);
        if (cache.Unavailable) cacheStatus = "SQLite 不可用 · 直接读取日志";
        else if (cache.Hits + cache.Written > 0)
            cacheStatus = $"SQLite · 复用 {cache.Hits} 份归档 · 新建 {cache.Written} 份索引";

        var priorTitles = titleVersion;
        ReadTitles(root);
        if (onlyChanges && !changed && priorTitles == titleVersion) return null;
        lastReportDate = today;

        var rows = new List<SessionRow>();
        var ledger = new List<UsageEntry>();
        var projectCosts = new Dictionary<string, CostEstimate>(StringComparer.Ordinal);
        var days = new Dictionary<DateOnly, long>();
        foreach (var group in files.Values.GroupBy(c => c.Id))
        {
            var samples = SessionSamples(group);
            var projectPath = group.Select(c => c.ProjectPath).FirstOrDefault(path => path != null);
            var sessionCost = UsageEntry.AddCodex(ledger, samples, projectPath ?? group.First().Project, group.Key);
            if (projectPath != null)
                projectCosts[projectPath] = projectCosts.GetValueOrDefault(projectPath) + sessionCost;
            string name = titles.GetValueOrDefault(group.Key) ?? $"{group.First().Project} · {group.Key[^Math.Min(6, group.Key.Length)..]}";
            long recentTokens = samples.Where(s => s.At > since && s.At <= now).Sum(s => s.Count.Total);
            if (recentTokens > 0)
                recent.Add(new(name, recentTokens));
            foreach (var bucket in samples.Where(s => s.At.LocalDateTime >= hourlyStart && s.At <= now)
                .GroupBy(s => StartOfHour(s.At)))
            {
                long usage = bucket.Sum(s => s.Count.Total);
                var source = new RecentSource(name, usage);
                if (hours.TryGetValue(bucket.Key, out var prior))
                {
                    if (prior.MainSource.Tokens > usage || (prior.MainSource.Tokens == usage &&
                        string.CompareOrdinal(prior.MainSource.Name, name) <= 0)) source = prior.MainSource;
                    usage += prior.Tokens;
                }
                hours[bucket.Key] = new(bucket.Key, usage, source);
            }
            var accountFiles = group.Where(c => accountId == null || c.AccountId == null || c.AccountId == accountId).ToList();
            var accountSamples = accountFiles.Count == group.Count() ? samples : SessionSamples(accountFiles);
            foreach (var sample in accountSamples)
            {
                var date = sample.At.LocalDateTime.Date;
                if (date < firstDay || date > today) continue;
                var key = DateOnly.FromDateTime(date);
                days[key] = days.GetValueOrDefault(key) + sample.Count.Total;
            }
            var daily = samples.Where(s => s.At.LocalDateTime.Date == today).ToList();
            var turns = group.SelectMany(c => c.Turns.Values).OrderByDescending(t => t.At)
                .DistinctBy(t => (t.Id, t.Type)).ToList();
            if (daily.Count == 0 && (turns.Count == 0 || turns[0].At.LocalDateTime.Date != today) &&
                (openTabs?.Contains(group.Key) != true || (turns.Count == 0 && samples.Count == 0))) continue;
            var meta = group.First();
            var window = group.Select(c => c.Windows.GetValueOrDefault(samples.LastOrDefault()?.Turn ?? ""))
                .Where(w => w.Size > 0).OrderByDescending(w => w.At).Select(w => (long?)w.Size).FirstOrDefault();
            var models = daily.Select(s => s.Model).OfType<string>().Distinct();
            rows.Add(new SessionRow(group.Key, meta.Project, string.Join(" / ", models),
                daily.Select(s => s.Count).Aggregate(new Tokens(0,0,0,0), (a,b) => a + b),
                daily.Count > 0 ? daily[^1].At : turns.Count > 0 ? turns[0].At : samples[^1].At)
            {
                Detail = new(titles.GetValueOrDefault(group.Key), meta.Origin, meta.Branch, meta.Created, samples, turns, window),
                ProjectPath = projectPath,
                SessionCost = sessionCost
            });
        }
        var displayRows = rows.OrderByDescending(r => r.Tokens.Total).Select(r => r.ProjectPath == null
            ? r : r with { ProjectCost = projectCosts[r.ProjectPath] }).ToList();
        var quotas = files.Values.Where(c => accountId != null && c.AccountId == accountId)
            .SelectMany(c => c.Quotas).Where(q => q.At <= now).ToList();
        return new LocalReport(displayRows, unreadable, days)
            { Recent = recent.OrderByDescending(s => s.Tokens).ToList(), Hours = hours.Values.ToList(), AsOf = now,
              Quotas = quotas, Ledger = ledger, CacheStatus = cacheStatus };
    }

    private static string? ProjectDirectory(string? cwd)
    {
        if (string.IsNullOrWhiteSpace(cwd)) return null;
        if (cwd.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) cwd = @"\\" + cwd[8..];
        else if (cwd.StartsWith(@"\\?\", StringComparison.Ordinal)) cwd = cwd[4..];
        if (cwd.StartsWith('/') && !cwd.StartsWith("//")) return cwd.TrimEnd('/') is { Length: > 0 } path ? path : "/";
        if (!Path.IsPathFullyQualified(cwd)) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd)).ToUpperInvariant(); }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    internal static DateTimeOffset StartOfHour(DateTimeOffset at)
    {
        var local = at.ToLocalTime();
        return new DateTimeOffset(local.Year, local.Month, local.Day, local.Hour, 0, 0, local.Offset);
    }

    private static List<UsagePoint> SessionSamples(IEnumerable<Cursor> cursors)
    {
        var recorded = cursors.SelectMany(c => c.RecordedTurns).ToHashSet(StringComparer.Ordinal);
        var responses = new HashSet<string>(StringComparer.Ordinal);
        return cursors.SelectMany(c => c.Samples).DistinctBy(pair => pair.Key).Select(pair => pair.Value)
            .Where(s => s.IsRecord || s.Turn == null || !recorded.Contains(s.Turn))
            .Where(s => s.Response == null || responses.Add(s.Response)).OrderBy(s => s.At).ToList();
    }

    private void ReadTitles(string root)
    {
        var index = new FileInfo(Path.Combine(root, "session_index.jsonl"));
        try
        {
            if (!index.Exists) { titles.Clear(); titleVersion = default; return; }
            var version = (index.FullName, index.Length, index.LastWriteTimeUtc);
            if (version == titleVersion) return;
            var next = new Dictionary<string, string>();
            using var file = new FileStream(index.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(file);
            while (reader.ReadLine() is string line)
            {
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    if (doc.RootElement.Str("id") is string id && doc.RootElement.Str("thread_name") is string name &&
                        !string.IsNullOrWhiteSpace(name)) next[id] = name;
                }
                catch (JsonException) { }
            }
            titles = next; titleVersion = version;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // Commit only newline-terminated records. A concurrent append finishes on the next refresh.
    private static void ReadTail(FileInfo file, Cursor c, CancellationToken ct)
    {
        using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        stream.Position = c.Offset;
        ReadRecords(stream, c, ct, stream.Length - stream.Position);
    }

    private static void ReadRecords(Stream stream, Cursor c, CancellationToken ct, long remaining = long.MaxValue)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64*1024);
        var row = new ArrayBufferWriter<byte>();
        bool skip = false;
        long position = c.Offset;
        try
        {
            while (remaining > 0)
            {
                ct.ThrowIfCancellationRequested();
                long start = position;
                int size = stream.Read(buffer, 0, (int)Math.Min(remaining, buffer.Length));
                if (size == 0) break;
                position += size;
                remaining -= size;
                for (int i = 0; i < size;)
                {
                    int nl = Array.IndexOf(buffer, (byte)'\n', i, size-i);
                    int next = nl < 0 ? size : nl;
                    var chunk = buffer.AsSpan(i, next-i);
                    if (!skip && row.WrittenCount == 0 && chunk.Length >= 512 && !Relevant(chunk[..512])) skip = true;
                    if (!skip && row.WrittenCount + chunk.Length <= MaxMetadataBytes) row.Write(chunk);
                    else skip = true;
                    if (nl >= 0)
                    {
                        if (!skip && Relevant(row.WrittenSpan[..Math.Min(row.WrittenCount,512)]))
                            Parse(row.WrittenMemory, c);
                        c.Offset = start + nl + 1;
                        row.Clear();
                        skip = false;
                    }
                    i = next+1;
                }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static bool Relevant(ReadOnlySpan<byte> start) =>
        start.IndexOf("\"token_count\""u8) >= 0 || start.IndexOf("\"turn_context\""u8) >= 0 ||
        start.IndexOf("\"session_meta\""u8) >= 0 || start.IndexOf("\"token_usage_record\""u8) >= 0 ||
        start.IndexOf("\"task_started\""u8) >= 0 || start.IndexOf("\"task_complete\""u8) >= 0 ||
        start.IndexOf("\"turn_aborted\""u8) >= 0;

    private static void Parse(ReadOnlyMemory<byte> line, Cursor c)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            var p = root.Field("payload");
            if (!DateTimeOffset.TryParse(root.Str("timestamp"), out var at)) return;
            JsonElement cum, last;
            bool isRecord = false;
            string? response = null;
            switch (root.Str("type"))
            {
                case "session_meta":
                    c.Id = p.Str("id") ?? p.Str("session_id") ?? c.Id;
                    c.AccountId = p.Str("creator_account_id");
                    c.Project = Path.GetFileName((p.Str("cwd") ?? "").TrimEnd('\\','/'));
                    c.ProjectPath = ProjectDirectory(p.Str("cwd"));
                    c.Origin = p.Str("originator") ?? p.Str("source");
                    c.Branch = p.Field("git").Str("branch");
                    if (DateTimeOffset.TryParse(p.Str("timestamp"), out var created)) c.Created = created;
                    if ((p.Field("history_base").ValueKind == JsonValueKind.Object || p.Str("forked_from_id") != null)
                        && DateTimeOffset.TryParse(p.Str("timestamp"), out var forkStart)) c.ForkStart = forkStart;
                    return;
                case "turn_context":
                    c.Model = p.Str("model") ?? c.Model;
                    c.Turn = p.Str("turn_id") ?? c.Turn;
                    return;
                case "event_msg" when p.Str("type") is "task_started" or "task_complete" or "turn_aborted":
                    string eventType = p.Str("type")!;
                    if (eventType == "task_started") c.Turn = p.Str("turn_id");
                    if (at < c.ForkStart || (p.Str("turn_id") ?? c.Turn) is not string turnId) return;
                    if (eventType == "task_started" && p.Num("model_context_window") is > 0 and long startWindow)
                        c.Windows[turnId] = (at, startWindow);
                    c.Turns[(turnId,eventType)] = new(at, turnId, eventType, p.Num("duration_ms"),
                        p.Num("time_to_first_token_ms"), p.Field("turn_attribution").Str("initiating_agent_path"),
                        p.Field("error").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined));
                    return;
                case "event_msg" when p.Str("type") == "token_count":
                    if (c.AccountId != null && !(at < c.ForkStart))
                        QuotaSample.Read(p.Field("rate_limits"), at, c.Quotas);
                    var info = p.Field("info");
                    if (info.Num("model_context_window") is > 0 and long size && at >= (c.ForkStart ?? DateTimeOffset.MinValue))
                    {
                        c.Windows[c.Turn ?? ""] = (at, size);
                    }
                    cum = info.Field("total_token_usage");
                    last = info.Field("last_token_usage");
                    break;
                case "token_usage_record":
                    if (p.Str("thread_id") is string thread && Guid.TryParse(c.Id, out _) && thread != c.Id) return;
                    response = p.Str("response_id");
                    if (string.IsNullOrWhiteSpace(response)) response = null;
                    if (response != null && !c.Responses.Add(response)) return;
                    cum = p.Field("thread_token_usage");
                    last = p.Field("usage");
                    isRecord = true;
                    c.Turn = p.Str("turn_id") ?? c.Turn;
                    break;
                default: return;
            }
            var total = cum.Num("total_tokens") != null ? Tokens.Read(cum) : null;
            var previous = c.Previous;
            if (total != null) c.Previous = total;
            if (isRecord && c.Turn != null && last.Num("total_tokens") != null) c.RecordedTurns.Add(c.Turn);
            if (!isRecord && total != null && previous == total) return;
            if (at < c.ForkStart) return;
            var count = last.Num("total_tokens") != null ? Tokens.Read(last) :
                total != null && previous != null && total.Total >= previous.Total ? total - previous :
                c.ForkStart == null ? total : null;
            if (count == null || count.Total <= 0) return;
            var fields = last.Num("total_tokens") != null ? last : cum;
            c.Samples[(at,total?.Total,count.Total,isRecord)] = new(at, p.Str("model") ?? c.Model, count, c.Turn, isRecord, response,
                fields.Num("input_tokens") != null, fields.Num("cached_input_tokens") != null, fields.Num("output_tokens") != null,
                last.Num("reasoning_output_tokens"), last.Num("cache_write_input_tokens"), last.Num("total_tokens") != null);
        }
        catch (JsonException) { /* Some older logs contain malformed or interrupted records. */ }
    }
}
