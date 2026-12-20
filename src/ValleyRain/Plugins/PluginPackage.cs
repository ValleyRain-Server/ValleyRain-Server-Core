#pragma warning disable SYSLIB0050

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;

namespace ValleyRain
{
    /// <summary>
    /// One <c>.vsp</c> package at runtime. Several bundled plugins may share it, so the
    /// collectible <see cref="PackageLoadContext"/> is reference counted: it is unloaded
    /// only after the last plugin that came out of it has been unloaded.
    /// </summary>
    internal sealed class PluginPackageRuntime
    {
        private int _references;
        private bool _unloaded;

        public PluginPackageRuntime(string packagePath, string stem, PluginManifest manifest, PackageLoadContext context)
        {
            PackagePath = packagePath;
            Stem = stem;
            Manifest = manifest;
            Context = context;
        }

        public string PackagePath { get; }
        public string Stem { get; }
        public PluginManifest Manifest { get; }
        public PackageLoadContext Context { get; }

        public void AddReference() => _references++;

        /// <summary>Drops one reference; unloads the load context once nobody uses it.</summary>
        public void Release()
        {
            if (_references > 0)
                _references--;
            if (_references > 0 || _unloaded)
                return;

            _unloaded = true;
            try { Context.Unload(); }
            catch (Exception ex) { Log.Warn("Plugins", $"Could not unload package '{Stem}': {ex.Message}"); }

            // The probe only keeps a weak reference, so it cannot itself pin the context.
            PluginHost.TrackUnloadedContext(Stem, Context);
        }
    }

    /// <summary>
    /// ValleyRain 自有插件包格式 <c>.vsp</c>。
    ///
    /// 它是一个 ZIP 容器（和 .jar / .nupkg 同类的打包方式，但不是改名的 jar），
    /// 内部结构由我们自己的规范定义：
    /// <code>
    /// MyPlugin.vsp
    ///   plugin.json     清单（可选）
    ///   MyPlugin.dll    插件程序集（可附带私有依赖 DLL）
    /// </code>
    /// 一个包可以声明多个插件（清单里的 <c>plugins</c> 数组），它们共享同一个
    /// 可回收 AssemblyLoadContext，因此替换 .vsp 后可以直接热重载，无需重启服务端。
    /// 可写数据位于 <c>plugins/MyPlugin/</c>（单插件包）或
    /// <c>plugins/MyPlugin/&lt;插件名&gt;/</c>（多插件包）。
    /// </summary>
    internal static class PluginPackage
    {
        public const string Extension = ".vsp";

        private static readonly HashSet<string> HostAssemblies = new(StringComparer.OrdinalIgnoreCase)
        {
            "ValleyRain",
            "Stardew Valley",
            "StardewValley.GameData",
            "MonoGame.Framework",
            "xTile",
            "Lidgren.Network"
        };

        private const int MaxManifestBytes = 1024 * 1024;
        private const long MaxDllBytes = 64L * 1024 * 1024;
        private const long MaxTotalDllBytes = 512L * 1024 * 1024;

        private static string ReadCappedText(Stream stream, int maxBytes)
        {
            using var buffer = new MemoryStream();
            byte[] chunk = new byte[16 * 1024];
            int read;
            while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
            {
                if (buffer.Length + read > maxBytes)
                    throw new InvalidDataException($"文件解压后超过 {maxBytes} 字节限制。");
                buffer.Write(chunk, 0, read);
            }
            return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }

        private static byte[] ReadCappedBytes(Stream stream, long maxBytes)
        {
            using var buffer = new MemoryStream();
            byte[] chunk = new byte[64 * 1024];
            int read;
            while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
            {
                if (buffer.Length + read > maxBytes)
                    throw new InvalidDataException($"DLL 解压后超过 {maxBytes} 字节限制。");
                buffer.Write(chunk, 0, read);
            }
            return buffer.ToArray();
        }

        public static PluginManifest ReadManifest(string packagePath, string fallbackName)
        {
            try
            {
                using ZipArchive zip = ZipFile.OpenRead(packagePath);
                ZipArchiveEntry? entry = zip.GetEntry("plugin.json");
                if (entry == null)
                    return new PluginManifest { Name = fallbackName };

                using Stream entryStream = entry.Open();
                string json = ReadCappedText(entryStream, MaxManifestBytes);
                var options = new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                    ReadCommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                };
                PluginManifest? manifest = JsonSerializer.Deserialize<PluginManifest>(json, options);
                if (manifest == null)
                    return new PluginManifest { Name = fallbackName };

                if (string.IsNullOrWhiteSpace(manifest.Name))
                    manifest.Name = fallbackName;
                manifest.Normalize();
                return manifest;
            }
            catch (Exception ex)
            {
                Log.Warn("Plugins", $"Could not read plugin.json from '{Path.GetFileName(packagePath)}': {ex.Message}");
                return new PluginManifest { Name = fallbackName };
            }
        }

        /// <summary>
        /// Loads every enabled plugin declared by the package into one shared load context.
        /// Returns an empty list (with <paramref name="error"/> set) when nothing could be loaded.
        /// </summary>
        public static List<LoadedPlugin> LoadAll(
            string packagePath,
            string packageDataDirectory,
            PluginManifest manifest,
            ISet<string>? skipNames,
            out string? error,
            out PluginPackageRuntime? runtime)
        {
            error = null;
            runtime = null;
            string fileName = Path.GetFileName(packagePath);
            string stem = Path.GetFileNameWithoutExtension(packagePath);

            var assemblies = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using ZipArchive zip = ZipFile.OpenRead(packagePath);
                long totalBytes = 0;
                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    if (entry.Name.Length == 0 || !entry.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                        continue;

                    using Stream stream = entry.Open();
                    byte[] bytes = ReadCappedBytes(stream, MaxDllBytes);
                    totalBytes += bytes.Length;
                    if (totalBytes > MaxTotalDllBytes)
                        throw new InvalidDataException($"插件包 DLL 总大小超过 {MaxTotalDllBytes / 1024 / 1024}MB 限制。");
                    assemblies[Path.GetFileNameWithoutExtension(entry.Name)] = bytes;
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return new List<LoadedPlugin>();
            }

            return LoadAssemblies(packagePath, fileName, stem, assemblies, packageDataDirectory, manifest, skipNames,
                out error, out runtime);
        }

        /// <summary>
        /// Development mode: a folder holding <c>plugin.json</c> and one or more DLLs is a
        /// package, so a freshly built plugin can be loaded without packing a <c>.vsp</c>.
        /// </summary>
        public static bool IsDevelopmentPackage(string directory)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                    return false;
                if (!File.Exists(Path.Combine(directory, "plugin.json")))
                    return false;
                return Directory.EnumerateFiles(directory, "*.dll", SearchOption.TopDirectoryOnly).Any();
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Loads a package from a development folder (dll files at its root).</summary>
        public static List<LoadedPlugin> LoadAllFromDirectory(
            string directory,
            string packageDataDirectory,
            PluginManifest manifest,
            ISet<string>? skipNames,
            out string? error,
            out PluginPackageRuntime? runtime)
        {
            error = null;
            runtime = null;
            string stem = new DirectoryInfo(directory).Name;

            var assemblies = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            try
            {
                long totalBytes = 0;
                foreach (string dll in Directory.EnumerateFiles(directory, "*.dll", SearchOption.TopDirectoryOnly))
                {
                    using FileStream stream = File.OpenRead(dll);
                    byte[] bytes = ReadCappedBytes(stream, MaxDllBytes);
                    totalBytes += bytes.Length;
                    if (totalBytes > MaxTotalDllBytes)
                        throw new InvalidDataException($"插件目录 DLL 总大小超过 {MaxTotalDllBytes / 1024 / 1024}MB 限制。");
                    assemblies[Path.GetFileNameWithoutExtension(dll)] = bytes;
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return new List<LoadedPlugin>();
            }

            return LoadAssemblies(directory, stem, stem, assemblies, packageDataDirectory, manifest, skipNames,
                out error, out runtime);
        }

        private static List<LoadedPlugin> LoadAssemblies(
            string sourcePath,
            string sourceLabel,
            string stem,
            Dictionary<string, byte[]> assemblies,
            string packageDataDirectory,
            PluginManifest manifest,
            ISet<string>? skipNames,
            out string? error,
            out PluginPackageRuntime? runtime)
        {
            error = null;
            runtime = null;
            var loaded = new List<LoadedPlugin>();

            try
            {
                if (assemblies.Count == 0)
                {
                    error = "插件包中没有 DLL";
                    return loaded;
                }

                var context = new PackageLoadContext(sourceLabel, assemblies);
                var types = new List<Type>();
                foreach (var pair in assemblies)
                {
                    if (HostAssemblies.Contains(pair.Key))
                        continue;

                    // 共享契约已由 plugins/.shared 提供：包内同名副本必须跳过，否则会先在
                    // 本包上下文里载入一份私有副本，类型标识就与其它插件不一致了。
                    if (SharedContractHost.Provides(pair.Key))
                    {
                        Log.Debug("Plugins", $"{sourceLabel}: '{pair.Key}.dll' 由 plugins/.shared 提供，忽略包内副本。");
                        continue;
                    }

                    try
                    {
                        Assembly assembly = context.LoadFromBytes(pair.Value);
                        types.AddRange(GetLoadableTypes(assembly));
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("Plugins", $"{sourceLabel}: could not load '{pair.Key}.dll': {ex.Message}");
                    }
                }

                var candidates = types
                    .Where(type => typeof(IValleyPlugin).IsAssignableFrom(type) &&
                                   !type.IsAbstract && !type.IsInterface &&
                                   type.GetConstructor(Type.EmptyTypes) != null)
                    .ToList();

                var resolved = new List<(Type Type, PluginManifest Manifest)>();
                if (manifest.Plugins.Count > 0)
                {
                    for (int index = 0; index < manifest.Plugins.Count; index++)
                    {
                        PluginManifest.PluginEntry entry = manifest.Plugins[index];
                        string declaredName = !string.IsNullOrWhiteSpace(entry.Name)
                            ? entry.Name
                            : !string.IsNullOrWhiteSpace(entry.EntryType)
                                ? entry.EntryType.Split('.').Last()
                                : stem + "#" + (index + 1);

                        if (!entry.Enabled || (skipNames != null && skipNames.Contains(declaredName)))
                            continue;

                        Type? type = candidates.FirstOrDefault(candidate =>
                            string.Equals(candidate.FullName, entry.EntryType, StringComparison.Ordinal));
                        if (type == null)
                        {
                            Log.Warn("Plugins", $"{sourceLabel}: 找不到入口类型 '{entry.EntryType}'，跳过该子插件。");
                            continue;
                        }

                        resolved.Add((type, manifest.ForEntry(entry)));
                    }

                    // Every bundled plugin was disabled individually: that is a valid state,
                    // not a load failure.
                    if (resolved.Count == 0 && candidates.Count > 0)
                    {
                        context.Unload();
                        return loaded;
                    }
                }
                else
                {
                    Type? entryType = null;
                    if (!string.IsNullOrWhiteSpace(manifest.EntryType))
                    {
                        entryType = candidates.FirstOrDefault(type =>
                            string.Equals(type.FullName, manifest.EntryType, StringComparison.Ordinal));
                    }

                    entryType ??= candidates.FirstOrDefault();
                    if (entryType != null)
                        resolved.Add((entryType, manifest));
                }

                if (resolved.Count == 0)
                {
                    context.Unload();
                    error = string.IsNullOrWhiteSpace(manifest.EntryType) && manifest.Plugins.Count == 0
                        ? "插件包中没有找到 IValleyPlugin 实现"
                        : "找不到可加载的插件入口类型";
                    return loaded;
                }

                runtime = new PluginPackageRuntime(sourcePath, stem, manifest, context);
                bool single = !manifest.IsBundle;
                foreach ((Type type, PluginManifest effective) in resolved)
                {
                    var instance = (IValleyPlugin)Activator.CreateInstance(type)!;
                    string name = !string.IsNullOrWhiteSpace(effective.Name)
                        ? effective.Name
                        : !string.IsNullOrWhiteSpace(instance.Name)
                            ? instance.Name
                            : stem;

                    string dataDirectory = single
                        ? packageDataDirectory
                        : Path.Combine(packageDataDirectory, SanitizeFolderName(name));

                    Directory.CreateDirectory(dataDirectory);

                    var plugin = new LoadedPlugin
                    {
                        Name = name,
                        Version = string.IsNullOrWhiteSpace(effective.Version) ? instance.Version : effective.Version,
                        Author = string.IsNullOrWhiteSpace(effective.Author) ? instance.Author : effective.Author,
                        DirectoryName = stem,
                        SourcePath = sourcePath,
                        Manifest = effective,
                        Instance = instance,
                        Runtime = runtime,
                        FolderPath = dataDirectory,
                        IsBundle = !single
                    };

                    runtime.AddReference();
                    loaded.Add(plugin);
                }

                return loaded;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return loaded;
            }
        }

        /// <summary>Removes characters Windows rejects in directory names.</summary>
        internal static string SanitizeFolderName(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var chars = (name ?? "").Select(c => invalid.Contains(c) ? '_' : c).ToArray();
            string cleaned = new string(chars).Trim();
            return cleaned.Length == 0 ? "plugin" : cleaned;
        }

        private static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
        {
            try
            {
                return assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                return ex.Types.Where(type => type != null).Select(type => type!);
            }
            catch
            {
                return Array.Empty<Type>();
            }
        }
    }

    /// <summary>
    /// Collectible load context backed by assemblies read out of a .vsp package.
    /// Host assemblies (ValleyRain, game DLLs, BCL) resolve to the loaded copies.
    /// </summary>
    internal sealed class PackageLoadContext : AssemblyLoadContext
    {
        private readonly Dictionary<string, byte[]> _assemblies;

        public PackageLoadContext(string displayName, Dictionary<string, byte[]> assemblies)
            : base("Vsp:" + displayName, isCollectible: true)
        {
            _assemblies = assemblies;
        }

        public Assembly LoadFromBytes(byte[] bytes) => LoadFromStream(new MemoryStream(bytes));

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            foreach (Assembly loaded in Default.Assemblies)
            {
                if (string.Equals(loaded.GetName().Name, assemblyName.Name, StringComparison.OrdinalIgnoreCase))
                    return loaded;
            }

            // 共享契约优先于包内副本：同一份契约在所有插件包里必须是同一个 Type。
            if (SharedContractHost.TryGetAssembly(assemblyName.Name, out Assembly? shared))
                return shared;

            if (assemblyName.Name != null && _assemblies.TryGetValue(assemblyName.Name, out byte[]? bytes))
                return LoadFromBytes(bytes);

            return null;
        }
    }
}
