#Requires -Version 7.0
# Run after build/package.ps1 -Stack All -Variant Lite. No external account required.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$version = ([xml][IO.File]::ReadAllText("$root\CodexTray.csproj")).SelectSingleNode('/Project/PropertyGroup/Version').InnerText
$work = Join-Path $root 'obj\stack-tests'
$saved = @{}
foreach ($name in @('AI_TRAY_OFFLINE','AI_TRAY_DATA_DIR','CODEX_HOME','COPILOT_HOME','CLAUDE_CONFIG_DIR','GEMINI_CLI_HOME',
    'XDG_DATA_HOME','OPENCODE_DB','COPILOT_OTEL_FILE_EXPORTER_PATH','AI_TRAY_SCREENSHOT')) {
    $saved[$name] = [Environment]::GetEnvironmentVariable($name)
}

function Start-FixtureProcess([string]$File, [string[]]$Arguments) {
    $info = [Diagnostics.ProcessStartInfo]::new($File)
    $info.UseShellExecute = $false
    $info.WorkingDirectory = Split-Path -Parent $File
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $info.RedirectStandardOutput = $true
    $info.StandardOutputEncoding = [Text.Encoding]::UTF8
    foreach ($arg in $Arguments) { $info.ArgumentList.Add($arg) }
    [Diagnostics.Process]::Start($info)
}

function Read-FixtureSnapshot($Process) {
    $line = $Process.StandardOutput.ReadLineAsync()
    if (!$line.Wait(15000) -or !$line.Result) { throw 'No engine response' }
    if ($line.Result.Contains('C:\\demo') -or $line.Result.Contains('response-0-0')) {
        throw 'Unnecessary source details in the snapshot'
    }
    $line.Result | ConvertFrom-Json
}

function Test-Engine([string]$App) {
    $p = Start-FixtureProcess "$App\UsageEngine.exe" @()
    try {
        $data = Read-FixtureSnapshot $p
        $sample = $data.sessions | Where-Object id -EQ 'sample-0'
        if ($data.schema -ne 1 -or $data.sessions.Count -ne 6 -or $data.today.total -ne 90590 -or
            $data.today.cached -ne 62300 -or $data.days.Count -ne 365 -or $data.days[-1].tokens -ne 90590 -or
            $data.overall.today.total -ne 94790 -or $sample.turns[0].tps -ne 20 -or $sample.all.total -le 3240 -or
            $sample.projectKey -ne ($data.sessions | Where-Object id -EQ 'sample-1').projectKey -or
            ($data.providers | Where-Object name -EQ 'Claude Code').today.cost -ne '$0.42') {
            throw 'Inconsistent usage, duplicate response, cost or TPS'
        }
        $log = Join-Path $env:CODEX_HOME 'sessions\sample-0.jsonl'
        $timestamp = [DateTimeOffset]::Now.ToString('o')
        $start = @{timestamp=$timestamp;type='event_msg';payload=@{type='task_started';turn_id='active'}}
        $row = @{timestamp=$timestamp;type='token_usage_record';payload=@{
            turn_id='active';response_id='fresh';model='gpt-5.2'
            usage=@{input_tokens=12;cached_input_tokens=2;output_tokens=10;total_tokens=22}
        }}
        $lines = @($start,$row) | ForEach-Object { ConvertTo-Json $_ -Depth 6 -Compress }
        [IO.File]::AppendAllLines($log, [string[]]$lines)
        Start-Sleep -Milliseconds 150
        $p.StandardInput.WriteLine('refresh')
        $updated = Read-FixtureSnapshot $p
        $live = ($updated.sessions | Where-Object id -EQ 'sample-0').turns[0]
        if ($updated.today.total -ne 90612 -or $live.seconds -le 0 -or $live.tps -le 0) { throw 'Refresh failed' }
        $tick = ((Read-FixtureSnapshot $p).sessions | Where-Object id -EQ 'sample-0').turns[0]
        if ($tick.seconds -le $live.seconds) { throw 'Running timer did not advance' }
        $p.StandardInput.Close()
        if (!$p.WaitForExit(5000) -or $p.ExitCode) { throw 'Engine did not shut down on EOF' }
    } finally {
        if (!$p.HasExited) { $p.Kill($true) }
        $p.Dispose()
    }
}

try {
    $apps = @{}
    foreach ($kind in 'lite','win32','web') {
        $zip = Join-Path $root "dist\AI-Usage-Tray-v$version-win-x64-$kind.zip"
        $hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash
        if ($hash -ne ([IO.File]::ReadAllText("$zip.sha256") -split ' ')[0]) { throw "Hash mismatch for $kind" }
        $folder = Join-Path $work "$kind $hash"
        [IO.Compression.ZipFile]::ExtractToDirectory($zip,$folder,$true)
        $name = if ($kind -eq 'lite') { 'AI-Usage-Tray' } else { "AI-Usage-Tray-$kind" }
        $apps[$kind] = Join-Path $folder $name
    }
    if ((Get-FileHash "$($apps.web)\UsageEngine.exe").Hash -ne (Get-FileHash "$($apps.win32)\UsageEngine.exe").Hash) {
        throw 'The native engines differ'
    }
    . "$PSScriptRoot\fixture.ps1" -Folder "$work\data"
    Test-Engine $apps.win32
    & "$PSScriptRoot\test-web-engine.ps1" -App $apps.web
    . "$PSScriptRoot\fixture.ps1" -Folder "$work\data"
    foreach ($kind in 'lite','win32','web') {
        $env:AI_TRAY_SCREENSHOT = Join-Path $work "$kind.png"
        $app = $apps[$kind]
        if ($kind -eq 'lite') {
            $p = Start-FixtureProcess "$app\CodexTray.exe" @('--claude-status')
        } else {
            $params = @('--smoke-test')
            if ($kind -eq 'win32') { $params += $env:AI_TRAY_SCREENSHOT }
            $p = Start-FixtureProcess "$app\AIUsageTray.exe" $params
        }
        try {
            $p.StandardInput.WriteLine('{}')
            $p.StandardInput.Close()
            if (!$p.WaitForExit(65000) -or $p.ExitCode) { throw "Smoke test failed for $kind" }
            if ($kind -eq 'lite') {
                if ($p.StandardOutput.ReadToEnd().Trim() -ne 'Claude Code') { throw 'WPF status mode failed' }
            } elseif ((Get-Item -LiteralPath $env:AI_TRAY_SCREENSHOT).Length -lt 5000) {
                throw "No rendered output for $kind"
            }
            Write-Host "$kind OK"
        } finally {
            if (!$p.HasExited) { $p.Kill($true) }
            $p.Dispose()
        }
    }
} finally {
    foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name,$saved[$name]) }
}
