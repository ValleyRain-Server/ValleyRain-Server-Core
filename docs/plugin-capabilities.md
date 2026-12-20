# ValleyRain 插件能力与可实现效果

> 面向服主、插件作者和产品设计者：说明 ValleyRain 插件系统当前能做什么、能做出什么效果，以及哪些事情不能只靠服务端插件完成。
> 接口细节见 [plugin-api.md](plugin-api.md)，开发规范见 [plugin-development-guide.md](plugin-development-guide.md)，浏览器版见 [wiki/plugins.html](wiki/plugins.html)。

---

## 1. 一句话概括

ValleyRain 插件是**只运行在服务端进程内的扩展**，可以读取和修改游戏状态、监听服务端事件、注册命令、管理玩家与权限、持久化数据、提供跨插件服务；它不包含客户端 UI、渲染或客户端 Mod 能力。

适合做：

- 服务器运营：登录、欢迎、公告、权限、管理工具
- 玩法扩展：经济、签到、任务、活动、天气/时间控制
- 农场与生产：作物、动物、机器、建筑、邮件
- 数据与生态：统计、排行榜、跨插件服务、规则引擎
- 基础保护：锁箱、圈地、区域权限（服务器侧尽力执行）
- 插件平台：加载/启停/热重载/更新/仓库/诊断

不适合单独做：

- 客户端 HUD、菜单、贴图、动画、粒子等视觉内容
- 严格即时拦截开箱/建造/破坏（需要客户端 Mod 配合）
- 自定义物品/方块/地图内容的完整注册（需要 Content/SMAPI 体系）
- 依赖客户端脚本或客户端事件的玩法

---

## 2. 能力总览

| 能力 | 插件可以做什么 | 典型效果 |
| :--- | :--- | :--- |
| 生命周期 | `OnLoad / OnEnable / OnDisable / OnUnload`，观察其他插件启停 | 初始化资源、启停时保存状态、插件联动 |
| 事件 | 34 个服务端事件，支持优先级、取消与 `ignoreCancelled` | 拦截聊天/命令、监听加入/离开、任务完成、机器就绪、开箱等 |
| 命令 | 注册命令、别名、权限节点、冷却、参数 | `/register`、`/claim`、`/lock`、`/kit`、`/shop` |
| 权限 | 插件级能力 + 玩家权限节点、授权/撤销 | 只有指定玩家能使用领地管理命令 |
| 玩家 | 位置、生命/体力、Buff、装备、背包、金币、传送、踢人、邮件 | 登录冻结、状态面板、传送、发奖励、清背包 |
| 世界 | 地点、对象、掉落物、时间、日期、天气、存档/备份 | 强制天气、活动时间、清理地面、跨图传送 |
| 农场 | 作物、树木、动物、机器、建筑、邮件 | 自动收获、动物抚摸、机器产出、建筑修复 |
| NPC | 资料、生日、日程、礼物喜好 | 礼物助手、生日提醒、NPC 位置查询 |
| 任务 | 查询/添加/完成/移除任务 | 自定义任务线、活动任务、成就系统 |
| 配方 | 制作/烹饪配方、材料、产出、学习/遗忘 | 解锁配方、配方查询、活动限定配方 |
| 物品 | 物品描述、全类型搜索、发放/扣除 | 物品图鉴、商店、奖励系统 |
| 保护 | 矩形圈地、箱子锁、成员/标志/访问检查 | 家园领地、公共箱子锁、区域禁入 |
| 存储 | `data/storage.json` 键值持久化 | 签到、金币、玩家设置、统计数据 |
| 跨插件服务 | `Services` 注册/发现 | 经济 API、UI API、活动 API |
| 消息总线 | 插件间发布订阅 | 活动系统通知商店/统计插件 |
| 资源/本地化 | 内嵌资源、数据文件、`lang/<locale>.json` | 配置模板、图标/数据包、中文/英文文本 |
| 调度 | 间隔/一次性/每日任务、主线程队列、异步任务 | 定时公告、每日奖励、异步 IO |
| 规则引擎 | `rules/*.json` 条件 + 动作，无需编译 | 进服欢迎、雨天广播、命令触发奖励 |
| 插件管理 | 安装/更新/启停/热重载/仓库/诊断 | 服主在线管理插件 |

---

## 3. 分层 API

### 3.1 基础通用层

所有插件都会用到：

- `IValleyPlugin`：插件入口
- `IPluginLifecycle`：完整生命周期
- `IPluginContext`：Logger、Config、Storage、Scheduler、Commands、Events
- `PluginManifest` / `plugin.json`：名称、版本、依赖、权限、ApiVersion

### 3.2 领域专用层

按玩法领域拆分：

- `Players`：玩家状态与操作
- `World`：地点、时间、天气、掉落物、存档
- `Items`：物品元数据与搜索
- `Farm`：作物、树木、动物、机器、建筑、邮件
- `Npcs`：NPC 资料、生日、日程、礼物喜好
- `Quests`：任务日志与增删完成
- `Recipes`：制作/烹饪配方
- `Claims` / `ContainerLocks`：圈地与锁箱

### 3.3 扩展与保护层

- `PermissionService`：权限节点与玩家授权
- `Services` / `Messaging`：跨插件服务与消息
- `Resources` / `Localization`：资源与本地化
- `Scheduler.RunAsync` / `RunOnMainThread`：线程与异步
- `PluginResult`：结构化错误
- `RulesEngine`：无代码规则

---

## 4. 能做出什么效果

### 4.1 玩家与账号

- **登录/注册**：未登录玩家禁止聊天、移动或使用命令；`/register`、`/login`、`/logout`。
  - 参考 `samples/LoginPlugin`
  - 使用：`PlayerJoining`、`ChatMessage`、`CommandExecuting`、`Storage`、`IPlayer`
- **欢迎与公告**：进服私聊欢迎、全服播报、MOTD。
  - 参考 `samples/WelcomePlugin`
- **玩家状态面板**：`/mystatus` 显示位置、体力、生命、金币、技能、Buff、装备。
  - 使用：`IPlayer`、`IGameApi`
- **传送与召回**：`/home`、`/spawn`、活动集合点。
  - 使用：`IPlayer.TeleportTo`、`World.Warp`
- **奖励发放**：每日签到、在线奖励、活动补偿。
  - 使用：`Scheduler.ScheduleDaily`、`Storage`、`IPlayer.GiveItem`
- **玩家统计**：送礼、制作、烹饪、击杀、任务完成、游戏时长。

### 4.2 服务器运营

- **管理命令**：`/kick`、`/ban`、`/give`、`/tp`、`/money` 等内置命令已存在；插件可增加业务命令。
- **权限分层**：OP、控制台、普通玩家；插件可注册自己的权限节点。
- **自动公告**：每 10 分钟轮播公告、活动提醒。
- **活动开关**：统一启用/停用活动、商店、PVP 区域。
- **审计与诊断**：`plugins doctor`、`plugins stats`、`PluginAudit` 日志。
- **在线更新**：`plugins install/update/upgrade/check-updates`、仓库索引（详情/安装/更新）、SHA-256 校验。

### 4.3 世界与时间

- **强制天气**：晴天/雨天/雷雨/雪/大风/绿雨。
- **修改时间**：设定季节、日期、时间；活动倒计时。
- **清理掉落物**：`World.ClearDebris`。
- **跨图传送**：活动场地、家园、商店。
- **地图重同步**：`World.Resync`。
- **存档/备份**：`World.Save`、`World.Backup`。

### 4.4 农场与生产

- **自动收获**：检查成熟作物并收获到玩家背包或地上。
- **自动浇水**：雨天/早晨批量浇水。
- **动物管理**：抚摸、喂食、设置好感度。
- **机器管理**：设置产出、清空机器、检测机器就绪。
- **建筑管理**：建造、修复、拆除。
- **邮件系统**：发送邮件、查询邮件标记。

### 4.5 NPC、任务与配方

- **礼物助手**：查询 NPC 生日与物品喜好，提示“送什么最合适”。
- **NPC 位置查询**：`/npc <名字>` 显示当前地点与日程。
- **自定义任务线**：添加/完成任务、检查任务日志。
- **配方解锁**：活动奖励解锁制作/烹饪配方。
- **配方图鉴**：列出全部/已学配方、材料与产出。

### 4.6 物品与经济

- **物品图鉴**：按名称/ID 搜索全部物品类型，显示描述、分类、售价。
- **商店系统**：金币扣除 + 物品发放 + 存储订单。
- **奖励系统**：任务、签到、活动、补偿。
- **背包管理**：统计、扣除、发放、满包掉落提示。
- **团队/个人金币**：`IGameApi.Money`、`IPlayer.Money`。

### 4.7 保护：锁箱与圈地

- **锁箱**：
  - `/lock` 锁定附近箱子
  - `/lockaccess add <玩家>` 授权
  - 未授权开箱：提示并推离（服务器侧尽力）
- **圈地**：
  - `/claim create <名字> <宽> <高>` 创建矩形区域
  - `/claim add/remove <玩家>` 成员管理
  - `/claim flag <区域> <标志> on/off`：build/break/interact/container/crop/animal/denyentry
  - `DenyEntry` 区域：未授权玩家传送回上一格
- **可组合效果**：
  - 家园领地 + 箱子锁 + 公共活动区
  - 领地内禁止陌生人开箱
  - 领地内禁止陌生人进入
  - 其他插件通过 `CanBuild/CanBreak/CanOpenContainer` 做二次校验

> 严格即时拦截需要客户端 Mod；服务端插件负责权威状态、持久化、审计和兜底执行。

### 4.8 数据、统计与排行榜

- **签到/积分/金币**：`Storage` + `Scheduler.ScheduleDaily`
- **排行榜**：统计玩家击杀、出货、任务、活动积分
- **玩家档案**：首次加入时间、在线时长、最后位置
- **运营报表**：每日活跃、在线峰值、插件调用统计

### 4.9 跨插件生态

- **服务注册**：经济插件暴露 `economy.api`，商店/任务插件调用。
- **消息总线**：活动插件发布 `event.started`，商店/公告插件订阅。
- **依赖管理**：`Dependencies: ["Economy>=1.2.0"]`，按拓扑顺序加载。
- **多插件包**：一个 `.vsp` 打包多个插件，共享加载上下文。

### 4.10 资源与本地化

- **内嵌数据**：默认配置、物品表、活动配置。
- **插件数据文件**：玩家数据、日志、导出文件。
- **本地化**：`lang/en.json`、`lang/zh.json`，按玩家/服务器语言显示文本。

### 4.11 无代码规则

`rules/*.json` 可以不做编译实现：

- 进服欢迎
- 雨天广播
- 时间/季节条件奖励
- 命令触发动作
- 踢人/发物品/改天气/存档

示例见 `samples/rules/example.json`。

### 4.12 API v5：数据、实体与内容

- **启动期数据补丁**：在世界创建前修改物品、作物、建筑、NPC、商店、特殊订单等 22 类数据表。
- **ModData**：给玩家、地点、地图对象、建筑、背包物品打持久化标记。
- **按世界存档数据**：每个插件在每个世界拥有独立 JSON 数据。
- **怪物与订单**：查询/伤害/生成怪物；查询/开始/完成特殊订单。
- **商店与注册表**：只读商店库存；枚举已加载插件并获取跨插件 API。
- **深度农场/世界**：果树、动物改名/出售/产物、建筑移动、地图对象与地形要素。
- **Web 扩展**：插件面板、动作、自动刷新、嵌入 CSS/JS/图片与配置 Schema。

### 4.13 API v6：高级接口层

- **统一实体视图**：`context.Advanced.Entities` 查询玩家、NPC、怪物与动物。
- **容器内容读写**：`context.Advanced.Containers` 查询/写入/清空箱子槽位，创建箱子。
- **网络服务**：`context.Advanced.Network` 查看连接、延迟、带宽，发送私聊/广播/踢人。
- **多文件配置**：`context.Advanced.Config` 管理 `config/*.json`。
- **低层钩子**：`context.Advanced.Hooks` 的 `OnTick`、`OnPacketReceived` 与自定义事件。
- **能力协商**：`context.Compatibility` 的 `ApiVersion`、`Supports`、`Require`。
- **事件增强**：`SubscribeOnce<T>`、`Publish<T>` 与 `PacketReceived`。

---

## 5. 能力与 API 对照

| 想做的效果 | 主要 API |
| :--- | :--- |
| 登录/注册 | `PlayerJoining`、`ChatMessage`、`Commands`、`Storage` |
| 欢迎/公告 | `PlayerJoined`、`BroadcastChat`、`IPlayer.Message` |
| 每日签到 | `Scheduler.ScheduleDaily`、`Storage`、`IPlayer.GiveItem` |
| 商店 | `IGameApi.Money`、`IPlayer.GiveItem/CountItem/RemoveItem`、`Storage` |
| 传送/家园 | `IPlayer.TeleportTo`、`World.Warp` |
| 天气/时间活动 | `World.Weather`、`World.SetDate`、`Scheduler` |
| 作物自动化 | `IFarmService.Crops/Plant/Water/Harvest` |
| 动物/机器 | `IFarmService.Animals/PetAnimal/SetMachineOutput` |
| 礼物助手 | `INpcService.Find/GetGiftTaste` |
| 任务线 | `IQuestService.Add/Complete/ForPlayer` |
| 数据补丁 | `IPluginDataPatcher`、`context.Data`、`content` |
| 实体标记 | `context.ModData` |
| 每档数据 | `context.SaveData` |
| 怪物管理 | `context.Monsters` |
| 特殊订单 | `context.SpecialOrders` |
| 商店查询 | `context.Shops` |
| 跨插件 API | `context.ModRegistry.GetApi<T>`、`IPluginApiProvider` |
| 配方解锁 | `IRecipeService.Learn/All/Known` |
| 物品图鉴 | `IItemService.Search/Describe` |
| 锁箱 | `IContainerLockService`、`ContainerOpenAttempt` |
| 圈地 | `IClaimService`、`PlayerMoved`、`ClaimFlags` |
| 权限控制 | `IPermissionService`、`ICommandBuilder.Permission` |
| 跨插件 API | `Services.Register/Get`、`Messaging.Publish/Subscribe` |
| 本地化 | `Localization.Get`、`Resources.ReadText` |

---

## 6. 不能只靠服务端插件完成的事

| 需求 | 原因 | 建议 |
| :--- | :--- | :--- |
| 自定义 HUD/菜单/图标/动画 | 服务端无渲染与客户端 UI | 客户端 Mod |
| 严格即时阻止开箱 | 开箱 UI 在客户端 | 客户端 Mod + 服务端校验 |
| 严格即时阻止建造/破坏 | 客户端交互先发生 | 客户端 Mod + 服务端回滚 |
| 自定义物品/方块/地图内容 | 需要 Content/SMAPI 内容体系 | Content Pack / SMAPI Mod |
| 客户端脚本/客户端事件 | 插件只跑服务端 | 客户端 Mod |
| 任意客户端-服务端自定义消息 | 当前插件 API 尚未提供网络通道 | 需要补 `IPluginNetwork` |
| 完整原版玩法模拟 | 服务端目前只实现最小游戏状态 | 等待核心逻辑补齐 |
| 跨版本稳定 | 依赖反编译程序集 | 锁定游戏版本并做回归 |

---

## 7. 典型插件创意与难度

| 插件创意 | 难度 | 主要能力 |
| :--- | :--- | :--- |
| 欢迎/公告/ MOTD | 低 | 事件、聊天、配置 |
| 登录/注册 | 中 | 事件拦截、Storage、命令 |
| 每日签到/在线奖励 | 低 | 调度、Storage、物品 |
| 商店/经济 | 中 | 金币、物品、Storage、跨插件服务 |
| 礼物助手/ NPC 查询 | 低 | NpcService、命令 |
| 任务/成就系统 | 中高 | QuestService、事件、Storage |
| 农场自动化 | 中 | FarmService、调度、事件 |
| 锁箱/圈地 | 中高 | Claims、ContainerLocks、事件 |
| 活动系统 | 高 | 世界、事件、调度、消息总线、跨插件 |
| 玩家排行榜 | 中 | 统计、Storage、定时任务 |
| 管理面板 | 中 | 事件、权限、命令、指标 |

---

## 8. 自检插件与当前验证结果

仓库自带 `samples/CapabilityProbe`：启动约 3 秒后自动运行核心 API 自检，在服务端日志输出 `PROBE PASS/FAIL` 与汇总。把它的 `config.json` 设为 `{"Integration": true}` 后，还会在 5 秒后运行保护链路集成测试（会临时放置箱子、创建区域并移动主机，结束后清理）。

已验证环境：

- ValleyRain `0.9.13-alpha`，`Release` 构建
- 新世界服务端 + 3 个 `ValleyClient` 无头客户端
- `CapabilityProbe` 核心自检：**20 项 PASS，0 项 FAIL**
- `CapabilityProbe` 保护集成：**10 项 PASS，0 项 FAIL**

核心自检覆盖：上下文/生命周期、玩家服务与深度状态、世界、物品描述与搜索、农场、NPC、任务、配方、圈地、容器锁、存储、资源/本地化、跨插件服务/消息、权限、调度、命令执行、事件订阅、结构化结果。

保护集成覆盖：放置箱子 → 锁定 → 触发 `Chest.openChestEvent` → `ContainerOpenAttempt` 被取消 → 玩家被推离；创建 `DenyEntry` 区域 → `CanEnter` 拒绝 → `PlayerMoved` 后传送回原位。

多客户端联机验证（`ValleyClient`）：

- 注册 / 退出 / 错误密码 / 正确登录 / 未登录聊天与命令拦截
- OP 玩家执行 `/claim create|here|flag|add|info`、`/lock`（附近无箱子时正确报错）
- 非 OP 玩家缺少 `protection.claim` 时被拒绝
- 控制台 `plugins perm grant|check|revoke` 授权后，普通玩家可创建自己的区域
- 领地写入共享存储 `plugins/.shared/claims.json`，重启前持续存在
- 欢迎插件、登录插件、示例插件与多插件包同时加载，生命周期、热重载、启停、统计均正常

真实客户端开箱实验：

- 用 `ValleyClient --open-chest` 在服务端保留的测试箱子旁打开箱子，客户端能看到动画与 `frameCounter` 变化；
  但服务端日志没有观察到普通箱子的 `frameCounter` / `openChestEvent` 变化，因此没有触发 `ContainerOpenAttempt`。
- 结论：普通箱子的打开以客户端本地 UI 为主，服务端能否观察到取决于客户端的 location delta 同步；
  当前无头客户端的多人时钟/树 tick 不完整，无法据此验证真实客户端。服务端锁箱仍需客户端 Mod 或自定义网络通道才能做到可靠即时拦截。
- 测试世界可把 `CapabilityProbe` 配置为 `{"Integration": true, "KeepArtifacts": true}` 保留锁定箱子，供真实客户端手动复测。

尚未覆盖：

- 真实 Stardew 客户端 + 客户端 Mod 下的开箱阻断与位置回退
- 建造/破坏/种植的真实玩家交互拦截

运行方式：

```powershell
dotnet build .\samples\CapabilityProbe -c Release
# 打包后放入服务端 plugins/，启动服务端，搜索日志中的 PROBE
# 需要保护链路集成测试时，在 plugins/CapabilityProbe/config.json 写入：
# { "Enabled": true, "Integration": true }
```

## 9. 推荐阅读

- 完整 API：[plugin-api.md](plugin-api.md)
- 开发规范：[plugin-development-guide.md](plugin-development-guide.md)
- 浏览器 API 参考：[wiki/plugins.html](wiki/plugins.html)
- 示例插件：
  - `samples/ExamplePlugin`
  - `samples/WelcomePlugin`
  - `samples/LoginPlugin`
  - `samples/BundleSample`
  - `samples/ProtectionPlugin`
- 清单 Schema：[plugin.schema.json](plugin.schema.json)
