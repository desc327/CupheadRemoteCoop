param(
    [string]$CupheadDir = "D:\steam\steamapps\common\Cuphead",
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$ProjectRoot = Split-Path -Parent $PSScriptRoot
$DllPath = Join-Path $ProjectRoot "bin\$Configuration\CupheadRemoteCoop.dll"

if (-not (Test-Path $DllPath)) {
    & (Join-Path $PSScriptRoot "build.ps1") -Configuration $Configuration -CupheadDir $CupheadDir
}

$DistRoot = Join-Path $ProjectRoot "dist"
$PackDir = Join-Path $DistRoot "CupheadRemoteCoop-FriendPack"
$ZipPath = Join-Path $DistRoot "CupheadRemoteCoop-FriendPack.zip"

if (Test-Path $PackDir) { Remove-Item $PackDir -Recurse -Force }
if (Test-Path $ZipPath) { Remove-Item $ZipPath -Force }
New-Item -ItemType Directory -Path $PackDir -Force | Out-Null

# Bundle BepInEx 5 runtime files from local game directory so friend gets a 1-click all-in-one install!
$PayloadDir = Join-Path $PackDir "files"
New-Item -ItemType Directory -Path (Join-Path $PayloadDir "BepInEx\core") -Force | Out-Null
New-Item -ItemType Directory -Path (Join-Path $PayloadDir "BepInEx\plugins\CupheadRemoteCoop") -Force | Out-Null

foreach ($rootFile in @("winhttp.dll", "doorstop_config.ini", ".doorstop_version")) {
    $src = Join-Path $CupheadDir $rootFile
    if (Test-Path $src) {
        Copy-Item $src (Join-Path $PayloadDir $rootFile) -Force
    }
}

$bepCoreSrc = Join-Path $CupheadDir "BepInEx\core"
if (Test-Path $bepCoreSrc) {
    Copy-Item (Join-Path $bepCoreSrc "*") (Join-Path $PayloadDir "BepInEx\core") -Recurse -Force
}

Copy-Item $DllPath (Join-Path $PayloadDir "BepInEx\plugins\CupheadRemoteCoop\CupheadRemoteCoop.dll") -Force

# Encode Chinese prompts as Base64 UTF-8 so install.ps1 is 100% ASCII-safe on any Windows codepage
function ToB64([string]$s) { [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($s)) }

$bTitle   = ToB64 "=== 茶杯头低延迟远程联机 Mod 一键安装工具 ==="
$bAskPath = ToB64 "未自动找到茶杯头路径，请粘贴 Cuphead 游戏根目录（包含 Cuphead.exe）"
$bBadPath = ToB64 "路径无效，未找到 Cuphead.exe："
$bTarget  = ToB64 "目标游戏目录："
$bBackup  = ToB64 "已自动备份冲突的旧联机插件到："
$bDone    = ToB64 "安装完成！请通过 Steam 启动茶杯头，主菜单选「远程联机」或随时按 F8 打开面板。"
$bExit    = ToB64 "按回车键退出"

$installPs1 = @"
`$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
function U([string]`$b) { [System.Text.Encoding]::UTF8.GetString([Convert]::FromBase64String(`$b)) }

Write-Host (U "$bTitle") -ForegroundColor Cyan

`$cupheadDir = `$null
`$regSteam = (Get-ItemProperty -Path "HKCU:\Software\Valve\Steam" -ErrorAction SilentlyContinue).SteamPath
`$candidates = @()
if (`$regSteam) { `$candidates += `$regSteam }
`$candidates += @("C:\Program Files (x86)\Steam", "D:\Steam", "D:\SteamLibrary", "E:\SteamLibrary")

foreach (`$base in `$candidates) {
    `$vdf = Join-Path `$base "steamapps\libraryfolders.vdf"
    if (Test-Path `$vdf) {
        `$raw = Get-Content `$vdf -Raw
        `$ms = [regex]::Matches(`$raw, '"path"\s+"([^"]+)"')
        foreach (`$m in `$ms) {
            `$lib = `$m.Groups[1].Value -replace '\\\\', '\'
            `$tryPath = Join-Path `$lib "steamapps\common\Cuphead"
            if (Test-Path (Join-Path `$tryPath "Cuphead.exe")) {
                `$cupheadDir = `$tryPath
                break
            }
        }
    }
    if (`$cupheadDir) { break }
    `$direct = Join-Path `$base "steamapps\common\Cuphead"
    if (Test-Path (Join-Path `$direct "Cuphead.exe")) {
        `$cupheadDir = `$direct
        break
    }
}

if (-not `$cupheadDir) {
    `$cupheadDir = Read-Host (U "$bAskPath")
}

`$cupheadDir = `$cupheadDir.Trim().Trim('"')
if (-not (Test-Path (Join-Path `$cupheadDir "Cuphead.exe"))) {
    throw ((U "$bBadPath") + `$cupheadDir)
}

Write-Host ((U "$bTarget") + `$cupheadDir)

`$oldMod = Join-Path `$cupheadDir "BepInEx\plugins\CupheadOnline"
if (Test-Path `$oldMod) {
    `$disabled = Join-Path `$cupheadDir "BepInEx\plugins_disabled"
    New-Item -ItemType Directory -Path `$disabled -Force | Out-Null
    `$bak = Join-Path `$disabled ("CupheadOnline_" + (Get-Date -Format "yyyyMMdd-HHmmss"))
    Move-Item `$oldMod `$bak -Force
    Write-Host ((U "$bBackup") + `$bak) -ForegroundColor Yellow
}

`$filesDir = Join-Path `$PSScriptRoot "files"
Copy-Item (Join-Path `$filesDir "*") `$cupheadDir -Recurse -Force

Write-Host ""
Write-Host (U "$bDone") -ForegroundColor Green
Read-Host (U "$bExit")
"@

$installBat = "@echo off`r`nchcp 65001 >nul`r`npowershell -NoProfile -ExecutionPolicy Bypass -File `"%~dp0install.ps1`"`r`n"

$readmeTxt = @"
茶杯头低延迟远程联机 Mod（CupheadRemoteCoop v1.3.0）
======================================================

【一、安装方法（发给好友即可一键安装）】
1. 解压本压缩包。
2. 双击运行「一键安装到茶杯头.bat」（会自动查找 Steam 茶杯头目录，安装 BepInEx 5 与联机插件，并自动隔离可能冲突的旧联机 Mod）。

【二、打开与操作联机菜单（全程支持键盘 / 手柄）】
- 主菜单直接选择「远程联机」，或在游戏中随时按 F8 打开/收起。
- 方向键 / WASD / 手柄十字键与摇杆移动选项，Enter / Z / 空格 / 手柄 A 确认，Esc / X / 手柄 B 返回（同时支持鼠标）。

【三、低延迟联机方式（按推荐优先级）】
▶ 方式 1：公网 IPv6 直连 UDP（极限最低延迟，免蓝盾免中转！）
  - 房主（1P）：选「UDP 直连 · 创建房间」，面板会自动识别本机公网 IPv6 地址（如 [240e:...]:27066），选中一键复制发给好友。
  - 好友（2P）：选「UDP 直连 · 加入房间」->「从剪贴板粘贴 IP 地址」->「立即直连加入」。

▶ 方式 2：Steam 好友联机（免配置，支持 Valve SDR 节点与打洞）
  - 注意：若提示「检测不到 Steam / IPC 握手失败」，请先彻底退出 Steam++ 与 Steam，以普通权限重启 Steam 后再从库中启动游戏。
  - 房主（1P）：选「Steam 联机 · 创建房间」-> 选「邀请 Steam 好友」在内置列表选人发邀请（或复制房间码）。
  - 好友（2P）：选「Steam 联机 · 加入好友房间」自动扫描并一键加入。

▶ 方式 3：EasyTier / Tailscale / 蓝盾等虚拟局域网 + UDP 直连
  - 同样支持 IPv4 直连，内置 900B VPN MTU 自动分片与 GZip 压缩。

【四、v1.3.0 新增与修复】
- 全新茶杯头原版主页风格联机 UI：改用 Unity 原生 uGUI 复用游戏主菜单真实字体，无框居中复古排版 + 深棕胶片暗角底 + 金色菱标高亮，彻底告别旧版方框面板。
- 修复进入关卡后发包序号归零导致 1P 画面看不到 2P 移动和操作的问题，以及 2P 跑酷关生物隐身问题。
- 彻底修复 2P 装备栏卡死问题（双方可完全独立开关装备栏并即时同步配装）。
- 升级 UDP 为 IPv6 + IPv4 双栈直连，并支持自动识别公网 IPv6 地址。
"@

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText((Join-Path $PackDir "install.ps1"), $installPs1, $utf8NoBom)
[System.IO.File]::WriteAllText((Join-Path $PackDir "一键安装到茶杯头.bat"), $installBat, [System.Text.Encoding]::ASCII)
[System.IO.File]::WriteAllText((Join-Path $PackDir "使用说明.txt"), $readmeTxt, $utf8NoBom)

Compress-Archive -Path (Join-Path $PackDir "*") -DestinationPath $ZipPath -Force
$zipInfo = Get-Item $ZipPath
Write-Host "[Package] 好友一键安装包已生成: $($zipInfo.FullName) ($([math]::Round($zipInfo.Length / 1KB, 1)) KB)"
