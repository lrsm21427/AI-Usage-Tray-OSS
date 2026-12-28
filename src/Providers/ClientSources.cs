using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Microsoft.Data.Sqlite;

namespace CodexTray;

internal sealed partial class ClientSources
{
    private const long MaxFileSize = 64 * 1024 * 1024;
    private const int MaxRows = 250_000;
    private static readonly EnumerationOptions ScanOptions = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = true
    };

    private static string Configured(string key, string fallback) =>
        Environment.GetEnvironmentVariable(key) is { Length: > 0 } path && Path.IsPathFullyQualified(path)
            ? path : fallback;

    public IReadOnlyList<ProviderSnapshot> Read(CancellationToken ct)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string claude = Path.Combine(Configured("CLAUDE_CONFIG_DIR", Path.Combine(home, ".claude")), "projects");
        string gemini = Path.Combine(Configured("GEMINI_CLI_HOME", home), ".gemini", "tmp");
        string data = Configured("XDG_DATA_HOME", Path.Combine(home, ".local", "share"));
        string opencode = Path.Combine(data, "opencode");
        string database = Configured("OPENCODE_DB", Path.Combine(opencode, "opencode.db"));
        return new[]
        {
            Scan("Claude Code", rows => ReadFiles(claude, "*.jsonl", rows, ReadClaude, ct)),
            Scan("Gemini CLI", rows => ReadFiles(gemini, "session-*.json*", rows, ReadGemini, ct)),
            Scan("GitHub Copilot CLI", rows => ReadCopilot(home, rows, ct)),
            Scan("OpenCode", rows =>
            {
                if (File.Exists(database)) ReadOpenCodeDatabase(database, rows, ct);
                else ReadFiles(Path.Combine(opencode, "storage", "message"), "*.json", rows, ReadOpenCodeFile, ct);
            })
        };
    }

    private sealed class Rows
    {
        private readonly Dictionary<string, ProviderUsage> items = new(StringComparer.Ordinal);
        public int Skipped;
        public int Count => items.Count;
        public IReadOnlyList<ProviderUsage> Values => items.Values.OrderByDescending(r => r.At).ToArray();

        public void Add(string key, ProviderUsage row)
        {
            if (Count >= MaxRows || row.Input < 0 || row.Output < 0 || row.Cached < 0 ||
                row.Cached > row.Input || row.CacheWrite < 0 || row.CacheWrite > row.Input - row.Cached ||
                row.Input > 1_000_000_000_000 || row.Output > 1_000_000_000_000 ||
                row.CostUsd is < 0 or > 1_000_000_000m)
            {
                Skipped++;
                return;
            }
            if (row.Input == 0 && row.Output == 0) return;
            // Claude and Gemini may emit several partial snapshots for one response.
            if (!items.TryGetValue(key, out var prior) || row.Output > prior.Output ||
                (row.Output == prior.Output && row.Input >= prior.Input)) items[key] = row;
        }
    }

    private static ProviderSnapshot Scan(string name, Action<Rows> load)
    {
        var rows = new Rows();
        try { load(rows); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or JsonException or InvalidCastException)
        {
            return new(name, "本机数据读取失败，请检查目录或数据库", Array.Empty<ProviderUsage>());
        }
        string status = rows.Count == 0 ? "未发现本机用量记录" : $"本机 · {rows.Count:N0} 条";
        if (rows.Skipped > 0) status += $" · 跳过 {rows.Skipped:N0} 项";
        return new(name, status, rows.Values);
    }

    private static void ReadFiles(string folder, string pattern, Rows rows,
        Action<JsonElement, string, Rows> parse, CancellationToken ct)
    {
        if (!Directory.Exists(folder)) return;
        foreach (var file in Directory.EnumerateFiles(folder, pattern, ScanOptions))
        {
            ct.ThrowIfCancellationRequested();
            if (rows.Count >= MaxRows) { rows.Skipped++; break; }
            try
            {
                using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (file.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
                    ReadLines(stream, file, rows, parse, ct);
                else if (file.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    if (stream.Length > MaxFileSize) { rows.Skipped++; continue; }
                    using var doc = JsonDocument.Parse(stream);
                    parse(doc.RootElement, file, rows);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            { rows.Skipped++; }
        }
    }

    private static void ReadLines(Stream stream, string file, Rows rows,
        Action<JsonElement, string, Rows> parse, CancellationToken ct)
    {
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is string line)
        {
            ct.ThrowIfCancellationRequested();
            if (rows.Count >= MaxRows) { rows.Skipped++; return; }
            if (line.Length == 0) continue;
            if (line.Length > 8 * 1024 * 1024) { rows.Skipped++; continue; }
            try
            {
                using var doc = JsonDocument.Parse(line);
                parse(doc.RootElement, file, rows);
            }
            catch (JsonException) { rows.Skipped++; }
        }
    }

    private static decimal? Money(JsonElement row, string key) =>
        row.Field(key) is { ValueKind: JsonValueKind.Number } n && n.TryGetDecimal(out var amount) ? amount : null;

    private static bool Timestamp(string? value, out DateTimeOffset at) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out at);

    private static void ReadClaude(JsonElement row, string file, Rows rows)
    {
        if (row.Str("type") != "assistant") return;
        var message = row.Field("message");
        var usage = message.Field("usage");
        if (usage.Num("input_tokens") is not long input || usage.Num("output_tokens") is not long output ||
            !Timestamp(row.Str("timestamp"), out var at)) return;
        var model = message.Str("model") ?? "未知模型";
        if (model == "<synthetic>") return;
        var session = row.Str("sessionId") ?? Path.GetFileNameWithoutExtension(file);
        var read = usage.Num("cache_read_input_tokens") ?? 0;
        var split = usage.Field("cache_creation");
        var write = usage.Num("cache_creation_input_tokens") ??
            (split.Num("ephemeral_5m_input_tokens") ?? 0) + (split.Num("ephemeral_1h_input_tokens") ?? 0);
        string key = (row.Str("requestId"), message.Str("id")) switch
        {
            (null, null) => row.Str("uuid") ?? $"{session}:{at.UtcTicks}",
            var (request, id) => $"{request}:{id}"
        };
        rows.Add(key, new(at, row.Str("cwd") ?? "Claude Code", model, input + read + write,
            read, output, Money(row, "costUSD"), session, write));
    }

    private static void ReadGemini(JsonElement row, string file, Rows rows)
    {
        var folder = Directory.GetParent(file);
        if (folder?.Name != "chats") return;
        string project = folder.Parent?.Name ?? "Gemini CLI";
        string session = row.Str("sessionId") ?? Path.GetFileNameWithoutExtension(file);
        var messages = row.Field("messages");
        if (messages.ValueKind == JsonValueKind.Array)
            foreach (var message in messages.EnumerateArray()) Add(message);
        else Add(row);

        void Add(JsonElement message)
        {
            var usage = message.Field("tokens");
            if (message.Str("type") != "gemini" || usage.Num("input") is not long input ||
                usage.Num("output") is not long output || !Timestamp(message.Str("timestamp"), out var at)) return;
            var cached = usage.Num("cached") ?? 0;
            input += usage.Num("tool") ?? 0;
            output += usage.Num("thoughts") ?? 0;
            // Older recordings sometimes reported uncached input separately.
            if (usage.Num("total") == input + output + cached) input += cached;
            string key = message.Str("id") ?? $"{session}:{at.UtcTicks}";
            rows.Add(key, new(at, project, message.Str("model") ?? "未知模型", input, cached, output, null, session));
        }
    }
}
