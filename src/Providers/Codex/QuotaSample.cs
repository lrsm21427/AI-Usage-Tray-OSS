using System;
using System.Collections.Generic;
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
