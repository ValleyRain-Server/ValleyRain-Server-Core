using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using StardewModdingAPI;
using StardewModdingAPI.Enums;
using StardewModdingAPI.Framework;
using StardewModdingAPI.Framework.ContentManagers;
using StardewModdingAPI.Framework.Events;
using StardewModdingAPI.Framework.Input;
using StardewModdingAPI.Framework.ModHelpers;
using StardewModdingAPI.Framework.ModLoading;
using StardewModdingAPI.Framework.Networking;
using StardewModdingAPI.Framework.Reflection;
using StardewModdingAPI.Toolkit;
using StardewModdingAPI.Toolkit.Framework.BundledModData;
using StardewModdingAPI.Toolkit.Framework.ModBlacklistData;
using StardewModdingAPI.Toolkit.Serialization;
using StardewModdingAPI.Toolkit.Utilities.PathLookups;
using StardewValley;
using StardewValley.Network;
using SmapiDayEndingEventArgs = StardewModdingAPI.Events.DayEndingEventArgs;
using SmapiGameLaunchedEventArgs = StardewModdingAPI.Events.GameLaunchedEventArgs;
using SmapiInventoryChangedEventArgs = StardewModdingAPI.Events.InventoryChangedEventArgs;
using SmapiItemStackSizeChange = StardewModdingAPI.Events.ItemStackSizeChange;
using SmapiLevelChangedEventArgs = StardewModdingAPI.Events.LevelChangedEventArgs;
using SmapiLogLevel = StardewModdingAPI.LogLevel;
using SmapiMod = StardewModdingAPI.Mod;
using SmapiPeerConnectedEventArgs = StardewModdingAPI.Events.PeerConnectedEventArgs;
using SmapiPeerDisconnectedEventArgs = StardewModdingAPI.Events.PeerDisconnectedEventArgs;
using SmapiReturnedToTitleEventArgs = StardewModdingAPI.Events.ReturnedToTitleEventArgs;
using SmapiSaveLoadedEventArgs = StardewModdingAPI.Events.SaveLoadedEventArgs;
using SmapiSavedEventArgs = StardewModdingAPI.Events.SavedEventArgs;
using SmapiSavingEventArgs = StardewModdingAPI.Events.SavingEventArgs;
using SmapiDayStartedEventArgs = StardewModdingAPI.Events.DayStartedEventArgs;
using SmapiOneSecondUpdateTickedEventArgs = StardewModdingAPI.Events.OneSecondUpdateTickedEventArgs;
using SmapiSkillType = StardewModdingAPI.Enums.SkillType;
using SmapiTimeChangedEventArgs = StardewModdingAPI.Events.TimeChangedEventArgs;
using SmapiUpdateTickedEventArgs = StardewModdingAPI.Events.UpdateTickedEventArgs;
using SmapiWarpedEventArgs = StardewModdingAPI.Events.WarpedEventArgs;

namespace ValleyRain.Smapi
{
    /// <summary>
    /// Runs standard SMAPI mods inside the headless server process: manifest resolution,
    /// helper assembly, mod lifecycle and event dispatch.
    ///
    /// The server's network protocol is untouched, so vanilla clients (without SMAPI) keep
    /// working. Only server-side logic mods are meaningful here; texture/UI mods fail on
    /// the content helpers and are isolated per mod.
    /// </summary>
    internal static class SmapiModHost
    {
        private const string Category = "SMAPI";

        private static readonly List<SmapiModState> Mods = new();

        private static bool _initialized;
        private static bool _started;
        private static string _modsPath = "";
        private static ModToolkit? _toolkit;
        private static JsonHelper? _json;
        private static ModRegistry? _registry;
        private static EventManager? _eventManager;
        private static AssemblyLoader? _loader;
        private static SMultiplayer? _multiplayer;
        private static SmapiMonitor? _hostMonitor;

        private static uint _ticks;
        private static long _lastSecondMs;
        private static int _lastTimeOfDay = -1;
        private static readonly SInputState EmptyInputState = new();

        private static DateTime _startedAtUtc;
        private static int _gameLaunchedCount;
        private static int _saveLoadedCount;
        private static int _dayStartedCount;
        private static int _timeChangedCount;
        private static int _oneSecondCount;
        private static int _dayEndingCount;
        private static int _savingCount;
        private static int _savedCount;
        private static int _peerConnectedCount;
        private static int _peerDisconnectedCount;
        private static int _warpCount;
        private static int _inventoryChangedCount;
        private static int _levelChangedCount;

        /// <summary>Whether the SMAPI compatibility layer is active.</summary>
        internal static bool IsActive => _initialized && _started;

        /// <summary>Whether <see cref="Initialize"/> ran (the layer is enabled and the mod list was scanned).</summary>
        internal static bool LayerEnabled => _initialized;

        /// <summary>The resolved SMAPI mod root, or an empty string before initialization.</summary>
        internal static string ModsRoot => _modsPath;

        /// <summary>Every installed mod, including disabled and failed ones (for diagnostics and the dashboard).</summary>
        internal static IReadOnlyList<SmapiModState> InstalledMods => Mods;

        /// <summary>Aggregate counters for <c>mods stats</c> and the dashboard.</summary>
        internal static SmapiHostStatistics GetStatistics()
        {
            int loaded = Mods.Count(state => state.Loaded);
            int disabled = Mods.Count(state => !state.Loaded && state.Disabled);
            int failed = Mods.Count - loaded - disabled;
            int commands = Mods.Sum(state => state.Commands?.Commands.Count ?? 0);

            return new SmapiHostStatistics
            {
                Enabled = _initialized,
                Started = _started,
                ModsRoot = _modsPath,
                Total = Mods.Count,
                Loaded = loaded,
                Disabled = disabled,
                Failed = failed,
                ContentPacks = Mods.Count(state => state.Metadata.IsContentPack),
                Commands = commands,
                Ticks = _ticks,
                Seconds = _oneSecondCount,
                GameLaunched = _gameLaunchedCount,
                SaveLoaded = _saveLoadedCount,
                DayStarted = _dayStartedCount,
                TimeChanged = _timeChangedCount,
                DayEnding = _dayEndingCount,
                Saving = _savingCount,
                Saved = _savedCount,
                PeerConnected = _peerConnectedCount,
                PeerDisconnected = _peerDisconnectedCount,
                Warped = _warpCount,
                InventoryChanged = _inventoryChangedCount,
                LevelChanged = _levelChangedCount,
                StartedAtUtc = _startedAtUtc
            };
        }

        /*********
        ** Lifecycle
        *********/

        /// <summary>Resolve manifests and load mod assemblies. Call after <c>HeadlessRuntime.Initialize</c> (needs <c>Game1.version</c>).</summary>
        internal static void Initialize(ServerConfig config)
        {
            if (_initialized)
                return;

            _initialized = true;

            ServerConfig.SmapiSection settings = config.Smapi;
            RegisterCommands();

            if (!settings.Enabled)
            {
                Log.Info(Category, "SMAPI 兼容层已禁用（Smapi.Enabled=false），服务端按原版逻辑运行。");
                return;
            }

            _modsPath = settings.ResolveModsRoot();
            if (!Directory.Exists(_modsPath))
            {
                Log.Info(Category, $"未找到 SMAPI mod 目录 '{_modsPath}'，跳过 mod 加载（插件系统不受影响）。");
                return;
            }

            _hostMonitor = new SmapiMonitor("host", "ValleyRain");
            _toolkit = new ModToolkit();
            _json = new JsonHelper();
            RegisterGameJsonConverters(_json);
            _registry = new ModRegistry();
            _eventManager = new EventManager(_registry);

            try
            {
                _multiplayer = new SMultiplayer(
                    _hostMonitor,
                    _eventManager,
                    _json,
                    _registry,
                    onModMessageReceived: model =>
                    {
                        try
                        {
                            _eventManager.ModMessageReceived.Raise(new StardewModdingAPI.Events.ModMessageReceivedEventArgs(model, _json!));
                        }
                        catch (Exception ex)
                        {
                            Log.Warn(Category, $"派发 ModMessageReceived 失败：{ex.Message}");
                        }
                    },
                    settings.LogNetworkTraffic);
            }
            catch (Exception ex)
            {
                // Without it no mod can be assembled (IMultiplayerHelper is mandatory), so report
                // the reason once instead of repeating it for every mod.
                Log.Warn(Category, "无法创建 SMAPI 多人会话对象，mod 的 helper.Multiplayer 将不可用。", ex);
            }

            if (_multiplayer != null)
                SmapiModNetwork.Initialize(_multiplayer, _eventManager, _registry, _json, _hostMonitor, settings.LogNetworkTraffic);

            try
            {
                _loader = new AssemblyLoader(
                    Constants.Platform,
                    _hostMonitor,
                    paranoidMode: settings.ParanoidWarnings,
                    rewriteMods: true,
                    logTechnicalDetailsForBrokenMods: false);
            }
            catch (Exception ex)
            {
                Log.Error(Category, "无法创建 mod 程序集加载器，已跳过 mod 加载。", ex);
                return;
            }

            Log.Info(Category, $"SMAPI {Constants.ApiVersion} 兼容层启动：游戏 {Constants.GameVersion}，mod 目录 {_modsPath}。");

            try
            {
                LoadMods();
            }
            catch (Exception ex)
            {
                Log.Error(Category, "加载 SMAPI mod 时发生未预期错误，已跳过全部 mod（服务端继续运行）。", ex);
            }

            // Install the content pipeline before Entry runs, so mods can resolve internal asset names
            // and register AssetRequested handlers, then reload the data catalogs before world creation.
            bool pipelineInstalled = false;
            if (settings.ContentPipeline && _eventManager != null && _registry != null && _multiplayer != null && _json != null)
            {
                pipelineInstalled = SmapiContentPipeline.Initialize(_hostMonitor!, _registry, _eventManager, _multiplayer, _json);
                if (pipelineInstalled)
                    AttachModContentManagers();
            }
            else if (!settings.ContentPipeline)
            {
                Log.Info(Category, "内容管线已禁用（Smapi.ContentPipeline=false），AssetRequested 不会触发。");
            }

            // Server-only defaults must be written before Entry reads each mod's config.json.
            ApplyServerModDefaults(_modsPath);

            InitializeMods();

            if (pipelineInstalled)
            {
                try
                {
                    HeadlessRuntime.ReloadGameDataCatalogs();
                }
                catch (Exception ex)
                {
                    // A bad AssetRequested edit must not prevent the server from starting; keep the
                    // initial catalogs and let the operator fix the mod.
                    Log.Error(Category, "通过 SMAPI 内容管线重载数据表失败，继续使用初始数据表。请检查 mod 的资源编辑是否产生了非法数据。", ex);
                }
            }
        }

        /// <summary>Fire <c>GameLaunched</c>/<c>SaveLoaded</c>/<c>DayStarted</c> once the server is ready.</summary>
        internal static void Start()
        {
            if (!_initialized || _started || _eventManager == null)
                return;

            _started = true;
            _startedAtUtc = DateTime.UtcNow;
            _lastSecondMs = 0;
            _lastTimeOfDay = -1;

            HookServerEvents();

            MarkSaveContextLoaded();

            Log.Debug(Category, $"SMAPI 事件管理器 #{_eventManager.GetHashCode()}，ModMessageReceived 订阅={_eventManager.ModMessageReceived.HasListeners}。");

            _gameLaunchedCount++;
            Raise(_eventManager.GameLaunched, new SmapiGameLaunchedEventArgs());

            _saveLoadedCount++;
            Raise(_eventManager.SaveLoaded, new SmapiSaveLoadedEventArgs());

            _dayStartedCount++;
            Raise(_eventManager.DayStarted, new SmapiDayStartedEventArgs());

            int loaded = Mods.Count(state => state.Loaded);
            Log.Info(Category, loaded == 0
                ? "没有可用的 SMAPI mod；服务器协议未改变，原版客户端可直接加入。"
                : $"已启动 {loaded} 个 SMAPI mod；服务器协议未改变，原版客户端仍可直接加入。");
        }

        /// <summary>
        /// Apply settings a mod needs to work on a dedicated server, before its Entry reads config.json.
        /// Tractor Mod only creates a tractor on demand when <c>CanSummonWithoutGarage</c> is true; its
        /// default (false) assumes the player bought one in single-player, so remote summoning silently
        /// fails on a headless host.
        /// </summary>
        private static void ApplyServerModDefaults(string modsPath)
        {
            try
            {
                foreach (string dir in Directory.GetDirectories(modsPath))
                {
                    string manifestPath = Path.Combine(dir, "manifest.json");
                    if (!File.Exists(manifestPath))
                        continue;

                    string manifest;
                    try
                    {
                        manifest = File.ReadAllText(manifestPath);
                    }
                    catch
                    {
                        continue;
                    }

                    if (manifest.IndexOf("\"Pathoschild.TractorMod\"", StringComparison.OrdinalIgnoreCase) < 0)
                        continue;

                    string configPath = Path.Combine(dir, "config.json");
                    if (!File.Exists(configPath))
                    {
                        File.WriteAllText(configPath, "{\n  \"CanSummonWithoutGarage\": true\n}");
                        Log.Info(Category, $"已为 Tractor Mod 生成服务端配置（CanSummonWithoutGarage=true）：{configPath}");
                        continue;
                    }

                    string json = File.ReadAllText(configPath);
                    JsonNode? node;
                    try
                    {
                        node = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions
                        {
                            CommentHandling = JsonCommentHandling.Skip,
                            AllowTrailingCommas = true
                        });
                    }
                    catch (Exception ex)
                    {
                        Log.Warn(Category, $"Tractor Mod 的 config.json 无法解析，跳过自动配置：{ex.Message}");
                        continue;
                    }

                    if (node is not JsonObject obj)
                        continue;

                    if (obj["CanSummonWithoutGarage"] is JsonValue existing &&
                        existing.TryGetValue<bool>(out bool alreadyEnabled) && alreadyEnabled)
                    {
                        continue;
                    }

                    obj["CanSummonWithoutGarage"] = true;
                    File.WriteAllText(configPath, obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                    Log.Info(Category, "已把 Tractor Mod 的 CanSummonWithoutGarage 设为 true（专用服没有已购拖拉机，必须允许现场创建）。");
                }
            }
            catch (Exception ex)
            {
                Log.Warn(Category, $"应用服务端 mod 默认配置失败：{ex.Message}");
            }
        }

        /// <summary>
        /// Register the game-model JSON converters SMAPI adds during its interactive startup
        /// (Color/Keybind/Point/Vector2/Rectangle). Without them, reading a mod config that contains a
        /// <c>KeybindList</c> throws "Unable to find a constructor to use" (e.g. Tractor Mod's config.json)
        /// and the mod is quarantined before it ever runs.
        /// </summary>
        private static void RegisterGameJsonConverters(JsonHelper json)
        {
            Assembly smapi = typeof(StardewModdingAPI.Mod).Assembly;
            foreach (string name in new[]
                     {
                         "StardewModdingAPI.Framework.Serialization.ColorConverter",
                         "StardewModdingAPI.Framework.Serialization.KeybindConverter",
                         "StardewModdingAPI.Framework.Serialization.PointConverter",
                         "StardewModdingAPI.Framework.Serialization.Vector2Converter",
                         "StardewModdingAPI.Framework.Serialization.RectangleConverter"
                     })
            {
                try
                {
                    Type? converter = smapi.GetType(name);
                    if (converter != null)
                        json.JsonSettings.Converters.Add((Newtonsoft.Json.JsonConverter)Activator.CreateInstance(converter, nonPublic: true)!);
                }
                catch (Exception ex)
                {
                    Log.Warn(Category, $"注册 JSON 转换器 {name} 失败：{ex.Message}");
                }
            }
        }

        /// <summary>
        /// Keep SMAPI's <see cref="StardewModdingAPI.Context"/> in sync with the headless host. The embedded
        /// SMAPI core never runs its own load pipeline, so without this the context stays at
        /// <c>LoadStage.None</c> and mods that call <c>Helper.Data.ReadSaveData</c> inside
        /// <c>SaveLoaded</c> throw "Can't use ... when a save file isn't loaded" (e.g. Tractor Mod).
        /// </summary>
        private static void MarkSaveContextLoaded()
        {
            try
            {
                Type context = typeof(StardewModdingAPI.Context);
                const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

                context.GetProperty("IsGameLaunched", flags)?.SetValue(null, true);
                context.GetProperty("LoadStage", flags)?.SetValue(null, LoadStage.Ready);
                context.GetProperty("IsWorldReady", flags)?.SetValue(null, true);
            }
            catch (Exception ex)
            {
                Log.Warn(Category, $"同步 SMAPI 加载状态失败：{ex.Message}");
            }
        }

        /// <summary>Dispatch <c>UpdateTicked</c> and the throttled <c>OneSecondUpdateTicked</c>.</summary>
        internal static void Tick(long nowMs)
        {
            if (!_started || _eventManager == null)
                return;

            _ticks++;
            SmapiTickCounter.Set(_ticks);

            if (_eventManager.UpdateTicked.HasListeners)
                _eventManager.UpdateTicked.Raise(new SmapiUpdateTickedEventArgs());

            if (nowMs - _lastSecondMs >= 1000)
            {
                _lastSecondMs = nowMs;
                _oneSecondCount++;
                if (_eventManager.OneSecondUpdateTicked.HasListeners)
                    _eventManager.OneSecondUpdateTicked.Raise(new SmapiOneSecondUpdateTickedEventArgs());
            }
        }

        /// <summary>Raise <c>ReturnedToTitle</c>, unregister commands and dispose mods.</summary>
        internal static void Shutdown()
        {
            if (!_initialized)
                return;

            if (_started && _eventManager != null)
                Raise(_eventManager.ReturnedToTitle, new SmapiReturnedToTitleEventArgs());

            UnhookServerEvents();

            foreach (SmapiModState state in Mods)
            {
                try
                {
                    state.Commands?.UnregisterAll();
                }
                catch (Exception ex)
                {
                    Log.Warn(Category, $"注销 mod '{state.Monitor.DisplayName}' 的命令失败", ex);
                }

                if (state.Instance == null)
                    continue;

                try
                {
                    // Same order as SMAPI: dispose the helper first, then the mod.
                    state.Instance.Dispose();
                }
                catch (Exception ex)
                {
                    Log.Warn(Category, $"释放 mod '{state.Monitor.DisplayName}' 时出错", ex);
                }
            }

            try
            {
                _loader?.Dispose();
            }
            catch (Exception ex)
            {
                Log.Warn(Category, "释放 mod 程序集加载器时出错", ex);
            }

            Log.Info(Category, "SMAPI 兼容层已停止。");

            SmapiModNetwork.Reset();
            SmapiContentPipeline.Reset();
            SmapiModManager.InvalidateSnapshot();

            _initialized = false;
            _started = false;
            Mods.Clear();
            _toolkit = null;
            _json = null;
            _registry = null;
            _eventManager = null;
            _loader = null;
            _multiplayer = null;
            _hostMonitor = null;
            _ticks = 0;
            _lastSecondMs = 0;
            _lastTimeOfDay = -1;
            _startedAtUtc = default;
            _gameLaunchedCount = 0;
            _saveLoadedCount = 0;
            _dayStartedCount = 0;
            _timeChangedCount = 0;
            _oneSecondCount = 0;
            _dayEndingCount = 0;
            _savingCount = 0;
            _savedCount = 0;
            _peerConnectedCount = 0;
            _peerDisconnectedCount = 0;
            _warpCount = 0;
            _inventoryChangedCount = 0;
            _levelChangedCount = 0;
        }

        /*********
        ** Mod loading
        *********/

        private static void LoadMods()
        {
            var database = new ModDatabase();
            var resolver = new ModResolver();

            IModMetadata[] mods = resolver
                .ReadManifests(_toolkit!, _modsPath, new ModBlacklist(), database, useCaseInsensitiveFilePaths: true)
                .ToArray();

            resolver.ValidateManifests(
                mods,
                Constants.ApiVersion,
                Constants.GameVersion,
                _toolkit!.GetUpdateUrl,
                path => MinimalFileLookup.GetCachedFor(path));

            mods = resolver.ProcessDependencies(mods, database).ToArray();

            foreach (IModMetadata metadata in mods)
            {
                string folderName = Path.GetFileName(metadata.DirectoryPath.TrimEnd(Path.DirectorySeparatorChar));
                if (IsInternalFolder(folderName, metadata.DirectoryPath))
                    continue;

                var state = new SmapiModState(metadata, new SmapiMonitor(metadata.Manifest?.UniqueID, metadata.DisplayName));
                Mods.Add(state);

                if (metadata.IsIgnored)
                {
                    state.Disabled = true;
                    state.Error = "目录名以 . 开头，按 SMAPI 约定禁用";
                    continue;
                }

                if (metadata.Status == ModMetadataStatus.Failed)
                {
                    state.Error = metadata.Error
                        ?? metadata.FailReason?.ToString()
                        ?? "清单校验失败";
                    Log.Warn(Category, $"跳过 mod '{state.Monitor.DisplayName}'：{state.Error}");
                    continue;
                }

                if (metadata.Manifest?.ContentPackFor != null)
                {
                    CreateContentPack(state, metadata);
                    continue;
                }

                LoadMod(state, metadata);
            }

            _registry!.AreAllModsLoaded = true;
            SmapiModManager.InvalidateSnapshot();
        }

        /// <summary>Internal folders (incoming downloads, trash) must not appear as mods.</summary>
        private static bool IsInternalFolder(string folderName, string directoryPath)
        {
            if (folderName.Equals(".incoming", StringComparison.OrdinalIgnoreCase) ||
                folderName.Equals(".trash", StringComparison.OrdinalIgnoreCase) ||
                folderName.Equals(SmapiModMarket.TrashFolderName, StringComparison.OrdinalIgnoreCase))
                return true;

            // Dot-prefixed folders are SMAPI's "disabled" convention, but only real mods carry a manifest.
            return folderName.StartsWith('.') && !File.Exists(Path.Combine(directoryPath, "manifest.json"));
        }

        private static void LoadMod(SmapiModState state, IModMetadata metadata)
        {
            string modName = state.Monitor.DisplayName;

            try
            {
                string? entryDll = metadata.Manifest?.EntryDll;
                if (string.IsNullOrWhiteSpace(entryDll))
                {
                    state.Error = "manifest.json 未声明 EntryDll";
                    Log.Info(Category, $"mod '{modName}' 没有 EntryDll，跳过加载。");
                    return;
                }

                var dll = new FileInfo(Path.Combine(metadata.DirectoryPath, entryDll));
                if (!dll.Exists)
                {
                    state.Error = $"入口程序集不存在：{entryDll}";
                    Log.Warn(Category, $"跳过 mod '{modName}'：{state.Error}");
                    return;
                }

                Assembly assembly = _loader!.Load(metadata, dll, assumeCompatible: false);
                _registry!.TrackAssemblies(metadata, assembly);

                Type[] entryTypes = assembly.DefinedTypes
                    .Where(type => type.IsClass && !type.IsAbstract && typeof(SmapiMod).IsAssignableFrom(type))
                    .Select(type => type.AsType())
                    .ToArray();

                if (entryTypes.Length != 1)
                {
                    state.Error = $"程序集应包含恰好一个 Mod 子类，实际 {entryTypes.Length} 个";
                    Log.Warn(Category, $"跳过 mod '{modName}'：{state.Error}");
                    return;
                }

                if (_multiplayer == null)
                    throw new InvalidOperationException("SMAPI 多人会话对象不可用");

                var entry = Activator.CreateInstance(entryTypes[0]) as SmapiMod
                    ?? throw new InvalidOperationException($"无法实例化入口类型 {entryTypes[0].FullName}");

                TranslationHelper translations = BuildTranslations(metadata, state.Monitor);
                ModHelper helper = BuildHelper(metadata, state, translations);

                entry.ModManifest = metadata.Manifest!;
                entry.Helper = helper;
                entry.Monitor = state.Monitor;

                metadata.SetMod(entry, translations);
                _registry.Add(metadata);

                state.Instance = entry;
                state.Loaded = true;
                Log.Info(Category, $"已加载 mod '{modName}' {metadata.Manifest?.Version}（{entryDll}）。");
            }
            catch (Exception ex)
            {
                state.Error = ex.Message;
                state.Loaded = false;
                Log.Error(Category, $"加载 mod '{modName}' 失败：{ex.Message}", ex);
            }
        }

        /// <summary>Register a content pack (manifest with <c>ContentPackFor</c>) so its owning mod can read it.</summary>
        private static void CreateContentPack(SmapiModState state, IModMetadata metadata)
        {
            string packName = state.Monitor.DisplayName;

            try
            {
                IManifest manifest = metadata.Manifest!;
                TranslationHelper translations = BuildTranslations(metadata, state.Monitor);
                var content = new SmapiModContentHelper(metadata, state.Monitor, _json!);
                var pack = new ContentPack(
                    directoryPath: metadata.DirectoryPath,
                    manifest: manifest,
                    content: content,
                    translation: translations,
                    jsonHelper: _json!,
                    fileLookup: MinimalFileLookup.GetCachedFor(metadata.DirectoryPath));

                metadata.SetMod(pack, state.Monitor, translations);
                _registry!.Add(metadata);
                state.Loaded = true;
                state.ContentHelper = content;

                Log.Info(Category, $"已加载内容包 '{packName}'（{manifest.ContentPackFor?.UniqueID} 专用）。");
            }
            catch (Exception ex)
            {
                state.Error = ex.Message;
                state.Loaded = false;
                Log.Error(Category, $"加载内容包 '{packName}' 失败：{ex.Message}", ex);
            }
        }

        /// <summary>Content packs owned by the given mod, resolved lazily after every pack is registered.</summary>
        private static IContentPack[] GetContentPacks(IModMetadata owner)
        {
            if (_registry == null)
                return Array.Empty<IContentPack>();

            return _registry.GetAll(assemblyMods: false)
                .Where(candidate => candidate.IsContentPack && owner.HasId(candidate.Manifest.ContentPackFor!.UniqueID))
                .Select(candidate => candidate.ContentPack!)
                .Where(pack => pack != null)
                .ToArray();
        }

        /// <summary>Create the temporary content pack requested by <c>helper.ContentPacks.CreateFake/CreateTemporary</c>.</summary>
        private static IContentPack CreateFakeContentPack(string directoryPath, IManifest manifest, IModMetadata parent)
        {
            var fake = new ModMetadata(
                displayName: manifest.Name,
                directoryPath: directoryPath,
                rootPath: _modsPath,
                manifest: manifest,
                dataRecord: null,
                isIgnored: false);

            var monitor = new SmapiMonitor(manifest.UniqueID, manifest.Name);
            TranslationHelper translations = BuildTranslations(fake, monitor);
            var content = new SmapiModContentHelper(fake, monitor, _json!);
            if (SmapiContentPipeline.TryCreateModContent(fake, out ModContentManager? pipelineManager) && pipelineManager != null)
                content.AttachPipeline(pipelineManager);
            var pack = new ContentPack(
                directoryPath: directoryPath,
                manifest: manifest,
                content: content,
                translation: translations,
                jsonHelper: _json!,
                fileLookup: MinimalFileLookup.GetCachedFor(directoryPath));

            parent.FakeContentPacks.Add(new WeakReference<ContentPack>(pack));
            return pack;
        }

        private static ModHelper BuildHelper(IModMetadata metadata, SmapiModState state, TranslationHelper translations)
        {
            var events = new ModEvents(metadata, _eventManager!);
            var commands = new SmapiCommandHelper(metadata, state.Monitor);
            var gameContent = new SmapiGameContentHelper(metadata, state.Monitor, _json!);
            var modContent = new SmapiModContentHelper(metadata, state.Monitor, _json!);
            var contentPacks = new ContentPackHelper(
                mod: metadata,
                contentPacks: new Lazy<IContentPack[]>(() => GetContentPacks(metadata)),
                createContentPack: (directoryPath, fakeManifest) => CreateFakeContentPack(directoryPath, fakeManifest, metadata));
            var data = new DataHelper(metadata, metadata.DirectoryPath, _json!);
            var reflection = new ReflectionHelper(metadata, metadata.DisplayName, new Reflector());
            var registry = new ModRegistryHelper(metadata, _registry!, new InterfaceProxyFactory(), state.Monitor);
            var multiplayer = new MultiplayerHelper(metadata, _multiplayer!);

            state.Commands = commands;
            state.ContentHelper = modContent;

            return new ModHelper(
                mod: metadata,
                modDirectory: metadata.DirectoryPath,
                currentInputState: () => EmptyInputState,
                events: events,
                gameContentHelper: gameContent,
                modContentHelper: modContent,
                contentPackHelper: contentPacks,
                commandHelper: commands,
                dataHelper: data,
                modRegistry: registry,
                reflectionHelper: reflection,
                multiplayer: multiplayer,
                translationHelper: translations);
        }

        /// <summary>Create the per-mod managed content manager for every helper built before the pipeline existed.</summary>
        private static void AttachModContentManagers()
        {
            foreach (SmapiModState state in Mods)
            {
                if (state.ContentHelper == null)
                    continue;

                if (SmapiContentPipeline.TryCreateModContent(state.Metadata, out ModContentManager? manager) && manager != null)
                    state.ContentHelper.AttachPipeline(manager);
            }
        }

        private static void InitializeMods()
        {
            foreach (SmapiModState state in Mods.Where(state => state.Loaded).ToArray())
            {
                SmapiMod mod = state.Instance!;

                try
                {
                    mod.Entry(mod.Helper);
                    Log.Debug(Category, $"mod '{state.Monitor.DisplayName}' 的 Entry 已完成。");
                }
                catch (Exception ex)
                {
                    // Isolate the failure: the remaining mods and the server keep running.
                    state.Loaded = false;
                    state.Error = "Entry 抛出异常：" + ex.Message;
                    state.Commands?.UnregisterAll();
                    Log.Error(Category, $"mod '{state.Monitor.DisplayName}' 的 Entry 抛出异常，已隔离该 mod。", ex);
                    continue;
                }

                try
                {
                    state.Metadata.SetApi(mod.GetApi());
                }
                catch (Exception ex)
                {
                    Log.Warn(Category, $"mod '{state.Monitor.DisplayName}' 的 GetApi 抛出异常，其他 mod 无法获取它的 API。", ex);
                }
            }

            _registry!.AreAllModsInitialized = true;
        }

        /*********
        ** Events
        *********/

        // Event handlers are kept as fields so Shutdown can detach them again; inline lambdas
        // could not be unsubscribed and would double-fire after an in-process restart.
        private static readonly Action<ValleyRain.DayStartedEventArgs> DayStartedHandler = _ =>
        {
            _dayStartedCount++;
            Raise(_eventManager!.DayStarted, new SmapiDayStartedEventArgs());
        };

        private static readonly Action<ValleyRain.TimeChangedEventArgs> TimeChangedHandler = args =>
        {
            _timeChangedCount++;
            int oldTime = _lastTimeOfDay < 0 ? args.TimeOfDay : _lastTimeOfDay;
            _lastTimeOfDay = args.TimeOfDay;
            Raise(_eventManager!.TimeChanged, new SmapiTimeChangedEventArgs(oldTime, args.TimeOfDay));
        };

        private static readonly Action<ValleyRain.DayEndingEventArgs> DayEndingHandler = _ =>
        {
            _dayEndingCount++;
            Raise(_eventManager!.DayEnding, new SmapiDayEndingEventArgs());
        };

        private static readonly Action<ValleyRain.SavingEventArgs> SavingHandler = _ =>
        {
            _savingCount++;
            Raise(_eventManager!.SaveCreating, new StardewModdingAPI.Events.SaveCreatingEventArgs());
            Raise(_eventManager!.Saving, new SmapiSavingEventArgs());
        };

        private static readonly Action<ValleyRain.SavedEventArgs> SavedHandler = _ =>
        {
            _savedCount++;
            Raise(_eventManager!.Saved, new SmapiSavedEventArgs());
            Raise(_eventManager!.SaveCreated, new StardewModdingAPI.Events.SaveCreatedEventArgs());
        };

        private static readonly Action<ValleyRain.PlayerEventArgs> PlayerJoinedHandler = args =>
        {
            _peerConnectedCount++;
            Raise(_eventManager!.PeerConnected, new SmapiPeerConnectedEventArgs(CreatePeer(args.PlayerId)));
        };

        private static readonly Action<ValleyRain.PlayerEventArgs> PlayerLeftHandler = args =>
        {
            _peerDisconnectedCount++;
            IMultiplayerPeer peer = SmapiModNetwork.TakePeer(args.PlayerId);
            Raise(_eventManager!.PeerDisconnected, new SmapiPeerDisconnectedEventArgs(peer));
        };

        private static void HookServerEvents()
        {
            ServerEvents.DayStarted += DayStartedHandler;
            ServerEvents.TimeChanged += TimeChangedHandler;
            ServerEvents.DayEnding += DayEndingHandler;
            ServerEvents.Saving += SavingHandler;
            ServerEvents.Saved += SavedHandler;
            ServerEvents.PlayerJoined += PlayerJoinedHandler;
            ServerEvents.PlayerLeft += PlayerLeftHandler;

            // SMAPI's Warped fires when the player's location changes, which the simulation loop
            // reports for every farmhand (walking through a door or being teleported).
            ServerEvents.PlayerLocationChanged += RaiseWarped;
            ServerEvents.PlayerInventoryChanged += RaiseInventoryChanged;
            ServerEvents.PlayerSkillLevelChanged += RaiseLevelChanged;
        }

        /// <summary>Detach the server events so a later <see cref="Initialize"/> starts clean.</summary>
        private static void UnhookServerEvents()
        {
            ServerEvents.DayStarted -= DayStartedHandler;
            ServerEvents.TimeChanged -= TimeChangedHandler;
            ServerEvents.DayEnding -= DayEndingHandler;
            ServerEvents.Saving -= SavingHandler;
            ServerEvents.Saved -= SavedHandler;
            ServerEvents.PlayerJoined -= PlayerJoinedHandler;
            ServerEvents.PlayerLeft -= PlayerLeftHandler;
            ServerEvents.PlayerLocationChanged -= RaiseWarped;
            ServerEvents.PlayerInventoryChanged -= RaiseInventoryChanged;
            ServerEvents.PlayerSkillLevelChanged -= RaiseLevelChanged;
        }

        /// <summary>Wrap a connected farmhand ID the way SMAPI exposes it to mods.</summary>
        private static IMultiplayerPeer CreatePeer(long playerId)
        {
            return SmapiModNetwork.RegisterPeer(playerId);
        }

        private static void RaiseWarped(PlayerLocationChangedEventArgs args)
        {
            if (_eventManager == null)
                return;
            if (!Game1.otherFarmers.TryGetValue(args.PlayerId, out Farmer? farmer))
                return;

            GameLocation? newLocation = Game1.getLocationFromName(args.ToLocation);
            if (newLocation == null)
                return;

            _warpCount++;
            if (!_eventManager.Warped.HasListeners)
                return;

            GameLocation oldLocation = Game1.getLocationFromName(args.FromLocation) ?? newLocation;
            Raise(_eventManager.Warped, new SmapiWarpedEventArgs(farmer, oldLocation, newLocation));
        }

        private static void RaiseInventoryChanged(PlayerInventoryChangedEventArgs args)
        {
            if (_eventManager == null)
                return;
            if (!Game1.otherFarmers.TryGetValue(args.PlayerId, out Farmer? farmer))
                return;

            _inventoryChangedCount++;

            // Rebuilding every changed item is the most expensive part of this path, so skip it
            // entirely when no mod listens.
            if (!_eventManager.InventoryChanged.HasListeners)
                return;

            var added = new List<Item>();
            var removed = new List<Item>();
            foreach (InventoryStackChange change in args.Changes)
            {
                Item? item = TryCreateItem(change);
                if (item == null)
                    continue;

                if (change.Delta > 0)
                    added.Add(item);
                else if (change.Delta < 0)
                    removed.Add(item);
            }

            if (added.Count == 0 && removed.Count == 0)
                return;

            Raise(_eventManager.InventoryChanged, new SmapiInventoryChangedEventArgs(
                farmer,
                added.ToArray(),
                removed.ToArray(),
                Array.Empty<SmapiItemStackSizeChange>()));
        }

        private static void RaiseLevelChanged(PlayerSkillLevelChangedEventArgs args)
        {
            if (_eventManager == null)
                return;
            if (!Game1.otherFarmers.TryGetValue(args.PlayerId, out Farmer? farmer))
                return;

            SmapiSkillType? skill = args.Skill.ToLowerInvariant() switch
            {
                "farming" => SmapiSkillType.Farming,
                "mining" => SmapiSkillType.Mining,
                "foraging" => SmapiSkillType.Foraging,
                "fishing" => SmapiSkillType.Fishing,
                "combat" => SmapiSkillType.Combat,
                "luck" => SmapiSkillType.Luck,
                _ => null
            };
            if (skill == null)
                return;

            _levelChangedCount++;
            if (!_eventManager.LevelChanged.HasListeners)
                return;

            Raise(_eventManager.LevelChanged, new SmapiLevelChangedEventArgs(farmer, skill.Value, args.OldLevel, args.NewLevel));
        }

        /// <summary>Recreate a representative item for an inventory delta reported by the server.</summary>
        private static Item? TryCreateItem(InventoryStackChange change)
        {
            try
            {
                string id = string.IsNullOrWhiteSpace(change.QualifiedId) ? change.ItemId : change.QualifiedId;
                if (string.IsNullOrWhiteSpace(id))
                    return null;

                Item item = ItemRegistry.Create(id, Math.Max(1, Math.Abs(change.Delta)));
                return item;
            }
            catch (Exception ex)
            {
                Log.Debug(Category, $"无法为物品 '{change.QualifiedId}' 构造事件对象：{ex.Message}");
                return null;
            }
        }

        private static void Raise<T>(ManagedEvent<T> managedEvent, T args)
        {
            try
            {
                // ManagedEvent.Raise already isolates each handler and logs failures per mod.
                managedEvent.Raise(args);
            }
            catch (Exception ex)
            {
                Log.Error(Category, $"派发 SMAPI 事件 {managedEvent.EventName} 时发生异常", ex);
            }
        }

        /*********
        ** Translations
        *********/

        private static TranslationHelper BuildTranslations(IModMetadata metadata, IMonitor monitor)
        {
            LocalizedContentManager.LanguageCode language = LocalizedContentManager.CurrentLanguageCode;
            var translations = new TranslationHelper(metadata, language.ToString(), language);

            try
            {
                translations.SetTranslations(ReadTranslations(metadata.DirectoryPath, monitor));
            }
            catch (Exception ex)
            {
                monitor.Log($"读取 i18n 翻译失败：{ex.Message}", SmapiLogLevel.Warn);
            }

            return translations;
        }

        /// <summary>Read <c>i18n/*.json</c> and <c>i18n/&lt;locale&gt;/*.json</c> into SMAPI's translation shape.</summary>
        private static IDictionary<string, IDictionary<string, string>> ReadTranslations(string modDirectory, IMonitor monitor)
        {
            var translations = new Dictionary<string, IDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

            string root = Path.Combine(modDirectory, "i18n");
            if (!Directory.Exists(root))
                return translations;

            foreach (string file in Directory.GetFiles(root, "*.json", SearchOption.TopDirectoryOnly))
                AddTranslationFile(translations, Path.GetFileNameWithoutExtension(file), file, monitor);

            foreach (string directory in Directory.GetDirectories(root))
            {
                string locale = Path.GetFileName(directory);
                foreach (string file in Directory.GetFiles(directory, "*.json", SearchOption.TopDirectoryOnly))
                    AddTranslationFile(translations, locale, file, monitor);
            }

            return translations;
        }

        private static void AddTranslationFile(IDictionary<string, IDictionary<string, string>> translations, string locale, string path, IMonitor monitor)
        {
            try
            {
                if (!_json!.ReadJsonFileIfExists<Dictionary<string, string>>(path, out Dictionary<string, string>? data) || data == null)
                {
                    monitor.Log($"翻译文件 '{Path.GetFileName(path)}' 为空或格式不正确。", SmapiLogLevel.Warn);
                    return;
                }

                if (!translations.TryGetValue(locale, out IDictionary<string, string>? combined))
                {
                    translations[locale] = data;
                    return;
                }

                foreach ((string key, string value) in data)
                    combined.TryAdd(key, value);
            }
            catch (Exception ex)
            {
                monitor.Log($"翻译文件 '{Path.GetFileName(path)}' 解析失败：{ex.Message}", SmapiLogLevel.Warn);
            }
        }

        /*********
        ** Commands
        *********/

        private static void RegisterCommands()
        {
            Program.CommandRegistry.Register(new ServerCommand(
                name: "mods",
                usage: "mods [list|info <id>|deps [id]|config <id>|enable <id|all>|disable <id|all>|stats|market|search <q>|install <来源>:<modId>|update [id|all]|remove <id>]",
                description: "管理 SMAPI mod：列表、详情、依赖图、配置、启停与运行统计。",
                handler: ModsCommand,
                permission: CommandPermission.Operator));
        }

        private static void ModsCommand(CommandContext context)
        {
            string action = context.Arguments.Length > 0 ? context.Arguments[0].ToLowerInvariant() : "list";
            string argument = context.Arguments.Length > 1 ? context.Arguments[1] : "";

            switch (action)
            {
                case "info":
                    ShowModInfo(context, argument);
                    break;

                case "deps":
                    foreach (string line in SmapiModManager.DescribeDependencies(argument))
                        context.Output.Write(line);
                    break;

                case "config":
                    ShowModConfig(context, argument);
                    break;

                case "enable":
                    SetModEnabled(context, argument, enable: true);
                    break;

                case "disable":
                    SetModEnabled(context, argument, enable: false);
                    break;

                case "stats":
                    ShowStatistics(context);
                    break;

                case "search":
                    SearchMarket(context, argument);
                    break;

                case "install":
                    InstallFromMarket(context, argument, context.Arguments.Length > 2 ? context.Arguments[2] : "");
                    break;

                case "update":
                    UpdateFromMarket(context, argument);
                    break;

                case "remove":
                    RemoveFromMarket(context, argument);
                    break;

                case "market":
                    ShowMarketStatus(context);
                    break;

                case "reload":
                    context.Output.Write("mods reload 需要卸载程序集与 Harmony 补丁，计划在 P2 提供；当前请重启服务端（或 mods disable/enable 后重启）。");
                    break;

                case "list":
                    ListMods(context);
                    break;

                case "help":
                    context.Output.Write("用法：mods [list|info <id>|deps [id]|config <id>|enable <id|all>|disable <id|all>|stats|market|search <关键词>|install <来源>:<modId>|update [id|all]|remove <id>]");
                    context.Output.Write("  list            列出所有 mod（含已禁用/失败）");
                    context.Output.Write("  info <id>       查看清单、依赖、命令与错误");
                    context.Output.Write("  deps [id]       mod 依赖图：提供方 ← 依赖方、未满足项");
                    context.Output.Write("  config <id>     查看 mod 的 config.json 顶层键值");
                    context.Output.Write("  enable/disable  以目录点前缀启停 mod（重启后生效）");
                    context.Output.Write("  stats           兼容层运行统计（事件计数、命令数、运行时长）");
                    context.Output.Write("  market          mod 市场状态：Key、检查周期、待更新列表");
                    context.Output.Write("  search <词>     在 CurseForge / Nexus 搜索 mod");
                    context.Output.Write("  install <尾号|链接|来源:modId>  下载并安装 mod（如 19508 或 CurseForge:123）；尾号默认为 Nexus mod 尾号");
                    context.Output.Write("  update [id|all] 更新市场安装的 mod（重启后生效）");
                    context.Output.Write("  remove <id>     把 mod 目录移到 mods/.trash（重启后生效）");
                    break;

                default:
                    context.Output.Write($"未知子命令 '{action}'。执行 mods help 查看用法。");
                    break;
            }
        }

        private static void ListMods(CommandContext context)
        {
            IReadOnlyList<SmapiModInfo> mods = SmapiModManager.Snapshot();
            if (mods.Count == 0)
            {
                context.Output.Write(_initialized
                    ? $"没有发现 SMAPI mod（目录：{_modsPath}）。"
                    : "SMAPI 兼容层未启用。");
                return;
            }

            int loaded = mods.Count(mod => mod.Loaded);
            int disabled = mods.Count(mod => mod.Disabled);
            context.Output.Write($"SMAPI mod（{mods.Count}，目录 {_modsPath}）：");
            context.Output.Write($"  已加载 {loaded} · 已禁用 {disabled} · 失败 {mods.Count - loaded - disabled}");

            foreach (SmapiModInfo mod in mods)
            {
                string marker = mod.Loaded ? "●" : mod.Disabled ? "○" : "✖";
                string version = string.IsNullOrWhiteSpace(mod.Version) ? "" : " v" + mod.Version;
                string commands = mod.Commands.Count == 0 ? "" : $" · 命令 {string.Join(",", mod.Commands)}";
                string error = string.IsNullOrWhiteSpace(mod.Error) ? "" : $" · {mod.Error}";
                context.Output.Write($"  {marker} {mod.Name}{version}（{mod.Id}）{commands}{error}");
            }

            context.Output.Write("  提示：mods deps 查看依赖图，mods info <id> 查看详情。");
        }

        private static void ShowModInfo(CommandContext context, string id)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                context.Output.Write("用法：mods info <UniqueID>");
                return;
            }

            SmapiModInfo? mod = SmapiModManager.Snapshot().FirstOrDefault(candidate =>
                string.Equals(candidate.Id, id, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(candidate.Name, id, StringComparison.OrdinalIgnoreCase));
            if (mod == null)
            {
                context.Output.Write($"没有找到 UniqueID 为 '{id}' 的 mod。");
                return;
            }

            context.Output.Write($"名称：{mod.Name}");
            context.Output.Write($"UniqueID：{mod.Id}");
            context.Output.Write($"版本：{(string.IsNullOrWhiteSpace(mod.Version) ? "-" : mod.Version)}");
            context.Output.Write($"作者：{(string.IsNullOrWhiteSpace(mod.Author) ? "-" : mod.Author)}");
            context.Output.Write($"目录：{mod.DirectoryPath}");
            context.Output.Write($"状态：{(mod.Loaded ? "已加载" : mod.Disabled ? "已禁用" : "加载失败")}");
            if (!string.IsNullOrWhiteSpace(mod.Error))
                context.Output.Write($"原因：{mod.Error}");
            if (!string.IsNullOrWhiteSpace(mod.EntryDll))
                context.Output.Write($"入口：{mod.EntryDll}");
            context.Output.Write($"配置：{(mod.HasConfig ? mod.ConfigPath : "无 config.json（首次读取时生成）")}");
            context.Output.Write($"命令：{(mod.Commands.Count == 0 ? "无" : string.Join(", ", mod.Commands))}");

            if (mod.Dependencies.Count == 0)
            {
                context.Output.Write("依赖：无");
            }
            else
            {
                context.Output.Write("依赖：");
                foreach (SmapiModDependencyInfo dependency in mod.Dependencies)
                {
                    string kind = dependency.IsRequired ? "必需" : "可选";
                    string state = dependency.Satisfied
                        ? $"满足（v{dependency.ProviderVersion}）"
                        : $"未满足（{dependency.Problem}）";
                    context.Output.Write($"  · {dependency.Spec} [{kind}] → {state}");
                }
            }
        }

        private static void ShowModConfig(CommandContext context, string id)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                context.Output.Write("用法：mods config <UniqueID>");
                return;
            }

            IReadOnlyList<KeyValuePair<string, string>> entries = SmapiModManager.ReadConfig(id);
            if (entries.Count == 0)
            {
                context.Output.Write($"mod '{id}' 没有 config.json（mod 可能在首次读取配置时才生成）。");
                return;
            }

            context.Output.Write($"mod '{id}' 的 config.json（{entries.Count} 项，只读）：");
            foreach ((string key, string value) in entries)
                context.Output.Write($"  {key} = {value}");
        }

        private static void SetModEnabled(CommandContext context, string id, bool enable)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                context.Output.Write($"用法：mods {(enable ? "enable" : "disable")} <UniqueID|all>");
                return;
            }

            if (string.Equals(id, "all", StringComparison.OrdinalIgnoreCase))
            {
                SmapiModInfo[] targets = SmapiModManager.Snapshot()
                    .Where(mod => mod.Folder.StartsWith('.') != enable)
                    .ToArray();
                if (targets.Length == 0)
                {
                    context.Output.Write($"没有需要{(enable ? "启用" : "禁用")}的 mod。");
                    return;
                }

                foreach (SmapiModInfo mod in targets)
                {
                    try
                    {
                        context.Output.Write(SmapiModManager.SetEnabled(mod.Id, enable));
                    }
                    catch (Exception ex)
                    {
                        context.Output.WriteError($"{mod.Name}：{ex.Message}");
                    }
                }

                context.Output.Write("重启服务端后生效。");
                return;
            }

            try
            {
                context.Output.Write(SmapiModManager.SetEnabled(id, enable));
            }
            catch (Exception ex)
            {
                context.Output.WriteError(ex.Message);
            }
        }

        private static void SearchMarket(CommandContext context, string query)
        {
            context.Output.Write($"正在后台搜索 mod 市场：{query}（结果写入日志）…");
            Task.Run(() =>
            {
                try
                {
                    IReadOnlyList<ModMarketEntry> results = SmapiModMarket.Search(query, "", 10, out IReadOnlyList<string> errors);
                    foreach (string error in errors)
                        Log.Info("SMAPI", "  ⚠ " + error);

                    if (results.Count == 0)
                    {
                        Log.Info("SMAPI", "mod 市场：没有搜索结果。");
                        return;
                    }

                    List<InstalledMarketMod> installed = SmapiModMarket.GetInstalledMarketMods();
                    Log.Info("SMAPI", $"mod 市场搜索结果（{results.Count}）：");
                    foreach (ModMarketEntry entry in results)
                    {
                        InstalledMarketMod? local = installed.FirstOrDefault(item =>
                            string.Equals(item.Source, entry.Source, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(item.ModId, entry.ModId, StringComparison.OrdinalIgnoreCase));
                        string state = local == null
                            ? ""
                            : PluginVersion.Compare(entry.Version, local.InstalledVersion) > 0
                                ? $" · 可更新（当前 {local.InstalledVersion}）"
                                : " · 已安装";

                        Log.Info("SMAPI", $"  [{entry.Source}] {entry.Name} v{entry.Version}（{entry.ModId}）{state}");
                        if (!string.IsNullOrWhiteSpace(entry.Summary))
                            Log.Info("SMAPI", "      " + Truncate(entry.Summary, 90));
                        Log.Info("SMAPI", $"      安装：mods install {entry.Source}:{entry.ModId}");
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn("SMAPI", "mod 市场搜索失败：" + ex.Message);
                }
            });
        }

        private static void InstallFromMarket(CommandContext context, string spec, string fileId)
        {
            if (string.IsNullOrWhiteSpace(spec))
            {
                context.Output.Write("用法：mods install <Nexus 尾号|mod 链接|Nexus:<modId>|CurseForge:<modId>> [fileId]");
                context.Output.Write("示例：mods install 19508 · mods install https://www.nexusmods.com/stardewvalley/mods/19508 · mods install CurseForge:123");
                return;
            }

            string raw = spec.Trim().Trim('"', '\'');
            string modId = raw;
            string source = "";

            // Nexus page link: https://www.nexusmods.com/stardewvalley/mods/19508
            Match nexusUrl = Regex.Match(raw, @"nexusmods\.com/stardewvalley/mods/(\d+)", RegexOptions.IgnoreCase);
            if (nexusUrl.Success)
            {
                source = "Nexus";
                modId = nexusUrl.Groups[1].Value;
            }
            else if (Regex.IsMatch(raw, @"^\d+$"))
            {
                // A bare number is the Nexus mod tail id (e.g. 19508).
                source = "Nexus";
                modId = raw;
            }
            else if (raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                     raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                source = "CurseForge";
                modId = raw;
            }
            else
            {
                int colon = modId.IndexOf(':');
                if (colon > 0)
                {
                    source = modId[..colon];
                    modId = modId[(colon + 1)..];
                }

                if (string.IsNullOrWhiteSpace(source))
                {
                    // No source given: prefer the first configured one.
                    source = SmapiModMarket.CurseForgeApiKey.Length > 0
                        ? "CurseForge"
                        : SmapiModMarket.NexusApiKey.Length > 0 ? "Nexus" : "";
                    if (source.Length == 0)
                    {
                        context.Output.Write("未配置任何 API Key：先在 Web 面板或 config.json → ModMarket 填写。");
                        return;
                    }
                }
            }

            bool started = SmapiModMarket.StartInstall(source, modId, fileId, out string message);
            context.Output.Write(message);
            if (started)
                context.Output.Write("下载在后台进行：mods market 查看进度；安装完成后重启服务端生效。");
        }

        private static void UpdateFromMarket(CommandContext context, string id)
        {
            bool started = SmapiModMarket.StartUpdate(id, out string message);
            context.Output.Write(message);
            if (started)
                context.Output.Write("更新在后台进行：mods market 查看进度；完成后重启服务端生效。");
        }

        private static void RemoveFromMarket(CommandContext context, string id)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                context.Output.Write("用法：mods remove <UniqueID|名称|目录>");
                return;
            }

            bool removed = SmapiModMarket.RemoveMod(id, out string message);
            if (removed)
                context.Output.Write(message);
            else
                context.Output.WriteError(message);
        }

        private static void ShowMarketStatus(CommandContext context)
        {
            ModMarketStatus status = SmapiModMarket.GetStatus();
            context.Output.Write(status.Enabled ? "mod 市场：已启用" : "mod 市场：未启用（ModMarket.Enabled=false 或 SMAPI 未启用）");
            string nexusState = status.NexusKeyBuiltIn ? "内置" : status.NexusConfigured ? "已配置" : "未配置";
            string curseState = status.CurseForgeKeyBuiltIn ? "内置" : status.CurseForgeConfigured ? "已配置" : "未配置";
            context.Output.Write($"  Nexus Key：{nexusState} · CurseForge Key：{curseState}");
            context.Output.Write($"  更新检查：{(status.UpdateCheckHours <= 0 ? "已关闭" : $"每 {status.UpdateCheckHours} 小时")} · " +
                                 $"上次：{(status.LastCheckUtc.HasValue ? status.LastCheckUtc.Value.ToLocalTime().ToString("MM-dd HH:mm") : "尚未检查")}");
            if (!string.IsNullOrWhiteSpace(status.LastCheckSummary))
                context.Output.Write("  " + status.LastCheckSummary);

            if (status.Busy)
                context.Output.Write($"  进行中：{status.Stage}（{status.Percent}%）");
            else if (!string.IsNullOrWhiteSpace(status.Message))
                context.Output.Write("  最近结果：" + status.Message);

            if (status.Updates.Count == 0)
            {
                context.Output.Write("  待更新：无");
            }
            else
            {
                context.Output.Write("  待更新：");
                foreach (ModMarketUpdate update in status.Updates)
                    context.Output.Write($"    · {update.Name} {update.InstalledVersion} → {update.LatestVersion}（mods update {update.Folder}）");
            }

            context.Output.Write($"  目录：{status.Root}");
        }

        private static string Truncate(string text, int limit)
        {
            string value = text.Replace('\n', ' ').Replace('\r', ' ').Trim();
            return value.Length <= limit ? value : value[..limit] + "…";
        }

        private static void ShowStatistics(CommandContext context)
        {
            SmapiHostStatistics stats = GetStatistics();

            context.Output.Write(stats.Enabled
                ? $"SMAPI 兼容层：{(stats.Started ? "运行中" : "已启动、等待开服")}"
                : "SMAPI 兼容层：未启用（Smapi.Enabled=false 或加载失败）");
            context.Output.Write($"mod：总 {stats.Total} · 已加载 {stats.Loaded} · 已禁用 {stats.Disabled} · 失败 {stats.Failed} · " +
                                 $"内容包 {stats.ContentPacks} · 命令 {stats.Commands}");
            context.Output.Write($"事件：UpdateTicked {stats.Ticks} · 每秒 tick {stats.Seconds} · GameLaunched {stats.GameLaunched} · " +
                                 $"SaveLoaded {stats.SaveLoaded} · DayStarted {stats.DayStarted} · TimeChanged {stats.TimeChanged}");
            context.Output.Write($"世界/存档：DayEnding {stats.DayEnding} · Saving {stats.Saving} · Saved {stats.Saved} · " +
                                 $"PeerConnected {stats.PeerConnected} · PeerDisconnected {stats.PeerDisconnected} · " +
                                 $"Warped {stats.Warped} · 背包 {stats.InventoryChanged} · 技能 {stats.LevelChanged}");
            context.Output.Write($"运行时长：{stats.Uptime:hh\\:mm\\:ss} · 目录：{stats.ModsRoot}");
        }

        /*********
        ** Helpers
        *********/

        /// <summary>
        /// Keeps <c>SCore.TicksElapsed</c> in sync so <see cref="SmapiUpdateTickedEventArgs.Ticks"/>
        /// and <c>IsOneSecond</c> behave as mods expect. SMAPI's own loop never runs here.
        /// </summary>
        private static class SmapiTickCounter
        {
            private static readonly Action<uint>? Setter = BuildSetter();

            private static bool _warned;

            public static void Set(uint ticks)
            {
                if (Setter == null)
                {
                    if (!_warned)
                    {
                        _warned = true;
                        Log.Debug(Category, "未能定位 SCore.TicksElapsed，mod 读到的 tick 计数将始终为 0。");
                    }

                    return;
                }

                try
                {
                    Setter(ticks);
                }
                catch (Exception ex)
                {
                    if (!_warned)
                    {
                        _warned = true;
                        Log.Debug(Category, $"更新 SCore.TicksElapsed 失败：{ex.Message}");
                    }
                }
            }

            /// <summary>Compile the private field's setter once, instead of reflecting on every tick.</summary>
            private static Action<uint>? BuildSetter()
            {
                FieldInfo? field = typeof(SCore).GetField(
                    "<TicksElapsed>k__BackingField",
                    BindingFlags.Static | BindingFlags.NonPublic);
                if (field == null)
                    return null;

                try
                {
                    ParameterExpression value = Expression.Parameter(typeof(uint), "value");
                    return Expression.Lambda<Action<uint>>(
                        Expression.Assign(Expression.Field(null, field), value),
                        value).Compile();
                }
                catch
                {
                    return null;
                }
            }
        }
    }
}


