using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.VisualBasic.FileIO;

namespace CodexTray;

internal sealed partial class ClientSources
{
    public ProviderSnapshot Import(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length > MaxFileSize) throw new InvalidDataException("单个报表不能超过 64 MB。");
        var rows = new Rows();
        string name, kind;
        if (path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
        {
            name = "Cursor";
            kind = "用量 CSV";
            ReadCursor(file, rows);
        }
        else
        {
            // Windows PowerShell 5.1 redirects CLI output as UTF-16LE by default.
            using var reader = new StreamReader(file, detectEncodingFromByteOrderMarks: true);
            using var doc = JsonDocument.Parse(reader.ReadToEnd());
            var root = doc.RootElement;
            if (root.Field("daily") is { ValueKind: JsonValueKind.Array } daily)
            {
                name = "ccusage";
                kind = "日汇总";
                ReadDaily(daily, rows);
            }
            else if (root.Field("sessions") is { ValueKind: JsonValueKind.Array } sessions)
            {
                name = "Tokscale";
                kind = "会话汇总 · 按最后活跃日归集";
                ReadSessions(sessions, rows);
            }
            else throw new InvalidDataException("请选择 Cursor 用量 CSV、ccusage daily 或 tokscale sessions 的 JSON 报表。");
        }
        if (rows.Count == 0) throw new InvalidDataException("报表中没有可识别的用量记录，请检查文件格式。");
        string status = $"{kind} · {rows.Count:N0} 条";
        if (rows.Skipped > 0) status += $" · 跳过 {rows.Skipped:N0} 项";
        return new(name, status, rows.Values);
    }

    private static void ReadCursor(Stream file, Rows rows)
    {
        using var parser = new TextFieldParser(file);
        parser.SetDelimiters(",");
        var names = parser.ReadFields() ?? Array.Empty<string>();
        int Column(string name) => Array.FindIndex(names, n => string.Equals(n.Trim(), name, StringComparison.OrdinalIgnoreCase));
        int date = Column("Date"), model = Column("Model"), cost = Column("Cost");
        int write = Column("Input (w/ Cache Write)"), input = Column("Input (w/o Cache Write)");
        int cached = Column("Cache Read"), output = Column("Output Tokens"), total = Column("Total Tokens");
        if (new[] { date, model, write, input, cached, output }.Min() < 0)
            throw new InvalidDataException("Cursor 报表需要 Date、Model、缓存写入、普通输入、缓存读取和输出列。");
        static bool Number(string field, out long n) =>
            long.TryParse(field, NumberStyles.Integer | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out n) && n >= 0;
        while (!parser.EndOfData)
        {
            string[]? fields;
            try { fields = parser.ReadFields(); }
            catch (MalformedLineException) { rows.Skipped++; continue; }
            if (fields == null || fields.Length != names.Length || !Timestamp(fields[date], out var at) ||
                !Number(fields[write], out long writes) || !Number(fields[input], out long ordinary) ||
                !Number(fields[cached], out long reads) || !Number(fields[output], out long outputs))
            { rows.Skipped++; continue; }
            long inputs = ordinary + writes + reads;
            if (total >= 0 && Number(fields[total], out long reported) && reported != inputs + outputs)
            {
                if (reported == writes + reads + outputs && writes >= ordinary)
                {
                    inputs = writes + reads;
                    writes -= ordinary;
                }
                else { rows.Skipped++; continue; }
            }
            decimal? amount = cost >= 0 && decimal.TryParse(fields[cost].TrimStart('$'),
                NumberStyles.Number, CultureInfo.InvariantCulture, out decimal usd) ? usd : null;
            string key = string.Join('|', at.UtcTicks, fields[model], ordinary, reads, writes, outputs);
            rows.Add(key, new(at, "Cursor", fields[model], inputs, reads, outputs, amount, "", writes));
        }
    }

    private static void ReadDaily(JsonElement daily, Rows rows)
    {
        foreach (var day in daily.EnumerateArray())
        {
            if (!Timestamp(day.Str("period") ?? day.Str("date"), out var date)) { rows.Skipped++; continue; }
            string project = day.Str("project") ?? day.Str("agent") ?? "ccusage";
            var models = day.Field("modelBreakdowns");
            if (models.ValueKind == JsonValueKind.Array && models.GetArrayLength() > 0)
                foreach (var model in models.EnumerateArray()) Add(model);
            else Add(day);

            void Add(JsonElement record)
            {
                if (record.Num("inputTokens") is not long input || record.Num("outputTokens") is not long output)
                { rows.Skipped++; return; }
                var read = record.Num("cacheReadTokens") ?? record.Num("cachedInputTokens") ?? 0;
                var write = record.Num("cacheCreationTokens") ?? 0;
                if (record.Num("cachedInputTokens") == null) input += read + write;
                string model = record.Str("modelName") ?? record.Str("model") ?? Models(record.Field("modelsUsed"));
                decimal? cost = Money(record, "cost") ?? Money(record, "totalCost") ?? Money(record, "costUSD");
                rows.Add($"{date:yyyy-MM-dd}:{project}:{model}", new(date, project, model, input, read, output, cost, "", write));
            }
        }
    }

    private static void ReadSessions(JsonElement sessions, Rows rows)
    {
        foreach (var item in sessions.EnumerateArray())
        {
            if (item.Num("lastActiveMs") is not (> 0 and <= 253402300799999 and long ms) ||
                item.Str("sessionId") is not string id || item.Num("input") is not long input ||
                item.Num("output") is not long output) { rows.Skipped++; continue; }
            long read = item.Num("cacheRead") ?? 0, write = item.Num("cacheWrite") ?? 0;
            var client = item.Str("client") ?? "Tokscale";
            rows.Add($"{client}:{id}", new(DateTimeOffset.FromUnixTimeMilliseconds(ms),
                item.Str("workspace") ?? client, Models(item.Field("models")), input + read + write,
                read, output + (item.Num("reasoning") ?? 0), Money(item, "cost"), id, write));
        }
    }

    private static string Models(JsonElement models) => models.ValueKind == JsonValueKind.Array && models.GetArrayLength() > 0
        ? string.Join(" / ", models.EnumerateArray().Select(m => m.ToString())) : "未分模型";
}
