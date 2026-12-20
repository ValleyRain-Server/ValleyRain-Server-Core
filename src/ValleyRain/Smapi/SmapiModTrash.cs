using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ValleyRain.Smapi
{
    /// <summary>One folder parked in <c>mods/.trash</c>, with the metadata written next to it.</summary>
    internal sealed class SmapiTrashEntry
    {
        public string Folder { get; init; } = "";
        public string Path { get; init; } = "";
        public string OriginalFolder { get; init; } = "";
        public string Name { get; init; } = "";
        public string ModId { get; init; } = "";
        public string Source { get; init; } = "";
        public string Reason { get; init; } = "";
        public DateTime TrashedAtUtc { get; init; }
        public long SizeBytes { get; init; }
    }

    /// <summary>
    /// Moves mod folders into <c>mods/.trash</c> and back. Each parked folder carries a
    /// <c>.trashinfo.json</c> marker so it can be restored or attributed after a restart.
    /// </summary>
    internal static class SmapiModTrash
    {
        private const string MarkerFile = ".trashinfo.json";
        private const string Category = "SMAPI";

        internal static string TrashRoot(string modsRoot, string trashName)
        {
            string root = Path.GetFullPath(modsRoot);
            string name = string.IsNullOrWhiteSpace(trashName) ? ".trash" : trashName.Trim();
            if (!IsSafeFolderName(name))
            {
                Log.Warn(Category, $"回收站目录名 '{trashName}' 无效，改用默认 .trash。");
                name = ".trash";
            }
            return Path.Combine(root, name);
        }

        private static bool IsSafeFolderName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return false;
            string value = name.Trim();
            if (value != name || value is "." or "..")
                return false;
            if (value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return false;
            if (value.Contains('/') || value.Contains('\\') || value.Contains(':'))
                return false;
            return string.Equals(Path.GetFileName(value), value, StringComparison.Ordinal);
        }

        private static bool TryResolveTrashEntry(string modsRoot, string trashName, string folder, out string path, out string error)
        {
            path = "";
            error = "";
            if (!IsSafeFolderName(folder))
            {
                error = "无效的回收站条目名。";
                return false;
            }
            string trash = Path.GetFullPath(TrashRoot(modsRoot, trashName));
            string candidate = Path.GetFullPath(Path.Combine(trash, folder));
            string prefix = trash.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                error = "回收站条目路径越界，已拒绝操作。";
                return false;
            }
            path = candidate;
            return true;
        }

        /// <summary>Move a folder under <c>mods/</c> into the trash; returns the relative path.</summary>
        internal static string Move(string modsRoot, string trashName, string directoryPath, string reason, string? name, string? modId, string? source)
        {
            string root = Path.GetFullPath(modsRoot);
            string sourcePath = Path.GetFullPath(directoryPath);
            if (!sourcePath.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("目标目录不在 mods/ 下，已拒绝移动。");

            string trash = TrashRoot(root, trashName);
            Directory.CreateDirectory(trash);

            string originalFolder = Path.GetFileName(sourcePath.TrimEnd(Path.DirectorySeparatorChar));
            string folder = originalFolder + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            string destination = Path.Combine(trash, folder);
            for (int suffix = 2; Directory.Exists(destination); suffix++)
                destination = Path.Combine(trash, folder + "-" + suffix);

            Directory.Move(sourcePath, destination);
            WriteMarker(destination, originalFolder, name, modId, source, reason);
            return Path.Combine(Path.GetFileName(trash), Path.GetFileName(destination));
        }

        internal static IReadOnlyList<SmapiTrashEntry> List(string modsRoot, string trashName)
        {
            var entries = new List<SmapiTrashEntry>();
            string trash = TrashRoot(modsRoot, trashName);
            if (!Directory.Exists(trash))
                return entries;

            foreach (string directory in Directory.GetDirectories(trash))
            {
                string folder = Path.GetFileName(directory);
                if (folder.StartsWith('.'))
                    continue;

                JsonNode? marker = ReadMarker(directory);
                entries.Add(new SmapiTrashEntry
                {
                    Folder = folder,
                    Path = directory,
                    OriginalFolder = SmapiModMarketApi.Text(marker?["originalFolder"]) ?? folder,
                    Name = SmapiModMarketApi.Text(marker?["name"]) ?? folder,
                    ModId = SmapiModMarketApi.Text(marker?["modId"]) ?? "",
                    Source = SmapiModMarketApi.Text(marker?["source"]) ?? "",
                    Reason = SmapiModMarketApi.Text(marker?["reason"]) ?? "",
                    TrashedAtUtc = ParseDate(SmapiModMarketApi.Text(marker?["trashedAtUtc"])),
                    SizeBytes = DirectorySize(directory)
                });
            }

            return entries.OrderByDescending(entry => entry.TrashedAtUtc).ToArray();
        }

        /// <summary>Restore one entry (matched by folder, original folder, name or mod id).</summary>
        internal static bool Restore(string modsRoot, string trashName, string idOrName, out string message)
        {
            message = "";
            string trash = TrashRoot(modsRoot, trashName);
            if (!Directory.Exists(trash))
            {
                message = "回收站是空的。";
                return false;
            }

            SmapiTrashEntry? entry = List(modsRoot, trashName).FirstOrDefault(candidate =>
                string.Equals(candidate.Folder, idOrName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(candidate.OriginalFolder, idOrName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(candidate.Name, idOrName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(candidate.ModId, idOrName, StringComparison.OrdinalIgnoreCase));
            if (entry == null)
            {
                message = $"回收站里没有找到 '{idOrName}'。";
                return false;
            }

            string targetName = IsSafeFolderName(entry.OriginalFolder) ? entry.OriginalFolder : entry.Folder;
            if (!IsSafeFolderName(targetName))
                targetName = "restored";
            string modsFull = Path.GetFullPath(modsRoot);
            string target = Path.GetFullPath(Path.Combine(modsFull, targetName));
            string modsPrefix = modsFull.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!target.StartsWith(modsPrefix, StringComparison.OrdinalIgnoreCase))
            {
                message = "还原目标路径越界，已拒绝操作。";
                return false;
            }
            for (int suffix = 2; Directory.Exists(target); suffix++)
                target = Path.GetFullPath(Path.Combine(modsFull, targetName + "-" + suffix));

            try
            {
                Directory.Move(entry.Path, target);
                TryDeleteFile(Path.Combine(target, MarkerFile));
                message = $"已从回收站还原到 mods/{Path.GetFileName(target)}；重启服务端后生效。";
                Log.Info(Category, message);
                return true;
            }
            catch (Exception ex)
            {
                message = $"还原失败：{ex.Message}";
                return false;
            }
        }

        /// <summary>Permanently delete one trash entry.</summary>
        internal static bool Delete(string modsRoot, string trashName, string folder, out string message)
        {
            if (!TryResolveTrashEntry(modsRoot, trashName, folder, out string path, out string pathError))
            {
                message = pathError;
                return false;
            }
            if (!Directory.Exists(path))
            {
                message = $"回收站里没有 '{folder}'。";
                return false;
            }

            try
            {
                Directory.Delete(path, recursive: true);
                message = $"已永久删除回收站条目 '{folder}'。";
                Log.Info(Category, message);
                return true;
            }
            catch (Exception ex)
            {
                message = $"删除失败：{ex.Message}";
                return false;
            }
        }

        /// <summary>Permanently delete every trash entry.</summary>
        internal static bool Clear(string modsRoot, string trashName, out string message, out int removed, out long freedBytes)
        {
            removed = 0;
            freedBytes = 0;
            string trash = TrashRoot(modsRoot, trashName);
            if (!Directory.Exists(trash))
            {
                message = "回收站是空的。";
                return true;
            }

            try
            {
                foreach (string directory in Directory.GetDirectories(trash))
                {
                    string folder = Path.GetFileName(directory);
                    if (folder.StartsWith('.'))
                        continue;

                    long size = DirectorySize(directory);
                    try
                    {
                        Directory.Delete(directory, recursive: true);
                        removed++;
                        freedBytes += size;
                    }
                    catch (Exception ex)
                    {
                        Log.Warn(Category, $"清空回收站时无法删除 '{folder}'：{ex.Message}");
                    }
                }

                message = removed == 0
                    ? "回收站是空的。"
                    : $"已清空回收站：删除 {removed} 项，释放 {FormatSize(freedBytes)}。";
                Log.Info(Category, message);
                return true;
            }
            catch (Exception ex)
            {
                message = $"清空回收站失败：{ex.Message}";
                return false;
            }
        }

        internal static long DirectorySize(string path)
        {
            try
            {
                long total = 0;
                foreach (string file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        total += new FileInfo(file).Length;
                    }
                    catch
                    {
                        // A file vanished mid-scan; ignore it.
                    }
                }
                return total;
            }
            catch
            {
                return 0;
            }
        }

        internal static string FormatSize(long bytes)
        {
            string[] units = { "B", "KB", "MB", "GB" };
            double value = bytes;
            int unit = 0;
            while (value >= 1024 && unit < units.Length - 1)
            {
                value /= 1024;
                unit++;
            }
            return unit == 0 ? $"{bytes} B" : $"{value:0.#} {units[unit]}";
        }

        private static void WriteMarker(string directory, string originalFolder, string? name, string? modId, string? source, string reason)
        {
            try
            {
                var marker = new JsonObject
                {
                    ["originalFolder"] = originalFolder,
                    ["name"] = name ?? originalFolder,
                    ["modId"] = modId ?? "",
                    ["source"] = source ?? "",
                    ["reason"] = reason,
                    ["trashedAtUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)
                };
                File.WriteAllText(Path.Combine(directory, MarkerFile), marker.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex)
            {
                Log.Warn(Category, $"写入回收站标记失败：{ex.Message}");
            }
        }

        private static JsonNode? ReadMarker(string directory)
        {
            try
            {
                string path = Path.Combine(directory, MarkerFile);
                return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) : null;
            }
            catch
            {
                return null;
            }
        }

        private static DateTime ParseDate(string? text) =>
            DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime value)
                ? value
                : DateTime.MinValue;

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
                // A leftover marker inside mods/ is harmless.
            }
        }
    }
}
