using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodexTray;

// WPF also reads this PascalCase schema. File locations stay in the engine.
internal sealed record Preferences(decimal Rate, decimal Fee, bool Auto, Dictionary<string, string> Paths);
[JsonSerializable(typeof(Preferences))]
internal sealed partial class PreferencesJson : JsonSerializerContext { }

internal sealed record SettingsView(decimal Rate, decimal Fee, bool Auto, string PriceStatus, string Error, string ClaudeStatus);

internal sealed class Sources
{
    private readonly string file = Path.Combine(TrayStorage.DirectoryPath, "sources.json");
    private readonly ClientSources reader = new();
    private readonly Dictionary<string, ProviderSnapshot> imports = new();
    private Preferences settings = new(0, 0, false, new());
    private string error = "";
    private byte[]? previous;
    private IReadOnlyList<ProviderSnapshot> clients = [];
    public IEnumerable<ProviderSnapshot> All => clients.Concat(imports.Values);
    public SettingsView View => new(settings.Rate, settings.Fee, settings.Auto, ApiPricing.Status, error, ClaudeQuota.Read());
    public bool Auto => settings.Auto;

    public Sources()
    {
        try
        {
            if (!File.Exists(file)) return;
            previous = File.ReadAllBytes(file);
            var loaded = JsonSerializer.Deserialize(previous, PreferencesJson.Default.Preferences);
            if (loaded is not { Rate: >= 0 and <= 10000, Fee: >= 0 and <= 10000000, Paths: not null }
                || loaded.Paths.Any(p => p.Key is not ("ccusage" or "Tokscale" or "Cursor")
                    || string.IsNullOrEmpty(p.Value) || !Path.IsPathFullyQualified(p.Value)))
                throw new JsonException();
            settings = loaded;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            error = "数据源配置无法读取，已暂停写入以保护原文件";
        }
    }

    public void Scan(CancellationToken ct)
    {
        clients = reader.Read(ct);
        foreach (var (name, path) in settings.Paths)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var source = reader.Import(path);
                if (source.Name != name) throw new InvalidDataException();
                imports[name] = source;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                imports[name] = new(name, "关联报表不可用，请重新选择文件", []);
            }
        }
    }

    private void Save(Preferences next)
    {
        if (error.Length > 0) throw new InvalidDataException(error);
        string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(TrayStorage.DirectoryPath);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(next, PreferencesJson.Default.Preferences);
            File.WriteAllBytes(temp, bytes);
            if (File.Exists(file) ? previous == null || !previous.SequenceEqual(File.ReadAllBytes(file)) : previous != null)
                throw new InvalidDataException("设置在其他窗口中已更改，请重启后再保存");
            File.Move(temp, file, true);
            settings = next;
            previous = bytes;
        }
        finally { File.Delete(temp); }
    }

    public string Configure(JsonElement command)
    {
        if (!command.GetProperty("rate").TryGetDecimal(out decimal rate) || rate is < 0 or > 10000 ||
            !command.GetProperty("fee").TryGetDecimal(out decimal fee) || fee is < 0 or > 10000000)
            throw new InvalidDataException("请检查汇率与订阅月费");
        Save(settings with { Rate = rate, Fee = fee, Auto = command.GetProperty("auto").GetBoolean() });
        return "已应用到费用分析";
    }

    public string Import(string path)
    {
        if (!Path.IsPathFullyQualified(path) || Path.GetExtension(path).ToLowerInvariant() is not (".json" or ".csv"))
            throw new InvalidDataException("请选择 CSV 或 JSON 报表");
        var report = reader.Import(path);
        var paths = new Dictionary<string,string>(settings.Paths) { [report.Name] = path };
        Save(settings with { Paths = paths });
        imports[report.Name] = report;
        return report.Name == "Cursor" ? "已关联 Cursor 用量，刷新时自动重读" : $"已关联 {report.Name}，仅用于对账";
    }

    public string Unlink(string name)
    {
        var paths = new Dictionary<string,string>(settings.Paths);
        if (!paths.Remove(name)) throw new InvalidDataException("找不到关联的报表");
        Save(settings with { Paths = paths });
        imports.Remove(name);
        return $"已取消关联 {name}，原文件保留";
    }

    public string Export(LocalReport local, string period, string path)
    {
        if (!Path.IsPathFullyQualified(path) || Path.GetExtension(path).ToLowerInvariant() is not (".json" or ".csv" or ".prom"))
            throw new InvalidDataException("请选择有效的导出格式");
        if (settings.Paths.Values.Contains(path, StringComparer.OrdinalIgnoreCase) ||
            Path.GetFullPath(path).StartsWith(TrayStorage.DirectoryPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("不能覆盖监控设置或已关联的报表");
        var last = DateOnly.FromDateTime(local.AsOf.LocalDateTime);
        var first = period switch {
            "today" => last, "week" => last.AddDays(-6), "month" => last.AddDays(-29), "all" => DateOnly.MinValue,
            _ => throw new InvalidDataException("请选择有效的时间范围")
        };
        var extra = All.Where(p => !IsReference(p.Name))
            .SelectMany(p => p.Usage.Select(u => UsageEntry.FromProvider(p.Name, u)));
        var entries = local.Ledger.Concat(extra).Where(e => e.Date >= first && e.Date <= last)
            .Select(e => e with { Project = ProjectName(e.Project) }).ToList();
        if (entries.Count == 0) throw new InvalidDataException("当前范围没有可导出的记录");
        UsageExport.Write(path, entries);
        return $"已导出 {entries.Count:N0} 条记录";
    }

    internal static bool IsReference(string source) => source is "ccusage" or "Tokscale";
    internal static string ProjectName(string project) =>
        Path.GetFileName(project.TrimEnd('\\', '/')) is { Length: > 0 } name ? name : "未分类";
}
