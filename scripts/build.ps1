param(
    [string]$Configuration = "Release",
    [string]$CupheadDir = "D:\steam\steamapps\common\Cuphead"
)

$ErrorActionPreference = "Stop"
$ProjectRoot = Split-Path -Parent $PSScriptRoot
$CsprojPath = Join-Path $ProjectRoot "CupheadRemoteCoop.csproj"

$msbuildCandidates = @(
    "C:\Program Files (x86)\Microsoft Visual Studio\2019\Community\MSBuild\Current\Bin\MSBuild.exe",
    "C:\Program Files (x86)\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe",
    "C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe",
    "C:\Program Files (x86)\Microsoft Visual Studio\2019\BuildTools\MSBuild\Current\Bin\MSBuild.exe",
    "C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\MSBuild.exe"
)

$msbuild = $msbuildCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $msbuild) {
    $cmd = Get-Command msbuild -ErrorAction SilentlyContinue
    if ($cmd) { $msbuild = $cmd.Source }
}

if (-not $msbuild) {
    throw "未找到 MSBuild.exe，请安装 Visual Studio 2019/2022 或 Build Tools。"
}

Write-Host "[Build] 使用 MSBuild: $msbuild"
Write-Host "[Build] 茶杯头目录: $CupheadDir"

& $msbuild $CsprojPath /p:Configuration=$Configuration /p:Platform=x64 "/p:CupheadDir=$CupheadDir" /nologo /v:minimal
if ($LASTEXITCODE -ne 0) {
    throw "编译失败，退出码: $LASTEXITCODE"
}

$dllPath = Join-Path $ProjectRoot "bin\$Configuration\CupheadRemoteCoop.dll"
if (-not (Test-Path $dllPath)) {
    throw "未找到编译产物: $dllPath"
}

$info = Get-Item $dllPath
Write-Host "[Build] 编译成功: $($info.FullName) ($($info.Length) bytes)"
