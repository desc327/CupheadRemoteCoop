# CupheadRemoteCoop — 茶杯头低延迟远程双人联机 Mod

> 让 Steam 版《茶杯头（Cuphead）》突破「仅限本地双人」限制，实现 **双端 0ms 本地操作手感、原版无损画质、玩法与本地双人一致** 的原生远程联机 Mod。

---

## 核心特性

- **双端 0ms 本地操作手感**：房主（1P）与好友（2P）各自使用本机习惯的键盘或手柄直接操控角色，跳跃、冲刺、格挡（Parry）与射击本地即时响应，无需忍受视频串流（Remote Play / Parsec）的编解码延迟与画质压缩。
- **原版双人玩法完整复刻**：直接驱动游戏原生 `PlayerManager.Multiplayer` 机制，完整保留双人 Boss 血量倍率、大地图双人漫游、各自独立装备栏配装、队友死亡幽灵格挡复活、平台跑酷关、飞行射击关以及 DLC 圣杯小姐（Ms. Chalice）。
- **公平的本地受击判定**：双方各自在本地画面评估自身是否中弹，避免因网络抖动出现「明明躲开了却被空气打中」的糟糕体验；Boss 血量、阶段切换与胜负结算由房主权威同步。
- **全键盘 / 手柄原生交互体验**：
  - 在游戏主菜单直接注入原生风格 **「远程联机」** 选项；
  - 游戏内随时按 **`F8`** 呼出/收起联机面板，全程支持键盘方向键/WASD 与手柄十字键/摇杆/A/B 操作（打开时亦自动解锁鼠标）。
- **双模低延迟网络传输**：
  - **Steam 好友联机**：复用游戏自带 `Steamworks.NET`，免公网 IP 与端口映射，内置在线 Steam 好友扫描、一键邀请与房间码加入；
  - **直连 UDP（IPv6 + IPv4 双栈）**：支持公网 IPv6 直连（免第三方组网零中转延迟）、局域网及 EasyTier / Tailscale / ZeroTier / 蓝盾等虚拟局域网，内置 **900B MTU 自动分片 + GZip 压缩**，适配各类 VPN 隧道。
- **客机存档绝对安全**：联机期间在内存中同步房主存档与解锁内容，屏蔽客机写入本地/云存档；断开联机后自动还原客机原始个人存档。

---

## 快速安装与使用

### 1. 直接安装（推荐普通玩家）
前往本仓库右侧 **[Releases](../../releases)** 下载最新版本的 `CupheadRemoteCoop-FriendPack.zip`：
1. 解压压缩包；
2. 双击运行 **`一键安装到茶杯头.bat`**（自动定位 Steam 茶杯头目录，安装 BepInEx 5 与联机插件，并自动备份隔离可能冲突的旧版第三方联机插件）；
3. 通过 Steam 启动茶杯头（房主与好友需安装相同版本）。

### 2. 联机操作流程
在主菜单选择 **「远程联机」**，或在游戏中随时按 **`F8`** 打开联机菜单：

- **方式 A：Steam 好友联机（推荐，免配置）**
  - **房主（1P）**：选择「Steam 联机 · 创建房间」→ 选择「邀请 Steam 好友」在内置列表选人发邀请（或复制房间码发给好友）。
  - **好友（2P）**：选择「Steam 联机 · 加入好友房间」自动扫描好友房间一键加入（或接受 Steam 邀请 / 粘贴房间码）。
- **方式 B：UDP 极速直连（公网 IPv6 / 局域网 / EasyTier / Tailscale）**
  - **房主（1P）**：选择「UDP 直连 · 创建房间」（默认端口 `27066`），若本机有公网 IPv6 面板会自动识别并支持一键复制。
  - **好友（2P）**：选择「UDP 直连 · 加入房间」→ 粘贴房主地址 →「立即直连加入」。

> **低延迟与 Steam 故障排查提示**：
> - 若点击 Steam 联机提示「检测到 Steam 进程但握手失败」，通常是 `Steam++`（Watt Toolkit）或管理员权限不一致导致 Steamworks IPC 失效：请彻底退出 Steam 与 Steam++，以普通权限重启 Steam 后再从库中启动游戏。
> - 联机时建议关闭代理软件的 **TUN 全局虚拟网卡模式**，避免 UDP 流量绕路或破坏 P2P 打洞与 IPv6 直连。

---

## 技术架构概览

本项目针对茶杯头 **Unity 2017.4.9 (x64 Mono / CLR 2.0)** 与 **BepInEx 5.4.x + Harmony** 构建，采用 **混合主机权威 + 双端本地零延迟操控** 架构：

```text
CupheadRemoteCoop/
├── CupheadRemoteCoop.csproj      # .NET Framework 3.5 x64 工程配置
├── scripts/
│   ├── build.ps1                 # MSBuild 一键编译脚本
│   ├── deploy.ps1                # 本机部署与旧插件安全隔离/还原脚本
│   └── package-for-friend.ps1    # 好友一键安装包打包脚本
└── src/
    ├── Plugin.cs                 # BepInEx 插件入口、F8 热键与 FixedUpdate 周期管理
    ├── Net/
    │   ├── ITransport.cs         # 传输层抽象与协议定义
    │   ├── PacketCodec.cs        # 零分配二进制编解码 + GZip 压缩
    │   ├── SteamTransport.cs     # Steam 大厅 / P2P 三重回调 + 好友扫描
    │   └── UdpTransport.cs       # IPv6+IPv4 双栈 UDP + 900B MTU 可靠分片层
    ├── Session/
    │   ├── CoopSession.cs        # 会话状态机、握手、RTT 心跳与 60FPS 战斗锁帧
    │   └── SaveLoadoutSync.cs    # 客机存档保护、双人配装实时同步与独立装备栏补丁
    ├── Sync/
    │   ├── InputBridge.cs        # Rewired 双循环(Update/FixedUpdate)零延迟输入桥接
    │   ├── PlayerSlotPatches.cs  # 原生双人槽位激活与防手柄断线弹窗
    │   ├── PlayerSync.cs         # 按键变化即时推包 + 60Hz 状态流与平滑纠偏
    │   ├── CombatSync.cs         # 本地受击、幽灵 Parry 复活、全 Boss 血量/阶段/模式对齐
    │   ├── SceneSync.cs          # 房主权威切图、统一 RNG 种子与双端加载就绪屏障
    │   └── MainMenuPatch.cs      # 主菜单「远程联机」原生入口注入与光标解锁
    └── UI/
        └── CoopOverlayUI.cs      # 原版主页风格 Unity uGUI 联机界面（复用游戏字体 + 键盘/手柄/鼠标支持）
```

---

## 从源码编译（Windows）

环境要求：Steam 正版茶杯头（已安装 BepInEx 5 x64）+ Visual Studio 2019/2022（含 .NET Framework 3.5 目标包）。

```powershell
# 编译 Release x64 DLL（可传 -CupheadDir 指定你的游戏目录）
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 -CupheadDir "D:\steam\steamapps\common\Cuphead"

# 部署到本机茶杯头（自动备份并隔离冲突插件）
powershell -ExecutionPolicy Bypass -File .\scripts\deploy.ps1 -CupheadDir "D:\steam\steamapps\common\Cuphead"

# 打包发给好友的一键安装包 ZIP
powershell -ExecutionPolicy Bypass -File .\scripts\package-for-friend.ps1 -CupheadDir "D:\steam\steamapps\common\Cuphead"
```

---

## 变更记录与协议

- 完整版本改动见 [CHANGELOG.md](CHANGELOG.md)
- 开源协议：[MIT License](LICENSE)
