using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace CodexTray;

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
            JsonSerializer.Serialize(file, entries, TrayJson.Default.Entries);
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
