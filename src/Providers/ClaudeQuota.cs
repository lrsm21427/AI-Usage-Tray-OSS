using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodexTray;

internal static class ClaudeQuota
{
    private static string SnapshotPath => Path.Combine(TrayStorage.DirectoryPath, "claude-quota.json");

    public static string Settings()
    {
        var path = Environment.ProcessPath!.Replace('\\', '/');
        var status = new JsonObject { ["type"] = "command", ["command"] = $"\"{path}\" --claude-status" };
        return new JsonObject { ["statusLine"] = status }.ToJsonString(new JsonSerializerOptions {
            WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
    }

    // Claude Code passes its status line JSON on stdin. Keep only the two quota windows.
    public static void Capture()
    {
        var message = "Claude Code";
        try
        {
            using var input = Console.OpenStandardInput();
            using var doc = JsonDocument.Parse(input);
            var limits = Parse(doc.RootElement.Field("rate_limits"), DateTimeOffset.Now);
            if (limits.Count > 0)
            {
                message += " | " + Format(limits);
                string path = SnapshotPath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(limits, TrayJson.Default.Limits));
                    File.Move(temp, path, true);
                }
                finally { File.Delete(temp); }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { }
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
        output.WriteLine(message);
    }

    internal static List<Limit> Parse(JsonElement quotas, DateTimeOffset now)
    {
        var limits = new List<Limit>();
        foreach (var (slot, name, minutes) in new[] { ("five_hour", "5h", 300), ("seven_day", "7d", 10080) })
        {
            var w = quotas.Field(slot);
            if (w.Num("resets_at") is not (> 0 and <= 253402300799 and long unix) ||
                w.Field("used_percentage") is not { ValueKind: JsonValueKind.Number } raw ||
                !raw.TryGetDouble(out var used) || used is < 0 or > 100) continue;
            var reset = DateTimeOffset.FromUnixTimeSeconds(unix);
            if (reset > now) limits.Add(new("claude/" + slot, name, 100 - used, reset, minutes));
        }
        return limits;
    }

    private static string Format(IEnumerable<Limit> limits) =>
        string.Join(" · ", limits.Select(l => $"{l.Name} 剩余 {l.Remaining:0.#}%"));

    internal static string Read()
    {
        try
        {
            var snapshot = new FileInfo(SnapshotPath);
            if (snapshot.Exists && snapshot.Length <= 4096 &&
                JsonSerializer.Deserialize(File.ReadAllBytes(snapshot.FullName), TrayJson.Default.Limits) is { } data)
            {
                var active = data.Where(l => l?.Reset > DateTimeOffset.Now).ToList();
                if (active.Count > 0)
                    return $"{Format(active)} · 上报 {snapshot.LastWriteTime:MM/dd HH:mm}";
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        return "等待 Claude Code 状态栏上报额度";
    }
}
