using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace CodexTray;

internal static class Json
{
    public static JsonElement Field(this JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) ? field : default;
    public static string? Str(this JsonElement value, string key) =>
        value.Field(key) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;
    public static long? Num(this JsonElement value, string key) =>
        value.Field(key) is { ValueKind: JsonValueKind.Number } field && field.TryGetInt64(out var n) ? n : null;
}

internal sealed record Limit(string Id, string Name, double Remaining, DateTimeOffset? Reset, long? Minutes = null);
internal sealed record Account(string Plan, string Identity, string? AccountId, List<Limit> Limits,
    long? Lifetime, long? Peak, Dictionary<DateOnly, long> Days, string? Notice);

internal sealed class CodexAccount
{
    private string? binary;

    private static async Task<string> FindBinary(CancellationToken ct)
    {
        foreach (string directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        {
            string dir = directory.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(dir)) continue;
            string path = Path.Combine(dir, "codex.exe");
            if (File.Exists(path)) return path;
        }
        // Explorer may not inherit the Codex desktop process's PATH.
        var lookup = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
        };
        lookup.ArgumentList.Add("-NoProfile");
        lookup.ArgumentList.Add("-NonInteractive");
        lookup.ArgumentList.Add("-Command");
        lookup.ArgumentList.Add("[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false); (Get-AppxPackage -Name OpenAI.Codex | Select-Object -First 1).InstallLocation");
        lookup.StandardOutputEncoding = Encoding.UTF8;
        using var resolver = Process.Start(lookup)!;
        using var cleanup = ct.Register(() => Stop(resolver));
        string location = (await resolver.StandardOutput.ReadToEndAsync(ct)).Trim();
        await resolver.WaitForExitAsync(ct);
        if (Path.IsPathFullyQualified(location))
        {
            var path = Path.Combine(location, "app", "resources", "codex.exe");
            if (File.Exists(path)) return path;
        }
        throw new InvalidOperationException("找不到 Codex。请安装 Codex 桌面版，或将 codex.exe 加入 PATH。");
    }

    private static void Stop(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    public async Task<Account> ReadAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        if (binary == null || !File.Exists(binary)) binary = await FindBinary(token);
        var start = new ProcessStartInfo(binary, "app-server --stdio")
        {
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        };
        using var p = Process.Start(start)!;
        using var cleanup = token.Register(() => Stop(p));
        p.BeginErrorReadLine();
        int requestId = 0;
        async Task Send(JsonObject message)
        {
            await p.StandardInput.WriteLineAsync(message.ToJsonString().AsMemory(), token);
            await p.StandardInput.FlushAsync(token);
        }
        async Task<JsonElement> Call(string method, JsonObject? args = null)
        {
            int id = ++requestId;
            await Send(new JsonObject { ["id"] = id, ["method"] = method, ["params"] = args ?? new JsonObject() });
            while (await p.StandardOutput.ReadLineAsync(token) is string line)
            {
                using var doc = JsonDocument.Parse(line);
                var msg = doc.RootElement;
                if (msg.Num("id") != id) continue;
                if (msg.Field("error").ValueKind == JsonValueKind.Object)
                    throw new RpcException(msg.Field("error").Str("message") ?? method);
                return msg.Field("result").Clone();
            }
            throw new IOException("Codex 连接已关闭，请重新刷新。");
        }

        try
        {
            await Call("initialize", new JsonObject {
                ["clientInfo"] = new JsonObject { ["name"] = "codex_usage_tray", ["title"] = "Codex Usage Tray", ["version"] = "1.0.0" },
                ["capabilities"] = new JsonObject { ["experimentalApi"] = true }
            });
            await Send(new JsonObject { ["method"] = "initialized", ["params"] = new JsonObject() });
            var profile = (await Call("account/read")).Field("account");
            if (profile.Str("type") != "chatgpt") throw new InvalidOperationException("请在 Codex 桌面端登录 ChatGPT 账号，然后刷新。");
            List<string> issues = new();
            JsonElement quota = default, usage = default;
            try { quota = await Call("account/rateLimits/read"); }
            catch (RpcException ex) { issues.Add("额度读取失败 · " + ex.Message); }
            try { usage = await Call("account/usage/read"); }
            catch (RpcException ex) { issues.Add("账号用量读取失败 · " + ex.Message); }
            var summary = usage.Field("summary");
            var days = new Dictionary<DateOnly, long>();
            if (usage.Field("dailyUsageBuckets") is { ValueKind: JsonValueKind.Array } buckets)
                foreach (var day in buckets.EnumerateArray())
                    if (DateOnly.TryParseExact(day.Str("startDate"), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var date) && day.Num("tokens") is long count) days[date] = count;
            var accountId = quota.Str("accountId");
            return new Account(profile.Str("planType")?.ToUpperInvariant() ?? "ChatGPT", accountId ?? profile.Str("email") ?? "",
                accountId, ParseLimits(quota), summary.Num("lifetimeTokens"), summary.Num("peakDailyTokens"), days,
                issues.Count == 0 ? null : string.Join("   ", issues));
        }
        finally
        {
            p.StandardInput.Close();
            if (!p.HasExited && !p.WaitForExit(750)) Stop(p);
        }
    }

    internal static List<Limit> ParseLimits(JsonElement result)
    {
        var limits = new List<Limit>();
        void Add(JsonElement bucket, string id)
        {
            foreach (string slot in new[] { "primary", "secondary" })
            {
                var window = bucket.Field(slot);
                if (window.Field("usedPercent") is not { ValueKind: JsonValueKind.Number } percent ||
                    !percent.TryGetDouble(out var used)) continue;
                long? minutes = window.Num("windowDurationMins");
                string length = minutes switch
                {
                    > 0 when minutes % 1440 == 0 => $"{minutes / 1440} 天",
                    > 0 when minutes % 60 == 0 => $"{minutes / 60} 小时",
                    > 0 => $"{minutes} 分钟",
                    _ => slot == "primary" ? "主窗口" : "次窗口"
                };
                string label = id == "codex" ? length : (bucket.Str("limitName") ?? id) + " · " + length;
                var reset = window.Num("resetsAt");
                limits.Add(new Limit(id + "/" + slot, label, Math.Clamp(100 - used, 0, 100),
                    reset is >= 0 and <= 253402300799 ? DateTimeOffset.FromUnixTimeSeconds(reset.Value) : null, minutes));
            }
        }
        if (result.Field("rateLimitsByLimitId") is { ValueKind: JsonValueKind.Object } map)
            foreach (var bucket in map.EnumerateObject()) Add(bucket.Value, bucket.Name);
        var fallback = result.Field("rateLimits");
        var fallbackId = fallback.Str("limitId") ?? "codex";
        if (!limits.Any(l => l.Id.StartsWith(fallbackId + "/", StringComparison.Ordinal))) Add(fallback, fallbackId);
        return limits;
    }

    private sealed class RpcException(string message) : Exception(message);
}
