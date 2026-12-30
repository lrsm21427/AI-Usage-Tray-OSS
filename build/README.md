# Windows x64 打包

在 Windows 上安装 .NET 8 或更高版本的 SDK，从项目根目录用 PowerShell 执行以下命令。

## 按桌面技术栈打包

```powershell
# 默认构建 Rust + WebView2
.\build\package.ps1

# 一次生成 WPF 轻量版、C++ 原生版和 Rust WebView2 版
.\build\package.ps1 -Stack All -Variant Lite

# 也可以单独生成
.\build\package.ps1 -Stack Win32
.\build\package.ps1 -Stack Web
```

| 参数 | 附加构建工具 | 启动文件 |
| --- | --- | --- |
| Wpf | 无 | `AI-Usage-Tray\CodexTray.exe` |
| Win32 | Visual Studio 2022 或 Build Tools 的「使用 C++ 的桌面开发」工作负载及 Windows SDK | `AI-Usage-Tray-win32\AIUsageTray.exe` |
| Web | 同上，另需 Rust stable MSVC x64 和 Cargo | `AI-Usage-Tray-web\AIUsageTray.exe` |

Win32 与 Web 版共用 `apps/engine` 中的统计程序。打包脚本只编译一次 NativeAOT 引擎，再将它和 SQLite 随各自的界面分发。完整解压后启动对应的桌面程序，保留同目录下的 `UsageEngine.exe`、`e_sqlite3.dll` 和 Web 版的 `ui` 目录。运行 Win32 版无需安装 .NET，Web 版还需 Microsoft Edge WebView2 Runtime。

引擎通过子进程标准输入与输出传递数据。每行输出一个 UTF-8 JSON 对象，输入 `refresh` 请求刷新，关闭输入流即可停止引擎。新客户端按本机日期读取用量，每 2 秒检查 Codex 日志，每 2 分钟同步账号和其他平台。Web 版传入 `--web` 开启报表、设置、余额管理和增量计时。仅主程序的 Windows 文件对话框能够选择导入或导出路径。

生成三种包后，在 PowerShell 7 运行 `.\tests\test-stacks.ps1`。测试机需要 .NET 8 Desktop Runtime 和 WebView2。测试使用离线样例检查校验值、费用、去重、实时 TPS、刷新及退出，并将两个新界面的截图保存在 `obj\stack-tests`。仅测试 Web 引擎时，可运行 `.\tests\test-web-engine.ps1 -App .\obj\package\web\AI-Usage-Tray-web`，使用模拟密钥、独立配置和合成日志。

## WPF 打包选项

`-Variant` 仅影响 WPF 版。为兼容旧命令，只指定 `-Variant` 时自动选择 WPF。

```powershell
.\build\package.ps1 -Stack Wpf
```

选择 WPF 后默认生成 Lite 和 Portable 两个 ZIP。压缩包和同名的 `.sha256` 校验文件保存在 `dist\`。解压整个目录后双击 `CodexTray.exe`，保留同目录下的图标。

| 版本 | 使用场景 | 运行条件 |
| --- | --- | --- |
| Lite | 下载量最小，适合日常更新 | 已安装 .NET 8 Desktop Runtime x64 |
| Portable | 使用 Windows 自带的 ZIP 解压功能 | 自带 .NET 运行时 |
| Compact | 免安装运行时，优先减少下载量，解压后占用更多磁盘空间 | 需要能解压 7z 的工具 |

单独打包时指定版本。生成 Compact 需要支持 7zip 格式的 `tar.exe`。

```powershell
.\build\package.ps1 -Variant Lite
.\build\package.ps1 -Variant Portable
.\build\package.ps1 -Variant Compact
```

三种版本均保留 SQLite、Zstd 和完整应用功能。自带运行时的版本保留简体、繁体中文资源，其他语言回退到默认资源。Portable 对单文件程序启用内部压缩，Compact 直接对整个程序做 7z 压缩。

打包时可用 `-RuntimeVersion` 指定自带运行时的 8.0 补丁版本。更新依赖时同步检查本目录的第三方许可声明。脚本只生成本地文件，不会创建 Git 标签或上传 Release。
