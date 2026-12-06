<#
  墨阅 · 一键发布
  用法:
    .\build.ps1                 # 单文件，依赖系统 .NET 8 桌面运行时（约 450 KB）
    .\build.ps1 -SelfContained  # 单文件，自带运行时（约 60-70 MB）
#>
param(
    [switch]$SelfContained,
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$proj = Join-Path $root "src\NovelReader"
$out = Join-Path $root "publish"

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    $candidate = "C:\Program Files\dotnet"
    if (Test-Path (Join-Path $candidate "dotnet.exe")) {
        $env:PATH = "$candidate;$env:PATH"
    } else {
        throw "未找到 dotnet，请先安装 .NET 8 SDK。"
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
    "-o", $out
)
if ($SelfContained) {
    $args += "--self-contained", "true"
    $args += "-p:EnableCompressionInSingleFile=true"
} else {
    $args += "--self-contained", "false"
}

& dotnet @args
if ($LASTEXITCODE -ne 0) { throw "发布失败" }

$exe = Join-Path $out "NovelReader.exe"
$size = [math]::Round((Get-Item $exe).Length / 1KB, 1)
Write-Host ""
Write-Host "完成：$exe ($size KB)" -ForegroundColor Green
