using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CodexTray;

internal static partial class ApiPricing
{
    private const int MaxCatalogBytes = 32 * 1024 * 1024;
    private static string CachePath => Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "CodexUsageTray", "models-dev.json");

    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.All
    })
    {
        Timeout = TimeSpan.FromSeconds(25),
        MaxResponseContentBufferSize = MaxCatalogBytes,
        DefaultRequestHeaders = { { "User-Agent", "AIUsageTray/1.1 (Windows)" } }
    };
    private static readonly SemaphoreSlim Sync = new(1, 1);

    internal static async Task<string> RefreshAsync(CancellationToken ct)
    {
        if (!await Sync.WaitAsync(0, ct).ConfigureAwait(false)) return "价格同步中";
        try
        {
            using var response = await Client.GetAsync("https://models.dev/api.json", ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            var updated = Parse(bytes, DateTime.Now);
            Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
            string temp = CachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temp, bytes, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                File.Move(temp, CachePath, true);
                current = updated;
            }
            finally { File.Delete(temp); }
            return updated.Status;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return "同步超时，继续使用原价格";
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException
            or JsonException or InvalidDataException)
        {
            return "同步失败，继续使用原价格";
        }
        finally { Sync.Release(); }
    }

    private static Catalog LoadCatalog()
    {
        var cache = new FileInfo(CachePath);
        try
        {
            if (cache.Exists && cache.Length <= MaxCatalogBytes)
                return Parse(File.ReadAllBytes(cache.FullName), cache.LastWriteTime);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            // A broken or unreadable catalog must not prevent the dashboard from starting.
        }
        var models = BuiltIns();
        string label = $"内置价格 · {models.Count} 个模型";
        AddQualifiedIds(models);
        return new(models, label);
    }

    private static void AddQualifiedIds(Dictionary<string, Tariff> models)
    {
        foreach (var id in new List<string>(models.Keys))
        {
            string provider = id.StartsWith("claude-", StringComparison.Ordinal) ? "anthropic" :
                id.StartsWith("gemini-", StringComparison.Ordinal) ? "google" : "openai";
            models.Add(provider + "/" + id, models[id]);
        }
    }

    private static Catalog Parse(byte[] bytes, DateTime savedAt)
    {
        using var doc = JsonDocument.Parse(bytes);
        var rates = BuiltIns();
        AddQualifiedIds(rates);
        int count = 0;
        foreach (string provider in new[] { "openai", "anthropic", "google", "deepseek", "moonshotai",
                     "zai", "xai", "alibaba", "mistral", "minimax", "openrouter", "github-copilot" })
        {
            var models = doc.RootElement.Field(provider).Field("models");
            int before = count;
            if (models.ValueKind == JsonValueKind.Object)
            {
                foreach (var item in models.EnumerateObject())
                {
                    string id = item.Name;
                    if (id.Length is 0 or > 256 || item.Value.Str("id") != id ||
                        ReadTariff(item.Value.Field("cost")) is not {} tariff) continue;
                    var key = provider + "/" + id;
                    if (rates.TryGetValue(key, out var trusted))
                    {
                        // Never drop known tiers or cache rates when a catalog entry is incomplete.
                        if (trusted.Tiers.Length > tariff.Tiers.Length ||
                            (trusted.Base.Read != null && tariff.Base.Read == null) ||
                            (trusted.Base.Write != null && tariff.Base.Write == null)) continue;
                    }
                    rates[key] = tariff;
                    // A bare model ID is a direct-provider price. Gateways need an explicit prefix.
                    if (provider is not ("openrouter" or "github-copilot") && !id.Contains('/'))
                    {
                        if (trusted != null || !rates.ContainsKey(id)) rates[id] = tariff;
                    }
                    count++;
                }
            }
            if (before == count && provider is "openai" or "anthropic" or "google")
                throw new InvalidDataException("Incomplete price catalog");
        }
        return new(rates, $"models.dev · {count} 条价格 · {savedAt:MM-dd HH:mm}");
    }

    // The stable models.dev feed includes a legacy context_over_200k alias for other thresholds
    // too. Only the explicit tier size can distinguish 100k, 200k and 272k contexts.
    private static Tariff? ReadTariff(JsonElement cost)
    {
        if (ReadRate(cost) is not {} standard) return null;
        var tiers = cost.Field("tiers");
        if (tiers.ValueKind == JsonValueKind.Undefined)
            return cost.Field("context_over_200k").ValueKind == JsonValueKind.Undefined ? new(standard) : null;
        if (tiers.ValueKind != JsonValueKind.Array) return null;
        var bands = new List<Tier>();
        foreach (var row in tiers.EnumerateArray())
        {
            var tier = row.Field("tier");
            if (tier.Str("type") != "context" || tier.Num("size") is not (> 0 and long threshold) ||
                ReadRate(row) is not {} rate) return null;
            bands.Add(new(threshold, rate));
        }
        bands.Sort((a, b) => a.Above.CompareTo(b.Above));
        return new(standard, bands.ToArray());
    }

    private static Rate? ReadRate(JsonElement cost)
    {
        decimal? Price(string name)
        {
            var field = cost.Field(name);
            return field.ValueKind == JsonValueKind.Number && field.TryGetDecimal(out decimal value) &&
                value is >= 0 and <= 1_000_000 ? value : null;
        }
        if (Price("input") is not decimal input || Price("output") is not decimal output ||
            (input == 0 && output == 0) || (Price("reasoning") is decimal reasoning && reasoning != output))
            return null;
        return new(input, Price("cache_read"), output, Price("cache_write"));
    }
}
