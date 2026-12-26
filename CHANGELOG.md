# 更新日志（Changelog）

本项目遵循语义化版本规范，每次改动均同步至 GitHub 仓库与 Releases。

## [v1.4.0] - 2026-12-26
### 修复与低延迟优化
- **彻底修复双人联机格挡（Parry）延迟与双倍顿帧卡顿**：
  - 定位到核心根因：茶杯头原版在每次格挡命中（`AbstractParryEffect.hit_cr`）与释放大招（`StartSuper`）时会调用 `PauseManager.Pause/Unpause` 实现 `0.185s` 顿帧；此前 Mod 全局 Hook 了 `PauseManager`，导致每次格挡都会向客机广播可靠 `PauseSync` 包并与客机本地格挡顿帧冲突，引发 `200~450ms` 双重定格或提前解冻；
  - 改为仅 Hook 真正暂停菜单 `AbstractPauseGUI.PauseGameplay / UnpauseGameplay`（排除装备栏），格挡与大招顿帧彻底不再通过网络来回互锁；
  - 幽灵复活位置同步由 `30Hz` 提升至 `60Hz` 并收紧位置收敛，格挡/冲刺期间提升远端位置追赶权重，大幅改善双人格挡粉色物体与互救幽灵的手感。
- **全链路消除 25~33ms 软件管线延迟（Steam 与 UDP 双模式同时受益）**：
  - 调整 `Plugin.Update()` 帧管线顺序，改为「先收网包 (`PollNetwork`) → 再采样本机并提交本帧远端输入 (`SampleFrame`) → 同帧立即发送 (`TickSync`)」，消除整整 1 帧（`16.7ms`）的接收缓存延迟；
  - 修复 `PlayerSync.Tick()` 中 `ConsumeLocalInputDirty()` 在节流窗口内误清空脏标记的问题，并为所有按键按下边沿（跳跃/格挡/冲刺/大招/射击）开启 `0ms` 零节流即时推包；
  - 将 UDP 可靠包重传间隔降至 `25ms` 并提升接收线程优先级。
- **Steam 中继/直连状态可视化与日志诊断**：
  - 右上角实时角标与联机面板直接区分显示 `Steam直连` 与 `Steam中继` 并将通道状态写入日志，方便一键判断是否因代理/TUN 或 NAT 触发了 Valve 海外中继。

## [v1.3.3] - 2026-12-26
### 修复
- **修复从主菜单进入「远程联机」时确认键穿透误触「创建 Steam 房间」**：
  - 此前在茶杯头主菜单按确认键（`Enter`/`Z`/`Space`/手柄 `A`）打开「远程联机」面板时，同一按键会在当前/下一帧穿透到 `CoopOverlayUI`，瞬间自动触发第 1 项「创建 Steam 房间」并直接跳进「联机房间」页，导致玩家看不到主页面的「UDP 直连建房 / UDP 直连加入」等全部入口；
  - 新增开屏输入吸收机制（`InputBridge.AbsorbMenuOpenInput()`）与关闭面板 2 帧防穿透保护，彻底隔绝打开/关闭联机菜单时的误触，并在房间页「断开联机」旁标注「返回主页」。

## [v1.3.2] - 2026-12-26
### 修复
- **彻底修复 Steam 创建房间卡在「正在创建 Steam 房间...」与 `Steamworks is not initialized` 根因缺陷**：
  - 此前 `SteamTransport.IsSteamAvailable()` 在启动首帧直接读取 `SteamManager.Initialized` 属性，触发其 getter 在首个引导场景自动创建一个未挂载 `DontDestroyOnLoad` 的孤立 `SteamManager`；切换至标题场景时该对象被 Unity 销毁并调用 `SteamAPI.Shutdown()`，同时 `s_EverInialized` 保持为 `true`，导致游戏原生 `OnlineInterfaceSteam.Init()` 抛出 `Tried to Initialize the SteamAPI twice in one session!`，使整局游戏的 Steam P2P、建房及成就/DLC 接口全部失效并持续刷出异常日志；
  - 改为通过反射无副作用读取 `SteamManager.s_instance` 与 `m_bInitialized`，等待游戏自身在 `Cuphead.Current`（`DontDestroyOnLoad`）下正常创建 `SteamManager` 后再注册回调；
  - 为 `CreateHostLobby`、`JoinLobby`、`Poll` 增加完整异常捕获与原生客户端存活校验，杜绝卡死与日志刷屏。
- **精细化中英文排版字距**：微调 `LetterSpacing` 系数（主标题 `24` / 菜单行 `10` / 状态与提示 `8`），消除中文挤压的同时避免 `Steam` 等英文单词被过度拉宽。

## [v1.3.1] - 2026-12-26
### 修复
- **修复原版中文字体重叠与行距错位**：
  - 将 uGUI 文本统一改为 `FontStyle.Normal`（消除茶杯头自带加粗中文字体叠加伪加粗导致的横向挤压重叠）；
  - 挂载游戏原生 `UnityEngine.UI.LetterSpacing` 字距组件，确保所有中英文字符间距均匀舒展；
  - 将选中项左右金色菱标改为独立 45° 旋转几何图形，移除行内 `<size>` 富文本标签，消除选中行垂直基线跳动；
  - 提高深棕暗角底透明度至 `96%~98.5%`，避免主菜单底层文字隐约透出干扰视线。

## [v1.3.0] - 2026-12-26
### 新增与界面全面重制
- **全新茶杯头原版主页风格 UI（原生 Unity uGUI 重写）**：
  - 彻底移除旧版 IMGUI 程序员方框界面，改用 `1280×720` 等比缩放的 Unity 原生 `Canvas` 渲染；
  - 自动捕获并复用茶杯头主菜单（`SlotSelectScreen`）的真实官方字体与选中配色，搭配程序化 1930s 深棕暖色剧场暗角底、动态微噪胶片颗粒与渐变分隔线；
  - 采用无框居中大号复古排版，选中项平滑缩放高亮并辅以金色复古小菱标（`◆`），底部配备原版风格按键提示条，与茶杯头主菜单画面高度统一；
  - 同时完整支持键盘方向键/WASD、手柄十字键/摇杆/A/B 以及鼠标悬停点击（零 `EventSystem` 依赖，全场景稳定可用）。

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
