# 构建并发布到 app\<版本>\
param(
    [string]$Version = "0.1.3"
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (Test-Path (Join-Path $PSScriptRoot 'src')) { $root = $PSScriptRoot }

$out = Join-Path $root "app\$Version"
Write-Host "publish DSH-Shell -> $out" -ForegroundColor Cyan
dotnet publish (Join-Path $root 'src\DSH-Shell.csproj') -c Release -o $out
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed: $LASTEXITCODE" }
Write-Host "done: $out\DSH-Shell.exe" -ForegroundColor Green
