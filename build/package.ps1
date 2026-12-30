#Requires -Version 5.1
[CmdletBinding()]
param(
    [ValidateSet('Lite', 'Portable', 'Compact')]
    [string[]]$Variant = @('Lite', 'Portable'),
    [ValidateSet('Wpf', 'Win32', 'Web', 'All')]
    [string[]]$Stack = @('Web'),
    [ValidatePattern('^8\.0\.\d+$')]
    [string]$RuntimeVersion = '8.0.34'
)

$ErrorActionPreference = 'Stop'
# Keep the original WPF-only invocation working when a variant is requested explicitly.
if ($PSBoundParameters.ContainsKey('Variant') -and !$PSBoundParameters.ContainsKey('Stack')) { $Stack = @('Wpf') }
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'CodexTray.csproj'
$version = ([xml][IO.File]::ReadAllText($project)).SelectSingleNode('/Project/PropertyGroup/Version').InnerText
$dist = Join-Path $root 'dist'
$utf8 = [Text.UTF8Encoding]::new($false)
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Directory]::CreateDirectory($dist) | Out-Null
# Windows PowerShell 5.1 only supports Optimal. Newer runtimes also offer SmallestSize.
$zipLevel = if ([Enum]::IsDefined([IO.Compression.CompressionLevel], 'SmallestSize')) {
    'SmallestSize'
} else { 'Optimal' }

function Get-RuntimeNotices([bool]$Native) {
    if ($Native) {
        $assetsFile = 'apps\engine\obj\project.assets.json'
        $runtime = "runtime.win-x64.microsoft.dotnet.ilcompiler\$RuntimeVersion"
    } else {
        $assetsFile = 'obj\project.assets.json'
        $runtime = "microsoft.netcore.app.runtime.win-x64\$RuntimeVersion"
    }
    $assets = [IO.File]::ReadAllText((Join-Path $root $assetsFile)) | ConvertFrom-Json
    $paths = @("$runtime\LICENSE.TXT", "$runtime\THIRD-PARTY-NOTICES.TXT")
    if (!$Native) { $paths += "microsoft.windowsdesktop.app.runtime.win-x64\$RuntimeVersion\LICENSE" }
    foreach ($path in $paths) {
        $file = $assets.packageFolders.PSObject.Properties.Name |
            ForEach-Object { Join-Path $_ $path } |
            Where-Object { [IO.File]::Exists($_) } | Select-Object -First 1
        if (!$file) { throw "Missing runtime notice: $path" }
        $path
        [IO.File]::ReadAllText($file)
    }
}

function Publish-Wpf([string]$mode, [string]$app) {
    $options = @('publish', $project, '-c', 'Release', '-r', 'win-x64', '--nologo',
        "-p:TrayPackage=$mode", '-o', $app)
    if ($mode -eq 'lite') {
        $options += '--no-self-contained'
    } else {
        $options += '--self-contained', "-p:RuntimeFrameworkVersion=$RuntimeVersion"
    }
    & dotnet @options
    if ($LASTEXITCODE) { throw "Publish failed for $mode" }
}

function Assert-PackageFiles([string]$Folder, [string[]]$Expected) {
    $items = Get-ChildItem -LiteralPath $Folder -Force
    if (!$items -or (Compare-Object $Expected $items.Name) -or
        ($items | Where-Object { ($_.PSIsContainer -ne ($_.Name -eq 'ui')) -or
            (!$_.PSIsContainer -and $_.Length -eq 0) -or $_.Attributes -band [IO.FileAttributes]::ReparsePoint })) {
        throw "Unexpected or missing files in $Folder. Check this directory before packaging."
    }
}

$modes = @()
if ($Stack -contains 'All') { $Stack = @('Wpf', 'Win32', 'Web') }
if ($Stack -contains 'Wpf') { $modes += $Variant }
$clients = @($Stack | Where-Object { $_ -ne 'Wpf' })
if ($clients.Count) {
    # The native collector is identical in the Win32 and WebView2 distributions.
    $engine = Join-Path $root 'obj\package\engine'
    & dotnet publish (Join-Path $root 'apps\engine\UsageEngine.csproj') --nologo -c Release -r win-x64 `
        "-p:RuntimeFrameworkVersion=$RuntimeVersion" "-p:Version=$version" -o $engine
    if ($LASTEXITCODE) { throw 'Native engine publish failed.' }
    $modes += $clients
}

foreach ($kind in ($modes | Select-Object -Unique)) {
    $mode = $kind.ToLowerInvariant()
    $native = $mode -in @('win32','web')
    $work = Join-Path $root "obj\package\$mode"
    # Unpacking the three stacks into one directory must not overwrite another client.
    $folder = if ($native) { "AI-Usage-Tray-$mode" } else { 'AI-Usage-Tray' }
    $app = Join-Path $work $folder
    $files = @('THIRD-PARTY-NOTICES.txt')
    if ($native) {
        & (Join-Path $root "apps\$mode\build.ps1") -OutputDirectory $app
        Copy-Item -LiteralPath "$engine\UsageEngine.exe", "$engine\e_sqlite3.dll" -Destination $app -Force
        $files += 'AIUsageTray.exe', 'UsageEngine.exe', 'e_sqlite3.dll'
        if ($mode -eq 'web') { $files += 'ui', 'WEB-NOTICES.txt' }
    } else {
        Publish-Wpf $mode $app
        $files += 'CodexTray.exe', 'CodexTray.ico'
    }

    $notices = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'THIRD-PARTY-NOTICES.txt'))
    if ($mode -ne 'lite') { $notices += "`n" + ((Get-RuntimeNotices $native) -join "`n`n") }
    [IO.File]::WriteAllText((Join-Path $app 'THIRD-PARTY-NOTICES.txt'), $notices, $utf8)

    # Only package the selected publish output. Never collect files from dist or user settings.
    if (Test-Path -LiteralPath (Join-Path $root 'LICENSE')) {
        if ($native) { Copy-Item -LiteralPath "$root\LICENSE" -Destination $app -Force }
        $files += 'LICENSE'
    }
    Assert-PackageFiles $app $files
    if ($mode -eq 'web') { Assert-PackageFiles "$app\ui" @('index.html','style.css','app.js') }

    $ext = if ($mode -eq 'compact') { '7z' } else { 'zip' }
    $name = "AI-Usage-Tray-v$version-win-x64-$mode.$ext"
    $archive = Join-Path $dist $name
    $temp = Join-Path $work "$([guid]::NewGuid()).$ext"
    try {
        if ($mode -eq 'compact') {
            & tar.exe -c --format=7zip -f $temp -C $work AI-Usage-Tray
            if ($LASTEXITCODE) { throw 'Compact requires tar.exe with 7zip support.' }
        } else {
            [IO.Compression.ZipFile]::CreateFromDirectory($app, $temp, $zipLevel, $true)
        }
        $hash = (Get-FileHash -LiteralPath $temp -Algorithm SHA256).Hash.ToLowerInvariant()
        Move-Item -LiteralPath $temp -Destination $archive -Force
        [IO.File]::WriteAllText("$archive.sha256", "$hash  $name`n", $utf8)
        Write-Host ('{0}  {1:N2} MiB' -f $archive, ((Get-Item -LiteralPath $archive).Length / 1MB))
    } finally {
        if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp }
    }
}
