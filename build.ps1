# Builds dist\LetMeIn.exe with the C# compiler that ships with Windows
# (.NET Framework 4.x). No SDK or extra install needed.
$ErrorActionPreference = "Stop"

$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) { throw "csc.exe not found at $csc" }

$sources = Get-ChildItem (Join-Path $PSScriptRoot "src\LetMeIn") -Filter *.cs | ForEach-Object { $_.FullName }
$out = Join-Path $PSScriptRoot "dist"
New-Item -ItemType Directory -Force $out | Out-Null

& $csc /nologo /codepage:65001 /target:winexe `
    /out:"$out\LetMeIn.exe" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll `
    /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll `
    $sources

if ($LASTEXITCODE -ne 0) { throw "Build failed." }
Write-Host "Built $out\LetMeIn.exe"
