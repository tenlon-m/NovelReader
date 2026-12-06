<#
  墨阅 v2 · 带朗读版本单独发布
  不会覆盖 publish 目录里的 v1（无 TTS 版本）。
  用法: .\build-v2.ps1
#>
param(
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$proj = Join-Path $root "src\NovelReader"
$out = Join-Path $root "publish-v2"
$v1 = Join-Path $root "publish"

$dotnet = "dotnet"
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    $candidate = "C:\Program Files\dotnet\dotnet.exe"
    if (Test-Path $candidate) { $dotnet = $candidate }
    else { throw "未找到 dotnet，请先安装 .NET 8 SDK。" }
}

# 保留一份 v1 副本，v1 的 publish 原目录完全不动
$v1Exe = Join-Path $v1 "NovelReader.exe"
$v1Backup = Join-Path $root "publish-v1"
if (Test-Path $v1Exe) {
    New-Item -ItemType Directory -Force $v1Backup | Out-Null
    Copy-Item $v1Exe (Join-Path $v1Backup "NovelReader.exe") -Force
    $v1DataBackup = Join-Path $v1Backup "Data"
    $v1DataSource = Join-Path $v1 "Data"
    if (-not (Test-Path $v1DataBackup) -and (Test-Path $v1DataSource)) {
        Copy-Item $v1DataSource $v1DataBackup -Recurse
    }
}

if (Test-Path $out) {
    Get-ChildItem $out -Exclude "Data" | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
}

$args = @(
    "publish", $proj,
    "-c", $Configuration,
    "-r", "win-x64",
    "-p:PublishSingleFile=true",
    "-p:DebugType=None",
    "-p:DebugSymbols=false",
    "--self-contained", "false",
    "-o", $out
)

& $dotnet @args
if ($LASTEXITCODE -ne 0) { throw "发布失败" }

# v2 首次运行沿用 v1 的书架数据；已有 v2 Data 时不覆盖
$v2Data = Join-Path $out "Data"
$v1Data = Join-Path $v1 "Data"
if (-not (Test-Path $v2Data) -and (Test-Path $v1Data)) {
    Copy-Item $v1Data $v2Data -Recurse
}

$exe = Join-Path $out "NovelReader.exe"
$size = [math]::Round((Get-Item $exe).Length / 1KB, 1)
Write-Host ""
Write-Host "v2 完成：$exe ($size KB)" -ForegroundColor Green
Write-Host "v1 保留：$v1Exe" -ForegroundColor Yellow
Write-Host "v1 副本：$(Join-Path $v1Backup 'NovelReader.exe')" -ForegroundColor Yellow
