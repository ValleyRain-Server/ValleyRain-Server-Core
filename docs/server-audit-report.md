# ValleyRain 服务端全链路审计与修复报告

- 审计日期：2026-12-17
- 审计范围：`src/ValleyRain` 服务端全部模块（HTTP/面板 API、核心运行时、存档/备份、插件与 SMAPI 市场、TUI/FRP/更新/服务安装等）
- 版本基线：`0.9.13-alpha`
- 审计方式：静态代码审计 + 并发/边界场景分析 + 编译 + 运行时定向回归 + HTTP 并发压力测试

## 一、修复汇总

本轮共修复 21 类问题，其中高危 9 项、中危 11 项、低危 1 项；原“后续建议”12 项已在第二轮全部修复（见第三节）。

| 编号 | 级别 | 模块 | 问题 | 修复要点 |
| --- | --- | --- | --- | --- |
| 1 | 高 | `ConfigLoader.cs` | 第二次保存后 `Remote.Token` / `Frp.Token` / `Frp.SakuraAccessKey` 被清空 | 重建 `FileBaseline` 时完整保留密钥字段；保存改为在配置副本上过滤运行时覆盖项 |
| 2 | 高 | `ConfigLoader.cs` | 并发 `Save/Import/Reset` 使用固定 `.tmp` 且临时篡改全局 `ServerConfig.Current`，`editedKeys` 无锁 | `saveSync` 串行化写入/导入/重置/基线捕获；唯一临时文件并原子替换；不再修改运行中配置对象 |
| 3 | 高 | `SaveManager.cs` | 恢复出的 `*_restored_*` 世界保存时写回原世界目录，覆盖原存档 | 保存前解析并优先使用已验证的 `ActiveWorldFolder`，并校验存档目录名为单级安全目录名 |
| 4 | 高 | `SaveManager.cs` | 异步提交队列 `pendingCommits` 与 `CommitsIdle` 交错导致 `FlushPendingCommits` 提前返回 | 队列、计数、空闲事件统一在 `CommitLock` 内维护，消除丢失唤醒窗口 |
| 5 | 高 | `MaintenanceScheduler.cs` | 每日定时维护重启分支不可达 | 调整判断顺序：先检查计划时间是否已到并触发 `RequestRestart`，再推进到下一次维护时间 |
| 6 | 高 | `Smapi/SmapiModTrash.cs` | `/api/mods/trash` 的 `folder` 未校验，可路径穿越递归删除任意目录 | 校验回收站目录名、条目名单级安全性与规范化前缀边界；还原目标也限制在 `mods/` 下 |
| 7 | 高 | `Plugins/PluginPermissions.cs` | 插件命令守卫对 `"/stop"` 等带引号斜杠形式失效，普通 `commands` 权限可提权执行管理员命令 | 守卫头部归一化与 `ExecuteCommand` 保持一致（去 BOM/零宽/引号后 trim + 去前导 `/`） |
| 8 | 高 | `Smapi/SmapiModMarket.cs`、`Plugins/PluginPackage.cs` | 压缩包解压无体积/条目数限制（Zip 炸弹）；`plugin.json`/DLL 读取无上限 | 增加解压累计字节上限 2GB、条目数上限 50,000、路径非法字符/ADS 拦截；manifest 1MB、单 DLL 64MB、总 DLL 512MB 上限 |
| 9 | 高 | `BackupManager.cs` | 同秒备份同名会删除已有有效备份；备份文件模糊匹配可能恢复错世界；恢复目录同名覆盖且无解压上限 | 毫秒时间戳 + 冲突后缀；先写唯一 `.tmp` 成功后再原子改名；仅精确文件名匹配；恢复目标唯一命名并校验 zip 条目数与 4GB 解压上限；备份操作统一加锁 |
| 10 | 中高 | `Relauncher.cs` | 重启助手参数下限错误导致无参重启不拉起；等待旧进程 60 秒超时后仍双开服务端 | 参数下限改为 3 并校验 `args[2] == "--"`；`WaitForExit` 超时记录日志并中止重启；释放 `Process` |
| 11 | 中高 | `RemoteApi.cs` | `RunOnMainThread` 超时后回调仍执行且对已释放事件调用 `Set()`；`UptimeSeconds` 每请求泄漏进程句柄 | 改用 `TaskCompletionSource` + 超时放弃标志，超时后跳过排队回调；`Process.GetCurrentProcess()` 使用 `using` |
| 12 | 中高 | `AccessControl.cs` | AFK 检查使用 Stopwatch 毫秒与 `TickCount64` 比较，判定永不触发 | 统一使用 `Environment.TickCount64`，并加锁更新活动表 |
| 13 | 中高 | `RemoteApi.Web.cs`、`PanelOfflineApi.cs` | `config/reset`、`backups/create` 等写操作允许 GET，空 token + loopback 下可被本机/浏览器 CSRF 触发 | 在线与离线 API 对状态变更路径统一强制 POST，GET 返回 405 |
| 14 | 中高 | `PanelHost.cs` | 首次启动时将 `VALLEY_PANEL_TOKEN` 明文写入 `panel.json` | 先将默认配置落盘，再应用命令行/环境变量覆盖 |
| 15 | 中高 | `Plugins/PluginHost.cs` | 热重载失败 `Discard` 清理新实例时误清仍在运行旧版的调度任务、限流窗口和指标 | `Unload` 增加 `clearSharedRuntimeState` 参数；`Discard` 不清理共享运行时状态 |
| 16 | 中 | `HttpDownloader.cs` | 并行分块失败不取消其他 worker；4xx 永久错误也重试；默认 `MaxBytes` 无上限 | 增加链接取消源，任一 worker 致命失败立即取消其余分块；区分可重试与致命 4xx；默认上限设为 8GB |
| 17 | 中 | `FrpManager.cs`、`FrpDownloader.cs` | 启动异常产生孤儿 `frpc`；停止超时仍丢引用；延迟自动重启无视显式 Stop；下载可跳过 MD5、接受任意 HTTP 地址、复用固定 `.tmp` | 调整进程赋值与输出钩子异常清理；Stop 确认退出并释放进程；重启任务校验 `_intentionalStop` 与生命周期代际；下载强制 HTTPS 可信域名、非空 32 位 MD5、大小校验、唯一临时文件与已有文件校验 |
| 18 | 中 | `UpdateChecker.cs` | `preferredName` 选择逻辑为空操作；下载地址未校验；无完整性校验；失败残留临时文件 | 保存发布资产列表并按偏好精确/包含匹配；限制 HTTPS + GitHub/Gitee 域名；支持 `digest` SHA-256 校验（提供时）；失败清理 `.part-*` |
| 19 | 中 | `ServiceInstaller.cs` | 计划任务只写入硬编码参数，丢失 `--instance`/`--port` 等参数；`dotnet ValleyRain.dll` 托管时无法启动 | 根据宿主是否为 `dotnet` 重建命令参数，保留原始参数并补充 `--no-tui --non-interactive`，正确转义空格/引号 |
| 20 | 中 | `Cli/Tui/TuiInput.cs`、`TuiApp.cs`、`Program.cs` | `Start/Stop` 竞态导致读取线程未退出、CONIN 句柄泄漏、TUI 输入失效；异常退出未恢复终端 raw mode | 生命周期加锁并 `Join` 读取线程；句柄赋值与停止同临界区；新增 `EmergencyRestoreTerminal` 挂到未处理异常与 `ProcessExit` |
| 21 | 中 | `PanelInstanceCache.cs`、`ServerCommand.cs`、`ConfigLoader.cs` | 刷新信号丢失与旧线程覆盖新快照；命令注册表无锁并发修改；显式 `"Console": null` / `"Backup": null` 触发 NRE | 改用 `AutoResetEvent` + 代际号；注册表全部读写加锁并返回快照；`Normalize` 补齐 `Console` 与 `Backup` 段 |

## 二、验证结果

### 1. 编译
- `dotnet build src/ValleyRain/ValleyRain.csproj -c Release`：**0 警告 / 0 错误**。

### 2. 定向回归测试
- **配置密钥持久化**：向实例 `config.json` 写入测试 token，启动服务端执行两次 `config set` 后 `stop`：
  - 结果：**PASS**，`Remote.Token`、`Frp.Token`、`Frp.SakuraAccessKey` 均保留。
- **写接口 GET 防护**：启动面板离线 API 后请求：
  - `GET /i/default/api/config/reset` → **405 method not allowed**
  - `GET /i/default/api/backups/create` → **405 method not allowed**
- **回收站路径穿越防护**：在面板实例目录外创建哨兵目录，调用 `POST /i/default/api/mods/trash` 传入 `folder="..\\..\\..\\..\\audit-sentinel"`：
  - 结果：返回 **400 无效的回收站条目名**，哨兵目录与文件仍存在（**PASS**）。
- **插件命令权限守卫**：反射加载编译产物，注册内置命令后以仅含 `commands` 权限的插件访问守卫：
  - `stop`、`/stop`、`"\/stop"`、`plugins list`、`"/op" 123` 全部 **DENIED**（**PASS**）。
- **配置段空值归一化**：静态确认 `Normalize` 已补齐 `Console`/`Backup` 等全部配置段，避免反序列化显式 `null` 导致空引用。

### 3. 并发压力测试
- 对面板启用 24 并发线程，混合请求 `/api/panel/ping` 与 `/api/panel/instances`，共 **600 次请求**：
  - 错误数：**0**
  - 总耗时：**0.36s**
  - 吞吐：约 **1671 req/s**
  - 延迟：p50 **7.9ms**，p95 **17.6ms**，max **130.5ms**

### 4. 既有冒烟脚本说明
- `tools/smoke-test.ps1` 在 Windows PowerShell 5.1 下执行 17 条 CLI 命令，服务端退出码 0、无 ERROR/FATAL；其中中文断言 `插件性能剖析` 因 Windows PowerShell 5.1 将原生 UTF-8 控制台输出按 GBK 解码出现乱码，属于测试脚本编码环境问题（CI 建议使用 `pwsh` 或显式设置 UTF-8 控制台编码），非服务端功能回退。

## 三、第二轮修复（原 12 项后续建议已全部处理）

| 编号 | 模块 | 修复要点 |
| --- | --- | --- |
| 1 | `PanelHost.cs` | 面板请求增加并发闸门（`SemaphoreSlim` 64，超出返回 503）、每请求 120 秒硬超时（`Response.Abort()`）、Windows `HttpListenerTimeoutManager` 头/体/空闲/队列/最低发送速率限制；响应写出统一在 `finally` 关闭 |
| 2 | `PanelHost.cs` | 实例启动/停止/删除改按 `InstanceLocks` 每实例锁，移出全局 `LifecycleSync` 长等待，不同实例生命周期操作互不阻塞 |
| 3 | `PanelWebUi.cs`、`ConfigLoader.cs`、`Commands/ServerSettings.cs` | 代理目标仅接受回环/本机网卡地址或通配符解析出的回环地址，非本机 `BindAddress` 返回 502；转发时剥离 `token` 查询参数并限制请求体 512MB；配置加载/保存和设置项校验拒绝任意主机名形式的 `Remote.BindAddress` |
| 4 | `Cli/Tui/TuiApp.cs`、`TextEditorLauncher.cs` | TUI 编辑器改在渲染锁外独占运行，关服时通过 `keepRunning` 回调终止编辑器并恢复控制台模式，不再持 `renderSync` 阻塞关服 |
| 5 | `Cli/Tui/TuiInput.cs` | 独立 Esc 增加空闲超时判定并立即 flush，避免等待下一字符或 CSI 前缀 |
| 6 | `Plugins/ServerEvents.cs`、`PluginHost.cs` | 卸载插件时按 `AssemblyLoadContext` 反射清理静态 `ServerEvents` 委托订阅，防止 ALC 泄漏与重复触发 |
| 7 | `Plugins/PluginHost.cs` | 权限声明、依赖与版本检查提前到 `LoadAll` 实例化之前，缺失声明/依赖的插件不会先执行构造函数 |
| 8 | `Smapi/SmapiModMarket.cs`、`SmapiModHost.cs` | `mods update all` 的更新检查移入后台任务；TUI `mods search` 改后台执行并回显日志，主模拟线程不再同步等待网络 |
| 9 | `Smapi/SmapiModMarket.cs`、`SmapiModManager.cs`、`PanelOfflineModsApi.cs` | 新增变更计数与 `TryBeginMutation/EndMutation`，删除/禁用与安装更新任务统一互斥；离线删除/禁用/回收站操作纳入实例锁并校验目标路径位于 `mods/` 下 |
| 10 | `UpdateChecker.cs` | 发布资产无 `digest` 时匹配同名 `.sha256` 资产，下载后拉取并解析 64 位 SHA-256 摘要再校验；校验文件同样限制 HTTPS 可信域名与大小，失败清理临时包 |
| 11 | `SaveManager.cs`、`BackupManager.cs` | 异步保存提交与备份共享快照锁：备份先等待挂起提交完成，持锁复制存档目录到临时快照（跳过 `*.tmp-*`），释放锁后再压缩为 zip，最后清理快照目录 |
| 12 | `InstanceContext.cs`、`ServerConfig.cs`、`ConfigLoader.cs`、`PanelOfflineApi.cs`、`PanelOfflineModsApi.cs` | 离线 API 的实例上下文、`ServerConfig.Current`、基线/已编辑键与副作用抑制改为线程本地作用域；全局 `ScopeLock` 替换为每实例锁（与面板生命周期共用）；存储统计、离线备份创建/校验/恢复移出实例锁；离线 mod/插件配置写入改唯一临时文件并加锁原子替换 |

## 四、第二轮验证结果

### 1. 编译
- `dotnet build src/ValleyRain/ValleyRain.csproj -c Release`：**0 警告 / 0 错误**。

### 2. 面板离线 API 定向回归（新建临时实例 `audit-a` / `audit-b`，测试后删除并清理回收站）
- **跨实例并发配置隔离**：两实例各 10 轮并发 `POST /i/<id>/api/config` 写入不同 `World.FarmName`：
  - 结果：`okA=10`、`okB=10`；`audit-a` 仅包含 `FarmA*`（`FarmB` 命中 0 次），`audit-b` 仅包含 `FarmB*`（`FarmA` 命中 0 次）——**PASS**。
- **写接口 GET 防护**：`GET /i/audit-a/api/config/reset` → **405** ——**PASS**。
- **`Remote.BindAddress` 校验**：通过设置接口写入 `evil.example.com` → 返回 `ok:false` 与地址格式错误提示 ——**PASS**。
- **离线备份流程**：创建测试世界目录后 `POST /api/backups/create` 成功生成 `TestWorld_<毫秒时间戳>.zip`；`GET /api/backups` 可列出；`POST /api/backups/verify` 返回校验通过（1 个条目）——**PASS**。
- **离线 mod 配置并发写入**：两个并发 `POST /api/mods/config` 写入 `FakeMod` 配置，均返回成功，最终 `config.json` 为合法 JSON（最后一次写入值），目录无 `.tmp` 残留 ——**PASS**。

### 3. 面板代理 SSRF 防护验证（临时实例 + 运行中 PID 模拟实例在线）
- `Remote.BindAddress=127.0.0.1` 代理到本机面板端口：**200**，成功透传本机服务响应 ——**PASS**。
- `Remote.BindAddress=0.0.0.0`：解析为 `127.0.0.1` 并正常代理 ——**PASS**。
- `Remote.BindAddress=192.0.2.1`（非本机地址）：**502**，错误信息 `实例 Remote.BindAddress=192.0.2.1 不是本机地址，已拒绝面板代理。` ——**PASS**。

### 4. 静态确认
- 备份快照锁（`SaveManager.RunWithSaveLock` / `FlushPendingCommits` / 临时目录复制后压缩）与 `.sha256` 回退校验（`CollectAssets` 记录 `ChecksumUrl`、`TryFetchChecksum` / `TryParseSha256`）已完成代码走查与编译验证。

