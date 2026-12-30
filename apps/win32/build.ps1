#Requires -Version 5.1
[CmdletBinding()]
param([Parameter(Mandatory)][string]$OutputDirectory)

$ErrorActionPreference = 'Stop'
$root = (Get-Item -LiteralPath "$PSScriptRoot\..\..").FullName
$work = Join-Path $root 'obj\native-win32'
$dest = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (!(Test-Path -LiteralPath $vswhere)) { throw 'Visual Studio Build Tools with Desktop development with C++ are required.' }
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'No x64 MSVC installation found.' }

$version = [version]([xml][IO.File]::ReadAllText("$root\CodexTray.csproj")).SelectSingleNode('/Project/PropertyGroup/Version').InnerText
$ver = '{0},{1},{2},0' -f $version.Major, $version.Minor, $version.Build
[IO.Directory]::CreateDirectory($work) | Out-Null
Push-Location -LiteralPath $work
try {
    # Load the VS environment only in the build subprocess. All paths below are relative to obj/native-win32.
    $init = 'call "' + $vs + '\VC\Auxiliary\Build\vcvars64.bat" >nul'
    $rc = "rc.exe /nologo /d APP_VERSION=$ver /i ..\..\assets /fo app.res ..\..\apps\win32\app.rc"
    $cl = 'cl.exe /nologo /std:c++17 /permissive- /utf-8 /W4 /EHsc /O1 /MT /guard:cf /DNDEBUG /Fe:AIUsageTray.exe ..\..\apps\win32\main.cpp app.res /link /SUBSYSTEM:WINDOWS /OPT:REF /OPT:ICF /INCREMENTAL:NO'
    & $env:ComSpec /d /c "$init && $rc && $cl"
    if ($LASTEXITCODE) { throw 'Win32 compilation failed.' }
    [IO.Directory]::CreateDirectory($dest) | Out-Null
    if ($dest.TrimEnd('\') -ne $work) {
        Copy-Item -LiteralPath "$work\AIUsageTray.exe" -Destination $dest -Force
    }
} finally { Pop-Location }
