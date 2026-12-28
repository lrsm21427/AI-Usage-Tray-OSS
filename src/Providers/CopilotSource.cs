using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Microsoft.Data.Sqlite;

namespace CodexTray;

internal sealed partial class ClientSources
{
    private static void ReadCopilot(string home, Rows rows, CancellationToken ct)
    {
        var directory = Configured("COPILOT_HOME", Path.Combine(home, ".copilot"));
        var database = Path.Combine(directory, "session-store.db");
        if (File.Exists(database))
        {
            try { ReadCopilotDatabase(database, rows, ct); }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            { rows.Skipped++; }
        }

        // Native records and exported spans describe the same requests with different IDs.
        var path = Configured("COPILOT_OTEL_FILE_EXPORTER_PATH", "");
        if (rows.Count > 0 || !File.Exists(path)) return;
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        ReadLines(stream, path, rows, ReadCopilotSpan, ct);
    }

    private static void ReadCopilotDatabase(string path, Rows rows, CancellationToken ct)
    {
        var settings = new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2
        };
        using var connection = new SqliteConnection(settings.ToString());
        connection.Open();
        using var query = connection.CreateCommand();
        query.CommandText = "SELECT name FROM pragma_table_info('assistant_usage_events')";
        var columns = new HashSet<string>();
        using (var schema = query.ExecuteReader())
            while (schema.Read()) columns.Add(schema.GetString(0));
        if (!columns.IsSupersetOf(new[] { "id", "session_id", "created_at", "input_tokens", "output_tokens" }))
        {
            rows.Skipped++;
            return;
        }

        query.CommandText = "SELECT COUNT(*) FROM pragma_table_info('sessions') WHERE name IN ('id','cwd')";
        bool hasDirectory = Convert.ToInt32(query.ExecuteScalar()) == 2;
        string Column(string field) => columns.Contains(field) ? "e." + field : "NULL";
        query.CommandText = $"""
            SELECT e.id, e.session_id, e.created_at, e.input_tokens, e.output_tokens,
                {Column("cache_read_tokens")}, {Column("cache_write_tokens")}, {Column("reasoning_tokens")},
                {Column("token_details_json")}, {Column("copilot_usage_model")}, {Column("model")},
                {(hasDirectory ? "s.cwd" : "NULL")}
            FROM assistant_usage_events e
            {(hasDirectory ? "LEFT JOIN sessions s ON s.id = e.session_id" : "")}
            """;
        using var reader = query.ExecuteReader();
        string? Value(int i) => reader.IsDBNull(i) ? null : reader.GetValue(i).ToString();
        long TokensAt(int i) => long.TryParse(Value(i), out var n) ? n : 0;
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            if (rows.Count >= MaxRows) { rows.Skipped++; break; }
            if (Value(1) is not string session || !Timestamp(Value(2), out var at) ||
                reader.IsDBNull(3) || reader.IsDBNull(4)) { rows.Skipped++; continue; }
            var output = TokensAt(4);
            var reasoning = TokensAt(7);
            if (reasoning > 0 && !IncludesReasoning(Value(8), output)) output += reasoning;
            string model = Value(9) is { Length: > 0 } billed ? billed : Value(10) ?? "auto";
            rows.Add($"{session}:{Value(0)}", new(at, Value(11) ?? "GitHub Copilot CLI", model,
                TokensAt(3), TokensAt(5), output, null, session, TokensAt(6)));
        }
    }

    private static bool IncludesReasoning(string? details, long output)
    {
        if (string.IsNullOrWhiteSpace(details)) return false;
        try
        {
            using var doc = JsonDocument.Parse(details);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return false;
            var categories = doc.RootElement.EnumerateArray();
            return categories.Any(d => d.Str("tokenType") == "output" && d.Num("tokenCount") == output)
                && !categories.Any(d => d.Str("tokenType") == "reasoning");
        }
        catch (JsonException) { return false; }
    }

    private static void ReadCopilotSpan(JsonElement row, string file, Rows rows)
    {
        var attrs = row.Field("attributes");
        if (row.Str("type") is not (null or "span") ||
            (attrs.Str("gen_ai.operation.name") != "chat" && row.Str("name")?.StartsWith("chat ", StringComparison.Ordinal) != true) ||
            attrs.Num("gen_ai.usage.input_tokens") is not long input || attrs.Num("gen_ai.usage.output_tokens") is not long output)
            return;
        var trace = row.Str("traceId") ?? row.Field("spanContext").Str("traceId");
        var span = row.Str("spanId") ?? row.Field("spanContext").Str("spanId");
        var id = attrs.Str("gen_ai.response.id") ?? (trace != null && span != null ? $"{trace}:{span}" : null);
        if (id == null) { rows.Skipped++; return; }
        var time = row.Field("startTime");
        DateTimeOffset at;
        if (time.ValueKind == JsonValueKind.Array && time.GetArrayLength() > 0 &&
            time[0].ValueKind == JsonValueKind.Number && time[0].TryGetInt64(out long seconds) &&
            seconds is > 0 and <= 253402300799) at = DateTimeOffset.FromUnixTimeSeconds(seconds);
        else if (!Timestamp(row.Str("startTime") ?? row.Str("timestamp"), out at)) { rows.Skipped++; return; }
        var model = attrs.Str("gen_ai.response.model") ?? attrs.Str("gen_ai.request.model") ?? "auto";
        var session = attrs.Str("gen_ai.conversation.id") ?? attrs.Str("copilot_chat.session_id") ?? trace ?? id;
        var read = attrs.Num("gen_ai.usage.cache_read.input_tokens") ?? attrs.Num("gen_ai.usage.cache_read_input_tokens") ?? 0;
        var write = attrs.Num("gen_ai.usage.cache_write.input_tokens") ?? attrs.Num("gen_ai.usage.cache_creation.input_tokens") ?? 0;
        rows.Add(id, new(at, "GitHub Copilot CLI", model, input, read, output, null, session, write));
    }
}
