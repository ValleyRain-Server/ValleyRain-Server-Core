---
name: valleyrain-plugin-authoring
description: 面向 ValleyRain 服务器服主的完整插件开发教程。假设用户只有已安装的 ValleyRain 服务端（ValleyRain.exe / ValleyRain.dll / Content / plugins / config.json），不需要克隆源码。文档从零教 AI 写出一个完整可运行的 .vsp 插件：工程文件、plugin.json、权限、命令、事件、配置、Web 面板、数据补丁、ModData、SaveData、构建、打包、部署与验证。可直接作为 Skill 使用，也可整段复制给其他 AI。Do not use for SMAPI mods, client-side UI, or source-level engine changes.
---

# ValleyRain v6 插件开发完整教程（服主版）

> 适用版本：ValleyRain `0.9.13-alpha`，插件 API `v6`。需要限制运行环境的插件，可在 `plugin.json` 的 `MinimumServerVersion` 写 `0.9.13`。

这份文档写给 **ValleyRain 服务器服主**，也写给被服主请来写插件的 AI。

前提：你有一份已经安装好的 ValleyRain 服务端，**不需要克隆源码**：

```text
ValleyRain/
  ValleyRain.exe
  ValleyRain.dll
  Stardew Valley.dll
  StardewValley.GameData.dll
  MonoGame.Framework.dll
  ...
  Content/
  plugins/
  saves/
  config.json
```

插件是独立的 `.vsp` 包，放进 `plugins/` 即可加载。开发插件只需要：

1. 装有 .NET 8 SDK；
2. 指向服务器目录里的 `ValleyRain.dll`；
3. 按本教程写 3 个文件并打包。

---

# 第一部分：从零写一个完整插件（ServerHelper）

这个插件包含：欢迎语、进服统计、命令、自动公告、Web 面板、配置表单。
它用到的 API：`Commands`、`Events`、`Scheduler`、`Players`、`ModData`、`SaveData`、`Control`、`IPluginWebUi`。

## 1. 确认环境

先向服主确认：

- 服务器目录（包含 `ValleyRain.exe`）：例如 `C:\ValleyRain`
- 插件名：例如 `ServerHelper`
- 需要哪些权限：本插件需要 `chat`、`players`、`world`、`web`
- 是否已安装 .NET 8 SDK：

```powershell
dotnet --version
```

如果没有，提示安装：https://dotnet.microsoft.com/download/dotnet/8.0

## 2. 创建插件目录

```text
C:\ValleyRainPlugins\ServerHelper\
  ServerHelper.csproj
  plugin.json
  ServerHelper.cs
```

## 3. 写 `plugin.json`

```json
{
  "Name": "ServerHelper",
  "Version": "1.0.0",
  "Author": "you",
  "Description": "欢迎语、进服统计、自动公告与 Web 面板示例。",
  "ApiVersion": 6,
  "MinimumServerVersion": "0.9.0",
  "Dependencies": [],
  "Permissions": [ "chat", "players", "world", "web" ],
  "ConfigSchema": [
    {
      "Key": "WelcomeMessage",
      "Label": "欢迎语",
      "Type": "text",
      "Group": "消息",
      "Default": "欢迎 {player} 来到服务器！",
      "Placeholder": "支持 {player}",
      "Required": true
    },
    {
      "Key": "AutoAnnounceMinutes",
      "Label": "自动公告间隔（分钟）",
      "Type": "integer",
      "Group": "消息",
      "Default": "30",
      "Min": 0,
      "Max": 1440,
      "Description": "0 表示关闭自动公告。"
    },
    {
      "Key": "Announcement",
      "Label": "公告内容",
      "Type": "text",
      "Group": "消息",
      "Default": "提示：输入 /serverhelper 查看服务器状态。",
      "Multiline": true
    },
    {
      "Key": "EnableVisitCounter",
      "Label": "统计进服次数",
      "Type": "boolean",
      "Group": "统计",
      "Default": "true"
    }
  ]
}
```

说明：

- `ApiVersion` 必须是 `6`。
- `Permissions` 只声明实际用到的能力。
- `ConfigSchema` 会出现在 WebUI 的“插件 → 配置”里，保存后自动重载插件。
- 依赖写法：`Dependencies` 为硬依赖（`Name`、`Name>=1.2.0`、`Name>=1.2.0 <2.0.0`），缺失即拒绝加载；`SoftDependencies` 只影响顺序；`LoadBefore` / `LoadAfter` 约束相对加载顺序。
- 同名插件被多个包提供时自动选择提供方（版本约束优先 → 版本高低 → 包名），落选入口在 `plugins list` 里显示为“已忽略”，`plugins deps` 给出选择理由。
- 开发调试：把 `plugin.json` 与编译出的 DLL 放进 `plugins/<名字>/`，开启 `Plugins.DevelopmentMode`，重建 DLL 后会自动热重载，无需打 `.vsp`。

## 4. 写 `ServerHelper.csproj`

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <AssemblyName>ServerHelper</AssemblyName>
    <RootNamespace>ServerHelper</RootNamespace>
  </PropertyGroup>

  <ItemGroup>
    <None Update="plugin.json" CopyToOutputDirectory="PreserveNewest" />
  </ItemGroup>

  <ItemGroup>
    <!-- 改成服主实际的 ValleyRain 安装目录 -->
    <Reference Include="ValleyRain">
      <HintPath>..\ValleyRain\ValleyRain.dll</HintPath>
      <Private>false</Private>
    </Reference>
  </ItemGroup>
</Project>
```

关键点：

- `HintPath` 必须指向服务器里的 `ValleyRain.dll`。
- `<Private>false</Private>` 表示不要把 `ValleyRain.dll` 复制到输出目录。
- 不需要引用 `Stardew Valley.dll`，除非插件直接使用游戏类型。

## 5. 写 `ServerHelper.cs`（完整代码）

```csharp
using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using ValleyRain;

namespace ServerHelper;

public sealed class HelperSettings
{
    public string WelcomeMessage { get; set; } = "欢迎 {player} 来到服务器！";
    public int AutoAnnounceMinutes { get; set; } = 30;
    public string Announcement { get; set; } = "提示：输入 /serverhelper 查看服务器状态。";
    public bool EnableVisitCounter { get; set; } = true;
}

public sealed class HelperStats
{
    public int TotalJoins { get; set; }
    public string LastJoin { get; set; } = "";
}

public sealed class ServerHelperPlugin : IValleyPlugin, IPluginWebUi
{
    private IPluginContext _context = null!;
    private HelperSettings _settings = new();
    private Guid _announceJob;

    public string Name => "ServerHelper";
    public string Version => "1.0.0";
    public string Author => "you";

    public void Initialize(IPluginContext context)
    {
        _context = context;
        _settings = context.GetConfig<HelperSettings>();

        context.RegisterCommand(
            "serverhelper",
            "serverhelper",
            "查看服务器在线人数与进服统计。",
            command =>
            {
                HelperStats stats = context.SaveData.Read<HelperStats>("stats") ?? new HelperStats();
                IPlayer? me = context.Players.Find(command.SenderName);
                int visits = 0;
                if (me != null)
                    int.TryParse(context.ModData.Get(me, "ServerHelper:visits"), out visits);

                command.Reply(
                    $"在线 {context.Players.Online.Count} 人；" +
                    $"累计进服 {stats.TotalJoins} 次；你的进服次数 {visits}。");
            },
            CommandPermission.Player);

        context.Events.PlayerJoined += args =>
        {
            IPlayer? player = context.Players.Find(args.PlayerId);
            if (player == null)
                return;

            player.Message((_settings.WelcomeMessage ?? "欢迎 {player}！").Replace("{player}", player.Name));

            if (!_settings.EnableVisitCounter)
                return;

            int visits = 0;
            int.TryParse(context.ModData.Get(player, "ServerHelper:visits"), out visits);
            visits++;
            context.ModData.Set(player, "ServerHelper:visits", visits.ToString());

            HelperStats stats = context.SaveData.Read<HelperStats>("stats") ?? new HelperStats();
            stats.TotalJoins++;
            stats.LastJoin = $"{player.Name} @ {DateTime.Now:yyyy-MM-dd HH:mm:ss}";
            context.SaveData.Write("stats", stats);
        };

        context.Events.SaveLoaded += args =>
            context.Logger.Info($"ServerHelper 已就绪：{args.FarmName} / {args.WorldFolder}");

        ScheduleAnnouncement();
    }

    private void ScheduleAnnouncement()
    {
        if (_announceJob != Guid.Empty)
            _context.Scheduler.Cancel(_announceJob);

        if (_settings.AutoAnnounceMinutes <= 0 || string.IsNullOrWhiteSpace(_settings.Announcement))
            return;

        _announceJob = _context.Scheduler.Schedule(
            TimeSpan.FromMinutes(_settings.AutoAnnounceMinutes),
            () => _context.BroadcastChat(_settings.Announcement));
    }

    public void Shutdown()
    {
        _context.SaveConfig(_settings);
        _context.Storage.Flush();
    }

    public IReadOnlyList<PluginWebPanel> GetWebPanels() => new[]
    {
        new PluginWebPanel
        {
            Id = "status",
            Title = "服务器助手",
            Icon = "🛠",
            Order = 20,
            RefreshSeconds = 30,
            Html = BuildPanelHtml()
        }
    };

    public string? HandleWebAction(string action, string? payload)
    {
        switch ((action ?? "").Trim().ToLowerInvariant())
        {
            case "refresh":
                return Json(new { text = "已刷新", html = BuildPanelHtml() });

            case "save":
                return Json(new { text = _context.Control.Save() ? "世界已保存" : "保存失败" });

            case "set-welcome":
            {
                string text = ReadField(payload, "text");
                if (string.IsNullOrWhiteSpace(text))
                    return Json(new { text = "欢迎语不能为空" });

                _settings.WelcomeMessage = text;
                _context.SaveConfig(_settings);
                return Json(new { text = "欢迎语已保存", html = BuildPanelHtml() });
            }

            default:
                return Json(new { text = "未知动作" });
        }
    }

    private string BuildPanelHtml()
    {
        HelperStats stats = _context.SaveData.Read<HelperStats>("stats") ?? new HelperStats();
        var sb = new StringBuilder();

        sb.Append("<div class='stack'>");
        sb.Append($"<div class='hint'>在线 {_context.Players.Online.Count} 人；" +
                  $"累计进服 {stats.TotalJoins} 次；最后加入：{E(stats.LastJoin)}</div>");

        sb.Append("<div class='row-inline'>");
        sb.Append("<button class='btn sm' data-plugin-action='refresh'>刷新</button>");
        sb.Append("<button class='btn sm' data-plugin-action='save'>保存世界</button>");
        sb.Append("</div>");

        sb.Append("<form class='row-inline' data-plugin-action='set-welcome'>");
        sb.Append($"<input class='input' name='text' value='{E(_settings.WelcomeMessage)}'>");
        sb.Append("<button class='btn sm primary' type='submit'>保存欢迎语</button>");
        sb.Append("</form>");

        sb.Append($"<div class='hint'>自动公告：" +
                  (_settings.AutoAnnounceMinutes > 0 ? $"{_settings.AutoAnnounceMinutes} 分钟" : "关闭") +
                  "</div>");
        sb.Append("</div>");
        return sb.ToString();
    }

    private static string E(string? value) => System.Net.WebUtility.HtmlEncode(value ?? "");

    private static string Json(object value) => JsonSerializer.Serialize(value);

    private static string ReadField(string? payload, string name)
    {
        if (string.IsNullOrWhiteSpace(payload))
            return "";

        try
        {
            using JsonDocument document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty(name, out JsonElement value))
            {
                return value.ValueKind == JsonValueKind.String
                    ? value.GetString() ?? ""
                    : value.ToString();
            }
        }
        catch
        {
            // 非 JSON payload 直接当字符串使用。
        }

        return payload.Trim();
    }
}
```

这段代码在做什么：

- `Initialize`：读取配置、注册 `/serverhelper` 命令、监听玩家加入、监听世界加载。
- `PlayerJoined`：发欢迎语；用 `ModData` 记录该玩家进服次数；用 `SaveData` 记录全服总进服次数。
- `Scheduler`：按配置定时广播公告。
- `IPluginWebUi`：在 WebUI「插件 → WebUI 面板」显示面板，按钮通过 `data-plugin-action` 触发动作。
- `HandleWebAction`：刷新面板、保存世界、修改欢迎语。
- `Shutdown`：保存配置和存储。

## 6. 构建

```powershell
dotnet build "C:\ValleyRainPlugins\ServerHelper\ServerHelper.csproj" -c Release
```

输出目录：

```text
C:\ValleyRainPlugins\ServerHelper\bin\Release\net8.0\
  ServerHelper.dll
  plugin.json
  ...
```

## 7. 打包成 `.vsp`

```powershell
$ValleyRoot = 'C:\ValleyRain'
$PluginDir  = 'C:\ValleyRainPlugins\ServerHelper'
$PluginsDir = Join-Path $ValleyRoot 'plugins'

$outDir = Join-Path $PluginDir 'bin\Release\net8.0'
$zip = Join-Path $PluginsDir 'ServerHelper.vsp'
if (Test-Path $zip) { Remove-Item $zip -Force }

$temp = Join-Path $env:TEMP ('vsp-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temp | Out-Null
Copy-Item "$outDir\plugin.json" $temp
Copy-Item "$outDir\ServerHelper.dll" $temp
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($temp, $zip)
Remove-Item $temp -Recurse -Force
```

`.vsp` 里只应该有：

```text
plugin.json
ServerHelper.dll
```

不要放 `ValleyRain.dll` 等宿主程序集。

## 8. 部署与重载

```text
<ValleyRain>/plugins/ServerHelper.vsp
```

WebUI 默认是关闭的：`config.json` 里 `Remote.Enabled` 默认 `false`，默认端口 `24643`。要先用页面操作，就把 `Remote.Enabled` 改成 `true` 并重启；否则直接用下面的接口。启用后在 WebUI 的“插件”页面点击重载，或执行：

```powershell
Invoke-RestMethod -Method Post -Uri http://127.0.0.1:24643/api/plugins/action `
  -ContentType 'application/json' -Body '{"action":"reload","name":"ServerHelper"}'
```

如果服主改过 Remote 端口，把 `24643` 换成实际端口。

## 9. 验证

1. WebUI（需 `Remote.Enabled=true`）“插件”页显示 `ServerHelper` 状态为“已加载”。
2. 游戏内或控制台执行 `/serverhelper`，应返回在线人数和进服统计。
3. WebUI「插件 → WebUI 面板」出现“服务器助手”面板。
4. 点“刷新”后出现“已刷新”；点“保存世界”后出现“世界已保存”。
5. 在“插件 → 配置”里修改欢迎语，保存后重载，面板中的欢迎语同步变化。
6. 玩家加入后，面板中的累计进服次数增加。
7. 重启服务端后，进服统计仍然存在（SaveData 持久化）。

## 10. 如何继续扩展这个插件

- 想加“每日签到”：用 `Scheduler.ScheduleDaily` + `ModData` 记录当天是否已签到。
- 想加“排行榜”：用 `SaveData` 保存分数，用 Web 面板展示。
- 想加“自动备份”：用 `context.Control.Backup("自动")`。
- 想加“玩家管理”：用 `context.Players` 的 `Kick`、`TeleportTo`、`GiveItem`。
- 想加“Web 表单”：在 `ConfigSchema` 增加字段，在 `IPluginWebUi` 里读取 `context.GetConfig<T>()`。

---

# 第二部分：进阶完整插件（启动期数据补丁）

这个插件演示如何在不改源码的前提下修改游戏数据：修改物品分类、注册一个新商店。
它需要 `content` 权限，并且 csproj 额外引用 `StardewValley.GameData.dll`。

## 1. `plugin.json`

```json
{
  "Name": "DataPatchExample",
  "Version": "1.0.0",
  "Author": "you",
  "Description": "启动期数据补丁示例：修改物品分类并注册测试商店。",
  "ApiVersion": 6,
  "MinimumServerVersion": "0.9.0",
  "Dependencies": [],
  "Permissions": [ "content", "world" ]
}
```

## 2. `DataPatchExample.csproj`

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <AssemblyName>DataPatchExample</AssemblyName>
    <RootNamespace>DataPatchExample</RootNamespace>
  </PropertyGroup>

  <ItemGroup>
    <None Update="plugin.json" CopyToOutputDirectory="PreserveNewest" />
    <Reference Include="ValleyRain">
      <HintPath>..\ValleyRain\ValleyRain.dll</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="StardewValley.GameData">
      <HintPath>..\ValleyRain\StardewValley.GameData.dll</HintPath>
      <Private>false</Private>
    </Reference>
  </ItemGroup>
</Project>
```

## 3. `DataPatchExample.cs`（完整代码）

```csharp
using System.Collections.Generic;
using StardewValley.GameData.Shops;
using ValleyRain;

namespace DataPatchExample;

public sealed class DataPatchPlugin : IValleyPlugin, IPluginDataPatcher
{
    public string Name => "DataPatchExample";
    public string Version => "1.0.0";
    public string Author => "you";

    public void PatchData(IPluginDataPatchContext context)
    {
        if (context.Data.Objects.TryGetValue("388", out var wood))
        {
            wood.Category = 12345;
            wood.Price = 100;
        }

        context.Data.Shops["DataPatchShop"] = new ShopData
        {
            Currency = 0,
            Owners = new List<ShopOwnerData>(),
            Items = new List<ShopItemData>()
        };

        context.Logger.Info(
            $"数据补丁完成：物品 {context.Data.Objects.Count}，商店 {context.Data.Shops.Count}。");
    }

    public void Initialize(IPluginContext context)
    {
        context.RegisterCommand(
            "datapatch",
            "datapatch",
            "查看数据补丁结果。",
            command =>
            {
                int category = context.Items.Describe("388")?.Category ?? -1;
                int dataCategory = context.Data.Objects.TryGetValue("388", out var wood)
                    ? wood.Category
                    : -1;
                ShopInfo? shop = context.Shops.Get("DataPatchShop");

                command.Reply(
                    $"Wood category={category}, dataCategory={dataCategory}; " +
                    $"shop={(shop != null ? "已注册" : "缺失")}; " +
                    $"商店总数={context.Shops.Count}");
            },
            CommandPermission.Player);
    }

    public void Shutdown()
    {
    }
}
```

验证：

```powershell
Invoke-RestMethod -Method Post -Uri http://127.0.0.1:24643/api/command `
  -ContentType 'application/json' -Body '{"command":"datapatch"}'
```

预期输出包含 `category=12345` 和 `shop=已注册`。

注意：

- 数据补丁在**世界创建前**运行，不能依赖 `IPluginContext`（那时还没有 Context）。
- 只能改 `Data/*` 数据表；贴图、音频、地图不能改。
- 宿主会自动调用 `ItemRegistry.ResetCache()`，让物品元数据读取新值。

---

# 第三部分：开发规则

1. 只写 ValleyRain 服务端插件，不写 SMAPI Mod、不写客户端 UI。
2. 不修改 ValleyRain 服务端文件，只使用公开插件 API。
3. 输出完整文件：`plugin.json`、`<插件名>.csproj`、`<插件名>.cs`。
4. 不要把宿主 DLL 打进 `.vsp`。
5. `ApiVersion` 必须是 `6`。
6. 不使用 Harmony、客户端输入/菜单、自定义 UDP 消息。
7. 所有游戏状态读写必须在模拟线程执行：`Initialize`、事件、命令、Web 动作，或 `Scheduler.RunOnMainThread`。
8. 写操作必须检查权限。
9. 构建 0 error；给出打包、部署、验证命令。

# 第四部分：权限

| 权限 | 覆盖操作 |
| :--- | :--- |
| `chat` | 私聊、广播 |
| `players` | 玩家状态、物品、传送、踢人、玩家/物品 ModData |
| `world` | 地点、对象、时间/天气、存档/备份、世界实体 ModData、SaveData |
| `commands` | 执行普通命令 |
| `commands.admin` | 特权命令、重启/关闭 |
| `web` | Web 面板、面板动作、嵌入资源 |
| `content` | 启动期数据补丁 |
| `*` | 全部 |

# 第五部分：API 速查

## IPluginContext

`Server`、`Logger`、`Events`、`Scheduler`、`Players`、`World`、`Items`、`Farm`、`Npcs`、`Quests`、`Recipes`、`Museum`、`Bundles`、`Shops`、`WorldState`、`Monsters`、`SpecialOrders`、`Control`、`Commands`、`Messaging`、`Storage`、`Resources`、`Localization`、`Claims`、`ContainerLocks`、`Data`、`ModData`、`SaveData`、`ModRegistry`、`Helper`、`Game`。

## 玩家

`IPlayer`：名字、ID、在线、OP、位置、延迟、IP、金币、体力、生命、等级、技能、背包、Buff、装备、职业、统计、邮件、收藏、好友、配偶、矿井深度、消息、踢人、传送、给物品、`SetInventorySlot`、`AdjustMoney`、恢复。

`IPlayerService`：`Online`、`All`、`Find`、`IsOnline`、`IsOperator`、`Operators`、`Kick`、`TeamMoney`、`UseSeparateWallets`、`TotalMoneyEarned`、`GetIndividualMoney`、`SetIndividualMoney`、`AdjustTeamMoney`、`AdjustIndividualMoney`。

## 世界 / 农场

`IWorldService`：地点、对象、地形、掉落物、传送、掉物品、保存、备份、时间、日期、天气、NPC 位置与日程。

`IWorldStateService`：`GoldenWalnuts`、`GoldenWalnutsFound`、`LowestMineLevel`、`LowestMineLevelForOrder`、`LostBooksFound`、`TimesFedRaccoons`、`PerfectionWaivers`、`BuriedNutsFound`、`FoundBuriedNuts`、`IsGoblinRemoved`、`IsSubmarineLocked`、`ParrotPlatformsUnlocked`、`GoldenCoconutCracked`、`MiniShippingBinsObtained`。写入需要 `world`。

`IFarmService`：作物、树、果树、动物、`AnimalHouses`、`AddAnimal`、机器、建筑、鱼塘（只读）、邮件。

## 高级层（context.Advanced）

大型插件用 `context.Advanced`，基础插件继续用 `context.Players/World/Farm` 即可。

| 成员 | 能力 |
| :--- | :--- |
| `Advanced.Entities` | `All`、`In(location)`、`OfKind("player"/"npc"/"monster"/"animal")`、`Find(id)` |
| `Advanced.Containers` | 箱子列表/查询、`Items`、`SetItem`、`ClearItem`、`AddItem`、`RemoveItem`、`CreateChest`（写需要 `world`） |
| `Advanced.Network` | `Peers`、`SentKBps/ReceivedKBps`、`GetPing`、`Send`、`Broadcast`、`Kick` |
| `Advanced.Config` | `config/*.json` 的 `Load/Save/Delete/Names` |
| `Advanced.Hooks` | `OnTick`、`OnPacketReceived`、`Publish<T>` 自定义事件 |
| `Compatibility` | `ApiVersion`、`Supports(feature)`、`Require(feature)` |

事件增强：`Events.SubscribeOnce<T>` 只执行一次；`Events.Publish<T>` 发布自定义事件；`PacketReceived` 观察入站包。

## 运行时保护

- `IPermissionService.Grant/Revoke` 需要 `players` 权限；授权/撤销会写入 `PluginAudit`。
- 服务端默认开启错误熔断：`Plugins.AutoDisableOnError=true`、`ErrorWindowSeconds=60`、`ErrorThreshold=20`。窗口内异常超限会自动卸载插件；配置仍为启用，下次启动重试。
- `Plugins.RequireTrustedPackage=true` 时，只加载 SHA-256 在 `Plugins.TrustedSha256` 或 `plugins/trusted-sha256.json` 中的 `.vsp`。

## NPC / 任务 / 配方

`INpcService`：资料、生日、日程、礼物喜好、对话表（只读：`GetDialogue`、`GetDialogueLine`）与 `Teleport`（跨地点移动，原版客户端可见）。对话/日程写入不会同步到原版客户端，已移除。

`IQuestService`、`IRecipeService`。

## 收藏 / 商店 / 怪物 / 订单

`IMuseumService`、`IBundleService`、`IShopService`、`IMonsterService`、`ISpecialOrderService`。

`IShopService` 只读；`Data/Shops` 补丁只在服务端内存生效，原版客户端用本地数据生成商店库存，界面看不到（实测改价 999 → 客户端 20）。

## 运维 / 命令 / 调度 / 事件 / 存储 / 消息

`IServerInfo`：`Peers`（每条连接的 IP 与 ping）、`SentKBps`、`ReceivedKBps`、在线人数、版本、运行时长等。

`IServerControl`、`ICommandService`、`ISchedulerService`、`IPluginEvents`、`IPluginStorage`、`IPluginMessaging`。

`PlayerJoining` / `PlayerJoined` / `PlayerLeft` 事件带 `Address`，`PlayerLeft` 还带 `Reason`。

## 数据 / ModData / SaveData / 注册表

`IGameDataService`、`IModDataService`、`IPluginSaveData`、`IModRegistry`、`IPluginHelper`。

## Web UI

`IPluginWebUi`：`GetWebPanels()`、`HandleWebAction(action, payload)`。

`PluginWebPanel`：`Id`、`Title`、`Description`、`Icon`、`Order`、`RefreshSeconds`、`Html`、`AllowActions`。

动作返回纯文本或 JSON `{ text, html, reload }`。

## 启动期数据补丁

`IPluginDataPatcher.PatchData(IPluginDataPatchContext context)`。

可修改 22 类 `Data/*` 表：物品、大件物品、武器、工具、裤子、衬衫、地点、地点上下文、建筑、NPC、作物、果树、农场动物、宠物、地板/路径、NPC 礼物喜好、制作配方、烹饪配方、成就、商店、特殊订单、巨型作物。

字典索引器赋值既可修改已有条目，也可新增条目；补丁后宿主会 `ResetCache`，新增物品会立刻出现在 `context.Items` 中。

# 第六部分：常用功能选型

| 想做的功能 | 用哪个 API |
| :--- | :--- |
| 进服欢迎 | `Events.PlayerJoined`、`IPlayer.Message` |
| 定时广播 | `Scheduler.Schedule`、`IPluginContext.BroadcastChat` |
| 每日签到 | `Scheduler.ScheduleDaily`、`ModData`、`SaveData` |
| 玩家排行榜 | `SaveData`、`IPlayer`、`IPluginWebUi` |
| 自动备份 | `Control.Backup` |
| 自动保存 | `Control.Save` |
| 传送/给物品 | `IPlayer.TeleportTo`、`IPlayer.GiveItem` |
| 天气/时间活动 | `World.Weather`、`World.SetDate` |
| 作物自动化 | `Farm.Plant/Water/Harvest` |
| 动物/机器 | `Farm.Animals/PetAnimal/SetMachineOutput`；`Farm.AnimalHouses/AddAnimal` |
| 商店/经济 | `Items`、`IPlayer.GiveItem/CountItem/RemoveItem`、`Players.TeamMoney`、`Players.AdjustTeamMoney`、`Players.AdjustIndividualMoney`、`Shops` |
| 背包槽位 | `IPlayer.SetInventorySlot` / `ClearInventorySlot` |
| 联机观察 | `Server.Peers`、`Server.SentKBps/ReceivedKBps`、`IPlayer.Ping/Address` |
| 实体查询 | `Advanced.Entities.OfKind/In/Find` |
| 箱子内容 | `Advanced.Containers.Items/SetItem/AddItem/RemoveItem/CreateChest` |
| 网络通信 | `Advanced.Network.Send/Broadcast/Kick`、`Events.PacketReceived` |
| 多文件配置 | `Advanced.Config.Load/Save` |
| 低层钩子 | `Advanced.Hooks.OnTick/OnPacketReceived/Publish` |
| API 能力协商 | `Compatibility.Supports/Require` |
| 全服进度 / 解锁 | `WorldState.GoldenWalnuts`、`WorldState.LowestMineLevel`、`WorldState.ParrotPlatformsUnlocked` |
| NPC 位置 | `Npcs.Teleport`（位置同步；对话/日程不同步） |
| 怪物生成 | `Monsters.Spawn`（原版客户端可见；`Speed=0` 可原地冻结） |
| 特殊订单 | `SpecialOrders.Start`（原版客户端队伍订单列表可见） |
| 农场动物 | `Farm.AddAnimal`（需已有动物舍；动物随地点 `animals` 同步，运行时新建建筑不会立即到客户端） |
| 鱼塘信息 | `Farm.FishPonds`、`Farm.GetFishPond` |
| 任务线 | `Quests.Add/Complete` |
| 数据修改 | `IPluginDataPatcher` + `content`（索引器赋值可新增条目） |
| 玩家/地点标记 | `ModData` |
| 按世界保存数据 | `SaveData` |
| 管理面板 | `IPluginWebUi` + `web` |

# 第七部分：构建、打包、部署

```powershell
$ValleyRoot = 'C:\ValleyRain'          # 含 ValleyRain.exe 的目录
$PluginDir  = 'C:\ValleyRainPlugins\MyPlugin'
$PluginsDir = Join-Path $ValleyRoot 'plugins'

dotnet build "$PluginDir\MyPlugin.csproj" -c Release

$outDir = Join-Path $PluginDir 'bin\Release\net8.0'
$zip = Join-Path $PluginsDir 'MyPlugin.vsp'
if (Test-Path $zip) { Remove-Item $zip -Force }

$temp = Join-Path $env:TEMP ('vsp-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temp | Out-Null
Copy-Item "$outDir\plugin.json" $temp
Copy-Item "$outDir\MyPlugin.dll" $temp
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($temp, $zip)
Remove-Item $temp -Recurse -Force
```

部署后通过 WebUI“插件”页重载，或：

```powershell
Invoke-RestMethod -Method Post -Uri http://127.0.0.1:24643/api/plugins/action `
  -ContentType 'application/json' -Body '{"action":"reload","name":"MyPlugin"}'
```

# 第八部分：验证清单

- 构建 0 error。
- `plugin.json` 可解析，`ApiVersion` 为 6。
- WebUI 插件页显示“已加载”。
- 每个命令/动作至少运行一次，查看 WebUI 日志或 `logs/`。
- Web 面板：检查「插件 → WebUI 面板」和配置/权限弹窗。
- 数据补丁：通过命令或 `context.Data` 确认值已修改。
- ModData / SaveData：写入后读回；重启验证持久化。
- 不出现未处理异常或权限越权。

# 第九部分：限制

- 不提供 Harmony 运行时补丁。
- 不提供客户端输入、菜单、UI；管理界面通过 `IPluginWebUi` 扩展 WebUI。
- 不提供自定义 UDP 网络消息类型；插件间使用进程内 `Messaging`。
- 内容补丁只覆盖 `Data/*` 数据表，不修改贴图、音频、地图等资产。
- 没有 SMAPI 的 `Input`、`Menu`、`SaveSerializer` 等客户端侧 API。

# 第十部分：服主常见问题

- **插件没加载**：检查 `.vsp` 是否在 `plugins/`；`plugin.json` 是否在包根目录；`ApiVersion` 是否为 6。
- **提示缺少 ValleyRain.dll**：`.vsp` 里误打包了宿主 DLL，删掉重新打包。
- **写操作无效**：检查 `plugin.json` 是否声明了对应权限。
- **Web 面板不显示**：检查是否实现 `IPluginWebUi` 且声明 `web`。
- **数据补丁没生效**：确认实现 `IPluginDataPatcher`，声明 `content`，且修改的是 `Data/*` 数据表。
- **构建失败**：确认安装了 .NET 8 SDK，`HintPath` 指向正确的 `ValleyRain.dll`。
- **端口不是 24643**：用服主实际配置的 Remote 端口替换验证命令中的地址。
- **WebUI 打不开**：`Remote.Enabled` 默认是 `false`，改成 `true` 后重启服务端；端口看 `config.json` 的 `Remote.Port`（默认 `24643`）。

# 第十一部分：AI 输出格式

当服主把这份文档交给你时，按以下格式回答：

1. 简短确认服务器目录、插件名、功能、权限与实现计划（不超过 10 行）。
2. 逐个文件输出完整内容，标明路径，例如 `MyPlugin/MyPlugin.csproj`。
3. 给出构建、打包、部署、重载、验证命令，路径使用服主提供的服务器目录。
4. 说明用到的权限、事件、Web 动作和数据补丁点。
5. 无法实现的部分明确说明限制，不要假装实现。
