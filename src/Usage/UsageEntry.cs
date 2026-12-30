using System;
using System.Collections.Generic;
using System.Linq;

namespace CodexTray;

internal readonly record struct UsageEntry(string Source, DateTimeOffset At, string Project, string Model,
    string Session, Tokens Tokens, CostEstimate Cost, decimal Savings, bool Reported)
{
    public DateOnly Date => DateOnly.FromDateTime(At.LocalDateTime);

    public static CostEstimate AddCodex(List<UsageEntry> entries, List<UsagePoint> points, string project, string session)
    {
        return ApiPricing.Estimate(points, (point, cost, savings) =>
            entries.Add(new("Codex", point.At, project, point.Model ?? "未知模型", session,
                point.Count, cost, savings, false)));
    }

    public static UsageEntry FromProvider(string source, ProviderUsage entry)
    {
        // Aggregated reports cannot establish per-request context tiers.
        var (cost, savings) = source is "ccusage" or "Tokscale"
            ? (new CostEstimate(0, 0, 1), 0m)
            : ApiPricing.AnalyzeExternal(entry.Model, entry.Input, entry.Cached, entry.Output, entry.CacheWrite);
        if (entry.CostUsd is decimal reported) cost = new(reported, 1, 0);
        return new(source, entry.At, entry.Project, entry.Model, entry.Session,
            new(entry.Input, entry.Cached, entry.Output, entry.Input + entry.Output), cost, savings, entry.CostUsd.HasValue);
    }
}

internal readonly record struct UsageTotals(long Tokens, long Cached, long Input, decimal Estimate,
    decimal Reported, decimal Savings, int Priced, int Missing, int FromSource)
{
    public decimal Amount => Estimate + Reported;
    public static UsageTotals Sum(IEnumerable<UsageEntry> entries)
    {
        UsageTotals sum = default;
        foreach (var item in entries)
        {
            var t = item.Tokens;
            sum = new(sum.Tokens + t.Total, sum.Cached + t.Cached, sum.Input + t.Input,
                sum.Estimate + (item.Reported ? 0 : item.Cost.Amount),
                sum.Reported + (item.Reported ? item.Cost.Amount : 0),
                sum.Savings + item.Savings, sum.Priced + item.Cost.Priced,
                sum.Missing + item.Cost.Missing, sum.FromSource + (item.Reported ? 1 : 0));
        }
        return sum;
    }
}
