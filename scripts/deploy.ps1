param(
    [string]$CupheadDir = "D:\steam\steamapps\common\Cuphead",
    [string]$Configuration = "Release",
    [switch]$RestoreOldMod
)

$ErrorActionPreference = "Stop"
$ProjectRoot = Split-Path -Parent $PSScriptRoot
$PluginsDir = Join-Path $CupheadDir "BepInEx\plugins"
$DisabledDir = Join-Path $CupheadDir "BepInEx\plugins_disabled"
$OldModDir = Join-Path $PluginsDir "CupheadOnline"
$OldModBackup = Join-Path $DisabledDir "CupheadOnline"
$TargetDir = Join-Path $PluginsDir "CupheadRemoteCoop"

if ($RestoreOldMod) {
    if (Test-Path $TargetDir) {
        Remove-Item $TargetDir -Recurse -Force
        Write-Host "[Restore] 已移除 CupheadRemoteCoop"
    }
    if (Test-Path $OldModBackup) {
        if (-not (Test-Path $PluginsDir)) { New-Item -ItemType Directory -Path $PluginsDir -Force | Out-Null }
        Move-Item $OldModBackup $OldModDir -Force
        Write-Host "[Restore] 已还原旧版 CupHeads 插件到: $OldModDir"
    } else {
        Write-Host "[Restore] 未发现备份的旧版插件: $OldModBackup"
    }
    exit 0
}

$dllPath = Join-Path $ProjectRoot "bin\$Configuration\CupheadRemoteCoop.dll"
if (-not (Test-Path $dllPath)) {
    Write-Host "[Deploy] 未检测到已编译 DLL，先自动编译..."
    & (Join-Path $PSScriptRoot "build.ps1") -Configuration $Configuration -CupheadDir $CupheadDir
}

# Isolate conflicting CupheadOnline (CupHeads) plugin into plugins_disabled backup folder
if (Test-Path $OldModDir) {
    if (-not (Test-Path $DisabledDir)) {
        New-Item -ItemType Directory -Path $DisabledDir -Force | Out-Null
    }
    if (Test-Path $OldModBackup) {
        $stamp = Get-Date -Format "yyyyMMdd-HHmmss"
        $OldModBackup = Join-Path $DisabledDir ("CupheadOnline_backup_" + $stamp)
    }
    Move-Item $OldModDir $OldModBackup -Force
    Write-Host "[Deploy] 已自动备份并隔离旧版 CupHeads 插件至: $OldModBackup"
}

if (-not (Test-Path $TargetDir)) {
    New-Item -ItemType Directory -Path $TargetDir -Force | Out-Null
}

Copy-Item $dllPath (Join-Path $TargetDir "CupheadRemoteCoop.dll") -Force

# Auto-migrate legacy F9 hotkey config to F8 when upgrading from v1.0.0
$cfgPath = Join-Path $CupheadDir "BepInEx\config\com.cuphead.remotecoopsync.cfg"
if (Test-Path $cfgPath) {
    $cfgText = Get-Content $cfgPath -Raw
    if ($cfgText -match "TogglePanelKey\s*=\s*F9") {
        $cfgText = $cfgText -replace "TogglePanelKey\s*=\s*F9", "TogglePanelKey = F8"
        $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
        [System.IO.File]::WriteAllText($cfgPath, $cfgText, $utf8NoBom)
        Write-Host "[Deploy] 已自动将配置文件快捷键从 F9 升级为 F8"
    }
}

Write-Host "[Deploy] 部署成功: $(Join-Path $TargetDir 'CupheadRemoteCoop.dll')"
Write-Host "[Deploy] 启动 Steam 茶杯头后在主菜单选「远程联机」或随时按 F8 打开联机面板。"
