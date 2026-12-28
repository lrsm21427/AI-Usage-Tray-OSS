using System;
using System.Collections.Generic;

namespace CodexTray;

internal sealed class QuotaPace
{
    private sealed record Window(DateTimeOffset Reset, long? Minutes, List<(DateTimeOffset At, double Remaining)> Samples);
    private readonly Dictionary<string, Window> history = new();
    private string? identity;

    public double? Observe(string account, Limit limit, DateTimeOffset now)
    {
        if (account != identity) { history.Clear(); identity = account; }
        if (string.IsNullOrEmpty(account) || limit.Reset is not {} reset || reset <= now) return null;
        string key = limit.Id;
        if (!history.TryGetValue(key, out var window) || window.Minutes != limit.Minutes ||
            !QuotaSample.SameReset(window.Reset, reset, limit.Minutes ?? 0))
            history[key] = window = new(reset, limit.Minutes, new());
        var samples = window.Samples;
        samples.RemoveAll(s => now - s.At > TimeSpan.FromHours(1));
        if (samples.Count > 0 && (now < samples[^1].At || limit.Remaining > samples[^1].Remaining)) samples.Clear();
        samples.Add((now, limit.Remaining));
        var first = samples[0];
        var elapsed = now - first.At;
        return elapsed.TotalMinutes >= 1 ? (first.Remaining - limit.Remaining) / elapsed.TotalHours : null;
    }

}
