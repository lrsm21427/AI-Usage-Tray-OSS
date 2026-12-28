using System;
using System.Globalization;
using System.Collections.Generic;
using System.Linq;

namespace CodexTray;

internal readonly record struct CostEstimate(decimal Amount, int Priced, int Missing)
{
    public static CostEstimate operator +(CostEstimate a, CostEstimate b) =>
        new(a.Amount + b.Amount, a.Priced + b.Priced, a.Missing + b.Missing);

    public string Display()
    {
        if (Priced == 0) return "—";
        if (Missing == 0 && Amount is > 0 and < .01m) return "<$0.01";
        decimal display = Missing > 0 ? decimal.Floor(Amount * 100) / 100 : Amount;
        return (Missing > 0 ? "≥$" : "$") + display.ToString("N2", System.Globalization.CultureInfo.InvariantCulture);
    }
}

internal static partial class ApiPricing
{
    // USD per million text tokens. Input counts in the monitor already include reads and writes.
    private sealed record Rate(decimal Input, decimal? Read, decimal Output, decimal? Write = null);
    private sealed record Tier(long Above, Rate Rate);
    private sealed record Tariff(Rate Base, params Tier[] Tiers);
    private sealed record Catalog(Dictionary<string, Tariff> Models, string Status);
    private static readonly (CostEstimate Cost, decimal Savings) Missing = (new(0, 0, 1), 0);
    private static volatile Catalog current = LoadCatalog();

    internal static string Status => current.Status;

    private static Dictionary<string, Tariff> BuiltIns()
    {
        // https://developers.openai.com/api/docs/pricing
        // https://platform.claude.com/docs/en/about-claude/pricing
        // https://ai.google.dev/gemini-api/docs/pricing
        static Tariff Gpt(decimal input, decimal read, decimal output) =>
            new(new(input, read, output, input * 1.25m),
                new Tier(272_000, new(input * 2, read * 2, output * 1.5m, input * 2.5m)));

        return new(StringComparer.OrdinalIgnoreCase)
        {
            ["gpt-6.3-astra"] = Gpt(8m, .40m, 40m),
            ["gpt-6.2-astra"] = Gpt(8m, .40m, 40m),
            ["gpt-6.2-sol"] = Gpt(2m, .10m, 10m),
            ["gpt-6.1-sol"] = Gpt(2m, .10m, 10m),
            ["gpt-6.1-terra"] = Gpt(1m, .05m, 5m),
            ["gpt-6-astra"] = Gpt(10m, 1m, 50m),
            ["gpt-6-sol"] = Gpt(2m, .20m, 10m),
            ["gpt-6-luna"] = Gpt(.10m, .01m, .50m),
            ["gpt-5.6-sol"] = Gpt(5m, .50m, 30m),
            ["gpt-5.6-terra"] = Gpt(2m, .20m, 12m),
            ["gpt-5.6-luna"] = Gpt(.20m, .02m, 1.20m),
            ["gpt-5.5"] = Gpt(5m, .50m, 30m),
            ["gpt-5.2"] = new(new(1.75m, .175m, 14m, 2.1875m)),
            ["claude-opus-5-6"] = new(new(4m, .20m, 20m, 5m)),
            ["claude-opus-5-5"] = new(new(4m, .20m, 20m, 5m)),
            ["claude-opus-5"] = new(new(5m, .50m, 25m, 6.25m)),
            ["claude-opus-4-8"] = new(new(5m, .50m, 25m, 6.25m)),
            ["claude-opus-4-7"] = new(new(5m, .50m, 25m, 6.25m)),
            ["claude-opus-4-6"] = new(new(5m, .50m, 25m, 6.25m)),
            ["claude-opus-4-5"] = new(new(5m, .50m, 25m, 6.25m)),
            ["claude-sonnet-5-6"] = new(new(2m, .10m, 10m, 2.50m)),
            ["claude-sonnet-5-5"] = new(new(2m, .10m, 10m, 2.50m)),
            ["claude-sonnet-5"] = new(new(2m, .20m, 10m, 2.50m)),
            ["claude-sonnet-4-6"] = new(new(3m, .30m, 15m, 3.75m)),
            ["claude-sonnet-4-5"] = new(new(3m, .30m, 15m, 3.75m)),
            ["claude-haiku-4-5"] = new(new(1m, .10m, 5m, 1.25m)),
            ["claude-haiku-5-5"] = new(new(.10m, .01m, .50m, .125m),
                new Tier(100_000, new(.50m, .05m, 2.5m, .625m))),
            ["gemini-3.1-pro-preview"] = new(new(2m, .20m, 12m),
                new Tier(200_000, new(4m, .40m, 18m))),
            ["gemini-3-flash-preview"] = new(new(.50m, .05m, 3m)),
            // https://cloud.google.com/model-garden/pricing
            ["gemini-2.5-pro"] = new(new(1.25m, .125m, 10m),
                new Tier(200_000, new(2.50m, .25m, 15m))),
            ["gemini-2.5-flash"] = new(new(.30m, .03m, 2.50m)),
            ["gemini-2.5-flash-lite"] = new(new(.10m, .01m, .40m))
        };
    }

    internal static bool IsLongSession(IReadOnlyList<UsagePoint> requests) =>
        requests.Any(r => r.Model == "gpt-5.5" && r.IsRequestUsage && r.Count.Input > 272_000);

    public static CostEstimate Estimate(IReadOnlyList<UsagePoint> requests,
        Action<UsagePoint,CostEstimate,decimal>? addEntry = null)
    {
        var catalog = current;
        bool longGpt55 = IsLongSession(requests);
        var total = new CostEstimate();
        foreach (var request in requests)
        {
            var row = AnalyzeRequest(request, longGpt55, catalog);
            total += row.Cost;
            addEntry?.Invoke(request, row.Cost, row.Savings);
        }
        return total;
    }

    internal static (CostEstimate Cost, decimal Savings) AnalyzeRequest(UsagePoint request, bool longGpt55) =>
        AnalyzeRequest(request, longGpt55, current);

    private static (CostEstimate Cost, decimal Savings) AnalyzeRequest(UsagePoint request, bool longGpt55, Catalog catalog)
    {
        if (!request.IsRequestUsage || !request.HasInput || !request.HasCache || !request.HasOutput ||
            request.Model == null) return Missing;
        var count = request.Count;
        return Calculate(catalog, request.Model, count.Input, count.Cached, count.Output,
            request.CacheWrite ?? 0, longGpt55);
    }

    internal static (CostEstimate Cost, decimal Savings) AnalyzeExternal(
        string model, long input, long cached, long output, long cacheWrite) =>
        Calculate(current, model, input, cached, output, cacheWrite, false);

    private static (CostEstimate Cost, decimal Savings) Calculate(Catalog catalog, string model,
        long input, long cached, long output, long writes, bool longGpt55)
    {
        if (input < 0 || cached < 0 || output < 0 || cached > input ||
            writes < 0 || writes > input - cached || string.IsNullOrWhiteSpace(model)) return Missing;

        var key = model.Trim();
        if (key.StartsWith("models/gemini-", StringComparison.OrdinalIgnoreCase)) key = key[7..];
        if (!catalog.Models.TryGetValue(key, out var tariff))
        {
            // A dated Claude or OpenAI snapshot can use the base price, but a model variant cannot.
            if (key.Length > 9 && key[^9] == '-' &&
                DateOnly.TryParseExact(key[^8..], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                key = key[..^9];
            else if (key.Length > 11 && key[^11] == '-' &&
                DateOnly.TryParseExact(key[^10..], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                key = key[..^11];
            else return Missing;
            if (!catalog.Models.TryGetValue(key, out tariff)) return Missing;
        }

        var rate = tariff.Base;
        // GPT-5.5 applies the long-context tier to the full session.
        bool sessionTier = longGpt55 && key.Equals("gpt-5.5", StringComparison.OrdinalIgnoreCase);
        foreach (var tier in tariff.Tiers)
            if (input > tier.Above || sessionTier) rate = tier.Rate;
        if ((cached > 0 && rate.Read == null) || (writes > 0 && rate.Write == null)) return Missing;
        decimal reads = cached * rate.Read.GetValueOrDefault();
        decimal charge = (input - cached - writes) * rate.Input + reads +
            writes * rate.Write.GetValueOrDefault() + output * rate.Output;
        decimal savings = Math.Max(0, cached * rate.Input - reads);
        return (new CostEstimate(charge / 1_000_000m, 1, 0), savings / 1_000_000m);
    }
}
