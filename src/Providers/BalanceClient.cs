using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CodexTray;

internal sealed record BalanceAccount(string Provider, string Alias, string ProtectedKey, decimal Threshold)
{
    public static BalanceAccount Create(string provider, string alias, string key, decimal threshold)
    {
        var bytes = Encoding.UTF8.GetBytes(key);
        try
        {
            var encrypted = ProtectedData.Protect(bytes, Encoding.UTF8.GetBytes(provider), DataProtectionScope.CurrentUser);
            return new(provider, alias, Convert.ToBase64String(encrypted), threshold);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public string ReadKey()
    {
        var bytes = ProtectedData.Unprotect(Convert.FromBase64String(ProtectedKey),
            Encoding.UTF8.GetBytes(Provider), DataProtectionScope.CurrentUser);
        try { return Encoding.UTF8.GetString(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}

internal sealed record BalanceResult(string Amount, string Breakdown, bool Low);

internal static class BalanceClient
{
    public const string DeepSeek = "DeepSeek";
    public const string Kimi = "Kimi 中国";
    public const string OpenRouter = "OpenRouter";

    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    }) { Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 256 * 1024 };

    public static async Task<BalanceResult> ReadAsync(BalanceAccount account, CancellationToken ct)
    {
        var url = account.Provider switch
        {
            DeepSeek => "https://api.deepseek.com/user/balance",
            Kimi => "https://api.moonshot.cn/v1/users/me/balance",
            OpenRouter => "https://openrouter.ai/api/v1/credits",
            _ => throw new InvalidDataException()
        };
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.ReadKey());
        using var response = await Client.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
        return Parse(account, json.RootElement);
    }

    internal static BalanceResult Parse(BalanceAccount account, JsonElement root)
    {
        static decimal Number(JsonElement element, string field)
        {
            var value = element.GetProperty(field);
            if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number)) return number;
            if (value.ValueKind == JsonValueKind.String &&
                decimal.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number)) return number;
            throw new InvalidDataException();
        }

        static string Money(decimal n) => n.ToString("#,##0.00####", CultureInfo.InvariantCulture);

        if (account.Provider == DeepSeek)
        {
            var amounts = new List<string>();
            var details = new List<string>();
            bool low = true;
            foreach (var info in root.GetProperty("balance_infos").EnumerateArray())
            {
                string unit = info.GetProperty("currency").GetString() switch
                {
                    "USD" => "$",
                    "CNY" => "¥",
                    _ => throw new InvalidDataException()
                };
                decimal total = Number(info, "total_balance");
                low &= total <= account.Threshold;
                amounts.Add(unit + Money(total));
                details.Add($"充值 {unit}{Money(Number(info, "topped_up_balance"))}　赠送 {unit}{Money(Number(info, "granted_balance"))}");
            }
            if (amounts.Count == 0) throw new InvalidDataException();
            return new(string.Join(" / ", amounts), string.Join(" · ", details), low || !root.GetProperty("is_available").GetBoolean());
        }

        var data = root.GetProperty("data");
        if (account.Provider == Kimi)
        {
            var balance = Number(data, "available_balance");
            return new("¥" + Money(balance),
                $"现金 ¥{Money(Number(data, "cash_balance"))}　代金券 ¥{Money(Number(data, "voucher_balance"))}",
                balance <= account.Threshold);
        }
        if (account.Provider != OpenRouter) throw new InvalidDataException();
        var bought = Number(data, "total_credits");
        var used = Number(data, "total_usage");
        string detail = $"已购 ${Money(bought)}　已用 ${Money(used)}";
        if (data.TryGetProperty("grant_credits", out _) && data.TryGetProperty("grant_usage", out _))
            detail += $"　另有赠额 ${Money(Number(data, "grant_credits") - Number(data, "grant_usage"))}";
        return new("$" + Money(bought - used), detail, bought - used <= account.Threshold);
    }
}
