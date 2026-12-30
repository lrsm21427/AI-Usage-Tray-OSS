#Requires -Version 7.0
# Integration test for the packaged WebView2 collector. Use only synthetic data.
param([Parameter(Mandatory)][string]$App)
$ErrorActionPreference = 'Stop'
$engine = (Get-Item -LiteralPath (Join-Path $App 'UsageEngine.exe')).FullName
$work = Join-Path (Split-Path $PSScriptRoot) ('obj\web-test-' + [guid]::NewGuid().ToString('N'))
$saved = @{}
foreach ($n in 'AI_TRAY_OFFLINE','AI_TRAY_DATA_DIR','CODEX_HOME','COPILOT_HOME','CLAUDE_CONFIG_DIR','GEMINI_CLI_HOME',
    'XDG_DATA_HOME','OPENCODE_DB','COPILOT_OTEL_FILE_EXPORTER_PATH') {
    $saved[$n] = [Environment]::GetEnvironmentVariable($n)
}

function Start-WebCollector {
    $info = [Diagnostics.ProcessStartInfo]::new($engine, '--web')
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $info.RedirectStandardOutput = $true
    $info.StandardInputEncoding = $info.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
    [Diagnostics.Process]::Start($info)
}

function Read-WebLine {
    $line = $process.StandardOutput.ReadLineAsync()
    if (!$line.Wait(15000) -or !$line.Result) { throw 'Missing snapshot or notice' }
    if ($line.Result.Contains($secret) -or $line.Result -match '(?i)protectedkey|:([/\\]+)demo') {
        throw 'Sensitive record in host communication'
    }
    $line.Result | ConvertFrom-Json
}

function Send-WebCommand([string]$Line, [string]$Op, [bool]$Success = $true) {
    $process.StandardInput.WriteLine($Line)
    for ($i=0;$i -lt 8;$i++) {
        $data = Read-WebLine
        if ($data.schema -eq 1) { $state = $data; continue }
        if ($data.event -ne 'notice' -or $data.op -ne $Op -or $data.ok -ne $Success -or !$state) {
            throw "Unexpected $Op result ($($data.message))"
        }
        return $state
    }
    throw "Missing $Op response"
}

try {
    . "$PSScriptRoot\fixture.ps1" -Folder $work
    $secret = 'local-only-' + [guid]::NewGuid().ToString('N')
    $date = [DateTimeOffset]::Now.ToString('o')
    $csv = Join-Path $work '用量 report.csv'
    $inputData = @(
        'Date,Model,Input (w/ Cache Write),Input (w/o Cache Write),Cache Read,Output Tokens,Cost'
        "$date,gpt-5.2,30,40,50,60,0.13"
    )
    [IO.File]::WriteAllLines($csv,[string[]]$inputData)
    $daily = Join-Path $work 'daily.json'
    [IO.File]::WriteAllText($daily,('{"daily":[{"date":"' + $date + '","inputTokens":222,"outputTokens":111}]}'))
    $process = Start-WebCollector
    $initial = Read-WebLine
    if ($initial.overall.today.total -ne 94790 -or !$initial.rankings.today.projects.Count -or
        ($initial.rankings.today.heat | Measure-Object -Sum).Sum -ne 94790 -or
        ($initial.rankings.today.trend.total | Measure-Object -Sum).Sum -ne 94790 -or
        !$initial.subscription.usd -or $initial.balances.Count) { throw 'Unexpected initial data' }
    $data = Send-WebCommand 'action:{"op":"settings","rate":7.12,"fee":39.99,"auto":false}' settings
    if ($data.settings.rate -ne 7.12 -or $data.settings.fee -ne 39.99) { throw 'Saving failed' }
    $null = Send-WebCommand 'action:{"op":"settings","rate":-1,"fee":1,"auto":false}' settings $false
    $null = Send-WebCommand 'action:{"op":"syncPrices"}' syncPrices $false
    $null = Send-WebCommand "import`t$csv" import
    $data = Send-WebCommand "import`t$daily" import
    if ($data.overall.today.total -ne 94970 -or $data.reports.Count -ne 2 -or
        ($data.reports | Where-Object name -eq ccusage).today.total -ne 333) { throw 'Report double counting' }
    foreach ($ext in 'csv','json','prom') {
        $result = Join-Path $work "导出.$ext"
        $null = Send-WebCommand "export`ttoday`t$result" export
        $content = [IO.File]::ReadAllText($result)
        if ($content -match 'ccusage|:([/\\]+)demo' -or $content -notmatch 'Cursor') { throw "Incorrect $ext export" }
        if ($ext -eq 'json' -and ((ConvertFrom-Json $content).Tokens.Total | Measure-Object -Sum).Sum -ne 94970) {
            throw 'Export does not match snapshot'
        }
    }
    $null = Send-WebCommand "export`tall`t$csv" export $false
    $payload = @{op='balanceAdd';provider='DeepSeek';alias='样例';key=$secret;threshold=3} | ConvertTo-Json -Compress
    $data = Send-WebCommand "action:$payload" balanceAdd
    if ($data.balances.Count -ne 1 -or [IO.File]::ReadAllText("$env:AI_TRAY_DATA_DIR\balances.json").Contains($secret)) {
        throw 'Credential protection failed'
    }
    $null = Send-WebCommand 'action:{"op":"balanceRefresh"}' balanceRefresh $false
    $process.StandardInput.Close()
    if (!$process.WaitForExit(5000) -or $process.ExitCode) { throw 'Collector failed to exit' }
    $process.Dispose()
    $process = Start-WebCollector
    $reloaded = Read-WebLine
    if ($reloaded.balances[0].alias -ne '样例' -or $reloaded.settings.rate -ne 7.12 -or
        $reloaded.overall.today.total -ne 94970) { throw 'Reload failed' }
    $remove = @{op='balanceRemove';id=$reloaded.balances[0].id} | ConvertTo-Json -Compress
    $data = Send-WebCommand "action:$remove" balanceRemove
    if ($data.balances.Count) { throw 'Balance removal failed' }
    $data = Send-WebCommand 'action:{"op":"unlink","name":"Cursor"}' unlink
    if ($data.overall.today.total -ne 94790 -or !(Test-Path -LiteralPath $csv)) { throw 'Unlink failed' }
    $live = @{timestamp=[DateTimeOffset]::Now.ToString('o');type='event_msg';payload=@{type='task_started';turn_id='active'}}
    [IO.File]::AppendAllText("$work\sessions\sample-0.jsonl", ($live | ConvertTo-Json -Compress) + "`n")
    $process.StandardInput.WriteLine('refresh')
    $null = Read-WebLine
    $tick = Read-WebLine
    if ($tick.event -ne 'tick' -or $tick.rows[0].id -ne 'sample-0' -or $tick.rows[0].seconds -le 0) {
        throw 'No incremental turn timer update'
    }
    Write-Host 'Web: totals, settings, imports, 3 export formats, privacy, account storage and reload OK'
} finally {
    if ($process) {
        if (!$process.HasExited) {
            $process.StandardInput.Close()
            if (!$process.WaitForExit(5000)) { $process.Kill($true) }
        }
        $process.Dispose()
    }
    foreach ($n in $saved.Keys) { [Environment]::SetEnvironmentVariable($n,$saved[$n]) }
}
