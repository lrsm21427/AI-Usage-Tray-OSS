# Synthetic, offline data. Run in the test process only.
param([Parameter(Mandatory)][string]$Folder)

$Folder = [IO.Path]::GetFullPath($Folder)
$env:AI_TRAY_OFFLINE = '1'
$env:AI_TRAY_DATA_DIR = Join-Path $Folder 'settings'
$env:CODEX_HOME = $env:COPILOT_HOME = $env:CLAUDE_CONFIG_DIR = $Folder
$env:GEMINI_CLI_HOME = $env:XDG_DATA_HOME = $Folder
$env:OPENCODE_DB = Join-Path $Folder 'empty.db'
$env:COPILOT_OTEL_FILE_EXPORTER_PATH = Join-Path $Folder 'empty.jsonl'
$today = [DateTimeOffset]::Now.AddMinutes(-1)
if ($today.Date -ne [DateTime]::Today) { $today = [DateTimeOffset]::new([DateTime]::Today) }
$encoding = [Text.UTF8Encoding]::new($false)

function Write-FixtureLog([string]$File, [object[]]$Rows) {
    $path = Join-Path $Folder $File
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path)) | Out-Null
    $lines = @($Rows | ForEach-Object { ConvertTo-Json $_ -Compress -Depth 8 })
    [IO.File]::WriteAllLines($path, [string[]]$lines, $encoding)
}

$names = @('结算流程优化', '商品检索', '数据同步', '订单导出', '库存预警', '权限管理')
$projects = @('Storefront','Storefront','Analytics','Storefront','Warehouse','Analytics')
$models = @('gpt-5.2','gpt-5.5','gpt-5.2','gpt-5.2','gpt-5.5','gpt-5.2')
$titles = for ($i=0; $i -lt $names.Length; $i++) {
    @{id="sample-$i";thread_name=$names[$i]}
}
Write-FixtureLog 'session_index.jsonl' $titles

for ($i=0; $i -lt $names.Length; $i++) {
    $records = @(
        @{timestamp=$today.AddDays(-40).ToString('o');type='session_meta';payload=@{id="sample-$i";cwd="C:\demo\$($projects[$i])"}}
        for ($d=35; $d -ge 0; $d--) {
            if ($d -gt 0 -and ($d+$i)%4 -eq 0) { continue }
            $stamp=$today.AddDays(-$d).ToString('o')
            $id="turn-$i-$d"
            $n=([int](($d*13+17*$i)%23)+3)*1000
            $out=240+10*$i
            @{timestamp=$stamp;type='event_msg';payload=@{type='task_started';turn_id=$id;model_context_window=128000}}
            $sample=@{timestamp=$stamp;type='token_usage_record';payload=@{
                model=$models[$i];turn_id=$id;response_id="response-$i-$d"
                usage=@{input_tokens=$n;cached_input_tokens=($n*7/10);output_tokens=$out;reasoning_output_tokens=32;total_tokens=($n+$out)}
            }}
            $sample
            if ($d -eq 0) { $sample } # Repeated response ID must be counted only once.
            @{timestamp=$stamp;type='event_msg';payload=@{type='task_complete';turn_id=$id;duration_ms=12000;time_to_first_token_ms=425}}
        }
    )
    Write-FixtureLog "sessions\sample-$i.jsonl" $records
}
Write-FixtureLog 'projects\sample.jsonl' @(
    @{type='assistant';timestamp=$today.ToString('o');requestId='example';costUSD=0.42
        message=@{id='msg';model='claude-sonnet-4-6';usage=@{input_tokens=1500;cache_read_input_tokens=2300;output_tokens=400}}}
)
