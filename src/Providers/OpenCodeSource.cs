using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using Microsoft.Data.Sqlite;

namespace CodexTray;

internal sealed partial class ClientSources
{
    private static void ReadOpenCodeDatabase(string path, Rows rows, CancellationToken ct)
    {
        var options = new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2
        };
        using var connection = new SqliteConnection(options.ToString());
        connection.Open();
        bool Exists(string name)
        {
            using var query = connection.CreateCommand();
            query.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=$name";
            query.Parameters.AddWithValue("$name", name);
            return query.ExecuteScalar() != null;
        }
        bool v1 = Exists("message");
        bool v2 = Exists("session_message");
        if (!v1 && !v2) { rows.Skipped++; return; }
        if (v1) ReadTable("message", "session", "json_extract(m.data,'$.role') = 'assistant'");
        if (v2) ReadTable("session_message", Exists("session_v2") ? "session_v2" : "session", "m.type = 'assistant'");

        void ReadTable(string table, string sessions, string filter)
        {
            using var query = connection.CreateCommand();
            bool join = Exists(sessions);
            string directory = join ? "s.directory" : "NULL";
            string link = join ? $"LEFT JOIN {sessions} s ON s.id=m.session_id" : "";
            query.CommandText = $"""
                SELECT m.id, m.session_id, m.data, {directory}
                FROM {table} m {link}
                WHERE json_valid(m.data) AND {filter} AND length(m.data) < 8388608
                """;
            using var reader = query.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                if (rows.Count >= MaxRows) { rows.Skipped++; break; }
                using var doc = JsonDocument.Parse(reader.GetString(2));
                AddOpenCode(doc.RootElement, reader.GetString(0), reader.GetString(1),
                    reader.IsDBNull(3) ? null : reader.GetString(3), rows);
            }
        }
    }

    private static void ReadOpenCodeFile(JsonElement row, string file, Rows rows)
    {
        if (row.Str("role") != "assistant") return;
        AddOpenCode(row, row.Str("id") ?? Path.GetFileNameWithoutExtension(file),
            row.Str("sessionID") ?? Directory.GetParent(file)!.Name, null, rows);
    }

    private static void AddOpenCode(JsonElement row, string id, string session, string? project, Rows rows)
    {
        var tokens = row.Field("tokens");
        var time = row.Field("time");
        if (tokens.Num("input") is not long input || tokens.Num("output") is not long output ||
            (time.Num("completed") ?? time.Num("created")) is not (> 0 and <= 253402300799999 and long ms)) return;
        var cache = tokens.Field("cache");
        var read = cache.Num("read") ?? 0;
        var write = cache.Num("write") ?? 0;
        var model = row.Str("modelID") ?? row.Field("model").Str("id") ?? "未知模型";
        rows.Add($"{session}:{id}", new(DateTimeOffset.FromUnixTimeMilliseconds(ms),
            project ?? row.Field("path").Str("root") ?? "OpenCode", model, input + read + write,
            read, output + (tokens.Num("reasoning") ?? 0), Money(row, "cost"), session, write));
    }
}
