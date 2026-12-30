#Requires -Version 5.1
[CmdletBinding()]
param([Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$target = Join-Path $root 'obj\web-target'
$triple = 'x86_64-pc-windows-msvc'
$priorFlags = $env:CARGO_ENCODED_RUSTFLAGS
$priorRC = $env:RC_EXE
try {
    if (!$env:RC_EXE) {
        $rc = Get-Command rc.exe -ErrorAction SilentlyContinue
        if ($rc) {
            $env:RC_EXE = $rc.Source
        } else {
            $kits = (Get-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows Kits\Installed Roots').KitsRoot10
            $env:RC_EXE = Get-ChildItem (Join-Path $kits 'bin\*\x64\rc.exe') |
                Sort-Object { [version]$_.Directory.Parent.Name } -Descending |
                Select-Object -First 1 -ExpandProperty FullName
        }
        if (!$env:RC_EXE) { throw 'Install the Windows SDK to compile the application icon.' }
    }
    $flags = @("--remap-path-prefix=$env:USERPROFILE=/user", "--remap-path-prefix=$root=/app", '-Ctarget-feature=+crt-static')
    if ($env:CARGO_HOME) { $flags += "--remap-path-prefix=$env:CARGO_HOME=/cargo" }
    $env:CARGO_ENCODED_RUSTFLAGS = $flags -join [char]31
    & cargo build --locked --release --target $triple --target-dir $target --manifest-path (Join-Path $PSScriptRoot 'Cargo.toml')
    if ($LASTEXITCODE) { throw 'Rust WebView2 host build failed.' }
} finally {
    $env:CARGO_ENCODED_RUSTFLAGS = $priorFlags
    $env:RC_EXE = $priorRC
}

$ui = Join-Path $OutputDirectory 'ui'
[IO.Directory]::CreateDirectory($ui) | Out-Null
Copy-Item -LiteralPath (Join-Path $target "$triple\release\ai-usage-tray-web.exe") -Destination (Join-Path $OutputDirectory 'AIUsageTray.exe') -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'WEB-NOTICES.txt') -Destination $OutputDirectory -Force
foreach ($file in @('index.html', 'app.js', 'style.css')) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "ui\$file") -Destination $ui -Force
}
