using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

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

internal static class UsageExport
{
    private static string Quote(string value)
    {
        if (value.TrimStart().FirstOrDefault() is '=' or '+' or '-' or '@') value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    public static void Write(string path, IReadOnlyList<UsageEntry> entries)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            WriteFile(temp, ext, entries);
            File.Move(temp,path,true);
        }
        finally { File.Delete(temp); }
    }

    private static void WriteFile(string path, string ext, IReadOnlyList<UsageEntry> entries)
    {
        using var file = File.Create(path);
        if (ext == ".json")
        {
            JsonSerializer.Serialize(file, entries);
            return;
        }
        using var writer = new StreamWriter(file, new UTF8Encoding(ext != ".prom"));
        if (ext == ".prom")
        {
            writer.NewLine = "\n";
            foreach (var source in entries.GroupBy(e => e.Source))
            {
                var s = UsageTotals.Sum(source);
                string label = "{source=\"" + source.Key + "\"}";
                writer.WriteLine($"ai_usage_tokens{label} {s.Tokens}");
                writer.WriteLine($"ai_usage_known_usd{label} {s.Amount.ToString(CultureInfo.InvariantCulture)}");
                writer.WriteLine($"ai_usage_unpriced_records{label} {s.Missing}");
            }
            return;
        }
        writer.WriteLine("本地时间,平台,项目,模型,会话,总Token,输入,其中缓存,输出,USD,费用来源,预估缓存节省USD");
        foreach (var row in entries.OrderByDescending(e => e.At))
        {
            string value = row.Cost.Priced == 0 ? "" : row.Cost.Amount.ToString(CultureInfo.InvariantCulture);
            string basis = row.Cost.Priced == 0 ? "缺少价格或明细" : row.Reported ? "来源上报" : "标准价估算";
            writer.WriteLine(string.Join(",", row.At.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz"), Quote(row.Source),
                Quote(row.Project), Quote(row.Model), Quote(row.Session), row.Tokens.Total, row.Tokens.Input,
                row.Tokens.Cached, row.Tokens.Output, value, basis, row.Savings.ToString(CultureInfo.InvariantCulture)));
        }
    }
}
