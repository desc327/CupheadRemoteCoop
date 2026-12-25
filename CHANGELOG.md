# 更新日志（Changelog）

本项目遵循语义化版本规范，每次改动均同步至 GitHub 仓库与 Releases。

## [v1.2.1] - 2026-12-25
### 修复
- **修复进入关卡后 1P 看不到 2P 移动与操作**：将 `PlayerSync` 拆分为 `ResetSession()` 与 `ResetForSceneChange()`，切图不再重置发包序号 `_sendSeq`，彻底解决房主把 2P 在关卡内的新包误判为旧包丢弃的问题，并增加序号归零自动恢复与双向首帧日志。
- **修复 2P 画面中生物/杂兵偶发隐身与消失**：移除 `EntitySync` 对敌方 `DamageReceiver` 坐标的层级哈希强覆写，避免跑酷关（Run & Gun）及召唤类 Boss 中同名 `(Clone)` 实体哈希碰撞导致生物被瞬移出屏幕或与动画冲突。

## [v1.2.0] - 2026-12-25
### 新增
- **UDP 升级为 IPv6 + IPv4 双栈直连**：自动识别并展示房主公网 IPv6 地址（`[IPv6]:27066`），支持一键复制，国内宽带支持 IPv6 时可完全绕过第三方 VPN 走物理直连。
- **Steam IPC 握手失败精准诊断**：直接尝试 `SteamAPI.Init()` 并在检测到 `steam.exe` 进程存在但握手失败时提示权限/代理（如 Steam++）冲突排查方法。

### 修复
- **彻底修复 2P 无法更换装备及关闭装备栏卡死**：
  - 拦截 `AbstractEquipUI.Close()`，允许 1P 与 2P 在大地图完全独立打开与关闭装备栏，不再卡死在「等待另一名玩家」背面；
  - 装备栏激活时禁用远端玩家卡片输入并屏蔽远端 `EquipMenu` 按键；
  - 在 `InputBridge` 中将摇杆与方向轴合成为 `MenuLeft / MenuRight / MenuUp / MenuDown` 边沿；
  - 同步存档时自动将 1P 已解锁武器、大招与护符镜像至 2P 仓库。
- **修复大地图暂停误同步**：限定 `PauseSync` 仅在战斗关卡内生效，一方在大地图开装备栏不再冻结另一方。

## [v1.1.0] - 2026-12-25
### 新增
- **原生主菜单入口与全键盘/手柄联机面板**：在茶杯头主菜单直接注入原生风格「远程联机」选项，游戏内快捷呼出键调整为 `F8`，全程支持键盘方向键/WASD 与手柄十字键/摇杆/A/B 导航（打开面板时同步解锁鼠标显示）。
- **内置 Steam 好友列表扫描与一键直连**：支持直接选择在线 Steam 好友发邀请，或自动扫描正在开房的茶杯头好友一键加入。
- **UDP 900B MTU 自动分片与 GZip 存档压缩**：彻底解决大尺寸存档/切图包在 VPN 隧道下超过 MTU 被丢弃的问题。
- **战斗双端 60FPS 同步锁帧**（默认开启，可在设置切换）与 `BossState` 攻击模式索引同步。

### 修复
- **修复 Steam 回调丢事件**：采用 `CallResult<T>` + 全局 `Callback<T>` + `SteamUtils.GetAPICallResult` 三重完成保障并主动泵送 `SteamAPI.RunCallbacks()`。
- **修复 `FixedUpdate` 漏按键与操作延迟**：分离 `Update` / `FixedUpdate` 按键边沿锁存，新增按键变化 0ms 即时推包。

## [v1.0.0] - 2026-12-25
### 初始发布
- 搭建基于 **BepInEx 5 + Harmony + .NET 3.5** 的茶杯头双人远程联机 Mod 完整框架。
- 实现 **混合主机权威 + 双端 0ms 本地操作** 架构（`InputBridge`、`PlayerSync`、`CombatSync`、`SceneSync`、`PlayerSlotPatches`）。
- 实现 **Steam P2P + 直连 UDP** 双通道传输、客机存档安全备份隔离、本地公平受击判定、幽灵格挡（Parry）复活与全 Boss 通用血量/阶段对齐。
