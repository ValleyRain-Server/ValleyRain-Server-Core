# ValleyRain 项目概览

> 本文档基于当前工作区代码（`v0.9.13-alpha`，插件 API v6）整理，面向后续开发、调试与优化。
> 最后核对：2026-12-06；`dotnet build ValleyRain.slnx -c Release` 与 4 个示例插件的 Release 构建均通过（0 警告 / 0 错误）。

---

## 1. 项目定位与核心功能

**ValleyRain** 是把《星露谷物语》（Stardew Valley）改造成**无 GUI 原生无头服务端**的实验性项目：不启动游戏画面，直接加载反编译得到的游戏程序集，通过反射 + mock 构造一个纯控制台服务器，让农场在房主下线后继续在线、玩家可随时连入。

核心功能：

| 能力 | 说明 |
| :--- | :--- |
| 无头运行 | 剥离 GUI / 渲染，Mock 纹理与字体，可在 1 核 / 512 MB 级别环境运行 |
| 多人联机 | 基于 `Lidgren.Network` 实现星露谷多人消息层：发现、连接审批、握手、传送、聊天、跨图同步 |
| 世界托管 | 权威世界构建、农舍与小屋、farmhand 槽位、玩家介绍、昼夜切换、隔夜结算 |
| 存档管理 | 直接读写游戏标准 XML 存档到服务端 `saves/`，支持世界选择、原子保存、zip 备份回滚 |
| 运维终端 | 全屏 TUI 仪表盘（状态栏 / 玩家列表 / 日志 / 命令输入）与纯滚动日志双模式 |
| 多实例与独立面板 | `instances/<id>/` 隔离配置、mod、插件、存档、日志与端口，旧根目录数据首次启动自动迁移到 `instances/default`；`ValleyRain.exe --panel` 纯面板模式（默认 `http://127.0.0.1:24640/`）管理实例创建、复制、启停、重启、删除与日志；`--panel --tui` 提供多实例主控 TUI |
| 离线 WebUI | 面板 `/i/<id>/` 统一托管实例 WebUI：运行时反向代理到实例 RemoteApi，停止时由面板离线 API 直接读写实例目录（配置、mod、插件、日志、存档、备份、访问控制、存储清理） |
| 命令与权限 | 32 条内置命令，Player / Operator / Console 三层权限，`ops.json` 持久化管理员 |
| 插件系统 | 自有 `.vsp` 插件包、隔离加载、热重载、34 个事件、优先级监听器、生命周期钩子、权限节点、资源/本地化、异步调度、圈地与锁箱、仓库与在线更新 |
| 规则引擎 | `rules/*.json` 条件 + 动作，无需编译即可扩展服务端行为 |
| 自动化客户端 | `src/ValleyClient` 无头协议客户端，用于端到端联调与掉落物/同步验证 |

> 当前定位仍是**实验性**：完整游戏逻辑（农业、季节推进、NPC、任务、节日等）尚未实现，且高度依赖游戏内部实现，游戏版本升级后容易失效。

---

## 2. 技术栈

| 维度 | 选型 |
| :--- | :--- |
| 语言 / 运行时 | C#，`.NET 8`（`net8.0`），`Nullable` 开启，`AllowUnsafeBlocks` |
| 应用类型 | 控制台可执行程序（无 GUI 依赖） |
| 网络 | `Lidgren.Network`（UDP），默认端口 `24642/udp` |
| 图形/内容兼容层 | `MonoGame.Framework.dll`、`xTile.dll`（仅类型与资源加载，不实际渲染） |
| 游戏程序集 | `Stardew Valley.dll`、`StardewValley.GameData.dll`（直接引用，来自 `deps/`） |
| 原生库 | `liblwjgl_lz4.dll`（Windows x64 / ARM64 需匹配架构） |
| 数据格式 | JSON（`System.Text.Json`）、XML（星露谷存档）、ZIP（`.vsp` 插件包 / 备份） |
| 终端 UI | 自研 ANSI/VT 备用屏差分渲染（无第三方 TUI 库） |
| 构建 / CI | `dotnet publish`，GitHub Actions（Windows x64 / ARM64 自包含发布） |
| 许可 | Apache License 2.0（`deps/` 下游戏程序集不在授权范围） |

---

## 3. 总体架构

### 3.1 启动链路

```
Terminal.Initialize / Log / Banner
        │
ConfigLoader.Load(args) + SaveSelection.Resolve        # 分层配置 + 世界选择
        │
TuiApp.TryStart(args, config)                          # 真实终端下接管全屏仪表盘
        │
PluginHost.LoadAll(config)                             # 扫描 .vsp（尚未 Initialize）
        │
HeadlessRuntime.Initialize()                           # 反射桥接 GameInternals，初始化无 GUI Game1
        │
WorldManager.InitializeWorld(worldSave)                # 新建/加载权威世界
        │
NetServer(Lidgren) + HeadlessGameServer                # UDP 传输 + IGameServer 适配
        │
RegisterBuiltInCommands() / RulesEngine.Initialize() / PluginHost.StartAll()
        │
SimulationLoop.RunUntilShutdown()                      # 单线程 60Hz 主循环
        │
PerformGracefulShutdown()                              # 保存、断连、插件卸载
```

### 3.2 线程模型（关键不变量）

- **模拟线程唯一权威**：`SimulationLoop` 以 16 ms（约 60 Hz）单线程推进游戏状态；网络收发、命令执行、插件回调、规则动作都在该线程完成，可直接读写 `Game1` / `Farmer`，无需锁。
- **TUI 渲染线程只读快照**：`TuiData` 提供不可变快照 + 环形日志缓冲（2000 条），渲染线程（约 12.5 Hz）不触碰游戏对象；命令通过 `ConsoleCommandReader.Enqueue` 回传给模拟线程。
- **隔夜结算同步执行**：`OvernightCoordinator` 在 `NewDaySynchronizer` 屏障内直接泵网络消息，零后台线程、零并发状态访问。
- **后台任务回归主线程**：插件下载/更新完成后，通过 `Program.DrainMainThreadTasks` 回到模拟线程安装与重载。

```
┌──────────────── 模拟线程（权威） ────────────────┐
│ SimulationLoop 60Hz                              │
│  ├─ 命令队列 / BackupManager.Tick / 插件调度器   │
│  ├─ HeadlessGameServer.receiveMessages/sendMessages
│  ├─ 世界与天气、时间、FarmerTeam、传送            │
│  └─ ServerEvents 同步派发 → 插件 / 规则引擎      │
└───────────────┬──────────────────────────────────┘
                │ TuiData.Snapshot（只读）
┌───────────────▼──────────────┐
│ TUI 渲染线程（12.5Hz 差分渲染）│  ← 键盘/鼠标输入 → 命令队列
└──────────────────────────────┘
```

### 3.3 无头实现要点

- `HeadlessContentManager`：Mock `Texture2D` / `SpriteFont` 等资源，避免创建图形设备。
- `HeadlessDisplayDevice`：为 `xTile` 提供无显示设备实现。
- `HeadlessRuntime`：集中反射桥接（`GameInternals`），注入 `Game1` 静态字段、`Multiplayer`、`NullSDKHelper` 等。
- `FormatterServices.GetUninitializedObject`：绕过构造函数与 XNA 图形上下文检查（代码中统一 `#pragma warning disable SYSLIB0050`）。

---

## 4. 目录结构与模块职责

```
ValleyRain/
├─ ValleyRain.slnx                 # 解决方案：服务端 + 无头客户端
├─ src/
│  ├─ ValleyRain/                  # 服务端主工程
│  │  ├─ Program.cs                # 启动入口（配置/运行时/世界/网络/主循环）
│  │  ├─ Program.Commands.cs       # 32 条内置命令注册与分发
│  │  ├─ Program.Shutdown.cs       # 优雅停服与自动存档
│  │  ├─ HeadlessRuntime.cs        # 反射桥接与无 GUI 运行时初始化
│  │  ├─ HeadlessGameServer.cs     # IGameServer + Lidgren 会话/握手/广播
│  │  ├─ SimulationLoop.cs         # 60Hz 权威模拟循环
│  │  ├─ OvernightCoordinator.cs   # 睡觉投票与隔夜同步结算
│  │  ├─ WorldManager.cs           # 世界构建、小屋/家具、统计
│  │  ├─ SaveManager.cs            # 原子化 XML 存档读写
│  │  ├─ SaveSelection.cs          # 启动时枚举/交互选择世界
│  │  ├─ BackupManager.cs          # 定时/手动 zip 备份与保留策略
│  │  ├─ ServerConfig.cs           # 分层配置模型与默认值
│  │  ├─ ConfigLoader.cs           # config.json / 环境变量 / CLI 解析与保存
│  │  ├─ ServerCommand.cs          # 命令模型、权限与注册表
│  │  ├─ ConsoleCommandReader.cs   # 控制台输入、历史、队列
│  │  ├─ Protocol.cs               # 协议消息常量与诊断描述
│  │  ├─ HeadlessContentManager.cs # 内容资源探测与图形 Mock
│  │  ├─ HeadlessDisplayDevice.cs  # xTile 显示设备 Mock
│  │  ├─ MockLidgrenMessageUtils.cs# 网络消息构造辅助
│  │  ├─ Cli/                      # Banner、Log、Style、Terminal、ConsoleUi
│  │  ├─ Cli/Tui/                  # TuiApp、TuiData、TuiInput、TuiScreen、TuiText
│  │  ├─ Commands/                 # 游戏内聊天命令、ops.json、聊天发送、运行时设置
│  │  ├─ Plugins/                  # 插件系统与规则引擎（见第 6 节）
│  │  ├─ Content/                  # 游戏资源（不纳入版本库，本地已有 3561 个文件）
│  │  └─ deps/                     # 游戏程序集与原生依赖（已提交）
│  └─ ValleyClient/                # 无头自动化客户端
│     ├─ Program.cs                # 连接、加入、聊天、睡觉、掉落物探测
│     ├─ ClientBootstrap.cs        # 复用服务端无 GUI 初始化
│     ├─ HeadlessClient.cs         # 客户端网络/状态机
│     └─ DebrisProbe.cs            # 掉落物同步验证
├─ samples/                        # ExamplePlugin / WelcomePlugin / LoginPlugin / BundleSample / rules
├─ docs/                           # v0.6 文档、插件 API、静态 Wiki（commands/permissions）
├─ tools/pack-plugin.ps1           # 插件打包为 .vsp
├─ .github/workflows/              # 构建、发布、README/发布卡片渲染
├─ config.json（运行时生成）        # 服务端配置
├─ ops.json（运行时生成）           # 管理员列表
├─ saves/ + backups/（运行时生成）  # 世界存档与备份
├─ plugins/ + rules/（运行时生成）  # 插件包与规则
└─ README.md / README_zh.md / NOTICE / LICENSE
```

### 4.1 关键模块说明

| 模块 | 职责与要点 |
| :--- | :--- |
| `Program.cs` | 固定启动顺序；把端口占用等前置错误包装为 `StartupException`（不带堆栈） |
| `HeadlessGameServer` | 大厅/活跃会话隔离；未完成 `PlayerIntroduction` 的连接不收游戏广播；按 `FarmerID` 校验发送者；实现 `IGameServer` |
| `SimulationLoop` | 无人在线暂停时钟；有人在线推进 10 分钟刻度；更新地点、仲裁 `FarmerTeam`、瞬时完成传送、刷新 Netcode 增量 |
| `OvernightCoordinator` | 处理 `sleep` ReadySynchronizer；支持 `Host.AutoSleep = players / always / off` |
| `SaveManager` | 单轨原子化 XML 存档，直接写入服务端 `saves/`，不污染 `%APPDATA%` |
| `BackupManager` | 启动前快照、定时快照、过夜保存后与关服保存后快照、手动 `backup`，按 `Backup.Keep` 清理旧包 |
| `ServerSettings` | `config.json` 运行时可编辑键注册表，区分“热生效 / 重启生效” |
| `OpStore` | `ops.json` 管理员持久化，联机 ID 优先、名字兜底 |
| `GameChatCommands` | 解析游戏内 `/命令`，兼容输入法吞斜杠、全角符号与别名 |
| `ServerChat` | 以宿主身份发送聊天，自动按中文内容选择 `zh` 语言标签避免乱码 |
| `TuiApp` | 备用屏差分渲染、焦点切换、浮层（帮助/操作/插件/设置/存档/插件日志/插件配置/安装）、鼠标支持 |
| `ValleyClient` | 真实协议栈多进程无头客户端，用于手工/脚本化端到端验证 |

---

## 5. 核心依赖与版本

### 5.1 项目版本

| 项 | 值 |
| :--- | :--- |
| 服务端版本 | `0.9.13` |
| 展示版本 | `0.9.13-alpha` |
| 插件 API | v6 |
| 目标框架 | `net8.0` |
| 游戏资源版本 | Content `G1.6.15` |

### 5.2 `deps/` 二进制

| 文件 | 用途 |
| :--- | :--- |
| `Stardew Valley.dll` | 游戏核心程序集（反射/mock 的基础） |
| `StardewValley.GameData.dll` | 游戏数据模型 |
| `Lidgren.Network.dll` | UDP 网络库 |
| `MonoGame.Framework.dll` | XNA 兼容类型（不实际渲染） |
| `xTile.dll` | 地图/瓦片类型 |
| `liblwjgl_lz4.dll` | 存档 LZ4 原生压缩（按 CPU 架构提供 x64 / ARM64 版本） |
| `System.Data.HashFunction.*.dll` | xxHash 等哈希支持 |

> `csproj` 会把 `deps/` 下除直接引用外的 DLL 一并复制到输出/发布目录，发布包不依赖本机游戏安装路径。
> 架构相关文件按 RID 选择：`win-arm64` 发布时用 `deps/liblwjgl_lz4.arm64.dll`、`frp/frpc.arm64.exe` 顶替同名 x64 原件；同时把**发布副本**里 `Stardew Valley.dll` 的 PE 架构字段由 `0x8664` 改写为 `0xAA64`（该程序集为纯 IL，但 .NET 会按 PE 架构拒绝跨架构加载），仓库内 `deps/` 原件保持不变。

---

## 6. 已实现的主要功能模块

### 6.1 服务端核心

- 无 GUI 启动、Content 资源自动探测（服务端目录、当前目录、用户目录、ProgramData、Steam 库、注册表）与缺资源中文提示。
- 权威世界构建：全地图、农舍、预分配 4 座农工小屋与初始家具礼盒。
- 单线程 60 Hz 模拟、无人在线自动暂停游戏时间、10 分钟游戏刻度换算。
- 多人握手、farmhand 列表/新建、玩家/地点介绍、位置根同步、跨图传送、聊天、`FarmerTeam` 同步。
- 昼夜切换 `NewDaySync` / `NetReady` 同步、睡觉投票、隔夜结算、farmhand 存档落盘。
- 优雅停服：保存世界、断开客户端、插件卸载、备份。

### 6.2 运维与终端

- 全屏 TUI：顶部状态（在线人数/日期/运行时长/TPS/内存）、玩家列表、滚动日志、命令输入；`F6` 焦点、`F1` 帮助、日志过滤/滚动、鼠标点击与滚轮。
- 纯滚动日志模式（`--no-tui` / `Console.Tui=false`）；Windows Server Core 自动降级并输出 `TUI Server Core detected`。
- 日志级别运行时切换、颜色能力探测、`NO_COLOR` / `FORCE_COLOR` 兼容。
- 世界存档列表/切换/删除、手动/定时备份、运行时配置修改。

### 6.3 命令与权限

- 三层权限：`Player`（7 条）、`Operator`（24 条）、`Console`（仅 `loglevel`；控制台始终最高权限）。
- 内置命令（32 条）：`help`、`list`、`who`、`time`、`motd`、`version`、`sleep`、`status`、`save`、`saves`、`backup`、`world`、`resync`、`setdate`、`settime`、`say`、`kick`、`ban`、`unban`、`banlist`、`op`、`deop`、`ops`、`give`、`heal`、`tp`、`money`、`plugins`、`rules`、`config`、`loglevel`、`stop`。
- 控制台与游戏内聊天共用同一命令注册表、权限检查与别名机制。

### 6.4 插件系统（`src/ValleyRain/Plugins/`）

| 文件 | 职责 |
| :--- | :--- |
| `PluginApi.cs` | 公共契约：`IValleyPlugin`、`IPluginContext`、各领域服务接口 |
| `PluginHost.cs` | 扫描/加载/卸载/热重载 `.vsp`，依赖排序、状态与统计 |
| `PluginManifest.cs` | `plugin.json` 清单解析与校验 |
| `PluginPackage.cs` | ZIP 包读取、程序集与私有依赖、`AssemblyLoadContext` 引用计数 |
| `PluginInstaller.cs` / `PluginRepository.cs` | 本地/URL/仓库安装、`sha256` 校验、更新检查与原子替换 |
| `PluginPermissions.cs` | `chat` / `players` / `world` / `commands` / `commands.admin` / `*` 运行时校验；命令权限按注册表判定 |
| `PluginStorage.cs` | `data/storage.json` 键值持久化（原子写） |
| `PluginScheduler.cs` | 间隔 / 一次性 / 每日任务，最小堆调度 |
| `PluginMetrics.cs` | 加载耗时、事件/命令/任务次数、耗时与异常、最后错误 |
| `PluginBus.cs` | 插件间发布订阅（同步派发、异常隔离） |
| `ServerEvents.cs` | 34 个服务端事件（开服/关服、存档加载、加入/离开、聊天、昼夜、存档、节日、传送、金币、生命/背包/技能/Buff/任务/机器/建筑/昏倒、玩家移动、开箱、入站包、插件生命周期等） |
| `PluginGameWatcher.cs` | 1 秒状态观察器，派生生命/背包/技能/Buff/任务/机器/建筑/节日/移动/开箱事件 |
| `PluginEventBus.cs` | 优先级监听器（Lowest…Monitor）、取消感知、异常隔离 |
| `PluginPackageWatcher.cs` | `plugins/*.vsp` 文件监视、防抖自动热重载 |
| `PluginRateLimiter.cs` | 插件命令/聊天每分钟限流 |
| `PermissionApi.cs` | 权限节点注册、玩家授权/撤销、OP 放行 |
| `ResourceApi.cs` | 内嵌资源、数据文件、本地化语言包 |
| `ProtectionApi.cs` | 圈地、箱子锁、成员与访问检查 |
| `PluginResult.cs` | 结构化结果与错误码 |
| `GameApi.cs` / `PlayerApi.cs` / `WorldApi.cs` / `FarmApi.cs` / `NpcApi.cs` / `QuestApi.cs` / `RecipeApi.cs` | 扁平门面与玩家/世界/农场/NPC/任务/配方 API |
| `PluginGameActions.cs` | 插件动作适配（踢人、传送、给物品、天气、时间等） |
| `RulesEngine.cs` | `rules/*.json` 事件 + 条件 + 动作，热重载，无编译扩展 |

插件能力要点：`.vsp` ZIP 容器、多插件包、依赖约束（`Name`、`Name>=1.2.0`、`Name^1.2.0`、`Name~1.2`、`Name=1.2.0`、区间）与循环检测、`plugins reload all` 按依赖拓扑序批量重载、最低服务端版本、隔离加载、`plugins reload/install/update/enable/disable/config/info/stats/doctor/search/repo/delete`、自动热重载、更新回滚、示例工程、`tools/pack-plugin.ps1` 与 `docs/plugin.schema.json`。

API 细节（v5 扩展）：启动期数据补丁（22 类 Data 目录，`content` 权限）、只读 `context.Data`、ModData（玩家/地点/对象/建筑/物品）、按世界 SaveData、ModRegistry/GetApi、Helper 门面、怪物查询/伤害/生成、特殊订单、商店、果树/动物/建筑/地形/地图对象、配偶/婚姻/邮件/离线玩家。v4 能力：玩家生命/力竭/恢复、结构化背包、Buff/装备/职业/技能经验/原版统计/邮件、地点列表与掉落物观察/清理、真实时钟状态、`IGameApi` 名字/联机 ID 双重重载、NPC 资料/生日/日程/礼物喜好、任务查询与增删完成、制作/烹饪配方与全物品类型搜索、调度器 `CancelAll`、命令 `TryRegister/Exists` 与基于注册表的权限判定、存储 `Clear`、插件配置原子写。

事件扩展：`PlayerHealthChanged`、`PlayerInventoryChanged`、`PlayerSkillLevelChanged`、`BuffsChanged`、`QuestCompleted`、`MachineReady`、`BuildingCompleted`、`PlayerPassedOut`、`FestivalEnded`，由 1 秒轮询观察器在模拟线程派发。

插件系统优化：`Plugins.AutoReload` 文件监视热重载、更新失败自动回滚、仓库 `sha256` 下载校验、`RequireExplicitPermissions` 显式权限模式、命令/聊天限流、`PluginAudit` 命令审计、调度器最小堆、事件/命令/任务耗时统计、`plugins doctor` 诊断、`plugin.schema.json` 与打包脚本校验。

### 6.5 无头自动化客户端

`src/ValleyClient` 复用服务端的无 GUI 初始化与内容管理器，可通过参数完成连接、加入、聊天、睡觉、传送与掉落物探测：

```
--server <host[:port]>  --content <path>  --item (O)388  --chunks 4
--timeout 20  --no-spawn  --spawn-client  --sleep <秒>
--keep-alive <秒>  --chat <文本>  --name <名称>
```

---

## 7. 配置系统

配置文件：可执行文件旁的 `config.json`（缺失时自动生成默认值）。优先级：**代码默认值 < config.json < 环境变量 < 命令行**。

| 配置段 | 关键项与默认值 |
| :--- | :--- |
| `Network` | `Port=24642`、`MaxConnections=16`、`ConnectionTimeoutSeconds=30`、`PingIntervalSeconds=5`、`MaximumTransmissionUnit=1200` |
| `World` | `FarmType=0`、`FarmName=HeadlessFarm`、`HostName=Host`、`Seed=0`、`StartingCabins=4`、`CabinsSeparate=false`、`MaxFarmhands=4`、`StarterParsnipSeeds=15`、`BundleType="Default"`（新档选 `Remixed` 则用混合礼包）、`BuildingPermission="On"`（`On`/`OwnedBuildings`/`Off`） |
| `Simulation` | `MillisecondsPerTenMinutes=7000`、`PassoutGraceMilliseconds=10000`（02:00 后强制昏倒宽限）、`PassoutKickTimeoutMilliseconds=15000`（无响应则断开，0 关闭）、`JoinTimeoutSeconds=120`（加入阶段超时）、`PeerSilenceTimeoutSeconds=120`（玩家静默断开）、`StaleSessionReclaimMilliseconds=15000`（重连接管旧会话） |
| `Paths` | `ContentPath=""`（自动探测）、`SavesDirectory="saves"`、`WorldSave=""`（最新存档）、`AskForWorldOnStartup=true` |
| `Logging` | `MinimumLevel="Info"` |
| `Host` | `AutoSleep="players"`、`SleepTime=2400`、`WelcomeMessage`、`Motd`、`AnnounceJoinLeave=true` |
| `Plugins` | `Enabled=true`、`Directory="plugins"`、`Disabled=[]`、`RequireExplicitPermissions=false`、`AutoReload=false`、`CommandsPerMinute=0`、`ChatsPerMinute=0`、`Profiling=true`、`SlowOperationMs=50`、`SlowAlertEnabled=true`、`SlowAlertCount=5`、`SlowAlertWindowSeconds=60` |
| `Console` | `Tui=true` |
| `Backup` | `Enabled=false`、`OnStartup=true`、`IntervalMinutes=0`、`AutoOnOvernight=true`、`AutoOnShutdown=true`、`Keep=7`、`Directory="backups"` |
| `Diagnostics` | `SlowTickMs=50`、`SummarySeconds=60`、`TickBudgetMs=12`、`DegradeUnderLoad=true`、`PluginHandlerWarnMs=500`（插件回调慢告警）、`PluginHandlerTripCount=10`（连续超时后自动停用监听器） |

命令行 / 环境变量：

| 参数 | 作用 |
| :--- | :--- |
| `--port <1024-65535>` | 覆盖 UDP 端口 |
| `--save <folder\|new>` | 指定启动世界或新建 |
| `--saves-dir <path>` / `VALLEY_SAVES_PATH` | 覆盖存档根目录 |
| `VALLEY_CONTENT_PATH` | 覆盖 Content 目录（优先级高于配置） |
| `VALLEY_GAME_PATH` | 指定游戏安装目录（原生依赖/资源兜底） |
| `--tui` / `--no-tui` | 强制启用/关闭全屏仪表盘 |
| `--log-level` / `--verbose` / `--quiet` / `VALLEY_LOG_LEVEL` | 日志级别 |
| `--color` / `--no-color` / `NO_COLOR` / `FORCE_COLOR` | 颜色控制 |

运行时通过 `config` 命令 / TUI 设置页修改：热生效项立即应用，传输/世界身份/路径/插件发现等标记为重启生效；`ConfigLoader.Save` 会用 baseline 防止一次性 CLI/环境变量覆盖被写回文件。

---

## 8. 构建、运行与部署

### 8.1 前置条件

- `.NET 8 SDK`（本机实测 SDK `10.0.404` 也可构建 `net8.0`）。
- 游戏资源 `Content`（当前 `G1.6.15`）：从 `content-*` 标签 Release 下载 `Content.zip` 解压到 `src/ValleyRain/Content`，或运行时用 `VALLEY_CONTENT_PATH` 指向。
- 无需 Steam 账号或客户端；发布包自带 .NET 运行时。

### 8.2 本地构建 / 运行

```powershell
# 构建
dotnet build src/ValleyRain/ValleyRain.csproj -c Release

# 运行服务端（默认 24642/udp）
dotnet run --project src/ValleyRain/ValleyRain.csproj -c Release

# 无头客户端联调
dotnet run --project src/ValleyClient/ValleyClient.csproj -c Release -- --server 127.0.0.1
```

首次启动会生成 `config.json`，并在交互终端询问/选择世界；`stop`（别名 `shutdown`、`quit`）优雅退出。

### 8.3 发布

```powershell
dotnet publish src/ValleyRain/ValleyRain.csproj -c Release -r win-x64 --self-contained true -o publish/win-x64
dotnet publish src/ValleyRain/ValleyRain.csproj -c Release -r win-arm64 --self-contained true -o publish/win-arm64
```

`csproj` 会把 `deps/` 原生依赖与 `Content/**` 复制到输出/发布目录，发布产物不依赖本机游戏安装。

### 8.4 CI / 发布流程

| 工作流 | 触发 | 内容 |
| :--- | :--- | :--- |
| `build-server.yml` | push / PR 到 `main`、`master`（`src/**`、`*.cs`、`*.csproj`、`*.slnx`）或手动 | 下载 Content → 发布 win-x64 / win-arm64 自包含 → 打 zip → 上传 Artifacts |
| `release.yml` | 推送 `v*` 标签或手动指定已存在标签 | 校验标签 → 构建并创建 GitHub Release |
| `readme-render.yml` | 文档/README 变更 | 渲染 README 相关产物 |
| `release-card.yml` | 发布相关 | 调用 `.github/scripts/render-release-card.mjs` 生成发布卡片 |

发布约定：服务端用 `v*` 标签；资源包用 `content-*` 标签（建议标记预发布，避免进入 Latest）；启动器为独立项目，不在本仓库维护，也不随本仓库发布。

### 8.5 防火墙

Windows 默认拦截入站 UDP，需放行端口（按实际端口调整）：

```bat
netsh advfirewall firewall add rule name="ValleyRain" dir=in action=allow protocol=UDP localport=24642
```

---

## 9. 代码规范与开发约定

- **空值与语言特性**：`Nullable` 开启、`ImplicitUsings` 开启；反射/序列化相关文件统一 `#pragma warning disable SYSLIB0050`。
- **注释语言**：类型/成员的 XML 文档注释以英文为主，面向玩家的控制台与聊天文案使用中文。
- **线程约束**：任何触碰 `Game1` / 世界状态的代码必须在模拟线程；TUI 与后台任务只能通过快照、队列、`DrainMainThreadTasks` 交互。
- **命令扩展**：在 `Program.Commands.cs` 通过 `ServerCommand` 注册，显式声明 `permission`（`Player` / `Operator` / `Console`）与 `scope`（如 `ConsoleOnly`）、别名与用法；控制台和游戏内自动共享。
- **配置扩展**：在 `ServerConfig` 增加强类型配置段与默认值；需要运行时修改时同步登记到 `ServerSettings`，标注是否 `NeedsRestart`。
- **插件边界**：公共 API 放在 `namespace ValleyRain`；插件不得引用宿主程序集之外的私有实现；权限在清单声明并在运行时校验；失败必须隔离到单个插件/包。
- **版本管理**：版本号写在 `ValleyRain.csproj`（`Version` / `InformationalVersion`），文档与 Wiki 顶部同步标注；发布依赖预推送标签。
- **依赖策略**：优先复用成熟方案；游戏程序集直接文件引用；本产品仅支持 Windows（Server Core / 普通版，x64 / ARM64），新增原生依赖需提供对应架构的 DLL 并确认复制规则。
- **提交与分支**：当前主分支 `main`；CI 在 push/PR 自动构建，发布走标签流程（不使用 `GITHUB_TOKEN` 推送工作流变更）。

---

## 10. 待开发 / 待优化 / 风险清单

### 10.1 功能缺口

- **完整游戏逻辑**：农业、季节推进、NPC、任务、节日等尚未实现；目前只 mock 运行服务器所需的最小状态。
- **SMAPI Mod 生态**：服务端当前不加载 SMAPI Mod；插件体系与 SMAPI 平行，仅覆盖服务端扩展。
- **启动器**：独立项目，不在本仓库维护，也不随本仓库发布。
- **自动化测试**：无单元测试工程；`ValleyClient` 为手工/脚本化端到端工具。

### 10.2 稳定性与兼容性

- 大量反射、`FormatterServices.GetUninitializedObject` 与图形 Mock，**游戏版本升级后极易失效**。
- 需要与游戏版本匹配的 `Content`（当前 `G1.6.15`），缺资源会启动失败并给出中文修复提示。
- 隔夜结算、跨图同步、`FarmerTeam` 锁等路径对时序敏感，修改时需重点回归多客户端场景。
- Windows Server Core 无桌面图形栈，TUI 会自动降级；游戏客户端本身无法在 Server Core 运行。

### 10.3 文档与代码漂移（已修复）

| 原问题 | 处理结果 |
| :--- | :--- |
| Wiki 称“30 条服务端命令”，未计入 `plugins`、`rules` | Wiki 首页、命令页、权限页统一为 **32 条**（Player 7 / Operator 24 / Console 1），并补充两条命令条目 |
| `docs/v0.6/README_zh.md` / `README.md` 称 `ValleyClient test` 运行 9 阶段回归 | 已改为当前真实用法：参数化联调客户端（连接/加入/聊天/睡觉/掉落物探测） |
| 文档称 `Program.cs` 保留硬编码 `D:\app\steam\...` 兜底 | 已改为 `HeadlessContentManager` 的 Steam 库/注册表自动探测说明 |
| `src/ValleyRain/config.json` 仅含 4 个配置段 | 已补齐为与 `ServerConfig` 一致的 9 个配置段 |
| README 曾提供“启动器发行版”链接 | 已移除；启动器为独立项目，不在本仓库维护或发布 |

> 建议后续把命令/权限 Wiki 与 `Program.Commands.cs` 的校验纳入 CI，避免再次漂移。

### 10.4 可优化方向

- 为 `SimulationLoop` / `HeadlessGameServer` / `SaveManager` 增加可重复的集成测试（利用 `ValleyClient` 多进程）。
- 将协议消息处理与业务逻辑进一步拆分，降低单文件体量（`HeadlessGameServer` 46 KB、`Program.Commands` 77 KB、`TuiApp` 88 KB）。
- 为插件 API 增加版本兼容层与弃用策略，降低热重载/升级破坏面。
- 将命令数量、权限层级等 Wiki 数据改为从代码生成或 CI 校验，避免手工维护滞后。
- 补充多语言文档与命令/权限自动生成，减少手工维护 Wiki。

---

## 11. 开发者快速上手清单

1. 安装 .NET 8 SDK。
2. 下载 `Content.zip`（`content-G1.6.15`）解压到 `src/ValleyRain/Content`。
3. `dotnet build src/ValleyRain/ValleyRain.csproj -c Release` 确认 0 警告 / 0 错误。
4. `dotnet run --project src/ValleyRain/ValleyRain.csproj` 启动，观察 TUI 或滚动日志。
5. 用另一进程运行 `ValleyClient` 验证连接/加入/聊天/掉落物同步。
6. 修改命令/配置/插件时，按第 9 节约定扩展，并在多客户端场景回归隔夜与跨图。
7. 发布前检查版本号、文档、`v*` 标签与 Content 版本匹配。

---

## 12. 关键文件索引

| 主题 | 文件 |
| :--- | :--- |
| 启动与命令 | [Program.cs](../src/ValleyRain/Program.cs)、[Program.Commands.cs](../src/ValleyRain/Program.Commands.cs) |
| 网络与模拟 | [HeadlessGameServer.cs](../src/ValleyRain/HeadlessGameServer.cs)、[SimulationLoop.cs](../src/ValleyRain/SimulationLoop.cs)、[OvernightCoordinator.cs](../src/ValleyRain/OvernightCoordinator.cs) |
| 世界与存档 | [WorldManager.cs](../src/ValleyRain/WorldManager.cs)、[SaveManager.cs](../src/ValleyRain/SaveManager.cs)、[SaveSelection.cs](../src/ValleyRain/SaveSelection.cs)、[BackupManager.cs](../src/ValleyRain/BackupManager.cs) |
| 配置 | [ServerConfig.cs](../src/ValleyRain/ServerConfig.cs)、[ConfigLoader.cs](../src/ValleyRain/ConfigLoader.cs)、[ServerSettings.cs](../src/ValleyRain/Commands/ServerSettings.cs) |
| TUI | [TuiApp.cs](../src/ValleyRain/Cli/Tui/TuiApp.cs)、[TuiData.cs](../src/ValleyRain/Cli/Tui/TuiData.cs)、[Terminal.cs](../src/ValleyRain/Cli/Terminal.cs) |
| 插件 API | [PluginApi.cs](../src/ValleyRain/Plugins/PluginApi.cs)、[PluginHost.cs](../src/ValleyRain/Plugins/PluginHost.cs)、[plugin-api.md](plugin-api.md) |
| 规则引擎 | [RulesEngine.cs](../src/ValleyRain/Plugins/RulesEngine.cs)、[示例](../samples/rules/example.json) |
| 无头客户端 | [ValleyClient/Program.cs](../src/ValleyClient/Program.cs) |
| 构建发布 | [ValleyRain.csproj](../src/ValleyRain/ValleyRain.csproj)、[build-server.yml](../.github/workflows/build-server.yml)、[release.yml](../.github/workflows/release.yml) |
| 文档 | [插件游戏内功能](plugin-gameplay-features.md)、[插件能力](plugin-capabilities.md)、[插件开发规范](plugin-development-guide.md)、[命令 Wiki](wiki/commands.html)、[权限 Wiki](wiki/permissions.html)、[插件 API Wiki](wiki/plugins.html) |
