using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodexTray;

internal sealed record QuotaSample(string Id, long Minutes, DateTimeOffset At, DateTimeOffset Reset, double Used)
{
    internal DateOnly Day => DateOnly.FromDateTime(At.LocalDateTime);

    public static void Read(JsonElement limits, DateTimeOffset at, List<QuotaSample> target)
    {
        if (limits.ValueKind != JsonValueKind.Object) return;
        string id = limits.Str("limit_id") ?? "codex";
        Add("primary");
        Add("secondary");

        void Add(string slot)
        {
            var window = limits.Field(slot);
            if (window.Num("window_minutes") is not (> 0 and long minutes) ||
                window.Num("resets_at") is not (>= 0 and <= 253402300799 and long seconds) ||
                window.Field("used_percent") is not { ValueKind: JsonValueKind.Number } value ||
                !value.TryGetDouble(out var used) || used is < 0 or > 100) return;
            var reset = DateTimeOffset.FromUnixTimeSeconds(seconds);
            if (reset <= at) return;
            var sample = new QuotaSample(id + "/" + slot, minutes, at, reset, used);
            if (target.Count > 0 && target[^1].Used == used && target[^1].Day == sample.Day &&
                target[^1].SameWindow(sample)) return;
            target.Add(sample);
        }
    }

    // Reported weekly reset times can drift by minutes between concurrent sessions.
    internal static bool SameReset(DateTimeOffset a, DateTimeOffset b, long minutes)
    {
        double toleranceSeconds = Math.Clamp(minutes * 60d * 0.01, 30, 300);
        return Math.Abs((a - b).TotalSeconds) <= toleranceSeconds;
    }

    public bool SameWindow(QuotaSample other) => Id == other.Id && Minutes == other.Minutes &&
        SameReset(Reset, other.Reset, Minutes);
}

internal sealed record QuotaDay(double Points, bool Partial);
internal sealed record QuotaForecast(string Label, bool Risk, int Count);

internal sealed class QuotaHistory
{
    private readonly string directory;
    private string? file;
    private List<QuotaSample> samples = new();
    public string? Error { get; private set; }

    public QuotaHistory(string? directory = null)
    {
        this.directory = directory ?? Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData), "CodexUsageTray");
    }

    public void Update(Account account, DateTimeOffset now, IReadOnlyList<QuotaSample>? logs = null)
    {
        var identity = account.AccountId ?? account.Identity;
        if (string.IsNullOrWhiteSpace(identity))
        {
            samples.Clear();
            file = null;
            return;
        }
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        var path = Path.Combine(directory, "quota-" + hash + ".json");
        try
        {
            if (path != file)
            {
                samples.Clear();
                file = null;
                if (File.Exists(path))
                    samples = JsonSerializer.Deserialize<List<QuotaSample>>(File.ReadAllBytes(path)) ?? new();
                file = path;
            }
            var incoming = logs ?? account.Limits
                .Where(l => l.Reset > now && l.Minutes > 0)
                .Select(l => new QuotaSample(l.Id, l.Minutes!.Value, now, l.Reset!.Value, 100 - l.Remaining)).ToList();
            var merged = new List<QuotaSample>();
            foreach (var series in samples.Concat(incoming).GroupBy(s => (s.Id, s.Minutes)))
            {
                // One opening sample and one high-water mark per day and reset period.
                QuotaSample? first = null;
                foreach (var sample in series.OrderBy(s => s.At))
                {
                    // A lagging session can still report the old window after a reset.
                    if (first != null && sample.Reset < first.Reset && !first.SameWindow(sample)) continue;
                    if (first == null || first.Day != sample.Day || !first.SameWindow(sample))
                    {
                        first = sample;
                        merged.Add(first);
                    }
                    else if (sample.Used > merged[^1].Used)
                    {
                        if (merged[^1] == first) merged.Add(sample);
                        else merged[^1] = sample;
                    }
                }
            }
            if (!samples.SequenceEqual(merged) || Error != null)
            {
                samples = merged;
                Directory.CreateDirectory(directory);
                File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(samples));
                File.Move(path + ".tmp", path, true);
            }
            Error = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Error = "额度历史读写失败";
        }
    }

    public static QuotaForecast? Forecast(Limit limit, Dictionary<DateOnly,QuotaDay> days, DateTimeOffset now)
    {
        if (limit.Minutes is not >= 1440 || limit.Reset is not {} reset || reset <= now) return null;
        var today = DateOnly.FromDateTime(now.LocalDateTime);
        var recent = days.Where(d => d.Key >= today.AddDays(-7) && d.Key < today && !d.Value.Partial)
            .Select(d => d.Value.Points).ToList();
        if (recent.Count < 2) return null;
        double average = recent.Average();
        double remaining = limit.Remaining - average * (reset - now).TotalDays;
        bool risk = remaining < 0;
        string estimate = risk ? $"预计 {now.AddDays(limit.Remaining / average).LocalDateTime:MM/dd HH:mm} 耗尽"
            : $"预计重置时剩余 {remaining:0.#}%";
        return new($"{limit.Name} · 日均消耗 {average:0.##} 个百分点 · {estimate}", risk, recent.Count);
    }

    public Dictionary<DateOnly, QuotaDay> Daily(Limit limit)
    {
        var days = new Dictionary<DateOnly, QuotaDay>();
        QuotaSample? previous = null;
        double peak = 0;
        foreach (var s in samples.Where(s => s.Id == limit.Id && s.Minutes == limit.Minutes))
        {
            bool newWindow = previous == null || !previous.SameWindow(s);
            bool gap = s.Used > 0 && (newWindow
                ? DateOnly.FromDateTime(s.Reset.AddMinutes(-s.Minutes).LocalDateTime) < s.Day
                : s.Day.DayNumber - previous!.Day.DayNumber > 1);
            if (newWindow) peak = 0;
            if (gap) peak = Math.Max(peak, s.Used);
            var day = days.GetValueOrDefault(s.Day) ?? new QuotaDay(0, false);
            days[s.Day] = new(day.Points + Math.Max(0, s.Used - peak), day.Partial || gap);
            peak = Math.Max(peak, s.Used);
            previous = s;
        }
        return days;
    }
}
