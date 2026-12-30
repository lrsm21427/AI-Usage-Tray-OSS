using System.Text.Json;

namespace CodexTray;

// Only the native dialog can construct tab-delimited file commands. A web action
// contains a JSON object on a single line and has no ability to choose a path.
internal sealed class Controls(Sources sources, BalanceService balances, bool offline)
{
    private Task<(bool Ok, string Message)>? balanceQuery;
    private Task<string>? priceQuery;
    private bool balanceRequested, priceRequested, alerts;
    private DateOnly? priceAttempt;
    public List<Notice> Notices { get; } = [];

    public void Schedule(CancellationToken ct)
    {
        if (offline) return;
        if (alerts && balances.Views.Length > 0) balanceQuery ??= balances.RefreshAsync(ct);
        if (sources.Auto && priceAttempt != DateOnly.FromDateTime(DateTime.Today))
            StartPrices(ct);
    }

    private void StartPrices(CancellationToken ct)
    {
        priceAttempt = DateOnly.FromDateTime(DateTime.Today);
        priceQuery ??= ApiPricing.RefreshAsync(ct);
    }

    public void Handle(string line, LocalReport? report, CancellationToken ct)
    {
        string op = "";
        void Reply(bool ok, string message) => Notices.Add(new(op, ok, message));
        try
        {
            if (line.StartsWith("import\t", StringComparison.Ordinal))
            {
                op = "import";
                Reply(true, sources.Import(line[7..]));
                return;
            }
            if (line.StartsWith("export\t", StringComparison.Ordinal))
            {
                op = "export";
                var fields = line.Split('\t');
                if (fields.Length != 3 || report == null) Reply(false, "请等待数据就绪后再导出");
                else Reply(true, sources.Export(report, fields[1], fields[2]));
                return;
            }
            if (!line.StartsWith("action:", StringComparison.Ordinal) || line.Length > 8192) return;
            using var json = JsonDocument.Parse(line.AsMemory(7));
            var args = json.RootElement;
            op = args.Str("op") ?? "";
            switch (op)
            {
                case "alerts":
                    alerts = args.Field("enabled").ValueKind == JsonValueKind.True;
                    if (alerts && !offline && balances.Views.Length > 0) balanceQuery ??= balances.RefreshAsync(ct);
                    break;
                case "settings":
                    Reply(true, sources.Configure(args));
                    if (!offline && sources.Auto && priceAttempt != DateOnly.FromDateTime(DateTime.Today)) StartPrices(ct);
                    break;
                case "syncPrices":
                    if (offline) { Reply(false, "离线模式下无法同步价格"); break; }
                    priceRequested = true;
                    StartPrices(ct);
                    break;
                case "unlink":
                    Reply(true, sources.Unlink(args.Str("name") ?? ""));
                    break;
                case "balanceRefresh":
                    balanceRequested = true;
                    balanceQuery ??= balances.RefreshAsync(ct);
                    break;
                case "balanceAdd" or "balanceRemove":
                    if (balanceQuery != null) { Reply(false, "余额正在刷新，请稍后操作"); break; }
                    var result = op == "balanceAdd" ? balances.Add(args) : balances.Remove(args.Str("id") ?? "");
                    Reply(result.Ok, result.Message);
                    if (result.Ok && op == "balanceAdd" && !offline)
                        balanceQuery = balances.RefreshAsync(ct);
                    break;
                default: Notices.Add(new("", false, "不支持的操作")); break;
            }
        }
        catch (InvalidDataException e) { Reply(false, e.Message); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Reply(false, op is "export" or "import" ? "请检查文件格式、占用情况和读写权限" : "操作失败，请检查输入和本地设置");
        }
    }

    // The engine's single writer sends the new state before the acknowledgement.
    public bool Collect(out bool reprice)
    {
        reprice = false;
        bool changed = false;
        if (balanceQuery is { IsCompleted: true })
        {
            if (balanceRequested)
            {
                var result = balanceQuery.IsCompletedSuccessfully ? balanceQuery.Result : (false, "余额查询失败");
                Notices.Add(new("balanceRefresh", result.Item1, result.Item2));
            }
            balanceRequested = false;
            balanceQuery = null;
            changed = true;
        }
        if (priceQuery is { IsCompleted: true })
        {
            var message = priceQuery.IsCompletedSuccessfully ? priceQuery.Result : "价格同步失败";
            reprice = message == ApiPricing.Status;
            if (priceRequested) Notices.Add(new("syncPrices", reprice, message));
            priceRequested = false;
            priceQuery = null;
            changed = true;
        }
        return changed;
    }
}
