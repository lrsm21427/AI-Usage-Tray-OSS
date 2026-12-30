using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace CodexTray;

internal sealed partial class LocalUsage
{
    private string cacheStatus = "SQLite · 尚无压缩日志";

    // Compressed files are immutable snapshots. Never replay cached entries for absent files.
    private sealed partial class ArchiveCache : IDisposable
    {
        private sealed record Item(long? Cumulative, UsagePoint Point);
        private sealed record WindowInfo(string Turn, DateTimeOffset At, long Size);
        private sealed record Snapshot(string Id, string Project, string? Path, string? Account,
            string? Origin, string? Branch, DateTimeOffset? Created, List<Item> Samples,
            List<WindowInfo> Windows, List<TurnEvent> Turns, HashSet<string> RecordedTurns, List<QuotaSample> Quotas);
        [JsonSerializable(typeof(Snapshot))]
        private sealed partial class ArchiveJson : JsonSerializerContext { }
        private SqliteConnection? db;
        public bool Unavailable { get; private set; }
        public int Hits { get; private set; }
        public int Written { get; private set; }

        private SqliteConnection Open()
        {
            if (db != null) return db;
            var dir = TrayStorage.DirectoryPath;
            Directory.CreateDirectory(dir);
            db = new SqliteConnection(new SqliteConnectionStringBuilder {
                DataSource = Path.Combine(dir, "archive.sqlite"), DefaultTimeout = 1
            }.ToString());
            db.Open();
            using var create = db.CreateCommand();
            create.CommandText = "CREATE TABLE IF NOT EXISTS archive_v1 (path TEXT PRIMARY KEY, size INTEGER, modified INTEGER, data BLOB)";
            create.ExecuteNonQuery();
            return db;
        }

        private static bool Recoverable(Exception ex) => ex is SqliteException or IOException or UnauthorizedAccessException
            or DllNotFoundException or TypeInitializationException;

        private static void Bind(SqliteCommand command, FileInfo file)
        {
            command.Parameters.AddWithValue("$path", file.FullName);
            command.Parameters.AddWithValue("$size", file.Length);
            command.Parameters.AddWithValue("$time", file.LastWriteTimeUtc.Ticks);
        }

        public Cursor? Load(FileInfo file)
        {
            if (Unavailable) return null;
            try
            {
                using var cmd = Open().CreateCommand();
                cmd.CommandText = "SELECT data FROM archive_v1 WHERE path=$path AND size=$size AND modified=$time";
                Bind(cmd, file);
                if (cmd.ExecuteScalar() is not byte[] data) return null;
                var s = JsonSerializer.Deserialize(data, ArchiveJson.Default.Snapshot);
                if (s is not { Id: not null, Samples: not null, Windows: not null, Turns: not null, RecordedTurns: not null, Quotas: not null }) return null;
                var cursor = new Cursor {
                    Id = s.Id, Project = s.Project, ProjectPath = s.Path, AccountId = s.Account, Origin = s.Origin,
                    Branch = s.Branch, Created = s.Created, RecordedTurns = s.RecordedTurns, Quotas = s.Quotas
                };
                foreach (var item in s.Samples)
                {
                    var point = item.Point;
                    cursor.Samples[(point.At, item.Cumulative, point.Count.Total, point.IsRecord)] = point;
                }
                foreach (var t in s.Turns) cursor.Turns[(t.Id, t.Type)] = t;
                foreach (var w in s.Windows) cursor.Windows[w.Turn] = (w.At, w.Size);
                Hits++;
                return cursor;
            }
            catch (JsonException) { return null; }
            catch (Exception ex) when (Recoverable(ex)) { Unavailable = true; return null; }
        }

        public void Save(FileInfo file, Cursor c)
        {
            if (Unavailable) return;
            try
            {
                var snapshot = new Snapshot(c.Id, c.Project, c.ProjectPath, c.AccountId, c.Origin, c.Branch, c.Created,
                    c.Samples.Select(x => new Item(x.Key.Item2, x.Value)).ToList(),
                    c.Windows.Select(x => new WindowInfo(x.Key, x.Value.At, x.Value.Size)).ToList(),
                    c.Turns.Values.ToList(), c.RecordedTurns, c.Quotas);
                using var cmd = Open().CreateCommand();
                cmd.CommandText = "INSERT OR REPLACE INTO archive_v1(path,size,modified,data) VALUES($path,$size,$time,$data)";
                Bind(cmd, file);
                cmd.Parameters.AddWithValue("$data", JsonSerializer.SerializeToUtf8Bytes(snapshot, ArchiveJson.Default.Snapshot));
                cmd.ExecuteNonQuery();
                Written++;
            }
            catch (Exception ex) when (Recoverable(ex)) { Unavailable = true; }
        }
        public void Dispose() => db?.Dispose();
    }
}
