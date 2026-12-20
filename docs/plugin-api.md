# ValleyRain 插件系统：功能与 API 参考

> 适用版本：ValleyRain v0.9.13-alpha（插件 API v6）
> 相关源码：`src/ValleyRain/Plugins/`、`tools/pack-plugin.ps1`、`samples/`
> 在线 API 参考：[docs/wiki/plugins.html](wiki/plugins.html)（浏览器打开）
> 能力与可实现效果：[plugin-capabilities.md](plugin-capabilities.md)
> 插件系统能力与状态：[plugin-status.md](plugin-status.md)

插件（Plugin）是 ValleyRain 自有格式的**服务端扩展**：编译成 .NET 程序集，打包为 `.vsp`，放进 `plugins/` 即可加载。它与 SMAPI Mod 是两套平行体系——插件只跑在服务端进程内，不参与客户端。

API 设计参考 Paper/Bukkit 的分层方式：`IPluginContext` 下按领域拆成 `Players` / `World` / `Items` / `Farm` / `Scheduler` / `Commands` / `Messaging` / `Storage` / `Services`，同时保留一个扁平字符串风格的 `Game` 门面，方便脚本式写法。

---

## 1. 功能总览

| 能力 | 说明 |
| :--- | :--- |
| 包格式 `.vsp` | ZIP 容器，内含 `plugin.json` + 插件 DLL（可附私有依赖 DLL） |
| 多插件包 | 一个 `.vsp` 可在 `plugins` 数组里声明多个插件，共享一个加载上下文，可分别启停 |
| 隔离加载 | 每个包加载进独立、可回收的 `AssemblyLoadContext`；引用计数归零才卸载 |
| 热重载 | `plugins reload <名字\|all>` 重新读取磁盘上的 `.vsp`，无需重启服务端 |
| 依赖解析 | `Dependencies` 支持 `*`、`^`、`~`、`=`、`>=`、`<` 与区间/逗号组合，按包拓扑排序加载，并提供传递链与版本仲裁冲突提示；多个包提供同名插件时自动选择提供方 |
| 版本门槛 | `MinimumServerVersion` 低于当前服务端版本时拒绝加载 |
| 权限系统 | `permissions` 声明 `chat/players/world/commands/commands.admin/*`，运行时校验 |
| 在线安装/更新 | `plugins install <URL>`、`plugins update`、`plugins check-updates`（基于 `updateUrl`） |
| 命令注册 | 插件命令与内置命令同一套权限/作用域/别名机制 |
| 事件 | 34 个服务端事件，卸载自动退订；支持优先级、取消感知与 `ignoreCancelled` |
| 生命周期 | `IPluginLifecycle`：OnLoad / OnEnable / OnDisable / OnUnload，并广播插件生命周期事件 |
| 监听器 | `Events.Subscribe<T>` 优先级监听器（Lowest…Monitor） |
| 权限节点 | `PermissionService`：四态默认、层级/通配、权限组、临时授权、外部提供者、OP 放行 |
| 资源与本地化 | 程序集内嵌资源、插件数据文件、`lang/<locale>.json` |
| 异步调度 | `RunOnMainThread` / `RunAsync`，与同步任务分离 |
| 命令构建器 | `Commands.Create("name")` 链式配置权限、别名、冷却 |
| 保护 API | 矩形圈地、容器锁、进入/开箱事件与服务器侧尽力执行 |
| 箱子选择菜单 | `context.Menus.Show(...)`：临时箱子即选项界面，拿走物品即选择；`ShowPaged` 支持分页/多选，翻页与确认用 `/menu` 命令 |
| 文本排版 | `context.Text`：按显示宽度换行（中文双宽）、语义前缀、标题/列表/键值对齐 |
| 结构化结果 | `PluginResult` / `PluginResult<T>` 与 `PluginErrorCode` |
| 定时任务 | 间隔 / 一次性 / 每日任务，卸载自动取消 |
| 插件通信 | `Messaging` 发布订阅（同步派发、异常隔离） |
| 键值存储 | `Storage` 持久化到 `data/storage.json`，原子写入 |
| 独立配置 | `GetConfig<T>/SaveConfig<T>` 读写 `config.json`；缺键自动回填并保留注释/排版；`plugins config` 可在控制台/TUI 改 |
| 游戏 API | 玩家、物品、地点、对象、时间、天气、存档、事件、命令等 |
| 农场 API | 作物（种/浇/收/移除）、树木、动物、机器、建筑、邮件 |
| NPC API | 村民资料、生日、日程、礼物喜好、跨地点传送 |
| 任务 API | 任务日志查询、添加、完成、移除 |
| 配方 API | 制作/烹饪配方查询、材料、产出、学习与遗忘 |
| 玩家深度状态 | Buff、装备、职业、技能经验、原版统计、邮件、床/昏倒 |
| 物品搜索 | 全物品类型搜索与描述/售价 |
| 自动热重载 | 监视 `.vsp` 变化并防抖重载 |
| 更新回滚 / 校验 | 加载失败回滚旧包；仓库 `sha256` 校验 |
| 显式权限 / 限流 | 拒绝未声明权限；按分钟限制插件命令/聊天；`plugins perm` 管理玩家节点授权 |
| 诊断 | `plugins doctor`、`plugins deps` 依赖解析、事件/命令/任务耗时统计、`plugins profile` 活动耗时排行、慢调用告警与基线对比、慢调用栈采样、每插件 CPU/分配软配额与可选熔断 |
| 跨插件服务 | `Services` 字符串键 + 契约类型键注册表（`plugins/.shared` 共享类型标识），卸载自动清理，支持热重载 |
| 运行统计 | 加载耗时、事件/命令/任务次数与异常、最后错误；`plugins stats` 与 TUI 展示 |
| 规则引擎 | `rules/*.json` 条件 + 动作，无需编译插件即可扩展服务端行为 |
| 插件仓库 | `plugins/repositories.json` 索引，`plugins search` / `plugins install <名字>` |
| 故障隔离 | 初始化/事件/任务抛异常只影响该插件 |

---

## 2. 目录与包结构

```
ValleyRain/
  plugins/
    ExamplePlugin.vsp          # 单插件包
    ExamplePlugin/             # 同名数据目录（自动创建）
      config.json              # 插件配置
      data/storage.json        # IPluginStorage 数据
    BundleSample.vsp           # 多插件包
    BundleSample/
      BundleGreeter/           # 每个子插件独立目录
      BundleClock/
    .shared/                   # 跨插件共享契约（不是插件包）
      SharedContracts.dll      # 提供者与消费者共用的契约程序集
```

`.vsp` 内部结构：

```
ExamplePlugin.vsp
  plugin.json                  # 清单（可选，但强烈建议）
  ExamplePlugin.dll            # 入口程序集
  SomeLibrary.dll              # 私有依赖（可选，同包内自动解析）
```

加载器会跳过宿主程序集（`ValleyRain`、`Stardew Valley`、`StardewValley.GameData`、`MonoGame.Framework`、`xTile`、`Lidgren.Network`），其余 DLL 读入内存后加载。

`plugins/.shared/` 里只放**跨插件契约**（接口/数据类）程序集，不放插件入口。它们被载入一个不可回收的共享上下文，因此：

- 两个插件引用同一份契约时得到同一个 `Type`，`Register<T>` / `Get<T>()` 才能命中；
- 包内如果也带了同名的契约 DLL，会被忽略（日志 DEBUG 级提示），以 `.shared` 为准；
- 替换 `.shared` 里的 DLL 需要重启服务端（日志与 `plugins doctor` 会提示“已变更，待重启”），热重载插件包不受影响。

---

## 3. `plugin.json` 清单

所有字段可选；缺省时回退到 `IValleyPlugin` 的属性值或包文件名。编辑器校验可用 [plugin.schema.json](plugin.schema.json)。

| 字段 | 类型 | 默认 | 说明 |
| :--- | :--- | :--- | :--- |
| `Name` | string | 包文件名 | 插件名 / 包名，唯一标识 |
| `Version` | string | `1.0.0` | 供依赖方与更新检查比较 |
| `Author` | string | 空 | 作者 |
| `Description` | string | 空 | 说明 |
| `EntryType` | string? | 自动发现 | 单插件包内多个实现时指定完整类型名 |
| `ApiVersion` | int | `3` | 插件 API 版本；新插件写 `6`，高于服务端 Current 会拒绝加载 |
| `MinimumServerVersion` | string? | 无 | 如 `0.9.0` |
| `Dependencies` | string[] | `[]` | 硬依赖：`Name`、`Name>=1.2.0`、`Name=1.2.0`、`Name^1.2.0`、`Name~1.2`、`Name*` 或区间 `Name>=1.2.0 <2.0.0`；缺失/禁用/版本不符/循环 → 拒绝加载 |
| `SoftDependencies` | string[] | `[]` | 软依赖：只影响加载顺序，缺失时仍加载 |
| `LoadBefore` | string[] | `[]` | 本插件应先于列出的插件加载（顺序约束，目标缺失忽略） |
| `LoadAfter` | string[] | `[]` | 本插件应后于列出的插件加载（顺序约束，目标缺失忽略） |
| `Permissions` | string[] | `[]` | 能力声明；空 = 兼容模式（全部允许 + 启动警告） |
| `UpdateUrl` | string? | 无 | `plugins update` 下载地址，仅 http/https |
| `Plugins` | object[] | `[]` | 多插件包声明，见下 |

依赖写法（`Dependencies` / `SoftDependencies` 通用）：

| 写法 | 含义 |
| :--- | :--- |
| `Name` | 只要存在即可，不限版本 |
| `Name*` | 同上（显式“任意版本”） |
| `Name 1.2.0` | 裸版本按最低版本处理，等价 `>=1.2.0` |
| `Name>=1.2.0` / `Name>1.2.0` / `Name<=2.0.0` / `Name<2.0.0` | 单调边界 |
| `Name=1.2.0` | 精确版本（按点分段比较，忽略 `-alpha`/`+build` 后缀） |
| `Name^1.2.3` | 兼容升级：`>=1.2.3 <2.0.0`；`^0.2.3` → `<0.3.0`，`^0.0.3` → `<0.0.4` |
| `Name~1.2.3` | 同小版本：`>=1.2.3 <1.3.0`；`~1` → `<2.0.0` |
| `N>=1.2.0 <2.0.0` | 显式区间，可用空格或逗号分隔多个约束 |

失败原因会写进 `plugins list` / `plugins info` / `plugins doctor`，并区分四种情况：依赖包未安装、依赖包被禁用（提示 `plugins enable`）、依赖包加载失败、版本不满足（同时给出实际版本）。

同名插件由多个包提供时，加载器自动选择提供方：先比较哪个候选满足全部硬依赖的版本约束（满足数量多者优先），再比版本高低，最后按包名排序保证结果稳定。落选包的该入口标记为“已忽略”（`plugins list` 显示为已禁用并给出原因），同包里的其他入口不受影响；`plugins deps` 会输出“已选择 X，忽略 Y、Z”及选择理由。热重载时若提供方切换，旧提供方会被卸载，保证同一个插件名只运行一份。

`plugins` 数组元素：

| 字段 | 类型 | 说明 |
| :--- | :--- | :--- |
| `EntryType` | string | 必填，`IValleyPlugin` 的完整类型名 |
| `Name` | string? | 子插件名；缺省取类型短名 |
| `Version` / `Author` / `Description` | string? | 覆盖包级值 |
| `Permissions` | string[] | 覆盖包级权限；空则继承 |
| `Enabled` | bool | 默认 `true`；`false` 时随包发布但不启动 |

示例（单插件）：

```json
{
  "Name": "ExamplePlugin",
  "Version": "1.2.0",
  "Author": "ValleyRain",
  "Description": "插件系统示例。",
  "ApiVersion": 6,
  "MinimumServerVersion": "0.9.0",
  "Permissions": [ "chat", "players", "world" ],
  "UpdateUrl": "https://example.com/ExamplePlugin.vsp"
}
```

示例（多插件包）：

```json
{
  "Name": "BundleSample",
  "Version": "1.0.0",
  "ApiVersion": 6,
  "Permissions": [ "chat" ],
  "Plugins": [
    { "EntryType": "BundleSample.GreeterPlugin", "Name": "BundleGreeter" },
    { "EntryType": "BundleSample.ClockPlugin", "Name": "BundleClock", "Permissions": [ "chat", "world" ] }
  ]
}
```

---

## 4. 最小可运行插件

```csharp
using System;
using ValleyRain;

public sealed class MySettings
{
    public string Greeting { get; set; } = "欢迎 {player}！";
}

public sealed class MyPlugin : IValleyPlugin
{
    private IPluginContext _context = null!;
    private MySettings _settings = null!;

    public string Name => "MyPlugin";
    public string Version => "1.0.0";
    public string Author => "you";

    public void Initialize(IPluginContext context)
    {
        _context = context;
        _settings = context.GetConfig<MySettings>();

        context.RegisterCommand("ping", "ping", "返回 pong。",
            ctx => ctx.Reply($"pong（在线 {ctx.Server.PlayerCount} 人）"));

        context.Events.PlayerJoined += args =>
        {
            IPlayer? player = context.Players.Find(args.PlayerId);
            player?.Message(_settings.Greeting.Replace("{player}", player.Name));
        };
    }

    public void Shutdown() => _context.Storage.Flush();
}
```

编译（引用 `ValleyRain.dll`，`net8.0`）→ 打包：

```powershell
dotnet build .\MyPlugin -c Release
.\tools\pack-plugin.ps1 -PluginDirectory .\MyPlugin -OutputPath .\plugins\MyPlugin.vsp
```

---

## 5. API 参考

### 5.1 `IValleyPlugin`

```csharp
public interface IValleyPlugin
{
    string Name { get; }
    string Version { get; }
    string Author { get; }

    void Initialize(IPluginContext context);  // 模拟线程，世界加载完成、开服前调用一次
    void Shutdown();                          // 卸载/关服时调用（关服场景世界已保存）
}
```

### 5.2 `IPluginContext`

| 成员 | 类型 | 说明 |
| :--- | :--- | :--- |
| `PluginName` | `string` | 插件名 |
| `ApiVersion` | `int` | 当前插件 API 版本（v6 = 6） |
| `PluginDirectory` | `string` | 插件数据根目录（单插件包 `plugins/<包>/`，多插件包 `plugins/<包>/<插件>/`） |
| `DataDirectory` | `string` | `PluginDirectory/data/`，已自动创建 |
| `Manifest` | `PluginManifest` | 解析并应用覆盖后的清单 |
| `Logger` | `IPluginLogger` | 分类日志 `Plugin:<名字>` |
| `Server` | `IServerInfo` | 只读实时状态 |
| `Events` | `IPluginEvents` | 事件，卸载自动退订 |
| `Players` | `IPlayerService` | 玩家查询与操作 |
| `World` | `IWorldService` | 地点、对象、时间、天气、存档 |
| `Items` | `IItemService` | 物品元数据与全类型搜索 |
| `Farm` | `IFarmService` | 作物、树木、动物、机器、建筑、鱼塘、邮件 |
| `Npcs` | `INpcService` | NPC 资料、生日、日程、礼物喜好、对话表（只读）与跨地点传送 |
| `WorldState` | `IWorldStateService` | 全服存档标志：矿井进度、金核桃、姜岛/浣熊状态 |
| `Quests` | `IQuestService` | 任务日志查询与添加/完成/移除 |
| `Recipes` | `IRecipeService` | 制作/烹饪配方查询与学习 |
| `Services` | `IPluginServiceRegistry` | 跨插件服务注册表：字符串键 + 契约类型键（卸载自动清理） |
| `Metrics` | `IPluginMetrics` | 本插件运行计数 |
| `Scheduler` | `ISchedulerService` | 同步任务、主线程队列与异步任务 |
| `PermissionService` | `IPermissionService` | 权限节点（四态默认/层级/通配）、权限组、临时授权、外部提供者、OP 放行 |
| `Claims` | `IClaimService` | 矩形圈地与访问检查 |
| `ContainerLocks` | `IContainerLockService` | 箱子锁与访问检查 |
| `Menus` | `IChestMenuService` | 箱子选择菜单：在玩家身旁放箱子，拿走物品即选择；`ShowPaged` 支持分页与多选，翻页/确认走 `/menu` 命令 |
| `Text` | `IPluginTextService` | 聊天文本排版：按显示宽度换行（中文双宽）、语义前缀、标题、列表、键值对齐 |
| `Resources` | `IResourceService` | 程序集资源与插件数据文件 |
| `Localization` | `ILocalizationService` | `lang/<locale>.json` 本地化 |
| `Commands` | `ICommandService` | 注册/注销/执行命令、 fluent 构建器 |
| `Messaging` | `IPluginMessaging` | 插件间消息 |
| `Storage` | `IPluginStorage` | 键值持久化 |
| `Advanced` | `IAdvancedPluginApi` | 高级层：实体、容器、网络、多文件配置与底层钩子 |
| `Compatibility` | `ICompatibilityService` | API 版本与能力协商（`Supports` / `Require`） |
| `Game` | `IGameApi` | 扁平字符串门面（旧写法兼容） |
| `LoadedPlugins` | `IReadOnlyList<string>` | 当前已加载插件名 |
| `Permissions` | `IReadOnlyList<string>` | 实际授予的权限 |
| `HasPermission(string)` | `bool` | 查询权限 |
| `RegisterCommand(...)` | 方法 | 等价于 `Commands.Register` |
| `BroadcastChat(string)` | 方法 | 全员广播（需要 `chat`） |
| `GetConfig<T>` / `SaveConfig<T>` | 方法 | 读写 `config.json` |

### 5.3 `IPluginLogger`

```csharp
void Debug(string message);
void Info(string message);
void Warn(string message);
void Error(string message, Exception? exception = null);
```

### 5.4 `IServerInfo`

| 成员 | 说明 |
| :--- | :--- |
| `PlayerCount` / `MaxPlayers` | 已认证联机玩家数（不含虚拟主机）/ 上限 |
| `FarmName` / `WorldFolder` | 农场名 / 存档目录名 |
| `Calendar` | `Y1 spring 3, 09:00` 形式 |
| `OnlinePlayers` | 在线玩家名列表（`IPlayerService.OnlineNames` 会额外包含虚拟主机） |
| `Peers` | 每条已认证连接的 `FarmerId`、`Name`、`Address` 与 `PingMilliseconds` |
| `SentKBps` / `ReceivedKBps` | 最近一次带宽采样的发送/接收 KB/s |
| `Version` | 服务端版本 |
| `Uptime` | 进程运行时长 |
| `IsClockRunning` | 世界时钟是否在推进（有人在线、非节日、未显式暂停） |
| `IsPaused` | `IsClockRunning` 的反面；无人在线时通常为 `true` |
| `IsFestivalDay` / `FestivalName` | 今天是否节日 / 节日名 |
| `LoadedPlugins` | 已加载插件名 |

### 5.5 `IPlayerService` 与 `IPlayer`

```csharp
public interface IPlayerService
{
    IReadOnlyList<IPlayer> Online { get; }
    IReadOnlyList<string> OnlineNames { get; }
    IReadOnlyList<IPlayer> All { get; }            // 含离线农场主
    int Count { get; }
    IPlayer? Find(string nameOrId);
    IPlayer? Find(long id);
    bool IsOnline(string nameOrId);
    bool IsOperator(string nameOrId);
    IReadOnlyList<string> Operators { get; }
    string? Kick(string nameOrId, string reason = "");

    // 团队钱包
    int TeamMoney { get; set; }                    // 写需要 players
    bool UseSeparateWallets { get; }
    long TotalMoneyEarned { get; }
    int GetIndividualMoney(IPlayer player);
    string? SetIndividualMoney(IPlayer player, int amount); // players
    int AdjustTeamMoney(int delta);                         // players，返回新余额
    string? AdjustIndividualMoney(IPlayer player, int delta); // players
}
```

`IPlayer` 每次访问都会重新解析对应 `Farmer`，所以可以安全地长期持有：

| 成员 | 权限 | 说明 |
| :--- | :--- | :--- |
| `Name` / `Id` / `IsOnline` / `IsHost` / `IsOperator` | - | 基本信息 |
| `Ping` / `Address` | - | 延迟与远端 IP（离线时 -1 / 空串） |
| `LocationName` / `TileX` / `TileY` | - | 位置 |
| `Money { get; set; }` | `players` | 个人金币 |
| `Stamina { get; set; }` / `MaxStamina` / `Level` | `players`（写） | 体力与等级 |
| `Health { get; set; }` / `MaxHealth` / `IsExhausted` | `players`（写） | 生命、生命上限、是否力竭 |
| `Heal()` | `players` | 恢复体力与生命并清除力竭 |
| `SkillLevel("farming"/"mining"/"foraging"/"fishing"/"combat"/"luck")` | - | 技能等级 |
| `Inventory` | - | `(O)388 x5 (木材)` 形式快照 |
| `InventoryItems` | - | 结构化背包快照：`Slot/ItemId/QualifiedId/Name/Stack/Quality` |
| `IsInBed` / `HasPassedOut` | - | 是否在床上 / 是否力竭昏倒 |
| `Buffs` / `AddBuff` / `RemoveBuff` / `ClearBuffs` | 读 / `players` | 当前 Buff 列表与增删清空 |
| `Equipment` / `Equip(slot, itemId)` | 读 / `players` | 帽子/上衣/裤子/靴子/左右戒指；槽位名 `hat/shirt/pants/boots/ring1/ring2` |
| `Professions` / `HasProfession` | - | 已获得的职业专精 |
| `SkillExperience(skill)` | - | 技能经验值（farming/mining/foraging/fishing/combat/luck） |
| `Stats` | - | 原版统计快照（送礼、制作、烹饪、出货、击杀、任务完成等 + 全部原始键值） |
| `MailReceived` / `Mailbox` | - | 已收到 / 待收邮件标记 |
| `Message(text)` | `chat` | 私聊 |
| `Kick(reason)` | `players` | 踢出 |
| `Teleport(x, y)` | `players` | 同地图传送 |
| `TeleportTo(location, x, y)` | `players` | 跨地图传送 |
| `GiveItem(itemId, count, quality)` | `players` | 发放物品；本机玩家写入背包，远端玩家掉在脚下由客户端拾取（原版背包由客户端拥有） |
| `SetInventorySlot(slot, itemId, count, quality)` / `ClearInventorySlot(slot)` | `players` | 写入/清空服务端侧背包槽位；远端客户端可能覆盖 |
| `CountItem` / `RemoveItem` | 读 / `players` | 服务端侧背包统计与扣除；远端玩家背包以客户端为准 |
| `AdjustMoney(delta)` | `players` | 增减个人钱包；共享钱包模式下直接增减团队余额 |
| `GetFriendshipPoints` / `GetFriendshipHearts` | - | 好感度 |
| `SetFriendshipPoints` / `AddFriendshipPoints` | `players` | 修改好感度 |

团队钱包：

| 成员 | 权限 | 说明 |
| :--- | :--- | :--- |
| `IPlayerService.TeamMoney { get; set; }` | 读 / `players` | 共享钱包余额（分账模式下仍是团队账户） |
| `IPlayerService.UseSeparateWallets` | - | 存档是否启用了分账钱包 |
| `IPlayerService.TotalMoneyEarned` | - | 团队累计收入 |
| `IPlayerService.GetIndividualMoney(player)` | - | 指定农场主的个人钱包（分账关闭时等同团队钱包） |
| `IPlayerService.SetIndividualMoney(player, amount)` | `players` | 设置个人钱包余额（仅分账模式；共享模式会返回错误提示） |
| `IPlayerService.AdjustTeamMoney(delta)` | `players` | 增减团队钱包并返回新余额 |
| `IPlayerService.AdjustIndividualMoney(player, delta)` | `players` | 增减个人钱包（仅分账模式） |

`IPlayer.Money` 读写的就是个人钱包；分账关闭时它与 `TeamMoney` 指向同一份余额。

### 5.6 `IWorldService` 与 `ILocation`

| 成员 | 权限 | 说明 |
| :--- | :--- | :--- |
| `LocationNames` / `LocationCount` / `Exists` / `Get` / `Farm` | - | 地点查询 |
| `Locations` | - | 所有已加载地点的 `ILocation` 快照列表 |
| `DebrisCount(location)` / `Debris(location)` | - | 掉落物数量 / 一行描述列表 |
| `ClearDebris(location)` | `world` | 清空指定地点的掉落物，返回清除数量并重新同步 |
| `Warp(player, location, x, y)` | `players` | 传送玩家（等价 `IPlayer.TeleportTo`） |
| `DropItem(location, x, y, itemId, count, quality)` | `world` | 在地上生成物品 |
| `Resync()` | - | 向所有客户端重发地图 |
| `Save()` / `Backup()` | `world` | 立即存档 / 备份 |
| `TimeOfDay { get; set; }` | `world`（写） | 600-2600 |
| `Year` / `Season { get; set; }` / `DayOfMonth { get; set; }` | `world`（写） | 日期 |
| `IsTimePaused { get; set; }` | `world`（写） | 暂停时间流逝 |
| `IsFestivalDay` / `FestivalName` | - | 节日 |
| `SetDate(season, day, time)` | `world` | 一次性改日期与时间 |
| `Weather { get; set; }` / `WeatherForTomorrow { get; set; }` | `world`（写） | `sunny/rain/storm/snow/wind/greenrain`（支持中文别名） |
| `IsRaining` / `IsSnowing` / `IsLightning` / `IsDebrisWeather` | - | 当前天气标志 |
| `NpcNames` / `GetNpcLocation` / `GetNpcSchedule` | - | NPC 查询（位置与日程只读） |

`ILocation`：`Name/DisplayName/IsOutdoors/IsFarm/IsGreenhouse`、`FarmerCount/ObjectCount/AnimalCount/BuildingCount/DebrisCount`、`Farmers/Characters/Animals/Buildings/Warps`、`Weather/IsRaining/IsSnowing`、`GetObjectAt/HasObjectAt`、`PlaceObject(itemId,x,y,count,quality)`（`world`）、`RemoveObject(x,y)`（`world`）、`RemoveObjects(itemId)`（`world`）。

### 5.7 `IItemService`

```csharp
bool Exists(string itemId);
IItemInfo? Describe(string itemId);              // 含 Description / Price / Category / MaxStack / IsPlaceable
IReadOnlyList<IItemInfo> Search(string? query, int limit = 50); // 全物品类型搜索
```

`Describe` 会创建一次性物品实例读取展示名、描述、售价与堆叠上限；`Search` 覆盖对象、大制作物、武器、工具、帽子、上衣、裤子、靴子、家具、地板、壁纸、小饰品等全部已注册类型，按 ID 或显示名匹配。

物品 ID 规则：`388` 自动补成 `(O)388`；`(F)xxx`、`(BC)xxx` 等原样使用。

### 5.7.1 `IFarmService`（农场 / 动物 / 建筑 / 邮件）

```csharp
// 作物
IReadOnlyList<CropInfo> Crops(string locationName);
CropInfo? GetCrop(string locationName, int x, int y);
string? Plant(string locationName, int x, int y, string seedId);      // world
string? Water(string locationName, int x, int y, bool watered = true); // world
HarvestResult Harvest(string locationName, int x, int y, string? player = null); // world（指定玩家时还需 players）
string? RemoveCrop(string locationName, int x, int y);                // world

// 树木
IReadOnlyList<TreeInfo> Trees(string locationName);
TreeInfo? GetTree(string locationName, int x, int y);
string? SetTreeGrowth(string locationName, int x, int y, int stage);  // world，0-5
string? ShakeTree(string locationName, int x, int y);                 // world
string? ChopTree(string locationName, int x, int y);                  // world，连树桩一起清除

// 动物
IReadOnlyList<AnimalInfo> Animals(string? locationName = null);
AnimalInfo? GetAnimal(long animalId);
string? PetAnimal(long animalId, string? player = null);              // players
string? FeedAnimal(long animalId, int fullness = 255);                // world
string? SetAnimalFriendship(long animalId, int points);               // world，0-1000
IReadOnlyList<AnimalHouseInfo> AnimalHouses(string? locationName = null);
string? AddAnimal(string buildingLocation, int x, int y, string animalType, string? name = null); // world

// 机器（熔炉、桶、罐头瓶……）
IReadOnlyList<MachineInfo> Machines(string locationName);
MachineInfo? GetMachine(string locationName, int x, int y);
string? SetMachineOutput(string locationName, int x, int y, string itemId,
                         int count = 1, int quality = 0, int minutesUntilReady = 0); // world
string? ClearMachine(string locationName, int x, int y);              // world

// 建筑
IReadOnlyList<BuildingInfo> Buildings(string? locationName = null);
BuildingInfo? GetBuilding(string locationName, int x, int y);
string? Build(string buildingType, int x, int y, string? locationName = null, bool instant = true); // world
string? RepairBuilding(string locationName, int x, int y);            // world
string? MoveBuilding(string locationName, int x, int y, int newX, int newY); // world
string? DemolishBuilding(string locationName, int x, int y);          // world

// 鱼塘（只读）
IReadOnlyList<FishPondInfo> FishPonds(string? locationName = null);
FishPondInfo? GetFishPond(string locationName, int x, int y);

// 邮件
string? SendMail(string mailId, string? player = null, bool tomorrow = false); // players，空玩家 = 所有在线
bool HasMail(string mailId, string? player = null);
IReadOnlyList<string> GetMail(string? player = null);
```

返回 `null`/`Success` 表示成功，否则返回中文错误串。`HarvestResult` 含 `ItemId/ItemName/Count/Quality/Regrows`，未指定玩家时产物掉在地上；指定玩家时 Host 玩家进入背包，远端玩家产物掉在目标格由客户端拾取。`Build` 的类型使用建筑数据 ID（`Coop`、`Barn`、`Shed` 等），建筑按 `instant` 立即完工或保留施工天数。`FishPondInfo` 含 `Location/TileX/TileY/FishId/FishName/FishCount`，只会返回已经建成鱼塘的建筑。`AnimalHouseInfo` 含 `Location/BuildingType/TileX/TileY/AnimalCount/Capacity`；`AddAnimal` 使用 `Data/FarmAnimals` 键（如 `White Chicken`、`Cow`），会检查动物舍是否已满。

> 邮件同步边界：`mailReceived` / `mailbox` 由客户端拥有，服务端 `SendMail` 对远端原版玩家不可见；自定义信件内容还依赖客户端 `Data/mail`。原版客户端下邮件能力只适合 Host 玩家，或配合客户端 Mod。

### 5.7.2 `Services` 与 `Metrics`

```csharp
// IPluginServiceRegistry —— 字符串键 + 契约类型键两种寻址方式
bool Register(string name, object service);        // 名字被别的插件占用时返回 false
bool Register<T>(T service) where T : class;       // 键 = "contract:" + typeof(T).FullName
object? Get(string name);
T? Get<T>(string name) where T : class;
T? Get<T>() where T : class;                       // 按契约类型取
bool TryGet<T>(string name, out T? service) where T : class;
bool TryGet<T>(out T? service) where T : class;
bool Remove(string name);
bool Remove<T>() where T : class;
IReadOnlyList<string> Names { get; }
```

插件卸载/热重载时，它注册的服务会被自动移除，其他插件不会拿到已卸载程序集里的对象。字符串键建议约定带前缀的服务名，例如 `example.greeting`。

**跨插件类型化服务**（推荐）：每个 `.vsp` 有自己的可回收加载上下文，直接把同一个接口 DLL 打进两个包会得到两份类型标识，`Get<T>()` 会静默返回 `null`。正确做法是把契约抽成独立程序集放到 `plugins/.shared/`，双方只引用它、不打包副本：

```csharp
// SharedContracts.dll → plugins/.shared/SharedContracts.dll
namespace ValleyRain.Samples.Contracts;
public interface IGreetingService { string Greet(string player, string message); }

// 提供者（ServiceProviderPlugin.vsp）
context.Services.Register<IGreetingService>(new GreetingService());

// 消费者（ServiceConsumerPlugin.vsp）
IGreetingService? service = context.Services.Get<IGreetingService>();
```

因为插件包按名称排序加载，消费者可能先于提供者初始化，所以初始化时解析不到不算错误：可用 `context.Scheduler.ScheduleOnce` 延迟重试，或在命令里现取现用。`plugins doctor` 会列出已载入的共享契约与当前注册的类型化服务及其提供者。

`IPluginMetrics`（`context.Metrics`）：`LoadMilliseconds`、`LoadedAt`、`EventCount/EventErrors/EventMilliseconds`、`CommandCount/CommandErrors/CommandMilliseconds`、`TaskRuns/TaskErrors/TaskMilliseconds`、`LastError/LastErrorAt`。事件、命令、定时任务的异常在计入统计后仍按原有隔离策略记日志。

### 5.7.3 `INpcService`（NPC / 村民）

```csharp
public interface INpcService
{
    IReadOnlyList<NpcInfo> All { get; }
    IReadOnlyList<string> Names { get; }
    bool Exists(string name);
    NpcInfo? Find(string name);
    string? GetLocation(string name);
    IReadOnlyList<string> GetSchedule(string name);   // HHMM: Location (x,y)
    string? Teleport(string name, string locationName, int tileX, int tileY); // world
    string GetGiftTaste(string npcName, string itemId); // love/like/neutral/dislike/hate/unknown

    // 好感度（0-2500）：读取不需要权限，写入需要 players
    int GetFriendship(string player, string npcName);
    string? SetFriendship(string player, string npcName, int points);

    // 对话表（只读；对话由客户端数据驱动，服务端写入不会同步）
    IReadOnlyDictionary<string, string> GetDialogue(string name);
    string? GetDialogueLine(string name, string key);
}
```

`SetFriendship` 直接改写 `Farmer.friendshipData`（`Clamp(0,2500)`）并强制同步；好感变化会触发 `FriendshipChanged` 事件。**实测：`SetFriendship("Tester","Abigail",250)` 后插件立即收到 `FriendshipChanged Abigail 0->250`。**

`NpcInfo`：`Name/DisplayName/Location/IsVillager/CanSocialize/CanReceiveGifts/IsBirthday/BirthdaySeason/BirthdayDay/Age`。
礼物喜好由原版 `NPC.getGiftTasteForThisItem` 判定，支持普通物品、料理与上下文标签。

`Teleport` 会把 NPC 移到指定地点的地砖坐标（跨地点时会从原地点移除），位置与生成属于 location delta，**原版客户端可见**（实测 `Evelyn` 从 `JoshHouse (2,17)` 移到 `Farm (12,9)` 后客户端显示 `npc Evelyn at (12,9)`）。写操作需要 `world` 权限。

对话表就是原版 `NPC.Dialogue`（键如 `spring_1`、`fall_Mon`），只提供 `GetDialogue` / `GetDialogueLine` 只读查询。**实测：原版客户端的对话与日程由客户端数据驱动，服务端写入不会同步**，因此不再提供对话/日程写入 API。

### 5.7.4 `IQuestService`（任务）

```csharp
public interface IQuestService
{
    IReadOnlyList<QuestInfo> ForPlayer(string player);
    IReadOnlyList<QuestInfo> ForPlayer(long playerId);
    IReadOnlyList<QuestInfo> AllOnline { get; }
    QuestInfo? Find(string player, string questId);
    bool Has(string player, string questId);
    string? Add(string player, string questId);       // players
    string? Complete(string player, string questId);  // players
    string? Remove(string player, string questId);    // players
}
```

`QuestInfo`：`PlayerName/PlayerId/Id/Title/Description/Completed/Accepted/Daily/Hidden/Timed/DaysLeft/MoneyReward/RewardDescription/QuestType/Objectives`。
自然完成任务时还会触发 `QuestCompleted` 事件。

> 同步边界：任务日志由客户端拥有。服务端对远端玩家的 `Add/Complete/Remove` 只改服务端副本，原版客户端不会显示；该 API 适用于本机（Host）玩家，或配合客户端 Mod。实测见 [plugin-status.md](plugin-status.md) 的「原版客户端同步边界」。

### 5.7.5 `IRecipeService`（配方）

```csharp
public interface IRecipeService
{
    IReadOnlyList<RecipeInfo> All(bool includeCooking = true, bool includeCrafting = true);
    IReadOnlyList<RecipeInfo> Known(string player, bool includeCooking = true, bool includeCrafting = true);
    RecipeInfo? Get(string name, bool cooking);
    bool Knows(string player, string name, bool cooking);
    string? Learn(string player, string name, bool cooking);   // players
    string? Forget(string player, string name, bool cooking);  // players
}
```

`RecipeInfo`：`Name/DisplayName/Description/IsCooking/OutputItemId/OutputQualifiedId/OutputName/OutputCount/Ingredients/TimesCrafted`。
`RecipeIngredientInfo` 含 `ItemId/QualifiedId/Name/Count/IsCategory`，类别型材料（如 `-5`）会标记 `IsCategory=true`。

### 5.8 `ISchedulerService`
```csharp
Guid Schedule(TimeSpan interval, Action action);  // 间隔任务
Guid ScheduleOnce(TimeSpan delay, Action action); // 一次性
Guid ScheduleDaily(Action action);                // 每个新的一天
bool Cancel(Guid id);
void CancelAll();                                 // 取消本插件的全部任务
int Count { get; }
```

所有任务在模拟线程执行；插件卸载时自动取消。

### 5.9 `ICommandService`

```csharp
void Register(string name, string usage, string description,
              Action<PluginCommandContext> handler,
              CommandPermission permission = CommandPermission.Player,
              params string[] aliases);
bool TryRegister(...);                // 同名/别名冲突时返回 false，不注册
bool Unregister(string name);
bool Exists(string name);             // 命令或别名是否已被占用（含内置命令）
string Execute(string commandLine);   // 需要 commands；特权命令需要 commands.admin
IReadOnlyList<string> Names { get; }
```

`Execute` 与 `Game.RunCommand` 的权限按**命令注册表**动态判定：目标命令为 `Operator` / `Console` 层级，或作用域为 `ConsoleOnly` 时，需要 `commands.admin`；其余命令只需 `commands`。因此 `give`、`tp`、`say`、`world`、`ops` 等 OP 命令不会因为没写进白名单而被绕过。

| 命令权限 | 含义 |
| :--- | :--- |
| `Player` | 所有玩家（控制台也可执行） |
| `Operator` | 需要 OP；控制台天然满足 |
| `Console` | 仅控制台 |

`PluginCommandContext`：`SenderName`、`SenderId`、`IsOperator`、`IsConsole`、`Arguments`、`ArgumentsText`、`Server`、`Reply`、`ReplyError`。

### 5.9.1 命令构建器

```csharp
context.Commands.Create("lock")
    .Description("锁定附近箱子。")
    .Usage("lock")
    .Permission("protection.lock")
    .Cooldown(TimeSpan.FromSeconds(2))
    .Aliases("lockchest")
    .Executor(ctx => { ... })
    .Register();
```

`Permission(node)` 使用 `PermissionService` 的节点；OP 与控制台放行。冷却按玩家与命令独立计算。`Register()` 返回 `bool`，名字/别名冲突时返回 `false`。

### 5.9.2 监听器优先级

```csharp
IDisposable sub = context.Events.Subscribe<ChatMessageEventArgs>(
    args => { if (bad) args.Cancel = true; },
    EventPriority.Highest,
    ignoreCancelled: false);
```

`EventPriority`：`Lowest`、`Low`、`Normal`、`High`、`Highest`、`Monitor`。
`Monitor` 最后执行；`ignoreCancelled=true` 时跳过已被前序监听器取消的事件。返回的 `IDisposable` 可主动退订，插件卸载时也会自动清理。

### 5.9.3 生命周期钩子

实现可选接口 `IPluginLifecycle`：

```csharp
public interface IPluginLifecycle
{
    void OnLoad(IPluginContext context); // 上下文创建后、Initialize 前
    void OnEnable();                     // Initialize 后 / 重新启用
    void OnDisable();                    // Shutdown 前 / 停用
    void OnUnload();                     // Shutdown 后、释放 ALC 前
}
```

宿主同时广播 `PluginLoaded`、`PluginEnabled`、`PluginDisabled`、`PluginUnloaded` 事件，其他插件可观察加载/启停。

### 5.9.4 权限服务

```csharp
context.PermissionService.Register("protection.lock", "锁定箱子", PermissionDefault.False);
context.PermissionService.Register("protection.open", "公开区域", PermissionDefault.NotOperator);
context.PermissionService.Grant("Alice", "protection.lock");
bool allowed = context.PermissionService.Has("Alice", "protection.lock");
```

- 节点名允许 `A-Z a-z 0-9 _ . - *`；用 `.` 表示层级（如 `shop.buy`）。
- 默认值四态：`False`（默认拒绝）、`True`（默认允许）、`Operator`（仅 OP）、`NotOperator`（非 OP）。未注册的子节点继承最近的已注册祖先默认值，例如声明 `shop` 会让 `shop.buy` 有同样的兜底。
- 授权支持精确节点、`parent.*`（整个子树）与 `*`（全部）；父节点授权不会自动覆盖子节点（与常见权限模型一致）。
- **权限组**：`CreateGroup("vip")`、`GroupGrant("vip","shop.buy")`、`GroupInherit("vip2","vip")`、`AddToGroup("Alice","vip")`，组之间可多层继承（环会被忽略）。玩家有效权限 = 显式授权 ∪ 所属组（含父组）。
- **临时权限**：`using var handle = context.PermissionService.Attach("Alice","shop.buy",TimeSpan.FromMinutes(10));`，到点自动失效，`Dispose` 立即撤销；`Temporary(player)` 可查当前生效节点。
- **外部权限提供者**：实现 `IExternalPermissionProvider`（`Check(plugin, player, node)` 返回 `bool?`）并 `RegisterProvider`，会先于内置数据被查询；`null` 表示弃权。提供者全局生效，插件卸载时自动注销。
- OP（`ops.json`）始终通过；控制台命令由命令层放行；授权持久化到插件 `data/permissions.json`，修改需要 `players` 权限并写入 `PluginAudit`。
- 控制台：`plugins perm` 查看节点与默认值；`plugins perm grant|revoke <玩家> <节点>`；`plugins perm check <玩家>`；`plugins perm temp <插件> <玩家> <节点> <秒>`；`plugins perm group <插件> list|create|delete|grant|revoke|inherit|uninherit|add|remove`；`plugins perm providers` 查看外部提供者。
- 命令构建器的 `Permission` 与 `Has` 使用同一套节点。

### 5.9.5 资源与本地化

```csharp
string? json = context.Resources.ReadText("data/defaults.json");
byte[]? icon = context.Resources.ReadBytes("icons/marker.png");
IReadOnlyList<string> files = context.Resources.ListData();

string text = context.Localization.Get("claim.created", "已创建区域 {0}", name);
```

- `IResourceService` 读取插件程序集内嵌资源（`<RootNamespace>/<path>` 或后缀匹配）与插件目录下的数据文件；数据写入使用临时文件原子替换并阻止路径穿越。
- `ILocalizationService` 默认加载 `lang/en.json`，可用 `SetLocale("zh")` 切换；文本支持 `string.Format` 参数。

### 5.9.6 调度与线程

- `Scheduler.Schedule/ScheduleOnce/ScheduleDaily`：模拟线程执行，适合游戏状态操作。
- `Scheduler.RunOnMainThread(action)`：把工作排队到下一次模拟 tick。
- `Scheduler.RunAsync(action)` / `RunAsync<T>(func)`：线程池执行，**不得**直接读写 `Game1`/`Farmer`；需要修改游戏状态时在完成后调用 `RunOnMainThread`。
- 异步任务同样计入 `TaskRuns/TaskErrors/TaskMilliseconds`，异常被隔离。

### 5.9.7 保护 API（圈地 / 锁箱）

```csharp
// 圈地
var error = context.Claims.Create(
    "home", owner, location, x, y, width, height,
    ClaimFlags.All, out Guid claimId);

bool canBuild = context.Claims.CanBuild(player, location, tileX, tileY);

// 锁箱
ContainerRef? chest = context.ContainerLocks
    .FindChestsNear(location, tileX, tileY, 3)
    .FirstOrDefault();
context.ContainerLocks.Lock(owner, chest.Location, chest.TileX, chest.TileY);
```

`ClaimFlags`：`Build`、`Break`、`Interact`、`Container`、`Crop`、`Animal`、`DenyEntry`、`All`。
`IClaimService` 支持创建/删除/重命名、成员增删、标志修改，以及 `CanEnter/CanBuild/CanBreak/CanInteract/CanOpenContainer/CanPlant/CanInteractWithAnimals` 查询。
`IContainerLockService` 支持锁定/解锁、成员、`AllowAll`、`FindChestsNear` 与 `CanAccess`。

圈地与锁箱是服务器级世界保护数据，所有插件共享同一份存储：`plugins/.shared/claims.json` 与 `plugins/.shared/container-locks.json`。因此 A 插件创建的领地，B 插件的 `CanEnter` 与管理命令也能看到；权限节点仍按插件隔离。

服务器侧为**尽力执行**：

- 打开箱子优先通过原版 `Chest.openChestEvent` 计数变化检测；同步箱子（如火山共享箱）会稳定触发。普通箱子的打开以客户端本地 UI/动画为主，`frameCounter` 是否到达服务端取决于客户端 location delta 同步，服务端不保证能观察到。
- 宿主同时以 100ms 周期轮询箱子 `frameCounter`，能观察到客户端同步过来的机盖动画时也会触发 `ContainerOpenAttempt`。
- 插件可设置 `Cancel`，宿主会提示并把玩家推离箱子；进入区域通过每秒位置变化（`PlayerMoved`）检测，可把未授权玩家传送回上一格。
- 真正可靠的即时阻断需要客户端 Mod 或自定义网络通道；服务端 API 保证权威记录、事件与兜底执行。

### 5.9.8 箱子选择菜单（`context.Menus`）

在纯原版客户端上显示"可点选的菜单"：宿主在玩家身旁放一个临时箱子，箱子里的每个物品就是一个选项，玩家拿走哪个就算选了哪个。选项物品本身作为奖励留在背包，服务端不做背包增删，因此不会复制物品。原版箱子界面没有按钮，所以翻页、提交、取消通过 Chat 命令 `/menu next`、`/menu prev`、`/menu confirm`、`/menu cancel`、`/menu status` 完成。

```csharp
var options = new List<ChestMenuOption>
{
    new() { Key = "wood",  Label = "木材 x20", ItemId = "(O)388", Count = 20 },
    new() { Key = "stone", Label = "石头 x20", ItemId = "(O)390", Count = 20 }
};

string? error = context.Menus.Show(
    player.Name,
    "每日奖励",
    options,
    result =>
    {
        if (result.Option != null)
            context.Logger.Info($"{result.Player} 选择了 {result.Option.Key}");
        else if (result.TimedOut)
            context.Logger.Info($"{result.Player} 超时未选择");
    },
    timeoutSeconds: 60);
```

分页与多选使用 `ShowPaged`：

```csharp
string? error = context.Menus.ShowPaged(
    player.Name,
    "选择奖励",
    options,
    result =>
    {
        // 多选时 result.Options 是全部选中项；result.Confirmed 表示玩家用 /menu confirm 提交。
        string keys = string.Join(",", result.Options.Select(option => option.Key));
        context.Logger.Info($"{result.Player} 提交了 {keys}（confirmed={result.Confirmed}）");
    },
    new ChestMenuLayout { MultiSelect = true, PageSize = 6 },
    timeoutSeconds: 90);
```

行为与限制：

- 需要 `players`（定位玩家）与 `world`（放置/回收箱子）权限；同一玩家只保留一个菜单，新菜单会取消旧的。
- 标题只作为聊天提示与回调信息，箱子本身不显示文字；选项靠物品图标/名称/数量区分，建议每个选项用不同物品 id。
- 服务端每个模拟 tick 扫描玩家背包中带 `ValleyRain.ChestMenu` 标记的物品来判定选择；背包满导致物品掉在地上、或选项被其他玩家拿走时不会判定成功，会等到超时。
- 多选菜单中拿走的物品立即计入选择；把物品放回箱子即取消该项选择。选中状态跨页保留，翻页后已选物品不会在箱子里重复出现。
- 单选菜单拿走即结束；多选菜单需要 `/menu confirm`（无选择时提示“还没有选择任何物品”）。分页菜单只用 `/menu next|prev` 翻页，页码会以聊天提示。
- 结束后自动删除箱子与仍在箱子里的选项；已经拿走的物品保留在背包（即奖励）。玩家离线、插件卸载、`Cancel(player)`、`/menu cancel` 会以 `Cancelled` 结束回调。
- 服务端不修改玩家背包（不同步删除物品），所以控件不放在箱子里，避免玩家背包残留无用道具。
- 箱子是普通世界箱子，其他玩家也能打开；需要独占时配合 `ContainerLocks` 或把玩家临时传送到封闭区域。

### 5.9.9 文本排版（`context.Text`）

原版客户端聊天框不解析颜色或富文本，服务端只能控制文本结构与换行。`context.Text` 统一处理中文/emoji 双宽字符、按显示宽度换行与行数上限，避免每个插件手写一套。

```csharp
foreach (string line in context.Text.Header("每日奖励", "服务器时间 06:00 刷新"))
    player.Message(line);

foreach (string line in context.Text.KeyValues(new[]
         {
             new KeyValuePair<string, string>("金币", "12,345"),
             new KeyValuePair<string, string>("在线", "3 人")
         }))
    player.Message(line);

foreach (string line in context.Text.Bullets(new[] { "木材 x20", "石头 x20" }, width: 28, maxLines: 4))
    player.Message(line);

player.Message(context.Text.Tone(PluginTextTone.Warning, "背包已满，奖励掉在脚边。"));
```

| 成员 | 说明 |
| :--- | :--- |
| `Wrap(text, width = 42, maxLines = 0)` | 按显示宽度换行；中文/emoji 计 2 列；优先在空格处断行；`maxLines` 超限时末行以 `…` 结尾 |
| `Tone(tone, text)` | `Info` 无前缀、`Success` → `✓ `、`Hint` → `提示：`、`Warning` → `⚠ `、`Error` → `✗ ` |
| `Header(title, subtitle?, width = 24)` | `══ 标题 ══` 加可选副标题 |
| `Bullets(items, width = 42, maxLines = 0)` | `· ` 项目符号列表，逐项换行 |
| `KeyValues(pairs, width = 42)` | 键名按最宽键对齐，续行缩进到值的起始列 |
| `Measure(text)` | 返回显示宽度（中文/emoji 计 2 列） |

原版客户端没有字体颜色/字号/按钮，`Text` 只做排版，不改变聊天协议。

### 5.10 `IGameApi`（扁平门面）

| 成员 | 权限 | 说明 |
| :--- | :--- | :--- |
| `OnlinePlayers` | - | `IPlayerInfo` 快照 |
| `Money { get; set; }` | `players`（写） | 团队金币 |
| `WorldFolder` / `Calendar` | - | 存档目录 / 游戏时间 |
| `GiveItem(player/playerId, itemId, count[, quality])` | `players` | 发放物品；远端玩家掉在脚下由客户端拾取 |
| `GetItemCount(player/playerId, itemId)` / `RemoveItem(player/playerId, itemId, count)` | 读 / `players` | 服务端侧物品统计与扣除（均支持名字或联机 ID；远端背包以客户端为准） |
| `Teleport(player/playerId, x, y)` | `players` | 传送 |
| `TeleportTo(player/playerId, location, x, y)` | `players` | 跨地图传送 |
| `Message(player/playerId, text)` | `chat` | 私聊 |
| `Broadcast(text)` | `chat` | 全员广播 |
| `Kick(player/playerId, reason)` | `players` | 踢人 |
| `IsOnline(name/id)` / `GetPlayer(name/id)` | - | 查询（名字或联机 ID） |
| `RunCommand(line)` | `commands`（+`commands.admin`） | 执行命令并捕获输出 |
| `Schedule` / `ScheduleOnce` / `ScheduleDaily` / `CancelSchedule` | - | 定时任务 |
| `Save()` | `world` | 立即存档 |
| `TimeOfDay` / `Season` / `DayOfMonth` / `Weather` | `world`（写） | 世界状态 |
| `Year` | - | 年份 |

### 5.11 `IPluginEvents`

| 事件 | 参数 | 触发时机 |
| :--- | :--- | :--- |
| `ServerStarted` | `Port`、`WorldFolder` | 世界就绪、开始接受连接 |
| `SaveLoaded` | `WorldFolder`、`FarmName` | 世界加载完成且所有插件完成 Initialize 后 |
| `ServerStopping` | `Reason` | 优雅关服、保存世界之前 |
| `PlayerJoining` | `PlayerName`、`PlayerId`、`Address`、`Cancel`、`CancelMessage` | 玩家通过校验、进入世界前；可拒绝 |
| `PlayerJoined` | `PlayerName`、`PlayerId`、`Address` | 玩家加入 |
| `PlayerLeft` | `PlayerName`、`PlayerId`、`Address`、`Reason` | 玩家断开（含断开原因） |
| `ChatMessage` | `PlayerName`、`PlayerId`、`Message`、`Cancel` | 玩家聊天；可拦截 |
| `DayStarted` | `Year`、`Season`、`DayOfMonth` | 过夜结算完成 |
| `DayEnding` | `Year`、`Season`、`DayOfMonth`、`Forced` | 开始过夜结算前 |
| `Saving` | `SavePath` | 世界写盘前 |
| `Saved` | `SavePath`、`Success` | 世界写盘后 |
| `TimeChanged` | `TimeOfDay`、`Year`、`Season`、`DayOfMonth` | 游戏内时间每 10 分钟 |
| `CommandExecuting` | `PlayerName`、`PlayerId`、`Command`、`ArgumentsText`、`RawLine`、`Cancel`、`CancelMessage` | 游戏内命令执行前；可拦截 |
| `CommandExecuted` | 同上 + `Succeeded` | 游戏内命令执行后 |
| `FestivalStarted` | `FestivalName`、`Location`、`StartTime` | 节日主活动开始 |
| `PlayerLocationChanged` | `PlayerName`、`PlayerId`、`FromLocation`、`ToLocation`、`TileX`、`TileY` | 玩家走到另一张地图 |
| `PlayerWarped` | `PlayerName`、`PlayerId`、`FromLocation`、`ToLocation`、`TileX`、`TileY` | 服务端传送玩家后 |
| `MoneyChanged` | `OldMoney`、`NewMoney`、`Delta` | 团队钱包变化 |
| `PlayerHealthChanged` | `OldHealth/NewHealth`、`OldStamina/NewStamina`、`OldExhausted/NewExhausted` | 生命、体力或力竭状态变化（1 秒轮询） |
| `PlayerInventoryChanged` | `Changes`（`ItemId/QualifiedId/Name/Delta`） | 背包堆叠变化（拾取、消耗、插件修改等） |
| `PlayerSkillLevelChanged` | `Skill`、`OldLevel`、`NewLevel` | 技能升级/降级 |
| `BuffsChanged` | `Added`、`Removed` | Buff 增删 |
| `QuestCompleted` | `QuestId`、`Title`、`MoneyReward` | 任务完成（含自然完成） |
| `MachineReady` | `Location`、`TileX`、`TileY`、`ItemId`、`ItemName` | 机器产出就绪 |
| `BuildingCompleted` | `Location`、`BuildingType`、`TileX`、`TileY` | 建筑建成/升级完成 |
| `ItemPickedUp` | `PlayerName`、`PlayerId`、`QualifiedItemId`、`ItemName`、`Count`、`Location` | 玩家背包物品增加（拾取/发放） |
| `BuildingPlaced` | `Location`、`BuildingType`、`TileX`、`TileY` | 地图上出现新建筑 |
| `BuildingDemolished` | `Location`、`BuildingType`、`TileX`、`TileY` | 建筑被拆除 |
| `PlayerDied` | `PlayerName`、`PlayerId`、`Location` | 玩家生命归零 |
| `MineLevelChanged` | `PlayerName`、`PlayerId`、`PreviousLevel`、`CurrentLevel` | 玩家进出矿洞或换层 |
| `FriendshipChanged` | `PlayerName`、`PlayerId`、`NpcName`、`PreviousPoints`、`CurrentPoints` | 玩家与 NPC 好感度变化 |
| `PlayerPassedOut` | `Location`、`TileX`、`TileY` | 玩家力竭昏倒 |
| `FestivalEnded` | `FestivalName` | 节日结束 |
| `PlayerMoved` | `FromLocation/ToLocation`、`FromTileX/Y`、`ToTileX/Y` | 玩家跨格/跨图移动（1 秒轮询） |
| `ContainerOpenAttempt` | `PlayerName`、`PlayerId`、`Location`、`TileX`、`TileY`、`Cancel`、`CancelMessage` | 客户端打开箱子；可取消并触发兜底推离 |
| `PacketReceived` | `MessageType`、`FarmerId`、`Address`、`PayloadBytes` | 观察入站多人数据包（只读，不能取消协议包） |
| `PluginLoaded` / `PluginEnabled` / `PluginDisabled` / `PluginUnloaded` | `PluginName`、`Version`、`PackageName`、（Disabled 含 `Reason`） | 插件生命周期观察 |

每个处理函数都有异常隔离：单个插件抛异常只记日志，不影响其他插件与服务端。
优先级监听器通过 `context.Events.Subscribe<T>` 注册；普通 C# 事件仍可用。`{ get; set; }` 的 `Cancel` 属性实现 `ICancellableEvent`，供 `ignoreCancelled` 判断。

`context.Events.SubscribeOnce<T>(...)` 只执行一次；`context.Events.Publish<T>(args)` 可发布自定义事件（事件类型建议放在共享契约程序集，保证跨插件类型一致）。

### 5.12 `IPluginMessaging`

```csharp
int Publish(string channel, object? payload = null);   // 返回送达的订阅者数量
void Subscribe(string channel, Action<PluginMessage> handler);
void Unsubscribe(string channel, Action<PluginMessage> handler);
IReadOnlyList<string> Channels { get; }
```

`PluginMessage`：`Channel`、`SenderPlugin`、`Payload`、`PayloadText`。同步派发，订阅者异常被隔离；插件卸载时自动退订。负载建议用字符串/基础类型/简单 DTO，避免跨程序集类型耦合。

### 5.13 `IPluginStorage`

```csharp
string? Get(string key);
T? GetJson<T>(string key);
void Set(string key, string value);
void SetJson<T>(string key, T value);
bool Remove(string key);
bool Contains(string key);
bool Clear();
IReadOnlyList<string> Keys { get; }
int Count { get; }
bool Flush();
```

落地文件 `data/storage.json`（先写临时文件再替换）；卸载与关服时自动 `Flush`。

### 5.14 配置 API

- 路径：`PluginDirectory/<fileName>`，默认 `config.json`
- 读取：`JsonSerializer`，`PropertyNameCaseInsensitive = true`，允许 `//` 注释与尾逗号
- 文件缺失或反序列化失败 → 返回默认实例（失败记警告），缺失时自动写入
- `SaveConfig<T>` 先写 `config.json.tmp` 再原子替换，避免半截文件
- 控制台/TUI 修改：`plugins config <名字> set <键> <值>`（值按 JSON 解析，失败当字符串）

### 5.15 配置 Schema 与插件 Web 面板

`plugin.json` 可声明 `configSchema`，WebUI 会据此渲染设置表单并在保存前校验：

```json
{
  "configSchema": [
    { "key": "enabled", "label": "启用", "type": "boolean", "default": "true" },
    { "key": "interval", "label": "间隔（分钟）", "type": "integer", "min": 1, "max": 1440, "required": true },
    { "key": "mode", "label": "模式", "type": "choice", "choices": ["simple", "advanced"] },
    { "key": "message", "label": "提示文本", "type": "text" }
  ]
}
```

- 支持的 `type`：`text`、`number`、`integer`、`boolean`、`choice`、`json`。
- 分组与呈现：`group` 渲染分组标题，`placeholder` 作为输入提示，`secret: true` 使用密码输入框，`multiline: true` 使用多行文本框。
- `required` 为 true 时缺失会被拒绝；`min` / `max` 只作用于数字；`choice` 必须在 `choices` 内。
- WebUI 插件卡片的“配置”会优先显示表单；没有 schema 或 JSON 无效时回退到原始 JSON 编辑器。
- 保存接口：`POST /api/plugins/config`，保存后自动重载插件。

插件实现 `IPluginWebUi` 后，可在 WebUI「插件 → WebUI 面板」中贡献面板：

```csharp
public sealed class MyPlugin : IValleyPlugin, IPluginWebUi
{
    public IReadOnlyList<PluginWebPanel> GetWebPanels() => new[]
    {
        new PluginWebPanel
        {
            Id = "stats",
            Title = "统计",
            Icon = "📊",
            Order = 10,
            RefreshSeconds = 30,
            Description = "查看插件运行数据",
            Html = "<button class='btn' data-plugin-action='refresh'>刷新</button><div id='x'></div>"
        }
    };

    public string? HandleWebAction(string action, string? payload)
    {
        if (action != "refresh")
            return "未知动作";
        return System.Text.Json.JsonSerializer.Serialize(new
        {
            text = $"当前时间：{DateTime.Now:HH:mm:ss}",
            html = BuildPanelHtml()
        });
    }
}
```

- 必须在 `permissions` 中声明 `web`，否则面板和动作都不会暴露。
- 面板 HTML 中的元素可使用 `data-plugin-action="动作名"`；表单提交时字段会作为 JSON `payload` 发送。
- `Icon` 显示在标签页；`Order` 越小越靠前；`RefreshSeconds` 大于 0 时前端会定时重新拉取面板（最小 5 秒）。
- `HandleWebAction` 返回普通文本时直接显示；返回 JSON 对象时支持 `text`、`html`、`reload`：`html` 会替换面板内容，`reload: true` 会重新拉取全部面板。
- 插件可把 CSS/JS/图片嵌入程序集，并用 `/api/plugins/web/resource?plugin=<插件名>&name=<资源名>` 引用（仅加载了插件且声明 `web` 时可用）。
- 后端接口：`GET /api/plugins/web/panels`、`POST /api/plugins/web/action`、`GET /api/plugins/web/resource`。
- 权限节点编辑：`GET /api/plugins/permissions?name=<插件名>` 返回节点与玩家授权；`POST /api/plugins/permissions` 接受 `{ name, action: "grant"|"revoke", player, node }`。WebUI 插件卡片的“权限”按钮即调用这两个接口。

### 5.16 `IServerControl`（`context.Control`）

面向运维的插件控制面，所有写操作按权限校验：

| 成员 | 权限 | 说明 |
| :--- | :--- | :--- |
| `Config` | - | 只读配置快照：端口、人数上限、农场名、存档目录、备份开关等 |
| `Backups` | - | 当前备份目录中的文件名列表 |
| `Save()` | `world` | 保存世界 |
| `Backup(label)` | `world` | 通过服务端备份管理器创建 zip 快照 |
| `Broadcast(text)` | `chat` | 全员广播（受插件聊天限流） |
| `KickAll(reason)` | `players` | 踢出全部在线玩家，返回人数 |
| `Restart(reason)` | `commands.admin` | 保存后优雅重启 |
| `Stop(reason)` | `commands.admin` | 保存后优雅关闭 |

### 5.16b `IAdminService`（`context.Admin`）

面向运维、没有客户端界面的运营能力（本批新增，已由 `samples/AdminProbe` 全覆盖实测）：

| 成员 | 权限 | 说明 |
| :--- | :--- | :--- |
| `UnlockAchievement(player, id)` | `players` | 解锁单个成就（支持离线玩家名或 ID） |
| `UnlockAllAchievements(player)` | `players` | 解锁全部成就 |
| `SendHud(player, text)` | `chat` | 用原版协议 21 在该玩家屏幕上弹提示 |
| `SendHudAll(text)` | `chat` | 对全部在线玩家弹提示 |
| `InspectSave()` | - | 只读存档体检报告（与 `savecheck` 输出一致） |
| `Backups` | - | 当前世界的备份文件名列表 |
| `BackupNow(label)` | `world` | 立即创建 zip 备份 |
| `Buildings()` | - | 农场建筑描述列表 |
| `DemolishBuilding(selector, force)` | `world` | 按 `#序号`/`x,y`/名称权威拆除，成功返回 `null`，否则返回拒绝原因 |
| `BuildingPermission` | 写入需 `world` | 读取/设置农工移动建筑权限（`On`/`OwnedBuildings`/`Off`） |
| `IsFestivalDay` / `TodaysFestivalName` / `FestivalStartTime` / `FestivalEndTime` | - | 今日节日信息 |
| `ForceEndEvent()` | `world` | 强制收尾卡住的剧情事件 |

### 5.17 `IMuseumService`（`context.Museum`）

读取博物馆捐赠状态（只读，无需额外权限）：

| 成员 | 说明 |
| :--- | :--- |
| `Donations` | 每件已捐赠物品的 `ItemId`、`Name`、`TileX`、`TileY` |
| `TotalArtifacts` | 博物馆总藏品数 |
| `DonatedCount` | 已捐赠数量 |
| `HasDonated(itemId)` | 是否已捐赠该物品 |
| `IsSuitableForDonation(itemId)` | 是否为可捐赠且尚未捐赠的藏品 |
| `TryGetFreeSpot(out x, out y)` | 下一个空展台坐标 |

### 5.18 `IBundleService`（`context.Bundles`）

读取社区中心/Joja 收集包（只读）：

| 成员 | 说明 |
| :--- | :--- |
| `All` | 全部 `BundleInfo`：`Key`、`Area`、`Index`、`Name`、`DisplayName`、`Ingredients`、`Reward`、`Complete`、`Slots` |
| `ForArea(area)` | 按区域过滤（如 `Pantry`、`Crafts Room`） |
| `Get(key)` / `IsComplete(key)` | 按 `区域/索引` 查询 |
| `CompletedCount` / `TotalCount` | 已完成/总收集包数量 |
| `AreAllAreasComplete` | 所有区域是否已完成 |

### 5.19 玩家收藏与社交快照

`IPlayer` 新增只读成员：

- `FishCaught`：`ItemCountInfo` 列表（`ItemId`、`Name`、`Count`、`LargestSize`）。
- `MineralsFound`、`RecipesCooked`：`ItemCountInfo` 列表。
- `Achievements`：已解锁成就 ID。
- `Friendships`：`FriendshipInfo` 列表（NPC、好感点、爱心、本周/今日送礼、今日交谈、关系状态、是否室友）。

### 5.20 游戏数据与启动期补丁（`content`）

插件可以实现 `IPluginDataPatcher`，在**数据目录加载完成、世界创建之前**修改游戏数据。所有新增/修改会直接影响首次生成的 NPC、作物、物品、建筑与商店。

```csharp
public sealed class MyPlugin : IValleyPlugin, IPluginDataPatcher
{
    public void PatchData(IPluginDataPatchContext context)
    {
        if (context.Data.Objects.TryGetValue("388", out var wood))
            wood.Price = 100;

        context.Data.Shops["MyShop"] = new ShopData { /* ... */ };

        // 索引器赋值也可以新增条目，而不只是修改已有条目：
        context.Data.Objects["MyItem"] = new ObjectData
        {
            Name = "MyItem",
            DisplayName = "自定义物品",
            Type = "Basic",
            Category = -999,
            Price = 10,
            Texture = "Maps/springobjects",
            SpriteIndex = 0
        };
        context.Logger.Info("数据补丁已应用");
    }
}
```

`IGameDataApi` 提供以下可变字典：`Objects`、`BigCraftables`、`Weapons`、`Tools`、`Pants`、`Shirts`、`Locations`、`LocationContexts`、`Buildings`、`Characters`、`Crops`、`FruitTrees`、`FarmAnimals`、`Pets`、`FloorsAndPaths`、`NpcGiftTastes`、`CraftingRecipes`、`CookingRecipes`、`Achievements`、`Shops`、`SpecialOrders`、`GiantCrops`。

- 需要 `content` 权限。
- 字典索引器赋值既可修改已有键，也可新增条目；新增物品/商店/配方会在补丁完成后立刻对 `context.Items`、`context.Shops` 等可见。
- 补丁完成后宿主会自动调用 `ItemRegistry.ResetCache()`，让物品元数据读取到新值（例如分类、名称等；价格的最终展示仍由游戏内对应的物品逻辑决定）。
- 运行时仍可通过 `context.Data` 读取同名目录（`IGameDataService`，只读）。
- 限制：该阶段只处理 **Data/*** 类型的数据表，不修改贴图、音频、地图等二进制资产。

### 5.21 `IModDataService`（`context.ModData`）

SMAPI 风格 `modData`，支持玩家、地点、地图对象、建筑与背包物品：

```csharp
context.ModData.Set(player, "MyPlugin:visits", "3");
string? visits = context.ModData.Get(player, "MyPlugin:visits");

context.ModData.Set(location, "MyPlugin:weather", "rain");
context.ModData.SetObject(location, 10, 12, "MyPlugin:owner", player.Name);
context.ModData.SetBuilding(location, 20, 8, "MyPlugin:level", "2");
context.ModData.SetItem(player, 0, "MyPlugin:source", "quest");
```

- 读操作无需权限；写玩家/物品需要 `players`，写地点/对象/建筑需要 `world`。
- 数据由游戏随存档序列化，跨重启保留。
- 提供 `All(...)` 与 `Remove(...)` 重载。

### 5.22 `IPluginSaveData`（`context.SaveData`）

每个世界、每个插件独立的 JSON 存档数据：

```csharp
context.SaveData.Write("state", new MyState { Counter = 3 });
MyState? state = context.SaveData.Read<MyState>("state");
bool deleted = context.SaveData.Delete("state");
```

- 路径：`saves/<世界>/plugin-data/<插件>/<key>.json`。
- 写/删需要 `world`；键名仅允许字母、数字、`_`、`-`、`.`。
- 复制/重命名世界时数据随存档一起移动。

### 5.23 `IModRegistry` 与 `IPluginHelper`

```csharp
IReadOnlyList<IModInfo> mods = context.ModRegistry.All;
IModInfo? other = context.ModRegistry.Get("OtherPlugin");
IMyApi? api = context.ModRegistry.GetApi<IMyApi>("OtherPlugin");
```

插件实现 `IPluginApiProvider.GetApi()` 即可把对象暴露给其他插件。

`context.Helper` 汇总常用服务：`Mods`、`Data`、`ModData`、`SaveData`、`World`、`Players`、`Monsters`、`SpecialOrders`、`Shops`、`Events`、`Commands`、`Translation`、`Log`。

### 5.24 `IMonsterService`（`context.Monsters`）

```csharp
IReadOnlyList<MonsterInfo> monsters = context.Monsters.All("Farm");
int health = context.Monsters.Damage("Farm", 10, 12, 50, "Host");
context.Monsters.Kill("Farm", 10, 12);
string? error = context.Monsters.Spawn("Farm", 20, 20, "GreenSlime");
```

- `All/Get/Count/Types` 只读。
- `Damage/Kill/Remove/Spawn` 需要 `world`。
- `Spawn` 的类型名来自 `Types`（如 `GreenSlime`、`Bat`、`Skeleton`）；生成的怪物随地点同步到原版客户端（实测可见、位置正确），如需让它原地不动可把 `Speed` 设为 0。

### 5.25 `ISpecialOrderService`（`context.SpecialOrders`）

```csharp
var active = context.SpecialOrders.Active;
var available = context.SpecialOrders.Available;
string? error = context.SpecialOrders.Start("OrderId");
bool completed = context.SpecialOrders.ForceComplete("OrderId");
```

- `Start/ForceComplete` 需要 `world`。
- `Start` 启动的订单会同步到原版客户端（实测客户端队伍订单列表可见）。
- `SpecialOrderInfo` 包含名称、说明、委托人、剩余天数、状态、金钱奖励与目标描述。

### 5.26 `IShopService`（`context.Shops`）

只读商店定义：`All`、`Get(key)`、`Count`。每个 `ShopInfo` 包含 `Currency`、`Owners` 与 `Items`（物品 ID、价格、库存、条件、以物易物字段）。要在启动时修改商店，请使用 `content` 数据补丁。

注意：原版客户端用**自己的** `Data/Shops` 生成商店库存，服务端内存里的数据补丁不会进入客户端界面（实测服务端改价 999、客户端仍显示 20）。需要原版客户端可见的商店行为，应通过服务端侧逻辑（金币、发货、箱子菜单）实现。

### 5.27 农场 / 世界 / 玩家追加

- `IFarmService`：`FruitTrees`、`GetFruitTree`、`HarvestFruitTree`、`ShakeFruitTree`；`RenameAnimal`、`SellAnimal`、`SetAnimalAge`、`SetAnimalHappiness`、`SetAnimalProduce`；`AnimalHouses`、`AddAnimal`；`MoveBuilding`；`FishPonds` / `GetFishPond`（鱼塘只读）。
  - `AddAnimal` 需要已建成的动物舍；动物数据随地点 `animals` 同步（实测原版客户端可见），但服务端运行时新建的建筑不会立即出现在客户端，动物舍内的动物需客户端进入该地点或重进世界后才可见。
- `IWorldService`：`Objects` / `GetObject`、`Terrain` / `GetTerrain`（耕地、树、果树、草、石头、杂草等）。
- `IPlayer`：`Spouse`、`IsMarried`、`IsDating`、`DeepestMineLevel`、`GetFriendship`、`HasReceivedMail`、`HasMailInMailbox`；`Ping`、`Address`、`SetInventorySlot`、`ClearInventorySlot`、`AdjustMoney`。
- `IPlayerService.All`：包含离线玩家的全部农场主。
- `IPlayerService` 团队钱包：`TeamMoney`、`UseSeparateWallets`、`TotalMoneyEarned`、`GetIndividualMoney`、`SetIndividualMoney`、`AdjustTeamMoney`、`AdjustIndividualMoney`。
- `INpcService` 对话表（只读）：`GetDialogue`、`GetDialogueLine`。
- `IServerInfo` 联机观察：`Peers`（IP/延迟）、`SentKBps`、`ReceivedKBps`；`PlayerJoining/Joined/Left` 事件带 `Address`，`PlayerLeft` 带 `Reason`。

### 5.29 `IWorldStateService`（`context.WorldState`）

全服共享、与具体地点无关的存档标志。读始终允许；写需要 `world`，写入后会 `UpdateFromGame1()` 并同步客户端。

```csharp
public interface IWorldStateService
{
    int GoldenWalnuts { get; set; }
    int GoldenWalnutsFound { get; set; }
    int LowestMineLevel { get; set; }
    int LowestMineLevelForOrder { get; set; }
    int LostBooksFound { get; set; }
    int TimesFedRaccoons { get; set; }
    int PerfectionWaivers { get; set; }
    int BuriedNutsFound { get; }
    IReadOnlyList<string> FoundBuriedNuts { get; }
    bool IsGoblinRemoved { get; set; }
    bool IsSubmarineLocked { get; set; }
    bool ParrotPlatformsUnlocked { get; set; }
    bool GoldenCoconutCracked { get; set; }
    int MiniShippingBinsObtained { get; set; }
}
```

示例：

```csharp
// 读取矿井进度与金核桃
int mine = context.WorldState.LowestMineLevel;
int walnuts = context.WorldState.GoldenWalnuts;

// 需要 world 权限：解锁鹦鹉平台并标记金椰子已敲开
context.WorldState.ParrotPlatformsUnlocked = true;
context.WorldState.GoldenCoconutCracked = true;

// 团队钱包
int shared = context.Players.TeamMoney;
context.Players.TeamMoney = shared + 1000;                  // 需要 players
```

`FoundBuriedNuts` 是已经挖出的埋藏金核桃键集合，`BuriedNutsFound` 为其数量。

### 5.30 高级 API 层（`context.Advanced`）

基础/通用接口保留在 `IPluginContext`；复杂插件使用 `context.Advanced`，低层钩子位于 `context.Advanced.Hooks`。

| 成员 | 接口 | 说明 |
| :--- | :--- | :--- |
| `Entities` | `IEntityService` | 统一实体视图：`All`、`In(location)`、`OfKind("player"/"npc"/"monster"/"animal")`、`Find(id)` |
| `Containers` | `IContainerService` | 箱子列表、按坐标查询、读槽位、写入/清空、添加/扣除物品、`CreateChest`（写需要 `world`） |
| `Network` | `INetworkService` | `Peers`、带宽、`GetPing`、`Send`、`Broadcast`、`Kick` |
| `Config` | `IConfigService` | `plugins/<插件>/config/*.json` 多文件配置的 `Load/Save/Delete/Names` |
| `Hooks` | `IPluginHooks` | `OnTick`、`OnPacketReceived`、`Publish<T>` 自定义事件 |

```csharp
// 统一实体查询
foreach (EntityInfo monster in context.Advanced.Entities
             .OfKind(EntityKinds.Monster)
             .Where(entity => entity.Location == "Farm"))
{
    context.Logger.Info($"{monster.Name} @ ({monster.TileX},{monster.TileY}) hp={monster.Health}");
}

// 箱子读写（world）
string? chestError = context.Advanced.Containers.CreateChest("Farm", 10, 8);
context.Advanced.Containers.AddItem("Farm", 10, 8, "388", 50);
int removed = context.Advanced.Containers.RemoveItem("Farm", 10, 8, "388", 10);

// 多文件配置
var settings = context.Advanced.Config.Load("economy", new EconomySettings());
context.Advanced.Config.Save("economy", settings);

// 低层 tick / 入站包观察 / 自定义事件
context.Advanced.Hooks.OnTick(args => { /* 每个 tick，保持轻量 */ }, intervalTicks: 5);
context.Advanced.Hooks.OnPacketReceived(args =>
    context.Logger.Debug($"packet type={args.MessageType} from={args.Address}"));
context.Advanced.Hooks.Publish(new MyPluginEvent { Message = "hello" });
```

`Compatibility`：

```csharp
int api = context.Compatibility.ApiVersion;              // 当前为 6
bool hasContainers = context.Compatibility.Supports("containers");
context.Compatibility.Require("hooks.tick");              // 不支持时抛 NotSupportedException
```

容器写入会重新同步地图；实体查询只读；网络发送遵循 `chat` / `players` 权限与限流。

### 5.28 本版新增与行为校准

| 能力 | 说明 |
| :--- | :--- |
| 高级 API 层 | `context.Advanced`：实体、容器、网络、多文件配置、低层钩子 |
| 实体统一视图 | `IEntityService`：玩家/NPC/怪物/动物的统一查询 |
| 容器内容读写 | `IContainerService`：箱子列表、槽位读写、添加/扣除、`CreateChest`（`world`） |
| 网络服务 | `INetworkService`：连接、延迟、带宽、私聊、广播、踢人 |
| 多文件配置 | `IConfigService`：`config/*.json` 的 `Load/Save/Delete/Names` |
| 低层钩子 | `IPluginHooks.OnTick`、`OnPacketReceived`、`Publish<T>` |
| API 协商 | `context.Compatibility`：`ApiVersion`、`Supports`、`Require` |
| 事件增强 | `SubscribeOnce<T>`、自定义事件 `Publish<T>`、`PacketReceived` 事件 |
| 背包槽位 | `IPlayer.SetInventorySlot` / `ClearInventorySlot` 修改服务端侧槽位；远端背包由客户端拥有（`players`） |
| 动物管理 | `IFarmService.AnimalHouses` 查询容量与数量；`AddAnimal` 向鸡舍/畜棚添加动物（`world`） |
| 联机观察 | `IServerInfo.Peers` 返回每条连接的 IP 与延迟；`SentKBps` / `ReceivedKBps` 暴露带宽 |
| 连接事件增强 | `PlayerJoining/PlayerJoined/PlayerLeft` 增加 `Address`，`PlayerLeft` 增加 `Reason` |
| 钱包操作 | `AdjustTeamMoney` / `AdjustIndividualMoney` / `IPlayer.AdjustMoney`；共享钱包模式自动走团队余额 |
| 数据补丁新增条目 | 字典索引器赋值即可新增物品/商店/配方，补丁后 `ResetCache` 让 `Items` 立即可见 |
| 世界状态 | `context.WorldState`：金核桃、矿井进度、失落之书、浣熊、鹦鹉平台、金椰子、迷你出货箱等存档标志 |
| 团队钱包 | `IPlayerService`：`TeamMoney`、`UseSeparateWallets`、`TotalMoneyEarned`、`GetIndividualMoney`、`SetIndividualMoney` |
| NPC 对话 | `INpcService`：读取/写入/删除 `NPC.Dialogue` 条目（写需要 `world`） |
| 鱼塘只读 | `IFarmService.FishPonds` / `GetFishPond`：鱼塘位置、鱼种与数量 |
| 启动期数据补丁 | `IPluginDataPatcher` + `content` 权限，修改 22 类游戏数据表，世界创建前生效 |
| 游戏数据读取 | `context.Data` 提供全部数据目录的只读视图 |
| ModData | 玩家/地点/对象/建筑/背包物品的 `modData` 读写 |
| 存档数据 | `context.SaveData` 按世界保存插件 JSON |
| ModRegistry / Helper | `context.ModRegistry` 枚举插件、获取他人 API；`context.Helper` 汇总服务 |
| 怪物服务 | 查询、伤害、击杀、移除与生成怪物 |
| 特殊订单 | 查询、开始与强制完成 |
| 商店 | 只读商店与库存定义 |
| 农场/世界深度 | 果树、动物管理、建筑移动、地图对象与地形要素查询 |
| 玩家深度 | 配偶/婚姻/约会、矿井深度、好友详情、邮件查询、离线玩家列表 |
| API v6 | `PluginApiVersion.Current=6` |
| `context.Control` | `Save` / `Backup` / `Broadcast` / `KickAll` / `Restart` / `Stop` 与只读配置快照 |
| `context.Museum` | 博物馆捐赠列表、总数、可捐赠判断与空展台坐标 |
| `context.Bundles` | 收集包定义、区域过滤、完成状态与全部区域判断 |
| `IPlayer` 收藏快照 | `FishCaught`、`MineralsFound`、`RecipesCooked`、`Achievements`、`Friendships` |
| 插件 Web 面板增强 | 图标/排序/自动刷新、动作返回 HTML 局部更新、嵌入资源托管 |
| 配置 Schema 增强 | `group`、`placeholder`、`secret`、`multiline` |
| 插件权限节点 UI | WebUI 查看节点与玩家授权，支持授权/撤销 |
| `IPlayer.Health` / `MaxHealth` / `IsExhausted` / `Heal()` | 补齐生命状态与一键恢复（`players`） |
| `IPlayer.InventoryItems` | 结构化背包快照，含槽位、限定 ID、名称、数量与品质 |
| `IWorldService.Locations` | 一次性获取所有地点的只读句柄列表 |
| `IWorldService.DebrisCount/Debris/ClearDebris`、`ILocation.DebrisCount` | 观察与清理掉落物，清理会重新同步地图（`world`） |
| `IServerInfo.IsClockRunning` | 真实反映时钟是否推进；`IsPaused` 为其反面，无人在线时不再恒为 `false` |
| `IGameApi` 名字 / 联机 ID 双重重载 | `GetItemCount`、`RemoveItem`、`TeleportTo`、`Kick`、`IsOnline`、`GetPlayer` 均支持 ID |
| `ISchedulerService.CancelAll()` | 一次取消本插件的全部定时任务 |
| `ICommandService.TryRegister` / `Exists` | 注册前可检测名字/别名冲突；`Register` 冲突时记录警告 |
| `IPluginStorage.Clear()` | 清空键值存储（保留文件，下一次 `Flush` 落盘） |
| 命令权限动态判定 | `RunCommand` / `Execute` 按注册表层级判定，OP/仅控制台命令必须 `commands.admin` |
| 调度统计统一 | `Game.Schedule*` 与 `Scheduler.Schedule*` 都计入 `TaskRuns/TaskErrors` |
| 配置原子写 | `SaveConfig<T>` 使用临时文件替换，避免写入中断留下半截 JSON |
| 玩家深度状态 | `Buffs`、`Equipment`/`Equip`、`Professions`、`SkillExperience`、`Stats`、`MailReceived`/`Mailbox`、`IsInBed`/`HasPassedOut` |
| NPC 服务 | `context.Npcs`：资料、生日、日程、礼物喜好 |
| 任务服务 | `context.Quests`：查询、添加、完成、移除 |
| 配方服务 | `context.Recipes`：全部/已学配方、材料、产出、学习与遗忘 |
| 物品搜索 | `Items.Search(query)` 覆盖全部物品类型，`Describe` 增加描述与售价 |
| 9 个新事件 | 生命/背包/技能/Buff/任务/机器/建筑/昏倒/节日结束 |
| 自动热重载 | `Plugins.AutoReload=true` 时监视 `plugins/*.vsp`，防抖后重载 |
| 事务式重载 | 新包先在新 ALC 内完成清单/依赖/API 校验与实例创建，成功后才卸载旧版本；失败保留旧插件继续运行 |
| 级联重载 | `Plugins.CascadeReload=true`（默认）时，重载 A 会按依赖图重载依赖 A 的插件 |
| 开发目录热载 | `Plugins.DevelopmentMode=true` 用 `plugins/<名字>/plugin.json + *.dll` 直接加载，并监视重建产物 |
| 依赖图 | 硬依赖、软依赖、`LoadBefore`/`LoadAfter`、版本区间共同参与拓扑排序；软依赖/顺序约束的循环仅告警并忽略该边；同名插件先选定提供方再参与排序 |
| 按序批量重载 | `plugins reload all` 按依赖拓扑序逐包重载（被依赖者先重载），跳过已禁用包；单个失败保留旧版本继续运行 |
| 卸载泄漏检测 | 卸载后 10s/60s 用弱引用复查 ALC 是否被回收，泄漏写入警告并在 `plugins doctor` 统计 |
| 插件类型 JSON | 配置/存档/存储中的插件自有类型由宿主反射映射器读写，不经过 `System.Text.Json` 的进程级反射缓存，避免旧 ALC 被钉住 |
| 更新回滚 | `plugins update` 加载失败会自动恢复旧包并重新加载 |
| 下载校验 | 仓库索引可声明 `sha256`，下载后校验 |
| 显式权限模式 | `Plugins.RequireExplicitPermissions=true` 拒绝未声明权限的插件 |
| 命令/聊天限流 | `Plugins.CommandsPerMinute` / `Plugins.ChatsPerMinute`，0 = 不限 |
| 诊断命令 | `plugins doctor` 输出包、命令、任务、订阅、存储与错误概览 |
| 命令审计 | 插件通过 API 执行命令时写入 `PluginAudit` 日志 |
| 错误熔断 | `Plugins.AutoDisableOnError`、`ErrorWindowSeconds`、`ErrorThreshold`：窗口内错误超限自动卸载插件（配置仍为启用，下次启动重试） |
| 插件包信任 | `Plugins.RequireTrustedPackage` + `Plugins.TrustedSha256` 或 `plugins/trusted-sha256.json`；未列入白名单的 `.vsp` 拒绝加载 |
| 权限审计 | `IPermissionService.Grant/Revoke` 需要 `players`，成功写入 `PluginAudit`；WebUI 操作走服务器旁路并记录访问审计 |
| API v6 | `PluginApiVersion.Current=6`，`plugin.json.ApiVersion` 过高会拒绝加载 |
| 游戏数据 / 内容补丁 | `context.Data` 只读数据目录；`IPluginDataPatcher` + `content` 在启动期修改数据表 |
| ModData / 存档数据 | `context.ModData` 读写实体 modData；`context.SaveData` 按世界保存插件 JSON |
| 怪物 / 订单 / 商店 | `context.Monsters`、`context.SpecialOrders`、`context.Shops` |
| 插件注册表 | `context.ModRegistry` 枚举插件、`GetApi<T>`；`context.Helper` 汇总常用服务 || 生命周期 | `IPluginLifecycle` + `PluginLoaded/Enabled/Disabled/Unloaded` 事件 |
| 优先级监听器 | `Events.Subscribe<T>(..., EventPriority, ignoreCancelled)` |
| 命令构建器 | `Commands.Create(...).Permission(...).Cooldown(...).Register()` |
| 权限节点 | `PermissionService` 注册、授权、撤销与查询 |
| 资源/本地化 | `Resources` 读取内嵌资源与数据文件；`Localization` 读取语言包 |
| 异步调度 | `RunOnMainThread` / `RunAsync` / `RunAsync<T>` |
| 圈地与锁箱 | `Claims` / `ContainerLocks` 与 `PlayerMoved`、`ContainerOpenAttempt` |
| 结构化结果 | `PluginResult` / `PluginResult<T>` / `PluginErrorCode` |

行为说明：

- `IPlayerService.Online` / `OnlineNames` 会包含虚拟主机（host farmer），`IServerInfo.PlayerCount` 只统计已认证的联机 farmhand；按人数做逻辑时建议明确选择其中一个。
- `IPlayer.Money`、`Stamina`、`Health` 的 setter 在缺少 `players` 权限时静默忽略（保持属性语法的兼容性）；需要错误反馈时使用返回 `string?` 的方法。
- `ICommandService.Register` 与 `TryRegister` 都拒绝与已有命令或别名冲突的注册；插件卸载时只移除自己注册成功的命令。

---

## 6. 权限模型

`plugin.json` 的 `permissions` 支持：

| 权限 | 覆盖的操作 |
| :--- | :--- |
| `chat` | `Message`、`Broadcast`、`BroadcastChat`、`Control.Broadcast` |
| `players` | 踢人、传送、金币/体力、物品增删、好感度、`Control.KickAll` |
| `world` | 地点对象增删、掉物品、改时间/日期/天气、存档/备份、`Control.Save/Backup` |
| `commands` | `RunCommand` / `Commands.Execute` 执行普通命令 |
| `commands.admin` | 执行 `stop/plugins/config/kick/ban/op/save/backup/sleep/setdate/settime/money/...` 等特权命令（自动包含 `commands`），以及 `Control.Restart/Stop` |
| `web` | 通过 `IPluginWebUi` 注册 WebUI 面板、处理面板动作、读取嵌入资源，并使用插件权限节点管理接口 |
| `content` | 通过 `IPluginDataPatcher` 在启动期修改游戏数据表 |
| `*` | 全部 |

- 未声明权限：兼容模式，全部允许，但启动时写一条警告。
- **强制显式权限**：`Plugins.RequireExplicitPermissions=true` 时，未声明 `permissions` 的插件会被拒绝加载，而不是授予全部权限。
- 权限不足的调用不会抛异常：返回 `"插件 'X' 缺少权限 'Y'..."` 错误串，或写日志后忽略（`Broadcast` / 只读属性赋值）。
- 只读查询（玩家列表、位置、物品名、地点信息、天气、日期、NPC/任务/配方资料）不受限，方便 UI/统计类插件。
- 插件通过 API 执行服务器命令会写入 `PluginAudit` 日志；可选 `Plugins.CommandsPerMinute` / `ChatsPerMinute` 做频率限制。
- `IPermissionService.Grant/Revoke` 需要 `players` 权限，成功后写入 `PluginAudit`；WebUI 的权限编辑走服务器旁路，不受插件权限限制，但会记录 `AuditLog`。
- **错误熔断**：`Plugins.AutoDisableOnError=true`（默认）、`ErrorWindowSeconds=60`、`ErrorThreshold=20`。事件/命令/任务/定时器/低层钩子的异常都会计入；超限后自动卸载该插件并触发 `PluginDisabled`（`Reason="auto-disabled: ..."`）。配置中的启用状态不变，下次启动会再次尝试。
- **插件包信任**：设置 `Plugins.RequireTrustedPackage=true` 后，只有 SHA-256 出现在 `Plugins.TrustedSha256` 或 `plugins/trusted-sha256.json`（字符串数组）中的 `.vsp` 才会加载；错误信息会给出实际哈希。

---

## 7. 管理命令 `plugins`

需要 OP，控制台与游戏内均可用：

| 子命令 | 作用 |
| :--- | :--- |
| `plugins` / `list` | 列出所有包与插件：已启用 / 已禁用 / 失败，含原因 |
| `install <路径\|URL\|名字>` | 安装本地 `.vsp`/`.zip`、从 http(s) 下载，或按仓库索引里的插件名安装 |
| `update <名字\|all>` | 按各插件 `updateUrl` 下载新版本，比较版本后替换并重载；配置了 `updateSha256` 时会校验哈希；失败保留原包 |
| `upgrade [名字\|all]` | 按 `plugins/repositories.json` 的仓库索引比较版本并更新（适合未声明 `updateUrl` 的包）；失败自动回滚旧包 |
| `check-updates [名字\|all]` | 只检查不安装，报告旧版本 → 新版本 |
| `reload <名字\|all>` | 热重载整个包（多插件包会一起重载） |
| `enable/disable <名字>` | 即时启停；包名 = 整包，子插件名 = 单个 |
| `config <名字> [list\|get\|set\|unset]` | 查看/修改插件 `config.json` 顶层键；写入后自动热重载（`--no-reload` 可关闭） |
| `info <名字>` | 清单、包名、权限、更新地址、数据目录、命令、任务数、运行统计、失败原因 |
| `perm [list\|check <玩家>\|grant <玩家> <节点>\|revoke <玩家> <节点>\|temp <插件> <玩家> <节点> <秒>\|group <插件> ...\|providers]` | 查看插件权限节点、玩家的授权，并授权/撤销/临时授权/管理权限组（无需 OP） |
| `stats [名字]` | 加载耗时、事件/命令/任务次数与耗时、异常、最后错误 |
| `profile [top 数量\|on\|off\|reset\|baseline [clear]]` | 性能剖析：事件/命令/任务/消息的耗时排行、按插件占比条形图、慢调用告警、基线对比、最慢调用栈样本；`baseline` 保存当前累计为基线 |
| `deps [名字]` | 依赖解析：提供方与版本、传递链（`A → B → C 未安装`）、多依赖方版本区间求交冲突、同名提供方选择（已选/忽略及理由） |
| `doctor` / `diagnostics` | 插件系统体检：目录、包/ALC、共享契约（`plugins/.shared`）与类型化服务、命令、任务、事件订阅、存储大小、依赖仲裁、失败原因与重复命令 |
| `search [关键词]` | 查询所有已配置仓库索引 |
| `repo [list\|add <名字> <URL>\|remove <名字>]` | 管理 `plugins/repositories.json` |
| `delete <名字> confirm` | 删除插件包；数据目录保留 |

> 在线安装/更新在后台下载，完成后会回到模拟线程安装并重载；`Plugins.Disabled` 会自动持久化。

`config.json` 的 `Plugins` 段：

| 键 | 默认 | 说明 |
| :--- | :--- | :--- |
| `RequireExplicitPermissions` | `false` | 拒绝未声明 `permissions` 的插件 |
| `AutoReload` | `false` | 监视 `*.vsp` 并自动热重载 |
| `DevelopmentMode` | `false` | 从 `plugins/<名字>/`（`plugin.json` + DLL）加载开发包，并监视 DLL 重建 |
| `CascadeReload` | `true` | 重载插件时级联重载依赖它的插件 |
| `AutoDisableOnError` | `true` | 错误熔断开关 |
| `ErrorWindowSeconds` / `ErrorThreshold` | `60` / `20` | 熔断窗口与阈值，0 关闭 |
| `RequireTrustedPackage` | `false` | 只允许 SHA-256 白名单内的 `.vsp` |
| `TrustedSha256` | `[]` | 受信任包哈希 |
| `CommandsPerMinute` | `0` | 插件命令 API 每分钟上限，0 = 不限 |
| `ChatsPerMinute` | `0` | 插件聊天每分钟上限，0 = 不限 |
| `Profiling` | `true` | 采集 `plugins profile` 的活动耗时（每次活动一次字典查找，可常开） |
| `SlowOperationMs` | `50` | 超过该毫秒数计为慢调用并保留一份调用栈样本 |
| `SlowAlertEnabled` | `true` | 同一活动窗口内慢调用超限时记录告警（依赖 `Profiling`） |
| `SlowAlertCount` | `5` | 窗口内慢调用达到该次数触发一次告警，0 回退为 5 |
| `SlowAlertWindowSeconds` | `60` | 告警滑动窗口（秒），同时作为同一活动的告警冷却时间 |
| `ResourceQuotaEnabled` | `false` | 按窗口结算每插件 CPU/分配软配额 |
| `CpuQuotaMsPerSecond` | `400` | 插件回调平均每秒耗时上限，0 = 不限制 |
| `AllocationQuotaMbPerMinute` | `256` | 插件回调内托管分配速率上限（MB/min），0 = 不限制 |
| `QuotaWindowSeconds` | `60` | 配额结算窗口（秒） |
| `QuotaConsecutiveWindows` | `3` | 连续多少个窗口超限后触发熔断 |
| `QuotaAutoDisable` | `false` | 配额连续超限时自动卸载插件（复用错误熔断的禁用流程） |
| `Disabled` | `[]` | 禁用的包名/插件名，也可用 `.disabled` 标记 |

### 7.1 插件仓库索引

`plugins/repositories.json`：

```json
{
  "repositories": [
    { "name": "official", "url": "https://example.com/plugins/index.json" }
  ]
}
```

索引文件可以是数组或 `{ "plugins": [...] }`，每个条目：

```json
{
  "name": "ExamplePlugin",
  "version": "1.3.0",
  "author": "ValleyRain",
  "description": "插件系统示例",
  "url": "https://example.com/plugins/ExamplePlugin-1.3.0.vsp",
  "homepage": "https://example.com/plugins/example",
  "permissions": [ "chat", "players", "world" ],
  "dependencies": [ "SharedContracts>=1.0.0" ],
  "tags": [ "example", "demo" ],
  "sha256": "可选：.vsp 的 SHA-256，下载后校验"
}
```

`homepage` / `dependencies` / `tags` 可选，只用于 WebUI 市场的详情展示；`dependencies` 同时提示玩家安装前先装依赖。`plugins search` 会拉取索引并缓存 5 分钟；`plugins install ExamplePlugin` 自动按版本号选最新的 `.vsp` 下载；声明 `sha256` 时会校验包完整性。`plugins update` 加载失败会自动恢复旧包；`plugins upgrade` 则直接从仓库索引更新。

WebUI「插件 → 插件市场」会显示每个条目的安装状态（未安装 / 已安装 / 可更新）、作者、描述、权限、依赖、标签与主页；点击安装或更新会分别执行 `plugins install` 与 `plugins upgrade`，完成后自动刷新状态。

### 7.2 规则引擎 `rules`

服务端启动时读取 `<服务端目录>/rules/*.json`，也可以通过 `rules reload` 重载。单个文件可以是单条规则、规则数组，或 `{ "rules": [...] }`：

```json
{
  "name": "welcome-rain",
  "event": "PlayerJoined",
  "once": false,
  "conditions": {
    "weather": "rain",
    "time": "600-1800",
    "permission": "player"
  },
  "actions": [
    { "type": "message", "text": "雨天好，{player}！现在 {time}，在线 {online} 人。" },
    { "type": "log", "text": "{player} 在雨天加入了 {farm}。" }
  ]
}
```

| 事件 | 说明 |
| :--- | :--- |
| `ServerStarted` / `ServerStopping` | 开服 / 关服 |
| `PlayerJoining` / `PlayerJoined` / `PlayerLeft` | 加入前 / 加入 / 离开 |
| `ChatMessage` / `CommandExecuting` / `CommandExecuted` | 聊天与命令；`message` 条件可匹配内容 |
| `DayStarted` / `DayEnding` / `TimeChanged` | 日期与时间 |
| `Saving` / `Saved` | 存档前后 |
| `FestivalStarted` | 节日开始 |
| `PlayerLocationChanged` / `PlayerWarped` | 换地图 / 传送 |
| `MoneyChanged` | 团队钱包变化 |

条件（全部可选，全部满足才执行）：`player`（支持 `*` 通配）、`permission`（`operator`/`player`/`*`）、`location`、`from-location`、`weather`、`season`、`day`、`year`、`time`、`online`、`money`、`festival`、`chance`（0-1 或百分比）、`message`。数字条件支持 `>=2`、`<1800`、`600-1200`、`1,3,5`。

动作：`message`（私聊，默认当前玩家）、`broadcast`、`give`（`item/count/quality`）、`kick`、`command`、`weather`、`time`、`money`、`save`、`log`、`mail`（`id`，指定玩家则只标记该玩家）。

文本支持占位符：`{player}`、`{playerId}`、`{location}`、`{from}`、`{message}`、`{event}`、`{time}`、`{year}`、`{season}`、`{day}`、`{weather}`、`{online}`、`{money}`、`{farm}`。单条规则/动作异常只记日志，不影响其他规则。

`rules` 命令：`rules list` 查看，`rules reload` 重载，`rules run <名字>` 手动执行（条件仍然生效）。

### 7.3 性能剖析 `plugins profile`

按「插件 + 活动类型 + 名称」累计耗时。活动类型：事件（`IPluginEvents`/优先级总线/Tick 钩子）、命令、任务（定时/每日/一次性/异步/主线程）、消息（`Messaging` 频道）。

```text
插件性能剖析：11 项活动 · 累计 123.6ms · 慢调用 1 次 · 阈值 50ms · 统计自 23:12:18
  耗时 TOP 10：
    1. [任务] CapabilityProbe · 一次性任务 · 2 次 · 总 110.1ms · 均 55.1ms · 最大 110ms · 慢 1
    5. [事件] DataPatchSample · Tick · 323 次 · 总 0.97ms · 均 0ms · 最大 0.16ms · 慢 0
  按类型：任务 95.6% · 命令 3.4% · 事件 1% · 消息 0%
  按插件（占已剖析耗时）：
   CapabilityProbe        ████████████████████  89.2%  110.3ms · 5 次
   LoginPlugin            █░░░░░░░░░░░░░░░░░░░   6.2%  7.62ms · 68 次
  对比基线（23:10:05）：平均耗时变化最大的 1 项
   ↑ [命令] ExamplePlugin · hello：均 0.4ms → 1.9ms（+375%）· 次数 20 → 26
  慢调用告警（60s 内 ≥5 次，累计 1 条，显示最近 1 条）：
   ⚠ [任务] CapabilityProbe · 一次性任务 · 60s 内 6 次 · 本次 110ms · 最慢 110ms · 23:12:30
  最慢调用样本：
   [110ms] CapabilityProbe · 任务 一次性任务 · 23:12:30（共 1 次慢调用）
      at ValleyRain.PluginHost.PluginSchedulerService.<>c__DisplayClass12_0.<Guard>b__0()
```

- `plugins profile 20`（等价 `profile top 20`）：只看耗时前 20 项。
- `plugins profile reset`：清空重新累计，适合改完插件前后做对比（性能基线、记录开关状态不受影响）。
- `plugins profile off|on`：临时暂停/恢复采集，数据保留。
- `plugins profile baseline`：把当前累计存成基线；之后 `plugins profile reset` 重新累计、再运行 `plugins profile`，即可看到每项活动平均耗时的变化（`↑` 变慢 / `↓` 变快，附百分比与次数）。`plugins profile baseline clear` 清除基线。
- 慢调用告警：同一活动在 `Plugins.SlowAlertWindowSeconds`（默认 60 秒）内出现 ≥ `Plugins.SlowAlertCount`（默认 5）次慢调用时，日志打一条 `WARN`（`PluginProfiler` 分类）、`plugins doctor` 输出一行红色告警、`plugins profile` 与 WebUI 面板列出最近告警。冷却时间等于窗口长度，同一活动一个窗口内最多报一次；`Plugins.SlowAlertEnabled=false` 关闭告警。告警依赖 `Profiling=true`。
- 采集默认开启（`Plugins.Profiling=true`），每次活动只有一次字典查找；超过 `Plugins.SlowOperationMs`（默认 50ms）的调用计为“慢”，并保留**最慢一次**调用栈——同一活动至少间隔 2 秒才会重新抓栈，避免抓栈本身拖慢服务端。
- **资源软配额**：`Plugins.ResourceQuotaEnabled=true` 时，剖析器按 `QuotaWindowSeconds` 窗口累计每个插件的回调耗时与托管分配量，结算为 CPU `ms/s` 与分配 `MB/min`。超过 `CpuQuotaMsPerSecond` 或 `AllocationQuotaMbPerMinute` 时写一条 `WARN`（`PluginProfiler` 分类），`plugins profile` 末尾列出每个插件的最近一次结算值与累计超限次数。窗口结算发生在该插件的下一次活动上；没有活动的插件不会产生结算。
- **配额熔断**：`QuotaAutoDisable=true` 且连续 `QuotaConsecutiveWindows` 个窗口超限时，复用错误熔断的自动禁用流程（`Reason="auto-disabled: 资源配额连续 ..."`），配置中的启用状态不变，下次启动会重试。默认关闭，避免误伤。
- 分配量用 `GC.GetAllocatedBytesForCurrentThread()` 测量插件回调线程上的分配；异步任务在各自线程上统计。它衡量的是“回调期间产生的分配”，不是插件程序集的常驻内存。
- 剖析数据不随插件卸载清除，便于对比热重载前后的表现；`plugins doctor` 会显示采集状态、阈值、告警开关与基线时间。
- WebUI「插件 → WebUI 面板」内置同名面板（伪插件名 `@host`，不依赖任何插件）：表格 + 告警/基线对比区块 + 按插件占比条形图 + 最慢调用栈，并提供刷新 / 暂停采集 / 清空数据 / 保存基线 / 清除基线按钮。

### 7.4 插件服务面板 `@host/services`

WebUI「插件 → WebUI 面板」的第二个内置面板（伪插件名 `@host`，面板 id `services`，不依赖任何插件），把跨插件服务链路画在一页里：

- **共享契约**：列出 `plugins/.shared` 里已载入的契约程序集（文件名 + 版本）；改动过的 DLL 会标注「已变更，待重启」，因为共享契约上下文不可回收。
- **类型化服务**：列出 `Services.Register<T>` 注册的契约（`接口全名 ← 提供者插件`）。
- **插件表**：每个已加载插件的版本、所属包、自己注册的服务数量（类型化 / 字符串），每行带「重载」「停用」按钮。
- **未加载**：被禁用或加载失败的插件，附原因与「启用」/「重试」按钮。
- **ALC 泄漏告警**：卸载（热重载/停用）后记录的可回收上下文探测结果，显示待检数量；超过 60 秒仍被引用的包会以黄色告警列出。

动作走 `/api/plugins/web/action`（`plugin` 固定为 `@host`）：`plugin-reload <插件名>`、`plugin-disable <插件名>`、`plugin-enable <插件名>`、`plugins-reload-all`、`services-refresh`。按钮上的插件名通过 `data-plugin-payload` 传递；返回 `{ text, html }` 后就地刷新面板。所有动作都在模拟线程执行，与 `plugins reload` / `plugins enable` 命令等价。

### 7.5 插件依赖面板 `@host/dependencies`

WebUI「插件 → WebUI 面板」的第三个内置面板（伪插件名 `@host`，面板 id `dependencies`），把依赖图摊平成一张表：

- **概览**：插件数、硬依赖 / 软依赖 / 顺序约束条数、依赖循环数与未满足条数。
- **依赖图**：SVG 分层图，被依赖的包在左、依赖方在右（按硬依赖最长链分列）；实线 = 硬依赖、虚线 = 软依赖、点线 = `LoadBefore`/`LoadAfter`，黄色边框表示加载失败或依赖循环，悬停显示插件版本与所属包。
- **插件表**：插件名、版本、所属包、状态（已加载 / 已禁用 / 加载失败 / 依赖循环），硬依赖逐条显示原始约束与实际提供方版本，未满足的约束以黄色标出；软依赖与 `LoadBefore`/`LoadAfter` 归到一列。
- **依赖问题**：循环链条（`A -> B -> A`）标红，另列每个包的未满足原因（未安装、提供方被禁用、提供方加载失败、版本不满足）。
- **按钮**：`刷新`、`按依赖顺序重载全部`（等价 `plugins reload all`，跳过已禁用包）、每行 `重载包`。

动作同样走 `/api/plugins/web/action`：`dependencies-refresh`、`dependencies-reload-all`、`dependencies-reload <包名>`，返回 `{ text, html }` 就地替换本面板。

TUI 插件页（F2）快捷键：`↑↓` 选择、`Enter/e` 启停、`r` 热重载、`l` 查看该插件日志、`c` 查看/修改配置、`i` 安装包、`d` 删除（按两次确认）。

---

## 8. 生命周期与线程模型

```
启动
 ├─ PluginHost.LoadAll(config)        # 主线程：扫描 .vsp、依赖排序、读取清单（尚未 Initialize）
 ├─ HeadlessRuntime.Initialize()      # 世界/内容/数据表
 ├─ WorldManager.InitializeWorld()
 ├─ ...Lidgren 监听...
 └─ PluginHost.StartAll(port)         # 模拟线程：逐个 Initialize(context)，然后 RaiseSaveLoaded / RaiseServerStarted
运行期
 ├─ SimulationLoop.StepSimulationTick # 每 16ms：PluginScheduler.Tick()（间隔/一次性任务）
 ├─ Program.DrainMainThreadTasks()    # 后台下载完成后的安装/重载回到模拟线程执行
 └─ ServerEvents.*                    # 事件在触发点同步派发（模拟线程）
关服
 ├─ ServerStopping                    # 保存世界之前
 ├─ SaveManager.WriteWorldSave()      # Saving -> 写盘 -> Saved
 └─ PluginHost.ShutdownAll()          # Shutdown() → 退订事件/消息 → 取消任务 → 注销命令 → Flush 存储 → 卸载 ALC
```

- **所有回调都在模拟线程**执行，可直接读写 `Game1`、`Farmer`、`Multiplayer` 状态，无需加锁。
- 不要在插件里起长时间阻塞的循环；网络下载请交给 `plugins install/update`（宿主已在后台执行）。
- 热重载顺序（事务式）：新包在新 ALC 中预加载并校验 → 成功后才 `Shutdown()` 旧实例 → 退订 → 取消任务 → 注销命令 → Flush → 卸载旧 ALC → 发布新实例；预检失败则保留旧版本。
- `Plugins.AutoReload=true` 时宿主用 `FileSystemWatcher` 监视 `plugins/*.vsp`，750ms 防抖后在模拟线程自动重载；安装/更新产生的写入会被临时抑制，避免重复重载。
- `Plugins.DevelopmentMode=true` 时改为监视 `plugins/<名字>/plugin.json` 与 `*.dll`（只认插件根下的文件，不触发数据目录写入），DLL 重建后自动重载。
- 事件观察器每秒检查一次状态变化（生命/背包/技能/Buff/任务/机器/建筑/节日），只读游戏状态，不修改存档。

---

## 9. 加载顺序与失败语义

1. 扫描 `plugins/*.vsp`（仅顶层，按文件名排序）；`Plugins.DevelopmentMode=true` 时 `plugins/<名字>/` 开发目录优先于同名 `.vsp`
2. 读清单；包名命中 `Plugins.Disabled`、`.disabled` 标记 → 整包禁用
3. 校验 `MinimumServerVersion`、插件 API 版本与（文件包）SHA-256 信任
4. 若开启 `Plugins.RequireExplicitPermissions`，未声明 `permissions` 的插件 → 标记失败
5. 构建依赖图：硬依赖、软依赖、`LoadBefore`/`LoadAfter` 与版本区间（含 `^`/`~`/精确/区间）参与拓扑排序；硬依赖缺失/被禁用/加载失败/版本不符/循环/重名 → 标记失败，软依赖与顺序约束的循环仅告警并忽略该边
6. 加载包；同包 DLL 只加载一次，子插件共享 `AssemblyLoadContext`
7. `Initialize` 抛异常 → 卸载该插件并标记失败

重载时第 1–7 步先在新 ALC 内完成（预检），任何一步失败都保留旧插件继续运行；成功后还能按 `Plugins.CascadeReload` 级联重载依赖方。`plugins reload all` 也按第 5 步的拓扑序逐包执行，因此被依赖的包总是先完成重载。

失败只影响该插件/该包，`plugins list` 会显示原因。

---

## 10. 示例与打包

仓库自带示例：

| 示例 | 演示内容 |
| :--- | :--- |
| `samples/ExamplePlugin` | 命令、全部事件、配置、玩家/世界/农场/NPC/任务/配方/物品 API、跨插件服务、运行统计、存储、消息总线、间隔/一次性/每日任务 |
| `samples/WelcomePlugin` | 进服欢迎语与配置 |
| `samples/LoginPlugin` | `/register /login /logout`、PBKDF2-SHA256 加盐账号存储、登录前拦截 |
| `samples/BundleSample` | 一个 `.vsp` 打包两个插件，共享加载上下文、独立数据目录与权限 |
| `samples/rules/example.json` | 规则引擎示例：进服欢迎（条件+占位符）与雨天早晨广播 |
| `samples/ProtectionPlugin` | Paper 风格命令构建器、优先级监听器、锁箱、矩形圈地、成员/标志管理与服务器侧尽力执行 |
| `samples/CapabilityProbe` | 启动后自动自检核心 API，并以 `PROBE PASS/FAIL` 输出结果；当前运行时验证核心 20/20、保护集成 10/10 通过 |
| `samples/WebPanelSample` | WebUI 面板与动作（返回 HTML 局部更新）、自动刷新、嵌入 CSS、配置 Schema 分组/密文/多行、`Control`/`Museum`/`Bundles` 与玩家收藏快照 |
| `samples/DataPatchSample` | 启动期数据补丁（修改价格/分类、注册商店）与 v5 服务自检：ModData、SaveData、Monsters、Shops、SpecialOrders、ModRegistry |
| `samples/ApiCoverageProbe` | API 覆盖自检：`apiprobe [分组]` 逐服务调用 60 个接口的公开成员，输出 `APIPROBE PASS/FAIL` 与汇总（当前 87 项通过、0 失败、3 项跳过） |
| `samples/MenuProbePlugin` | 菜单通道探针（自定义任务/邮箱/容器/对话）与 `chestmenu` 箱子选择菜单示例 |
| `samples/SharedContracts` | 跨插件契约程序集（编译后放进 `plugins/.shared/`） |
| `samples/ServiceProviderPlugin` | 实现契约并用 `Services.Register<IGreetingService>` 注册类型化服务 |
| `samples/ServiceConsumerPlugin` | 用 `Services.Get<IGreetingService>()` 调用别的插件（含延迟重试）；`plugin.json` 声明 `Dependencies: ["ServiceProviderPlugin^1.0.0"]` 演示版本约束依赖 |

打包与部署：

```powershell
dotnet build .\samples\ExamplePlugin -c Release
.\tools\pack-plugin.ps1 -PluginDirectory .\samples\ExamplePlugin -OutputPath .\plugins\ExamplePlugin.vsp
```

控制台执行 `plugins` 确认状态，`plugins info ExamplePlugin` 查看详情。

跨插件服务的部署顺序（以 `SharedContracts` 为例）：先 `dotnet build .\samples\ServiceConsumerPlugin`（会连带构建契约），把 `samples\SharedContracts\bin\Release\net8.0\SharedContracts.dll` 复制到 `plugins\.shared\`，再用 `pack-plugin.ps1` 打包提供者与消费者；缺了 `.shared` 里那份 DLL 时两个插件都会回退到包内副本，`Get<T>()` 会因类型标识不同而返回 `null`。

---

## 11. 版本兼容、错误处理与开发规范

### 11.1 API 版本

- `PluginApiVersion.Current = 6`；`plugin.json` 的 `ApiVersion` 高于当前值会拒绝加载。v1-v5 插件仍可加载（会提示升级），新增能力均为增量。
- 旧清单未写 `ApiVersion` 时按 3 处理；新增接口优先采用“追加 + 默认行为”，破坏性调整会提升 Current 并在文档标注迁移。
- `MinimumServerVersion` 仍用于约束服务端版本；建议同时写明 `ApiVersion`。

### 11.2 错误处理约定

- 旧 API 保持 **null = 成功，字符串 = 错误** 的约定（如 `GiveItem`、`Teleport`、`Claim.Create`）。
- 需要结构化错误的新 API 可使用 `PluginResult` / `PluginResult<T>` 与 `PluginErrorCode`（`InvalidArgument`、`NotPermitted`、`NotFound`、`Conflict`、`IoError`、`RateLimited`…）。
- 插件回调异常由宿主隔离并记录；**不要**在事件/命令/任务中吞掉异常后继续操作半完成状态。
- 权限不足的只读查询返回空/默认值；写操作返回错误串或写日志后忽略（`Broadcast`/属性 setter）。
- 所有文件写入使用临时文件替换（配置、存储、圈地、锁箱、权限均已如此）。

### 11.3 开发规范

1. 只在模拟线程修改游戏状态；异步任务完成后通过 `RunOnMainThread` 回主线程。
2. 事件监听使用 `Subscribe<T>` 并明确优先级；拦截型逻辑放 `Highest`/`Monitor`，只读统计放 `Low`。
3. 命令使用构建器声明权限节点与冷却，避免依赖 OP 硬编码。
4. 插件数据放在 `DataDirectory`，不要写入游戏 `Content` 或服务端根目录。
5. 大文件/网络请求用 `RunAsync`；不要在 `Initialize` 中阻塞等待网络。
6. 卸载时释放监听器、取消调度任务、保存状态；宿主会兜底，但插件应主动清理。
7. 新增 API 时同步更新 `docs/plugin-api.md`、`docs/wiki/plugins.html` 与 `docs/plugin.schema.json`。

## 12. 与 SMAPI Mod 的边界

| | ValleyRain 插件（`.vsp`） | SMAPI Mod（`mods/`） |
| :--- | :--- | :--- |
| 运行位置 | 仅服务端进程 | 客户端与服务端各装一份 |
| 客户端 UI | 不支持（HUD/标题需走 Mod） | 支持 |
| API 面 | 服务端玩家/世界/事件/存储/消息 | SMAPI 完整 API |
| 热重载 | 支持 | 计划中 |
| 适用场景 | 登录、管理、经济、公告、自动化、服务端玩法 | 内容扩展、双端一致的玩法逻辑 |

两者可以同时存在；命令命名空间共用，建议插件命令加前缀避免与 Mod 命令冲突。
