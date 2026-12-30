using System.Text;
using System.Text.Json;
using System.Collections.Concurrent;

namespace CodexTray;

internal static class Program
{
    private static async Task<(Account? Account, string Status)> Fetch(CodexAccount client, CancellationToken ct)
    {
        try
        {
            var account = await client.ReadAsync(ct);
            return (account, account.Notice == null ? "账号已同步" : "部分账号数据不可用");
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Third-party CLI errors can include local paths or account details.
            return (null, "未连接 Codex 账号，显示本机记录");
        }
    }

    private static async Task Main(string[] args)
    {
        if (args.Contains("--claude-status")) { ClaudeQuota.Capture(); return; }
        bool once = args.Contains("--once");
        bool web = args.Contains("--web");
        bool offline = Environment.GetEnvironmentVariable("AI_TRAY_OFFLINE") == "1";
        var root = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (string.IsNullOrWhiteSpace(root))
            root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");

        using var stop = new CancellationTokenSource();
        var ct = stop.Token;
        var commands = new BlockingCollection<string>(32);
        // The host owns stdin. EOF also terminates a running app-server query.
        if (!once) new Thread(() =>
        {
            try
            {
                using var reader = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
                while (reader.ReadLine() is string line)
                {
                    if (line == "quit") break;
                    if (line == "refresh" || (web && line.Length <= 32768)) commands.Add(line, ct);
                }
            }
            catch (IOException) { }
            catch (OperationCanceledException) { }
            finally { stop.Cancel(); }
        }) { IsBackground = true }.Start();

        var accountClient = new CodexAccount();
        var sources = new Sources();
        var balances = web ? new BalanceService(TrayStorage.DirectoryPath, offline) : null;
        var controls = balances == null ? null : new Controls(sources, balances, offline);
        var quotas = new QuotaMonitor();
        var usage = new LocalUsage();
        Account? account = null;
        string status = offline ? "离线模式" : "正在同步账号";
        Task<(Account? Account, string Status)>? query = null;
        Quota[] limits = [];
        Snapshot? snapshot = null;
        LocalReport? local = null;
        DateTimeOffset nextSync = DateTimeOffset.MinValue;
        DateTimeOffset nextLocal = DateTimeOffset.MinValue;
        DateTimeOffset lastRequest = DateTimeOffset.MinValue;
        using var output = Console.OpenStandardOutput();
        string? command = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var now = DateTimeOffset.Now;
                bool manual = command == "refresh";
                bool changed = false, receivedAccount = false;
                bool force = now >= nextSync || (manual && (now - lastRequest).TotalSeconds >= 1);
                if (controls != null)
                {
                    if (command is not null && !manual) controls.Handle(command, local, ct);
                    changed = controls.Collect(out bool reprice) || controls.Notices.Count > 0;
                    if (reprice)
                    {
                        nextLocal = DateTimeOffset.MinValue;
                        local = null;
                    }
                }
                if (force)
                {
                    nextSync = now.AddMinutes(2);
                    if (manual) lastRequest = now;
                    if (!offline) query ??= Fetch(accountClient, ct);
                    sources.Scan(ct);
                    if (!once) controls?.Schedule(ct);
                }
                if (query != null && (once || query.IsCompleted))
                {
                    (account, status) = await query;
                    query = null;
                    force = true;
                    receivedAccount = true;
                }
                if (force || now >= nextLocal)
                {
                    var report = usage.Read(root, account?.AccountId, ct, onlyChanges: !force && local != null);
                    if (report != null)
                    {
                        local = report;
                        if (receivedAccount) limits = quotas.Observe(account, report, web && !once);
                        changed = true;
                    }
                    nextLocal = DateTimeOffset.Now.AddSeconds(2);
                }
                if (changed)
                    snapshot = Snapshot.Create(local!, account, quotas.Error ?? status, limits, sources, balances);
                bool live = snapshot!.Tick(DateTimeOffset.Now);
                if (web && live && !changed && !manual)
                {
                    // Repainting the full dashboard on a clock tick disrupts search and active form fields.
                    var rows = snapshot.Sessions.Where(s => s.Turns.FirstOrDefault()?.Started != null)
                        .Select(s => new LiveRow(s.Id, s.Turns[0].Seconds, s.Turns[0].Tps)).ToArray();
                    output.Write(JsonSerializer.SerializeToUtf8Bytes(new TickEvent(rows), WireJson.Default.TickEvent));
                    output.WriteByte((byte)'\n');
                    output.Flush();
                }
                else if (changed || live || manual)
                {
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, WireJson.Default.Snapshot);
                    output.Write(bytes);
                    output.WriteByte((byte)'\n');
                    if (controls != null)
                    {
                        foreach (var notice in controls.Notices)
                        {
                            output.Write(JsonSerializer.SerializeToUtf8Bytes(notice, WireJson.Default.Notice));
                            output.WriteByte((byte)'\n');
                        }
                        controls.Notices.Clear();
                    }
                    output.Flush();
                }
                if (once) break;
                commands.TryTake(out command, 1000, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (IOException) { /* Host closed its output pipe. */ }
        finally { stop.Cancel(); }
    }
}
