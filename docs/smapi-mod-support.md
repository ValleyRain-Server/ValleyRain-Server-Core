# SMAPI Mod 支持：无头宿主技术方案

> 目标版本：ValleyRain v0.9.13-alpha（源自 ValleyServer 3.x）+ SMAPI 4.5.2 + Stardew Valley 1.6.15
> 相关文档：[插件系统功能与 API](plugin-api.md)

---

## 1. 目标与非目标

### 目标

1. 服务端进程内加载并运行标准 SMAPI Mod（`mods/<Mod>/manifest.json` + `EntryDll`），与客户端安装**同一套 Mod**。
2. 把服务端生命周期映射成 SMAPI 事件（`GameLaunched`、`SaveLoaded`、`UpdateTicked`、`DayStarted` 等）。
3. Mod 注册的 SMAPI 命令在服务端控制台与游戏内 `/` 都能执行。
4. `helper.Data`（config.json）、`helper.Translation`（i18n）、`helper.ModRegistry`、`helper.Reflection` 保持可用。
5. 单个 Mod 崩溃不影响服务端与其他 Mod。

### 非目标（本阶段）

- 不实现客户端 GUI、贴图渲染、输入系统；纯客户端 Mod（UI、贴图替换）在服务端加载会失败并被隔离。
- 不移除 ValleyRain 自有 `.vsp` 插件系统，两者并存（边界见 [plugin-api.md](plugin-api.md) 第 11 节）。
- 不在服务端执行 Harmony 补丁的"游戏画面"相关目标；Harmony 本身可用，但补丁 UI/绘制方法没有意义。

---

## 2. 已验证结论

| 项目 | 结论 |
| :--- | :--- |
| 游戏程序集 | `src/ValleyRain/deps/Stardew Valley.dll` = **1.6.15.24356**；SMAPI 构建所用游戏 DLL 完全一致 |
| SMAPI 版本 | tag `4.5.2`，commit `821167e`，程序集 `StardewModdingAPI 4.5.2.0` |
| 目标框架 | SMAPI = `net6.0`，服务端 = `net8.0`，`net8.0` 进程可直接引用并运行 |
| 构建结果 | `dotnet build` 0 错误，产物 `src/SMAPI/bin/Release/StardewModdingAPI.dll` |
| 许可证 | LGPL-3.0：允许 fork、修改、随闭源程序分发，但需提供修改后的源码 |
| 协议版本 | 服务端协议 1.6.15，与游戏 DLL 版本一致 |

构建命令（已在可行性验证中跑通）：

```powershell
dotnet build src/SMAPI/SMAPI.csproj -c Release `
  -p:GamePath="D:\SVE\Stardew Valley - SMAPI" `
  -p:CopyToGameFolder=false
```

---

## 3. 总体架构

```
┌────────────────────────── ValleyRain 进程 ──────────────────────────┐
│                                                                       │
│  Program.Run                                                          │
│    ├─ ConfigLoader / SaveSelection / PluginHost.LoadAll                │
│    ├─ HeadlessRuntime.Initialize        (Game1、Content、数据表)        │
│    ├─ WorldManager.InitializeWorld      (存档、地点、NPC)               │
│    ├─ SmapiModHost.Initialize(config)   ← 本方案新增                    │
│    │    ├─ ModToolkit / ModResolver     (清单、依赖、校验)               │
│    │    ├─ AssemblyLoader               (加载 EntryDll)                 │
│    │    └─ 每 Mod 组装 IModHelper（13 个依赖）                          │
│    ├─ Lidgren 监听 + PluginHost.StartAll                               │
│    └─ SmapiModHost.Start()              (GameLaunched / SaveLoaded)     │
│                                                                       │
│  SimulationLoop.StepSimulationTick (16ms)                              │
│    └─ SmapiModHost.Tick(simTime)        (UpdateTicked / OneSecond…)     │
│                                                                       │
│  ServerEvents.DayStarted ──► EventManager.DayStarted                   │
│  ServerEvents.TimeChanged ─► EventManager.TimeChanged                  │
└───────────────────────────────────────────────────────────────────────┘
```

四条通道：

| 通道 | P1 | P2 |
| :--- | :--- | :--- |
| 事件 | `GameLaunched` / `SaveLoaded` / `UpdateTicked` / `OneSecondUpdateTicked` / `DayStarted` / `TimeChanged` / `ReturnedToTitle` | `DayEnding`、`Saving/Saved`、`PeerConnected`、`Warped` |
| 命令 | `ICommandHelper.Add` → `ServerCommandRegistry` | 同步到 SMAPI 客户端命令（可选） |
| 内容 | `Game1.content` 直读；纹理/字体明确不支持 | `ContentCoordinator` + `AssetRequested` |
| 网络 | 仅本地自发自收（`SMultiplayer` 独立实例） | `254 ModMessage` 主转发 + `255 ModContext` 握手 |

---

## 4. 仓库与构建改造

### 4.1 Vendoring SMAPI 源码

按已确认的方案，仓库保存**完整 SMAPI 4.5.2 源码**：

```
src/SMAPI-Fork/                  # 完整源码（tag 4.5.2 / 821167e）
  LICENSE.txt
  CHANGELOG.md
  src/SMAPI/
  src/SMAPI.Toolkit/
tools/build-smapi.ps1            # 一键构建 + 复制 DLL
src/ValleyRain/deps/smapi/     # 构建产物（StardewModdingAPI.dll、SMAPI.Toolkit.dll）
```

`tools/build-smapi.ps1` 职责：

1. `dotnet build src/SMAPI-Fork/src/SMAPI/SMAPI.csproj -c Release -p:GamePath=<游戏目录> -p:CopyToGameFolder=false`
2. 复制到 `src/ValleyRain/deps/`：
   - `StardewModdingAPI.dll`、`SMAPI.Toolkit.dll`、`SMAPI.Toolkit.CoreInterfaces.dll`
   - `0Harmony.dll`、`Pintail.dll`、`Newtonsoft.Json.dll`、`Mono.Cecil*.dll`、`MonoMod.Common.dll`
   - 不复制游戏 DLL（`Stardew Valley.dll`、`MonoGame.Framework.dll`、`xTile.dll`、`Lidgren.Network.dll`、`StardewValley.GameData.dll`）——统一用 `deps/` 里的版本，避免程序集身份冲突

### 4.2 `ValleyRain.csproj`

```xml
<Reference Include="StardewModdingAPI">
  <HintPath>deps\StardewModdingAPI.dll</HintPath>
</Reference>
<Reference Include="SMAPI.Toolkit">
  <HintPath>deps\SMAPI.Toolkit.dll</HintPath>
</Reference>
```

其余 SMAPI 依赖放入 `deps/`，由现有 `deps\*.dll` 通配规则自动复制到输出与发布目录。

### 4.3 SMAPI fork 改动（全部集中在 4 个文件）

| 文件 | 改动 | 原因 |
| :--- | :--- | :--- |
| `src/SMAPI/Properties/AssemblyInfo.cs` | 追加 `[assembly: InternalsVisibleTo("ValleyRain")]` | 宿主需要构造 `ModResolver`/`AssemblyLoader`/`ModRegistry`/各 Helper 等内部类型 |
| `src/SMAPI.Toolkit/Properties/AssemblyInfo.cs` | 追加 `[assembly: InternalsVisibleTo("ValleyRain")]` | `ValidateManifests` 的 `Func<string, IFileLookup>` 参数与 `MinimalFileLookup` 都在 Toolkit 内部 |
| `src/SMAPI/Framework/SMultiplayer.cs:532-535` | `GetScreenId(...)` 直接 `return null;` | 无 `SGameRunner.Instance`，分屏判定不适用 |
| `src/SMAPI/Framework/ModHelpers/ModHelper.cs:85` | 输入状态由外部传入，宿主传 `() => new SInputState()` | 无硬件输入 |

不修改 `SCore`：其启动流程绑定 `SGameRunner`/`SGame`/控制台窗口，宿主侧只复刻需要的加载与初始化逻辑（见第 5 节）。

---

## 5. 无头宿主实现

### 5.1 新增文件

```
src/ValleyRain/Smapi/SmapiModHost.cs            加载流水线、生命周期、事件派发、命令桥
src/ValleyRain/Smapi/SmapiMonitor.cs            IMonitor → Log（分类 SMAPI:<ModId>）
src/ValleyRain/Smapi/HeadlessContentHelpers.cs  IGameContentHelper / IModContentHelper / IContentPackHelper 桩
src/ValleyRain/Smapi/SmapiCommandHelper.cs      ICommandHelper → ServerCommandRegistry 桥
samples/SmapiTestMod/                             验收用示例 Mod（事件/命令/配置/翻译）
```

### 5.2 加载流水线

```csharp
var toolkit  = new ModToolkit();
var resolver = new ModResolver();
var database = new ModDatabase();            // 空兼容表，不依赖 smapi-internal
var blacklist = new ModBlacklist();          // 空黑名单

IModMetadata[] mods = resolver
    .ReadManifests(toolkit, modsPath, blacklist, database, useCaseInsensitiveFilePaths: true)
    .Where(p => !p.IsIgnored)
    .ToArray();

resolver.ValidateManifests(
    mods, Constants.ApiVersion, Constants.GameVersion,
    toolkit.GetUpdateUrl,
    dir => MinimalFileLookup.GetCachedFor(dir));   // 大小写敏感场景用 CaseInsensitiveFileLookup

mods = resolver.ProcessDependencies(mods, database).ToArray();

using var loader = new AssemblyLoader(
    Constants.Platform, monitor,
    paranoidMode: false, rewriteMods: true, logTechnicalDetailsForBrokenMods: false);

foreach (IModMetadata mod in mods) { /* 见 5.3 */ }
```

要点：

- `Constants.GameVersion` 读取 `Game1.version`，必须在 `HeadlessRuntime.Initialize()` 之后调用。
- `Constants.Platform` 内部使用 Toolkit 的 `Platform`，无需额外初始化。
- 不使用 `ModDatabase`/`ModBlacklist` 的 JSON 文件版本，避免依赖 `smapi-internal/`。

### 5.3 单个 Mod 的装配

```csharp
// 1) 加载入口程序集
FileInfo dll = new FileInfo(Path.Combine(mod.DirectoryPath, mod.Manifest.EntryDll));
Assembly assembly = loader.Load(mod, dll, assumeCompatible: false);
registry.TrackAssemblies(mod, assembly);

// 2) 反射 Mod 子类（必须恰好一个、非抽象）
Type entryType = assembly.DefinedTypes
    .Single(t => typeof(Mod).IsAssignableFrom(t) && !t.IsAbstract);
Mod entry = (Mod)Activator.CreateInstance(entryType)!;

// 3) 组装 IModHelper
var events   = new ModEvents(mod, eventManager);
var commands = new SmapiCommandHelper(mod);                    // 桥到 ServerCommandRegistry
var content  = new HeadlessGameContentHelper(mod);             // Game1.content
var modContent = new HeadlessModContentHelper(mod);            // mod 目录文件
var packs    = new HeadlessContentPackHelper(mod);             // P1 返回空
var data     = new DataHelper(mod, mod.DirectoryPath, jsonHelper);
var reflect  = new ReflectionHelper(mod, mod.DisplayName, new Reflector());
var registryHelper = new ModRegistryHelper(mod, registry, new InterfaceProxyFactory(), monitor);
var mpHelper = new MultiplayerHelper(mod, smapiMultiplayer);   // 独立 SMultiplayer
var translation = new TranslationHelper(
    mod,
    LocalizedContentManager.CurrentLanguageCode.ToString(),    // 如 "en"/"zh"
    LocalizedContentManager.CurrentLanguageCode);

var helper = new ModHelper(
    mod, mod.DirectoryPath,
    () => new SInputState(),                                   // 输入桩
    events, content, modContent, packs, commands,
    data, registryHelper, reflect, mpHelper, translation);

// 4) 注入并注册
entry.ModManifest = mod.Manifest;
entry.Helper = helper;
entry.Monitor = monitor;
mod.SetMod(entry, translation);
registry.Add(mod);
```

全部 Mod 装配完后：

```csharp
registry.AreAllModsLoaded = true;
foreach (IModMetadata mod in registry.GetAll(assemblyMods: true, contentPacks: false))
{
    try { mod.Mod!.Entry(mod.Mod.Helper); }
    catch (Exception ex) { mod.LogAsMod($"Entry 崩溃：{ex}", LogLevel.Error); }
    try { mod.SetApi(mod.Mod.GetApi()); } catch { /* 记录警告 */ }
}
registry.AreAllModsInitialized = true;
```

顺序必须与 SMAPI 一致：先全部加载，再统一 `Entry`，保证 Mod 之间 `GetApi()` 能互相拿到。

### 5.4 Helper 依赖表

| 依赖 | 来源 | P1 行为 |
| :--- | :--- | :--- |
| `IMonitor` | 自研 `SmapiMonitor` | 4 个成员转发到 `Log.Info/Warn/Debug`，分类 `SMAPI:<UniqueID>` |
| `IModEvents` | `new ModEvents(mod, eventManager)` | 直接使用 |
| `IGameContentHelper` | 自研 | `Load<T>` → `Game1.content.Load<T>`；`Texture2D`/`IRawTextureData`/`SpriteFont` 抛 `NotSupportedException`（提示"服务端不加载贴图"）；`GetPatchHelper` 返回 `AssetData<T>` 包装 |
| `IModContentHelper` | 自研 | 读 mod 目录下 JSON/数据文件；纹理与 `GetInternalAssetName` 不支持 |
| `IContentPackHelper` | 自研 | `GetOwned()` 返回空；`CreateFake`/`CreateTemporary` 抛 `NotSupportedException` |
| `ICommandHelper` | 自研 `SmapiCommandHelper` | `Add(name, doc, cb)` → 注册 `ServerCommand`（默认 OP、控制台+游戏内），回调 `cb(name, args)` |
| `IDataHelper` | `new DataHelper(mod, dir, jsonHelper)` | 直接使用（config.json 读写） |
| `IModRegistry` | `new ModRegistryHelper(mod, registry, proxyFactory, monitor)` | 直接使用 |
| `IReflectionHelper` | `new ReflectionHelper(mod, displayName, new Reflector())` | 直接使用 |
| `IMultiplayerHelper` | `new MultiplayerHelper(mod, smapiMultiplayer)` | 独立 `SMultiplayer`，P1 仅自发自收 |
| `ITranslationHelper` | `new TranslationHelper(mod, locale, languageCode)` | 直接使用，读 `i18n/*.json` |
| 输入 | `() => new SInputState()` | 空状态；读按键的 Mod 会一直拿到"未按下" |

### 5.5 生命周期映射

| SMAPI 事件 | 服务端触发点 | 参数 |
| :--- | :--- | :--- |
| `GameLaunched` | `SmapiModHost.Start()`（开服 ready 后） | `new GameLaunchedEventArgs()` |
| `SaveLoaded` | 同上（存档已加载完毕） | `new SaveLoadedEventArgs()` |
| `UpdateTicked` | `SimulationLoop.StepSimulationTick` | `new UpdateTickedEventArgs()` |
| `OneSecondUpdateTicked` | 同上，累计 ≥1000ms | `new OneSecondUpdateTickedEventArgs()` |
| `DayStarted` | `ServerEvents.DayStarted` | `new DayStartedEventArgs()` |
| `TimeChanged` | `ServerEvents.TimeChanged` | `new TimeChangedEventArgs()` |
| `ReturnedToTitle` | `SmapiModHost.Shutdown()` | `new ReturnedToTitleEventArgs()` |

新增接入点：

| 文件 | 位置 | 改动 |
| :--- | :--- | :--- |
| `Program.cs` | `:51` 之后 | `SmapiModHost.Initialize(config);` |
| `Program.cs` | `:86` `PluginHost.StartAll` 之后 | `SmapiModHost.Start();` |
| `SimulationLoop.cs` | `:149` `PluginScheduler.Tick()` 旁 | `SmapiModHost.Tick(simTime);` |
| `Program.Shutdown.cs` | `:48` `PluginHost.ShutdownAll()` 前 | `SmapiModHost.Shutdown();` |
| `ServerConfig.cs` | 新增 `SmapiSection` | 见 5.7 |

### 5.6 命令桥

SMAPI 的 `ICommandHelper` 只有一个方法：

```csharp
ICommandHelper Add(string name, string documentation, Action<string, string[]> callback);
```

`SmapiCommandHelper.Add` 做三件事：

1. 校验名字（小写字母/数字/下划线，不能重复）；
2. 创建 `ServerCommand(name, usage: name, description: documentation, handler, CommandPermission.Operator, CommandScope.All)`；
3. 调用 `Program.CommandRegistry.Register(command)`，并记录以便卸载时 `Unregister`。

命令输出走 `CommandContext.Output`：控制台打印；游戏内通过 `ServerChat.SendTo` 回到玩家聊天。参数用 `ServerCommandRegistry.Tokenize` 分词后原样传给 SMAPI 回调。

> 默认 OP 是为了避免客户端 Mod 命令暴露给普通玩家；需要公开的命令在 Mod 内自行判断 `ctx` 或用插件命令。

### 5.7 配置项

`config.json` 新增：

```json
"Smapi": {
  "Enabled": true,
  "Directory": "mods",
  "LogNetworkTraffic": false,
  "ParanoidWarnings": false
}
```

对应 `ServerConfig.SmapiSection`：

| 字段 | 默认 | 说明 |
| :--- | :--- | :--- |
| `Enabled` | `true` | `false` 时完全跳过加载 |
| `Directory` | `"mods"` | 相对路径按可执行文件目录解析；与客户端 `Mods/` 内容一致 |
| `LogNetworkTraffic` | `false` | 打印 Mod 消息收发（P2 起生效） |
| `ParanoidWarnings` | `false` | 对应 SMAPI 的 `ParanoidWarnings` |

管理命令 `mods`（OP）：

- `mods` / `mods list`：列出已加载/失败/跳过的 Mod、版本、目录、失败原因
- `mods info <UniqueID>`：清单、依赖、已注册命令、事件订阅数
- `mods reload <UniqueID|all>`：P2 再实现（需要处理 ALC 与 Harmony 回收）

---

## 6. 分期路线

### P1 — 加载与运行（先出文档，再实现）

范围：

1. vendoring SMAPI 源码 + `build-smapi.ps1` + 3 处 fork 改动
2. `SmapiModHost`：清单 → 校验 → 依赖 → 加载 → 装配 → `Entry`
3. 事件派发（5.5 表前 6 项）、`mods` 管理命令、崩溃隔离
4. `samples/SmapiTestMod` 验收

验收标准：

- [ ] 示例 Mod 在 `Entry` 打印日志；`UpdateTicked` 每 16ms、`OneSecondUpdateTicked` 每秒触发
- [ ] 示例 Mod 的 `/hello` 在控制台与游戏内都能执行
- [ ] `helper.Data.ReadConfig/WriteConfig` 生成 `mods/SmapiTestMod/config.json`
- [ ] `helper.Translation.Get("greeting")` 返回 `i18n/default.json` 中的值
- [ ] `helper.Events.GameLoop.DayStarted` 在过夜后触发，日期与 `Calendar()` 一致
- [ ] 故意抛异常的 Mod 只被标记失败，其余 Mod 与服务端正常
- [ ] 纯客户端 Mod（引用 `Texture2D` 资源）加载失败但服务端不崩溃

### P2 — 内容管线与网络

1. `ContentCoordinator` 真实接入：
   - 构造参数见 `ContentCoordinator.cs:118`（`IServiceProvider`、`rootDirectory`、`CultureInfo`、`IMonitor`、`Multiplayer`、`Reflector`、`JsonHelper` + 4 个回调）
   - `ContentManagers/GameContentManager.cs:128-133` 应用 `AssetRequested`
   - 纹理路径命中 `ModContentManager.cs:211` 的 `Game1.graphics.GraphicsDevice` → 服务端需短路并返回错误，或支持 `IRawTextureData`
   - `CoreAssetPropagator` 置空；`ContentCoordinator.cs:425` 的 `Game1.locations` 需判空
2. Mod 消息：
   - `MessageType.ModMessage = 254`、`ModContext = 255`（`Networking/MessageType.cs`）
   - 信封：`ModMessageModel` JSON 包在 `OutgoingMessage(254, target, json)`
   - 主机转发逻辑参考 `SMultiplayer.cs:365`（发送）、`:480`（接收）、`:512`（转发）
   - 把服务端的 `Multiplayer` 实例替换为配置好的 `SMultiplayer`，或让 `SMultiplayer` 的 `peer.SendMessage` 走 `HeadlessGameServer`
3. 双端一致性握手：
   - Mod 列表：`SaveLoaded` 之后用内置 `ModContext(255)` 交换
   - 配置哈希：自定义 `"SVE.Handshake"` Mod 消息；不一致时踢人或只读
4. `mods reload`

### P3 — 发行与客户端配套

1. 登录 GUI 客户端 SMAPI Mod（`samples/LoginPlugin` 的服务端逻辑复用到客户端 UI）
2. 发行包：服务端（含 SMAPI 运行时 + 空 `mods/`）+ 客户端 Mod 包 + 一键安装脚本
3. 文档：安装、Mod 兼容性分级、常见崩溃排查

---

## 7. 风险与合规

| 风险 | 影响 | 对策 |
| :--- | :--- | :--- |
| 游戏版本升级（1.6.15 → 1.7） | SMAPI 与游戏 DLL 必须同步升级，否则程序集身份不匹配 | 版本三元组写入文档与启动日志；升级时同步重建 SMAPI |
| LGPL-3.0 | 分发修改版 SMAPI 需提供源码 | 仓库 vendoring 完整源码 + 改动清单；发行包附 `LICENSE.txt` 与源码地址 |
| 纯客户端 Mod | 服务端加载失败或事件抛异常 | 单个 Mod 隔离；`mods list` 显示失败原因；文档给兼容性分级 |
| Harmony 补丁 | 补丁 UI/绘制方法无意义，可能拖慢或崩溃 | 事件级 try/catch + 每 Mod 异常计数，超阈值自动停用 |
| 贴图/字体 | `Game1.graphics` 为 null | 内容 Helper 明确抛 `NotSupportedException`，错误文本提示"仅客户端可用" |
| 性能 | 每个 tick 派发事件 | 仅在 `HasListeners` 时构造事件参数；每秒事件单独节流 |
| 命令冲突 | Mod 命令与内置/插件命令重名 | `ServerCommandRegistry.Register` 先到先得并记警告 |

---

## 8. mod 市场（NexusMods / CurseForge）

服务端内置一个类似 MCSManager 的 mod 市场：Web 面板「SMAPI mod」页可直接搜索、安装、更新、删除，命令行对应 `mods search / install / update / remove / market`。

- 面板体验：页面分「已安装 mod / mod 市场 / 运行状态」三个标签（与插件页一致）。市场标签内再分 **Forge / Nexus / 市场设置** 三个子页：Forge 与 Nexus 各自有独立的搜索、仅未安装/仅已安装筛选、热度/最近更新/名称排序和分页（每页 12 条），卡片为紧凑横向布局（缩略图 + 名称 / 作者 / 版本 / id / 下载量 + 两行简介 + 安装、页面按钮）。顶部「链接安装」小卡片默认展开，**直接输入 Nexus 尾号（如 `19508`，即 `https://www.nexusmods.com/stardewvalley/mods/19508` 的尾号）或 Nexus 页面链接即可安装**，也支持 `Nexus:12345`、`CurseForge:123` 和 NXM 链接；终端 TUI 的 mod 页按 `i`（或控制台 `mods install 19508`）同样支持尾号安装；API Key 与目录线路统一收在「市场设置」里。下载、安装、更新与目录同步进度在市场标签内常驻显示，另有一个右下角悬浮进度条，切到其他页面也能看到。
- Forge 目录自动同步（免终端用户 Key）：独立仓库 `ValleyRain-Mod-Market` 的 `.github/workflows/forge-catalog.yml` 每 6 小时生成 `catalog.json` 并提交到 **`main` 分支**——配置了 Secret `CURSEFORGE_API_KEY` 时走官方 API；**没有 Key 时**用 cfwidget 公共镜像做「mod ↔ 作者」关系遍历（从 `tools/forge-catalog/seeds.json` 的 120 个热门种子出发，约上千次请求可收集 1000 条），同样不需要任何 Key（Actions 机房 IP 会被 CurseForge 的 Cloudflare 拦截，所以不能直接抓网页）。服务端从 GitHub / Gitee 两条线路拉取（面板可选线路，默认 GitHub 优先，失败自动回退 jsDelivr / ghfast 镜像），缓存到运行目录 `data/forge-cache.json`；也可切「官方 API」线路用自填 Key 直连。
- Nexus 目录同样自动同步且免 Key 浏览：同一 workflow 会解析 Pathoschild 的 SMAPI 兼容列表（`SmapiCompatibilityList/develop/data/mods.jsonc`），生成 `nexus-catalog.json` 并提交到 `ValleyRain-Mod-Market` 仓库的 `main` 分支（约 4500 个 Nexus mod，含名称、作者与兼容状态，自动去重）。服务端缓存到 `data/nexus-cache.json`，市场里可直接搜索、筛选、翻页并跳转 Nexus 页面；**安装**需要免费的 Nexus API Key 读取文件列表，实际下载由内置浏览器模拟点击完成。
- 目录仓库一次性配置：①（可选）在仓库 Settings → Secrets 添加 `CURSEFORGE_API_KEY`，没有也能免 Key 生成 Forge 目录；② 把本次改动推到 `main`（含 workflow 与 `tools/forge-catalog/sync.mjs`）；③ 手动运行一次 `forge-catalog` workflow（或等 6 小时），它会同时更新 `ValleyRain-Mod-Market` 仓库的 `catalog.json` 与 `nexus-catalog.json`；④ Gitee 可用镜像/导入该分支，分别把 `CatalogGiteeUrl` / `NexusCatalogGiteeUrl` 填成 gitee raw 地址即可双线路。
- 配置：`config.json → ModMarket`（`NexusApiKey`、`CurseForgeApiKey`、`UpdateCheckHours`、`MaxDownloadMB`、`TrashDirectory`、`CatalogSource`、`CatalogGithubUrl`、`CatalogGiteeUrl`、`NexusCatalogGithubUrl`、`NexusCatalogGiteeUrl`），也可在 Web 面板保存。
- 内置 Key：构建时可用 `-p:CurseForgeApiKey=…` / `-p:NexusApiKey=…`，或把 Key 放在项目下的 `curseforge.key` / `nexus.key`（均已加入 `.gitignore`）。Key 会作为程序集元数据打进发布包，用户开箱即用；**`config.json` 里填了自定义 Key 时优先使用自定义 Key**。
- 安装流程：解析元数据 → 取最新文件 → 解析下载地址（Nexus 直链被 Premium 限制时自动回退到内置 WebView2 浏览器模拟点击）→ 并行分块下载 zip → 安全解压（拒绝 `..` 越界）→ 读取 `manifest.json` → 尽力补装缺失的必需依赖（免 Key 时也能补装常见框架）→ 目标目录已存在则移入 `mods/.trash` → 结果落到 `mods/<Name>/` → 写入 `.market.json`（来源、modId、fileId、版本）。
- 更新：按 `.market.json` 对比来源版本；`mods update all` 一键更新，旧版本保留在 `mods/.trash`。
- 启停与回收站：**禁用会把 mod 目录移入 `mods/.trash`**（附 `.trashinfo.json` 标记，可在「回收站」卡片里还原），**删除是永久删除**（二次确认，不走回收站）；回收站卡片显示条目数与占用空间，支持单条还原/永久删除和一键清空。
- 已安装列表：支持关键词筛选、全选与批量禁用（入回收站）/批量删除（永久）。
- 一键重启：安装、更新、禁用、删除后，mod 页顶部会出现「立即重启」提示条，直接调用 `POST /api/server/action {action:restart}`。
- 定时检查：每 `UpdateCheckHours` 小时检查一次，只写日志与面板提示，不自动下载。
- 生效方式：安装、更新、启停、删除都需要**重启服务端**（SMAPI 在启动时加载程序集）。

限制：

- Forge 目录由 Actions 免 Key 生成；只有切到「官方 API」线路直连 CurseForge 时才需要自己的 Key（免费账号可在 console.curseforge.com 申请）。**下载/安装本身仍然免 Key**：通过公共镜像 cfwidget 取文件列表、从 CurseForge CDN 直接下载。目录为空时也可用「按 ID 安装」或 `mods install CurseForge:<modId|页面链接>`。
- CurseForge 会按 IP 限流，同步默认 6 小时一次、1000 条；频繁点「同步目录」可能返回 429。
- Nexus 目录来自 SMAPI 兼容列表，可免 Key 浏览约 4500 个 mod；**安装**需要自己的免费 Nexus API Key 读取元数据与文件列表，但**下载不需要 Premium**：移植了小火星露谷管理器（FireSVM）的模拟点击方案，点击卡片「安装 / 更新」后会打开内置 WebView2 浏览器窗口访问 Nexus 文件页，自动点击 Manual / Slow download 并拦截签名 CDN 链接，交给并行下载器下载。首次使用请先在 Nexus 页点击「Nexus 登录」在弹出窗口里登录一次（登录态保存在实例 `data/nexus-browser/`）；若安装过程中检测到未登录，会在弹窗等待登录后自动继续；遇到 Nexus 下载页 “Something went wrong.” 会自动刷新重试最多 3 次；点击失败时会调用页面接口获取下载链接作为兜底。
- 内置浏览器依赖 Microsoft Edge WebView2 Runtime（Windows 10/11 通常已自带）；Windows Server Core 等缺少 WebView2 的环境会给出提示，并仍可用 NXM 链接或签名直链安装。
- 免费 Nexus 账号也可通过「粘贴 NXM 链接」安装：在 N 网文件页点「Mod Manager Download」复制 `nxm://...` 链接，市场会带着链接里的 `key/expires` 调 `download_link.json`。**NXM 只免除 Premium，不免 API Key**：仍需要一个免费的 Nexus API Key（不带 `apikey` 调 `download_link.json` 会返回 401）；授权会过期，失败时重新复制即可。直接用 API Key 调 `download_link.json`（不带 NXM 参数）仍然需要 Premium。
- 如果不想配置 API Key，可在「链接安装」粘贴 Nexus 签名直链（浏览器右键「Download」→「复制链接地址」，形如 `...zip?md5=...&expires=...&user_id=...`），服务端直接下载安装；**完全不需要 API Key**，支持 `.zip` / `.7z` / `.rar` 压缩包（内置 SharpCompress 解压），链接会过期，且只接受 Nexus CDN 域名（`nexus-cdn.com` / `files.nexusmods.com`）。
- CurseForge 作者可以关闭第三方下载（官方 API 返回空地址）。
- 两种情况都会返回可读错误与 mod 页面链接，不会静默失败。

## 9. 附录

### 9.1 必须绕开的 SMAPI 成员

| 成员 | 原因 |
| :--- | :--- |
| `SGameRunner` / `SGame` | 依赖 MonoGame `Game` 循环与窗口 |
| `SCore.RunInteractively` / 控制台线程 | 与 ValleyRain 的命令行冲突 |
| `SChatBox` / `SDisplayDevice` | 需要绘制设备 |
| `Game1.graphics` | 无图形上下文 |
| `ModHelper` 的输入状态 | 无硬件输入 |
| `SMultiplayer.GetScreenId` | 分屏概念不适用 |

### 9.2 故障排查

| 现象 | 可能原因 | 处理 |
| :--- | :--- | :--- |
| `its DLL couldn't be loaded` | Mod 针对旧 API 或缺少依赖 DLL | 看日志中的 `SAssemblyLoadFailedException` 详情；确认 `mods/<Mod>/` 内私有 DLL 齐全 |
| `it needs the 'X' mod` | 依赖未安装或被隔离 | `mods list` 确认依赖状态 |
| `Entry 崩溃` | 访问 `Game1.graphics`/`Game1.player` 等尚未初始化的状态 | 把逻辑移到 `SaveLoaded` 或 `UpdateTicked` |
| 命令没反应 | 命令名冲突或仅客户端注册 | `mods info <id>` 查看已注册命令；确认 `ICommandHelper.Add` 被调用 |
| 贴图相关 `NotSupportedException` | 纯客户端 Mod | 属预期；在服务端 `mods/` 中移除该 Mod 或用 `.` 前缀目录禁用 |
| `Constants.GameVersion` 为空/NRE | 在 `HeadlessRuntime.Initialize` 之前初始化宿主 | 调整 `Program.cs` 调用顺序 |

### 9.3 参考

- SMAPI 4.5.2 源码：<https://github.com/Pathoschild/SMAPI/tree/4.5.2>
- 关键类：`Framework/ModLoading/ModResolver.cs`、`AssemblyLoader.cs`、`Framework/ModRegistry.cs`、`Framework/Events/EventManager.cs`、`Framework/SCore.cs`（`:405-522`、`:1951-2038`、`:2187-2206`）
- 插件系统：[plugin-api.md](plugin-api.md)
