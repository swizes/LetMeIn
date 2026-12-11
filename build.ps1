# Builds dist\LetMeIn.exe with the C# compiler that ships with Windows
# (.NET Framework 4.x). No SDK or extra install needed.
# The version comes from the VERSION file (MAJOR.MINOR.PATCH); -Version and
# -OutDir override it (used for testing the updater).
param(
    [string]$Version,
    [string]$OutDir
)
$ErrorActionPreference = "Stop"

$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) { throw "csc.exe not found at $csc" }

if (-not $Version) { $Version = (Get-Content (Join-Path $PSScriptRoot "VERSION") -Raw).Trim() }
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Version must look like 1.2.3, got '$Version'" }

$out = if ($OutDir) { $OutDir } else { Join-Path $PSScriptRoot "dist" }
$obj = Join-Path $out "obj"
New-Item -ItemType Directory -Force $obj | Out-Null

# Generated version attributes.
$versionInfo = Join-Path $obj "VersionInfo.cs"
@"
using System.Reflection;
[assembly: AssemblyVersion("$Version.0")]
[assembly: AssemblyFileVersion("$Version.0")]
[assembly: AssemblyInformationalVersion("$Version")]
"@ | Set-Content $versionInfo -Encoding UTF8

$icon = Join-Path $PSScriptRoot "assets\icon.ico"
$sources = @(Get-ChildItem (Join-Path $PSScriptRoot "src\LetMeIn") -Filter *.cs | ForEach-Object { $_.FullName }) + $versionInfo

& $csc /nologo /codepage:65001 /target:winexe `
    /out:"$out\LetMeIn.exe" `
    /win32icon:"$icon" `
    /resource:"$icon,LetMeIn.icon.ico" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll `
    /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll `
    $sources

if ($LASTEXITCODE -ne 0) { throw "Build failed." }
Write-Host "Built $out\LetMeIn.exe (version $Version)"
