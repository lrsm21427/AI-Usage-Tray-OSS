using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace CodexTray;

public partial class BalancePanel : UserControl
{
    private readonly string file;
    private readonly Func<BalanceAccount, CancellationToken, Task<BalanceResult>> query;
    private readonly Dictionary<BalanceAccount, (TextBlock Amount, TextBlock Detail, TextBlock Status)> rows = new();
    private readonly HashSet<BalanceAccount> pending = new();

    public BalancePanel() : this(Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "CodexUsageTray", "balances.json"), BalanceClient.ReadAsync) { }

    internal BalancePanel(string path, Func<BalanceAccount, CancellationToken, Task<BalanceResult>> query)
    {
        InitializeComponent();
        // A pasted key belongs only to the selected endpoint.
        Providers.AddHandler(RadioButton.CheckedEvent, new RoutedEventHandler((_, _) => Key.Clear()));
        file = path;
        this.query = query;
        try
        {
            var saved = File.Exists(path)
                ? JsonSerializer.Deserialize<List<BalanceAccount>>(File.ReadAllBytes(path)) ?? throw new JsonException()
                : new List<BalanceAccount>();
            if (saved.Any(a => a == null || string.IsNullOrWhiteSpace(a.Provider) ||
                               string.IsNullOrWhiteSpace(a.ProtectedKey) || string.IsNullOrWhiteSpace(a.Alias)))
                throw new JsonException();
            foreach (var account in saved.Distinct()) AddRow(account);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            ShowError("无法读取已保存的余额账号，请检查 " + file);
            Add.IsEnabled = false;
        }
        UpdateButtons();
    }

    private void ShowError(string message)
    {
        Error.Text = message;
        Error.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateButtons()
    {
        Empty.Visibility = rows.Count == 0 && Editor.Visibility != Visibility.Visible && Add.IsEnabled
            ? Visibility.Visible : Visibility.Collapsed;
        Refresh.IsEnabled = rows.Count > 0 && pending.Count == 0;
    }

    private void AddClick(object sender, RoutedEventArgs e)
    {
        Editor.Visibility = Visibility.Visible;
        Add.IsEnabled = false;
        UpdateButtons();
        Alias.Focus();
    }

    private void CancelClick(object sender, RoutedEventArgs e)
    {
        Key.Clear();
        Alias.Clear();
        Threshold.Text = "5";
        Editor.Visibility = Visibility.Collapsed;
        Add.IsEnabled = true;
        ShowError("");
        UpdateButtons();
    }

    private bool SaveAccounts(IEnumerable<BalanceAccount> next)
    {
        var temp = file + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(next));
            File.Move(temp, file, true);
            ShowError("");
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ShowError("无法保存账号，请检查本地文件写入权限。");
            return false;
        }
    }

    private async void SaveClick(object sender, RoutedEventArgs e)
    {
        string provider = DeepSeek.IsChecked == true ? BalanceClient.DeepSeek :
            Kimi.IsChecked == true ? BalanceClient.Kimi : BalanceClient.OpenRouter;
        string alias = Alias.Text.Trim();
        if (alias.Length == 0) alias = provider;
        if (rows.Keys.Any(a => a.Provider == provider && string.Equals(a.Alias, alias, StringComparison.OrdinalIgnoreCase)))
        {
            ShowError("该平台已使用此别名，请输入其他名称。");
            return;
        }
        string key = Key.Password.Trim();
        if (key.Length == 0 || key.Any(c => c < 33 || c > 126))
        {
            ShowError("请输入有效的 API Key。");
            return;
        }
        if (!decimal.TryParse(Threshold.Text.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture,
                out var threshold) || threshold < 0)
        {
            ShowError("阈值需为非负金额，单位与余额币种相同。");
            return;
        }
        BalanceAccount account;
        try { account = BalanceAccount.Create(provider, alias, key, threshold); }
        catch (CryptographicException) { ShowError("无法使用当前 Windows 用户加密密钥。"); return; }
        if (!SaveAccounts(rows.Keys.Append(account))) return;
        AddRow(account);
        CancelClick(sender, e);
        await RefreshAccount(account, CancellationToken.None);
    }

    private void AddRow(BalanceAccount account)
    {
        var row = new StackPanel { Margin = new Thickness(0,10,0,0) };
        var line = new DockPanel();
        var action = new Button { Content = "移除", Padding = new Thickness(8,2,8,2),
            ToolTip = "从本机移除该账号和已保存的密钥" };
        action.Click += (_, _) =>
        {
            if (!SaveAccounts(rows.Keys.Where(a => a != account))) return;
            rows.Remove(account);
            Accounts.Children.Remove(row);
            UpdateButtons();
        };
        var amount = new TextBlock { Text = "—", FontWeight = FontWeights.SemiBold, Margin = new Thickness(8,0,12,0),
            FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
        var status = new TextBlock { Foreground = MonitorPalette.Muted, VerticalAlignment = VerticalAlignment.Center };
        foreach (var item in new FrameworkElement[] { action, amount, status })
        {
            DockPanel.SetDock(item, Dock.Right);
            line.Children.Add(item);
        }
        string label = account.Provider == account.Alias ? account.Provider : $"{account.Provider} · {account.Alias}";
        line.Children.Add(new TextBlock { Text = label, ToolTip = $"{label}　低余额阈值 {account.Threshold}",
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
        var detail = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = MonitorPalette.Muted };
        row.Children.Add(line);
        row.Children.Add(detail);
        Accounts.Children.Add(row);
        rows.Add(account, (amount,detail,status));
    }

    private async void RefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync(CancellationToken.None);

    internal Task RefreshAsync(CancellationToken ct) =>
        Task.WhenAll(rows.Keys.ToArray().Select(account => RefreshAccount(account, ct)));

    private async Task RefreshAccount(BalanceAccount account, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !pending.Add(account)) return;
        UpdateButtons();
        var (amount, detail, status) = rows[account];
        status.Text = "查询中…";
        status.Foreground = MonitorPalette.Muted;
        try
        {
            var result = await query(account, ct);
            amount.Text = result.Amount;
            amount.Foreground = result.Low ? MonitorPalette.Amber : MonitorPalette.Cyan;
            detail.Text = result.Breakdown;
            detail.Foreground = MonitorPalette.Muted;
            status.Text = (result.Low ? "低余额 · " : "") + DateTime.Now.ToString("HH:mm:ss");
            status.Foreground = result.Low ? MonitorPalette.Amber : MonitorPalette.Muted;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { status.Text = "已取消"; }
        catch (Exception e) when (e is OperationCanceledException or HttpRequestException or JsonException or
            InvalidDataException or InvalidOperationException or KeyNotFoundException or CryptographicException or
            FormatException or OverflowException or IOException)
        {
            amount.Text = "—";
            status.Text = DateTime.Now.ToString("HH:mm:ss");
            detail.Text = e switch
            {
                HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => "密钥无效或缺少余额查询权限",
                HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => "请求频率受限，稍后重试",
                HttpRequestException or IOException or OperationCanceledException => "连接失败，请稍后重试",
                CryptographicException or FormatException => "密钥读取失败，请移除后重新添加",
                _ => "平台返回的余额数据不完整"
            };
            status.Foreground = MonitorPalette.Amber;
            detail.Foreground = MonitorPalette.Amber;
        }
        finally
        {
            pending.Remove(account);
            UpdateButtons();
        }
    }
}
