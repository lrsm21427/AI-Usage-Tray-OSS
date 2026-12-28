using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace CodexTray;

public partial class SourcesPanel : UserControl
{
    private sealed record Preferences(decimal Rate, decimal Fee, bool Auto, Dictionary<string,string> Paths);
    private readonly string settingsFile = Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "CodexUsageTray", "sources.json");
    private Preferences settings = new(0, 0, false, new());
    private readonly ClientSources reader = new();
    private IReadOnlyList<ProviderSnapshot> local = Array.Empty<ProviderSnapshot>();
    private readonly Dictionary<string, ProviderSnapshot> reports = new();
    private DateTime lastAttempt;
    private string codexInfo = "正在读取…";
    private bool scanning;
    private CancellationToken stopping;
    internal event Action<IReadOnlyList<ProviderSnapshot>, decimal, decimal>? SourcesChanged;
    internal event Action<string>? ViewRequested;
    internal event Action? PricingChanged;

    public SourcesPanel()
    {
        InitializeComponent();
        try
        {
            if (File.Exists(settingsFile))
            {
                var stored = JsonSerializer.Deserialize<Preferences>(File.ReadAllBytes(settingsFile));
                if (stored is not { Paths: not null, Rate: >= 0 and <= 10000, Fee: >= 0 and <= 10000000 })
                    throw new JsonException();
                settings = stored;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Notice.Text = "无法读取数据源设置";
        }
        if (settings.Rate > 0) Rate.Text = settings.Rate.ToString(CultureInfo.InvariantCulture);
        if (settings.Fee > 0) Fee.Text = settings.Fee.ToString(CultureInfo.InvariantCulture);
        Auto.IsChecked = settings.Auto;
        PriceStatus.Text = ApiPricing.Status;
        ClaudeStatus.Text = ClaudeQuota.Read();
    }

    private bool Save(Preferences next)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(settingsFile)!);
            File.WriteAllBytes(settingsFile + ".tmp", JsonSerializer.SerializeToUtf8Bytes(next));
            File.Move(settingsFile + ".tmp", settingsFile, true);
            settings = next;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SettingStatus.Text = "保存失败，请检查本地目录权限";
            return false;
        }
    }

    internal void ShowCodex(LocalReport? report)
    {
        Cache.Text = report?.CacheStatus ?? "";
        codexInfo = report == null ? "日志读取失败" : $"本机 · {report.Ledger.Count:N0} 条记录";
        DrawRows();
    }

    private void DrawRows()
    {
        Clients.Children.Clear();
        Imports.Children.Clear();
        void Add(StackPanel panel, string name, string status, bool ready, bool removable)
        {
            var row = new DockPanel { Margin = new Thickness(0,4,0,2) };
            if (removable)
            {
                var remove = new Button { Content="取消关联", Padding=new Thickness(8,2,8,2), Margin=new Thickness(6,0,0,0) };
                remove.Click += (_,_) =>
                {
                    var paths = new Dictionary<string,string>(settings.Paths);
                    paths.Remove(name);
                    if (!Save(settings with { Paths = paths })) return;
                    reports.Remove(name);
                    Notice.Text = "";
                    Notify();
                };
                DockPanel.SetDock(remove, Dock.Right);
                row.Children.Add(remove);
            }
            if (ready)
            {
                var view = new Button { Content="查看费用", Padding=new Thickness(8,2,8,2), Foreground=MonitorPalette.Cyan };
                view.Click += (_,_) => ViewRequested?.Invoke(name);
                DockPanel.SetDock(view, Dock.Right);
                row.Children.Add(view);
            }
            row.Children.Add(new TextBlock { Text=name, Width=150, FontWeight=FontWeights.SemiBold });
            row.Children.Add(new TextBlock { Text=status, TextTrimming=TextTrimming.CharacterEllipsis,
                ToolTip=removable ? settings.Paths[name] : status, Foreground=MonitorPalette.Muted });
            panel.Children.Add(row);
        }
        Add(Clients, "Codex", codexInfo, true, false);
        foreach (var provider in local) Add(Clients, provider.Name, provider.Status, provider.Usage.Count > 0, false);
        foreach (var name in settings.Paths.Keys)
        {
            var result = reports.GetValueOrDefault(name);
            Add(Imports, name, result?.Status ?? "无法读取，请重新关联文件", result?.Usage.Count > 0, true);
        }
    }

    private void Notify()
    {
        DrawRows();
        SourcesChanged?.Invoke(local.Concat(reports.Values).ToList(), settings.Rate, settings.Fee);
    }

    internal async Task RefreshAsync(CancellationToken ct)
    {
        stopping = ct;
        if (scanning) return;
        scanning = true;
        ClaudeStatus.Text = ClaudeQuota.Read();
        Scan.IsEnabled = ImportButton.IsEnabled = false;
        var paths = settings.Paths;
        try
        {
            var result = await Task.Run(() =>
            {
                var clients = reader.Read(ct);
                var imported = new Dictionary<string,ProviderSnapshot>();
                foreach (var (name,path) in paths)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var data = reader.Import(path);
                        if (data.Name == name) imported[name] = data;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException) { /* Per-file status in DrawRows. */ }
                }
                return (clients, imported);
            },ct);
            if (ct.IsCancellationRequested) return;
            local = result.clients;
            reports.Clear();
            foreach (var (name, data) in result.imported)
                if (settings.Paths.ContainsKey(name)) reports[name] = data;
            Notify();
            if (settings.Auto && lastAttempt.Date != DateTime.Today) await SyncPrices();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception) { Notice.Text = "客户端读取失败，请检查日志格式后重新扫描"; }
        finally
        {
            scanning = false;
            Scan.IsEnabled = ImportButton.IsEnabled = true;
        }
    }

    private async void ScanClick(object sender, RoutedEventArgs e) => await RefreshAsync(stopping);

    private void CopyClaude(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(ClaudeQuota.Settings());
            ClaudeStatus.Text = "已复制。将 statusLine 合并到 Claude Code 的 settings.json，首次响应后可查看支持的额度窗口。";
        }
        catch (System.Runtime.InteropServices.COMException) { Notice.Text = "剪贴板暂时被占用，请重试"; }
    }

    private async void ImportClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "用量报表|*.csv;*.json", CheckFileExists=true };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        string path = dialog.FileName;
        if (scanning) return;
        scanning = true;
        Scan.IsEnabled = ImportButton.IsEnabled = false;
        try
        {
            var data = await Task.Run(() => reader.Import(path));
            if (data.Usage.Count == 0) { Notice.Text = "文件没有可用的用量明细"; return; }
            var paths = new Dictionary<string,string>(settings.Paths) { [data.Name] = path };
            if (!Save(settings with { Paths=paths })) return;
            reports[data.Name] = data;
            Notice.Text = data.Name is "ccusage" or "Tokscale" ? "已关联独立对账报表，避免重复计入总额" : "";
            Notify();
            ViewRequested?.Invoke(data.Name);
        }
        catch (InvalidDataException ex) { Notice.Text = ex.Message; }
        catch (Exception) { Notice.Text = "导入失败，请检查文件权限与报表格式"; }
        finally
        {
            scanning = false;
            Scan.IsEnabled = ImportButton.IsEnabled = true;
        }
    }

    private void SaveClick(object sender, RoutedEventArgs e)
    {
        static bool Parse(string text, decimal max, out decimal value)
        {
            value = 0;
            return string.IsNullOrWhiteSpace(text) || (decimal.TryParse(text.Trim(), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out value) && value > 0 && value <= max);
        }
        if (!Parse(Rate.Text, 10000, out var rate) || !Parse(Fee.Text, 10000000, out var fee))
        {
            SettingStatus.Text = "请输入有效正数，留空可关闭对应功能";
            return;
        }
        if (!Save(settings with { Rate=rate, Fee=fee })) return;
        SettingStatus.Text = "已应用到费用分析";
        Notify();
    }

    private async void SyncClick(object sender, RoutedEventArgs e) => await SyncPrices();
    private async void AutoClick(object sender, RoutedEventArgs e)
    {
        if (!Save(settings with { Auto=Auto.IsChecked == true })) Auto.IsChecked = settings.Auto;
        else if (settings.Auto) await SyncPrices();
    }

    private async Task SyncPrices()
    {
        if (!Sync.IsEnabled) return;
        lastAttempt = DateTime.Now;
        Sync.IsEnabled = false;
        PriceStatus.Text = "正在同步 models.dev…";
        try
        {
            PriceStatus.Text = await ApiPricing.RefreshAsync(stopping);
            if (PriceStatus.Text == ApiPricing.Status)
            {
                Notify();
                PricingChanged?.Invoke();
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        finally { Sync.IsEnabled = true; }
    }
}
