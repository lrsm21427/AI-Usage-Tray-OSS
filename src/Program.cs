using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace CodexTray;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Contains("--claude-status"))
        {
            ClaudeQuota.Capture();
            return;
        }
        using var mutex = new Mutex(true, @"Local\CodexUsageTray.Main.v1", out bool first);
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\CodexUsageTray.Show.v1");
        if (!first) { show.Set(); return; }
        Forms.WindowsFormsSynchronizationContext.AutoInstall = false;
        System.Windows.Controls.ToolTipService.InitialShowDelayProperty.OverrideMetadata(typeof(FrameworkElement), new FrameworkPropertyMetadata(50));
        System.Windows.Controls.ToolTipService.BetweenShowDelayProperty.OverrideMetadata(typeof(FrameworkElement), new FrameworkPropertyMetadata(1000));
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        using var monitor = new MonitorApp();
        var listener = ThreadPool.RegisterWaitForSingleObject(show, (_, _) =>
        {
            if (!app.Dispatcher.HasShutdownStarted) app.Dispatcher.BeginInvoke(monitor.Open);
        }, null, Timeout.Infinite, false);
        app.Startup += (_,_) => monitor.Start(!args.Contains("--tray"));
        try { app.Run(); }
        finally { listener.Unregister(null); }
    }
}

internal sealed class MonitorApp : IDisposable
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string SettingsKey = @"Software\CodexUsageTray";
    private const string AppName = "CodexUsageTray";
    private readonly Dashboard dashboard = new();
    private readonly Forms.ContextMenuStrip menu = new();
    private readonly Forms.NotifyIcon tray;
    private readonly Forms.ToolStripMenuItem refresh, alerts, startup;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMinutes(2) };
    private readonly DispatcherTimer localTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly CancellationTokenSource stopping = new();
    private readonly CodexAccount accountReader = new();
    private readonly LocalUsage local = new();
    private readonly QuotaHistory quotaHistory = new();
    private readonly HashSet<string> notified = new(StringComparer.Ordinal);
    private readonly Icon icon;
    private bool updating, disposed;
    private bool checkingLogs, fullScanPending;
    private int priceRevision;
    private int displayedRevision;
    private string? accountId;

    public MonitorApp()
    {
        icon = new Icon(Path.Combine(AppContext.BaseDirectory, "CodexTray.ico"), Forms.SystemInformation.SmallIconSize);
        menu.BackColor = Color.FromArgb(39,42,48);
        menu.ForeColor = Color.FromArgb(231,234,240);
        menu.Renderer = new Forms.ToolStripProfessionalRenderer(new TrayMenuColors()) { RoundedEdges = false };
        menu.Items.Add("打开用量面板", null, (_,_)=>Open());
        refresh = (Forms.ToolStripMenuItem)menu.Items.Add("立即刷新", null, (_,_)=>_ = RefreshAsync());
        menu.Items.Add(new Forms.ToolStripSeparator());
        alerts = (Forms.ToolStripMenuItem)menu.Items.Add("剩余 ≤ 20% 时提醒", null, (_,_)=>ToggleAlerts());
        startup = (Forms.ToolStripMenuItem)menu.Items.Add("登录 Windows 时启动", null, (_,_)=>ToggleStartup());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("退出", null, (_,_)=>Application.Current.Shutdown());
        try
        {
            using var settings = Registry.CurrentUser.OpenSubKey(SettingsKey);
            alerts.Checked = (settings?.GetValue("Alerts") as int? ?? 1) != 0;
            if (settings?.GetValue("Notified") is string[] saved) notified.UnionWith(saved);
            using var run = Registry.CurrentUser.OpenSubKey(RunKey);
            startup.Checked = string.Equals(run?.GetValue(AppName) as string, StartupCommand(), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (IsSettingsError(ex)) { alerts.Checked = true; }
        tray = new Forms.NotifyIcon { Text="AI Usage Tray · 正在读取用量", Icon=icon, ContextMenuStrip=menu };
        tray.MouseClick += (_,e) => { if (e.Button == Forms.MouseButtons.Left) Open(); };
        tray.BalloonTipClicked += (_,_) => Open();
        dashboard.RefreshRequested += () => _ = RefreshAsync();
        dashboard.Sources.PricingChanged += () => { priceRevision++; _ = RefreshLocalAsync(); };
        timer.Tick += (_,_) => _ = RefreshAsync();
        localTimer.Tick += (_,_) => _ = RefreshLocalAsync();
    }

    public void Open()
    {
        dashboard.Reveal();
        _ = RefreshAsync();
    }
    public void Start(bool open)
    {
        tray.Visible = true;
        if (open) dashboard.Reveal();
        timer.Start();
        localTimer.Start();
        _ = RefreshAsync();
    }

    private Task<LocalReport?> ReadLocalAsync(CancellationToken ct, Account? account = null, bool onlyChanges = false)
    {
        var activeAccount = accountId;
        var openTabs = dashboard.OpenSessionIds;
        var root = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (string.IsNullOrWhiteSpace(root)) root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        return Task.Run(() =>
        {
            lock (local)
            {
                if (account != null) quotaHistory.Update(account, DateTimeOffset.Now);
                var report = local.Read(root, activeAccount, ct, openTabs, onlyChanges);
                if (account != null && report != null && report.Quotas.Count > 0)
                    quotaHistory.Update(account, DateTimeOffset.Now, report.Quotas);
                return report;
            }
        }, ct);
    }

    private async Task RefreshLocalAsync()
    {
        if (fullScanPending || checkingLogs || disposed || !dashboard.IsVisible) return;
        checkingLogs = true;
        var ct = stopping.Token;
        try
        {
            int version = priceRevision;
            var report = await ReadLocalAsync(ct, onlyChanges: version == displayedRevision);
            if (report != null && !fullScanPending && !ct.IsCancellationRequested)
            {
                dashboard.ShowLocal(report, null);
                displayedRevision = version;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Retry on the next tick. */ }
        finally { checkingLogs = false; }
    }

    private async Task RefreshAsync()
    {
        if (updating || disposed) return;
        updating = true; dashboard.Busy(true); refresh.Enabled = false;
        var ct = stopping.Token;
        _ = dashboard.Sources.RefreshAsync(ct);
        _ = dashboard.Balances.RefreshAsync(ct);
        string? accountError = null;
        Account? account = null;
        try
        {
            try { account = await Task.Run(() => accountReader.ReadAsync(ct), ct); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { accountError = "账号请求超时，请检查网络后刷新。"; }
            catch (Exception ex) when (!ct.IsCancellationRequested) { accountError = "账号连接失败 · " + ex.Message; }
            if (ct.IsCancellationRequested) return;
            dashboard.ShowAccount(account, accountError);
            UpdateTray(account);
            accountId = account?.AccountId;
            try
            {
                fullScanPending = true;
                var report = await ReadLocalAsync(ct, account);
                if (!ct.IsCancellationRequested) dashboard.ShowLocal(report, null);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) { dashboard.ShowLocal(null, "本地日志读取失败 · " + ex.Message); }
            finally { fullScanPending = false; }
            if (account != null && !ct.IsCancellationRequested) dashboard.ShowQuotaHistory(quotaHistory);
            if (!ct.IsCancellationRequested)
                dashboard.Status.Text = $"账号检查 {DateTime.Now:HH:mm:ss}    ·    账号每 2 分钟刷新    ·    本机用量每 2 秒检查";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            updating = false;
            if (!ct.IsCancellationRequested) { dashboard.Busy(false); refresh.Enabled = true; }
        }
    }

    private void UpdateTray(Account? account)
    {
        var text = account == null || account.Limits.Count == 0 ? "AI Usage Tray · Codex 额度暂不可用" : "Codex · " + string.Join(" / ",
            account.Limits.OrderBy(l=>l.Remaining).Select(l=>$"{l.Name} 剩 {l.Remaining:0.#}%"));
        tray.Text = text.Length <= 63 ? text : text[..62] + "…";
        if (account == null || account.Limits.Count == 0 || !alerts.Checked) return;

        var current = new HashSet<string>(StringComparer.Ordinal);
        var due = new List<Limit>();
        foreach (var limit in account.Limits.Where(l => l.Remaining <= 20))
        {
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{account.Identity}|{limit.Id}|{limit.Reset?.ToUnixTimeSeconds()}")));
            current.Add(key);
            if (!notified.Contains(key)) due.Add(limit);
        }
        if (current.SetEquals(notified)) return;
        notified.Clear(); notified.UnionWith(current);
        try { using var settings = Registry.CurrentUser.CreateSubKey(SettingsKey); settings.SetValue("Notified", current.ToArray(), RegistryValueKind.MultiString); }
        catch (Exception ex) when (IsSettingsError(ex)) { /* In-memory deduplication remains available. */ }
        if (due.Count > 0)
            tray.ShowBalloonTip(7000, "Codex 额度提醒", string.Join("；", due.Select(l=>$"{l.Name}剩余 {l.Remaining:0.#}%")), Forms.ToolTipIcon.Warning);
    }

    private static string StartupCommand() => "\"" + Environment.ProcessPath + "\" --tray";
    private sealed class TrayMenuColors : Forms.ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Color.FromArgb(39,42,48);
        public override Color ImageMarginGradientBegin => ToolStripDropDownBackground;
        public override Color ImageMarginGradientMiddle => ToolStripDropDownBackground;
        public override Color ImageMarginGradientEnd => ToolStripDropDownBackground;
        public override Color MenuItemSelected => Color.FromArgb(56,75,96);
        public override Color MenuItemBorder => MenuItemSelected;
        public override Color MenuBorder => Color.FromArgb(73,79,92);
        public override Color SeparatorDark => MenuBorder;
        public override Color SeparatorLight => ToolStripDropDownBackground;
        public override Color CheckBackground => Color.FromArgb(104,183,242);
        public override Color CheckSelectedBackground => CheckBackground;
    }
    private static bool IsSettingsError(Exception ex) => ex is IOException or UnauthorizedAccessException or System.Security.SecurityException;
    private void ToggleAlerts()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(SettingsKey);
            key.SetValue("Alerts", alerts.Checked ? 0 : 1);
            alerts.Checked = !alerts.Checked;
        }
        catch (Exception ex) when (IsSettingsError(ex)) { MessageBox.Show(ex.Message, "提醒设置"); }
    }
    private void ToggleStartup()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (startup.Checked) key.DeleteValue(AppName, false);
            else key.SetValue(AppName, StartupCommand());
            startup.Checked = !startup.Checked;
        }
        catch (Exception ex) when (IsSettingsError(ex)) { MessageBox.Show(ex.Message, "登录启动设置"); }
    }

    public void Dispose()
    {
        disposed = true; stopping.Cancel(); timer.Stop(); localTimer.Stop();
        tray.Visible = false; tray.Dispose(); menu.Dispose(); icon.Dispose();
        dashboard.CanClose = true;
        stopping.Dispose();
    }
}
