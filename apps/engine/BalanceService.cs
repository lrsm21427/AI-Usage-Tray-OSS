using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodexTray;

// The IPC contract deliberately excludes both the secret and the DPAPI payload.
internal sealed record BalanceView(string Id, string Provider, string Alias, decimal Threshold,
    string Amount, string Detail, string Status, bool Low);

// Use the WPF store's PascalCase property names, independently of the web protocol.
[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(List<BalanceAccount>))]
internal sealed partial class BalanceStoreJson : JsonSerializerContext { }

internal sealed class BalanceService
{
    private sealed class Entry(BalanceAccount account)
    {
        public BalanceAccount Account { get; } = account;
        public BalanceView View { get; set; } = new(Guid.NewGuid().ToString("N"), account.Provider,
            PrivateAlias(account.Alias) ? "已隐藏别名" : account.Alias, account.Threshold, "—", "", "未查询", false);
        public long LastQuery { get; set; } = -5000;
    }

    private readonly string file;
    private readonly bool offline;
    private readonly Func<BalanceAccount, CancellationToken, Task<BalanceResult>> query;
    private readonly ConcurrentDictionary<string, long> providerTimes = new();
    private List<Entry> entries = [];
    public BalanceView[] Views => entries.Select(e => e.View).ToArray();
    public string Error { get; private set; } = "";

    public BalanceService(string directory, bool offline,
        Func<BalanceAccount, CancellationToken, Task<BalanceResult>>? query = null)
    {
        file = Path.Combine(directory, "balances.json");
        this.offline = offline || Environment.GetEnvironmentVariable("AI_TRAY_OFFLINE") == "1";
        this.query = query ?? BalanceClient.ReadAsync;
        Reload();
    }

    private static bool Supported(string? provider) =>
        provider is BalanceClient.DeepSeek or BalanceClient.Kimi or BalanceClient.OpenRouter;

    private static bool PrivateAlias(string alias) => Path.IsPathRooted(alias.Trim()) ||
        alias.StartsWith("sk-", StringComparison.OrdinalIgnoreCase) || alias.Any(char.IsControl);

    private void Reload()
    {
        try
        {
            List<BalanceAccount> saved;
            try
            {
                using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                saved = JsonSerializer.Deserialize(stream, BalanceStoreJson.Default.ListBalanceAccount)
                    ?? throw new JsonException();
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { saved = []; }

            if (saved.Any(a => a == null || !Supported(a.Provider) || string.IsNullOrWhiteSpace(a.Alias) ||
                    string.IsNullOrWhiteSpace(a.ProtectedKey) || a.Threshold < 0))
                throw new JsonException();
            var existing = entries.ToDictionary(e => e.Account);
            entries = saved.Distinct().Select(a => existing.TryGetValue(a, out var old) ? old : new Entry(a)).ToList();
            Error = "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            Error = "余额账号配置无法读取，已暂停写入。请检查配置后刷新。";
        }
    }

    private (bool Ok, string Message) Save(List<Entry> next, string success)
    {
        // WPF also stages writes in balances.json.tmp. Take it exclusively, then check
        // for a concurrent change before replacing anything. Only our own file is removed.
        string temp = file + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var previous = entries;
            using var writer = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.Delete);
            bool committed = false;
            try
            {
                Reload();
                if (Error.Length > 0) return (false, Error);
                if (!previous.SequenceEqual(entries)) return (false, "余额账号已在其他窗口更改，列表已更新，请重试。");
                JsonSerializer.Serialize(writer, next.Select(e => e.Account).ToList(), BalanceStoreJson.Default.ListBalanceAccount);
                writer.Flush(true);
                File.Move(temp, file, true);
                committed = true;
            }
            finally { if (!committed) File.Delete(temp); }
            entries = next;
            return (true, success);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return (false, "无法保存余额账号，请检查写入权限或稍后重试。");
        }
    }

    public (bool Ok, string Message) Add(JsonElement command)
    {
        if (Error.Length > 0) return (false, Error);
        if (command.ValueKind != JsonValueKind.Object) return (false, "账号信息无效。");
        string Field(string name) => command.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString()!.Trim() : "";
        string provider = Field("provider"), alias = Field("alias"), key = Field("key");
        if (!Supported(provider)) return (false, "请选择支持的余额平台。");
        if (alias.Length == 0) alias = provider;
        if (key.Length is 0 or > 2048 || key.Any(c => c < 33 || c > 126)) return (false, "请输入有效的 API Key。");
        if (alias.Length > 30 || PrivateAlias(alias) || alias.Contains(key, StringComparison.Ordinal))
            return (false, "请使用不含路径或密钥的账号别名，最多 30 个字符。");
        if (!command.TryGetProperty("threshold", out var n) || n.ValueKind != JsonValueKind.Number ||
            !n.TryGetDecimal(out var threshold) || threshold < 0)
            return (false, "低余额阈值需为非负金额。");
        if (entries.Any(e => e.Account.Provider == provider && e.Account.Alias.Equals(alias, StringComparison.OrdinalIgnoreCase)))
            return (false, "该平台已使用此别名，请输入其他名称。");
        try
        {
            var account = BalanceAccount.Create(provider, alias, key, threshold);
            return Save([.. entries, new Entry(account)], "余额账号已保存。");
        }
        catch (CryptographicException) { return (false, "无法使用当前 Windows 用户加密密钥。"); }
    }

    public (bool Ok, string Message) Remove(string id)
    {
        if (Error.Length > 0) return (false, Error);
        var next = entries.Where(e => e.View.Id != id).ToList();
        return next.Count == entries.Count ? (false, "没有找到该余额账号。") : Save(next, "已移除余额账号。");
    }

    public async Task<(bool Ok, string Message)> RefreshAsync(CancellationToken ct)
    {
        Reload();
        if (Error.Length > 0) return (false, Error);
        if (offline) return (false, "离线模式下无法查询 API 余额。");
        if (entries.Count == 0) return (true, "尚未添加余额账号。");
        var due = entries.Where(e => Environment.TickCount64 - e.LastQuery >= 5000).ToArray();
        if (due.Length == 0) return (false, "余额刚刚刷新，请稍后再试。");

        var errors = await Task.WhenAll(due.GroupBy(e => e.Account.Provider)
            .Select(group => RefreshProvider(group, ct)));
        return errors.Sum() == 0 ? (true, "余额已刷新。") : (false, $"{errors.Sum()} 个账号余额查询失败。");
    }

    private async Task<int> RefreshProvider(IGrouping<string, Entry> group, CancellationToken ct)
    {
        int errors = 0;
        foreach (var entry in group)
        {
            ct.ThrowIfCancellationRequested();
            var provider = entry.Account.Provider;
            if (providerTimes.TryGetValue(provider, out var last))
            {
                long delay = last + 1000 - Environment.TickCount64;
                if (delay > 0) await Task.Delay((int)delay, ct);
            }
            providerTimes[provider] = entry.LastQuery = Environment.TickCount64;
            try
            {
                var result = await query(entry.Account, ct);
                entry.View = entry.View with { Amount = result.Amount, Detail = result.Breakdown, Low = result.Low,
                    Status = (result.Low ? "低余额 · " : "") + DateTime.Now.ToString("HH:mm:ss") };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e)
            {
                errors++;
                string reason = e switch
                {
                    HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => "密钥无效或缺少余额查询权限",
                    HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => "请求频率受限，稍后重试",
                    HttpRequestException or IOException or OperationCanceledException => "连接失败，请稍后重试",
                    CryptographicException or FormatException => "密钥读取失败，请移除后重新添加",
                    _ => "平台返回的余额数据不完整"
                };
                entry.View = entry.View with { Amount = "—", Detail = reason, Low = false, Status = "查询失败" };
            }
        }
        return errors;
    }
}
