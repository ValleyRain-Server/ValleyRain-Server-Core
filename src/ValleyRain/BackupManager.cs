using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;

namespace ValleyRain
{
    /// <summary>One zip snapshot under the backup directory.</summary>
    internal sealed class BackupEntry
    {
        public string FileName { get; init; } = "";
        public string FullPath { get; init; } = "";
        public long SizeBytes { get; init; }
        public DateTime ModifiedLocal { get; init; }
    }

    /// <summary>
    /// Zip snapshots of the active world under the saves directory, so a bad save can be rolled
    /// back without stopping the server. Only the simulation thread calls into this class.
    /// </summary>
    internal static class BackupManager
    {
        private static readonly object sync = new();
        private static bool startupHandled;
        private static long lastBackupMs;

        public static string ResolveBackupRoot()
        {
            string directory = ServerConfig.Current.Backup.Directory;
            if (string.IsNullOrWhiteSpace(directory))
                directory = "backups";

            return Path.IsPathRooted(directory)
                ? directory
                : Path.Combine(ServerConfig.Current.Paths.ResolveSavesRoot(), directory.Trim());
        }

        private static string ResolveWorldFolder()
        {
            if (!string.IsNullOrWhiteSpace(SaveManager.ActiveWorldFolder))
                return SaveManager.IsSafeSaveFolderName(SaveManager.ActiveWorldFolder)
                    ? SaveManager.ActiveWorldFolder
                    : "";

            string configured = ServerConfig.Current.Paths.WorldSave;
            if (string.IsNullOrWhiteSpace(configured) ||
                configured.Equals(SaveSelection.NewWorldChoice, StringComparison.OrdinalIgnoreCase))
            {
                return "";
            }

            return SaveManager.IsSafeSaveFolderName(configured) ? configured : "";
        }

        /// <summary>Runs on every simulation tick; handles the startup snapshot and the timer.</summary>
        public static void Tick(int onlinePlayers, long nowMs)
        {
            ServerConfig.BackupSection config = ServerConfig.Current.Backup;

            if (!startupHandled)
            {
                startupHandled = true;
                lastBackupMs = nowMs;
                if (config.Enabled && config.OnStartup)
                    RequestBackupAsync("启动");
                return;
            }

            if (!config.Enabled || config.IntervalMinutes <= 0)
                return;

            // Never snapshot with players online: the save folder is about to change and the
            // zip would capture a half-written save.
            if (onlinePlayers > 0)
            {
                lastBackupMs = nowMs;
                return;
            }

            if (nowMs - lastBackupMs < config.IntervalMinutes * 60_000L)
                return;

            lastBackupMs = nowMs;
            RequestBackupAsync("定时");
        }

        private static int _backgroundBackupPending;

        /// <summary>
        /// Saves on the simulation thread, then zips on the thread pool so a large world does
        /// not stall the tick loop.
        /// </summary>
        private static void RequestBackupAsync(string reason)
        {
            if (Interlocked.CompareExchange(ref _backgroundBackupPending, 1, 0) != 0)
                return;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    bool saved;
                    try
                    {
                        saved = RemoteApi.RunOnMainThread(() => SaveManager.WriteWorldSave(), 120000);
                    }
                    catch (TimeoutException)
                    {
                        Log.Warn("Backup", "等待主线程保存超时，本次自动备份已跳过。");
                        return;
                    }

                    if (!saved)
                    {
                        Log.Warn("Backup", "自动备份前的保存失败，本次已跳过。");
                        return;
                    }

                    BackupNow(reason);
                }
                catch (Exception ex)
                {
                    Log.Warn("Backup", $"自动备份失败：{ex.Message}");
                }
                finally
                {
                    Interlocked.Exchange(ref _backgroundBackupPending, 0);
                }
            });
        }

        /// <summary>
        /// Zips the save that was just written, on a worker thread and without asking the simulation
        /// thread for another save. Used after the overnight save.
        /// </summary>
        public static void QueueBackupAfterSave(string reason)
        {
            if (!ServerConfig.Current.Backup.Enabled)
                return;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    BackupNow(reason);
                }
                catch (Exception ex)
                {
                    Log.Warn("Backup", $"自动备份失败：{ex.Message}");
                }
            });
        }

        public static bool BackupNow(string reason)
        {
            lock (sync)
            {
                ServerConfig.BackupSection config = ServerConfig.Current.Backup;
                string world = ResolveWorldFolder();
                if (world.Length == 0)
                {
                    Log.Warn("Backup", "无法备份：当前世界尚未确定。");
                    return false;
                }

                string source = Path.Combine(ServerConfig.Current.Paths.ResolveSavesRoot(), world);
                if (!Directory.Exists(source))
                {
                    Log.Warn("Backup", $"无法备份：找不到世界目录 {source}。");
                    return false;
                }

                string root = ResolveBackupRoot();
                Directory.CreateDirectory(root);

                // Include milliseconds and a collision suffix; write to a unique temp file first and
                // only delete that temp on failure so a concurrent/failed backup never removes an
                // existing valid zip.
                string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
                string target = Path.Combine(root, $"{world}_{stamp}.zip");
                for (int suffix = 2; File.Exists(target); suffix++)
                    target = Path.Combine(root, $"{world}_{stamp}-{suffix}.zip");
                string temp = target + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";

                var watch = Stopwatch.StartNew();
                string snapshotDir = Path.Combine(
                    Path.GetTempPath(), "valleyrain-backup-" + Guid.NewGuid().ToString("N"));
                try
                {
                    // Wait for any async save commit, then copy the save folder while the
                    // committer is paused so the zip always sees a consistent snapshot.
                    if (!SaveManager.FlushPendingCommits(TimeSpan.FromSeconds(30)))
                        Log.Warn("Backup", "等待异步存档提交超时，将按当前磁盘状态创建快照。");

                    SaveManager.RunWithSaveLock(() => CopyDirectorySnapshot(source, snapshotDir));

                    ZipFile.CreateFromDirectory(snapshotDir, temp, CompressionLevel.Optimal, includeBaseDirectory: false);
                    File.Move(temp, target, overwrite: false);
                }
                catch (Exception ex)
                {
                    Log.Error("Backup", $"备份失败：{ex.Message}");
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                    return false;
                }
                finally
                {
                    try
                    {
                        if (Directory.Exists(snapshotDir))
                            Directory.Delete(snapshotDir, recursive: true);
                    }
                    catch
                    {
                    }
                }

                Prune(root, world, Math.Max(1, config.Keep));
                long size = 0;
                try { size = new FileInfo(target).Length; } catch { }

                Log.Info("Backup",
                    $"已备份世界 '{world}'（{reason}）：{target}（{size / 1024.0 / 1024.0:F1} MB，{watch.ElapsedMilliseconds} ms）。");
                return true;
            }
        }

        /// <summary>Lists backup snapshots, newest first (filtered to the active world when known).</summary>
        public static IReadOnlyList<BackupEntry> ListBackups()
        {
            string root = ResolveBackupRoot();
            if (!Directory.Exists(root))
                return Array.Empty<BackupEntry>();

            string world = ResolveWorldFolder();
            return new DirectoryInfo(root)
                .GetFiles("*.zip")
                .Where(file => world.Length == 0 || file.Name.StartsWith(world + "_", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .Select(file => new BackupEntry
                {
                    FileName = file.Name,
                    FullPath = file.FullName,
                    SizeBytes = file.Length,
                    ModifiedLocal = file.LastWriteTime
                })
                .ToArray();
        }

        /// <summary>Reads every entry fully so a truncated or corrupt snapshot is detected.</summary>
        public static bool Verify(string fileName, out string message)
        {
            lock (sync)
                return VerifyCore(fileName, out message);
        }

        private static bool VerifyCore(string fileName, out string message)
        {
            string? path = ResolveBackupPath(fileName);
            if (path == null)
            {
                message = $"找不到备份文件 '{fileName}'。";
                return false;
            }

            return VerifyPathCore(path, out message);
        }

        /// <summary>Verifies a snapshot by full path, so callers can resolve it under a scope and read it without holding instance locks.</summary>
        internal static bool VerifyPath(string? path, out string message)
        {
            lock (sync)
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    message = "找不到备份文件。";
                    return false;
                }
                return VerifyPathCore(path!, out message);
            }
        }

        private static bool VerifyPathCore(string path, out string message)
        {
            try
            {
                using ZipArchive archive = ZipFile.OpenRead(path);
                long total = 0;
                var buffer = new byte[64 * 1024];
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    if (entry.FullName.EndsWith("/", StringComparison.Ordinal))
                        continue;
                    using Stream stream = entry.Open();
                    int read;
                    while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                        total += read;
                }

                message = $"备份校验通过：{Path.GetFileName(path)}，{archive.Entries.Count} 个条目，{total / 1024.0 / 1024.0:F1} MB。";
                return true;
            }
            catch (Exception ex)
            {
                message = $"备份校验失败：{ex.Message}";
                return false;
            }
        }

        /// <summary>
        /// Extracts a snapshot into a <em>new</em> world folder (<c>&lt;world&gt;_restored_&lt;时间&gt;</c>)
        /// so the running world is never overwritten. The save data file inside the archive is
        /// renamed to match the new folder, because the server loads <c>&lt;folder&gt;/&lt;folder&gt;</c>.
        /// Returns the new folder name, or null on failure.
        /// </summary>
        public static string? RestoreToNewWorld(string fileName, out string message)
        {
            lock (sync)
                return RestoreToNewWorldCore(fileName, out message);
        }

        private static string? RestoreToNewWorldCore(string fileName, out string message)
        {
            string? path = ResolveBackupPath(fileName);
            if (path == null)
            {
                message = $"找不到备份文件 '{fileName}'。";
                return null;
            }

            string world = ResolveWorldFolder();
            if (world.Length == 0)
                world = "world";

            string savesRoot = ServerConfig.Current.Paths.ResolveSavesRoot();
            return RestoreToNewWorldAt(path, world, savesRoot, out message);
        }

        /// <summary>
        /// Extracts a resolved snapshot into a new world folder under <paramref name="savesRoot"/>.
        /// Callers that already resolved paths can run the heavy extraction outside instance locks.
        /// </summary>
        internal static string? RestoreToNewWorldAt(string? path, string world, string savesRoot, out string message)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                message = "找不到备份文件。";
                return null;
            }

            if (world.Length == 0 || !SaveManager.IsSafeSaveFolderName(world))
                world = "world";

            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            string targetName = $"{world}_restored_{stamp}";
            for (int suffix = 2; Directory.Exists(Path.Combine(savesRoot, targetName)); suffix++)
                targetName = $"{world}_restored_{stamp}-{suffix}";
            string targetDir = Path.Combine(savesRoot, targetName);

            try
            {
                // Bound extraction before touching disk so a malicious/corrupt zip cannot fill it.
                using (ZipArchive probe = ZipFile.OpenRead(path))
                {
                    const int maxEntries = 50_000;
                    const long maxTotalBytes = 4L * 1024 * 1024 * 1024;
                    if (probe.Entries.Count > maxEntries)
                        throw new InvalidDataException($"备份条目数过多（{probe.Entries.Count}）。");
                    long totalBytes = 0;
                    foreach (ZipArchiveEntry entry in probe.Entries)
                    {
                        totalBytes += entry.Length;
                        if (totalBytes > maxTotalBytes)
                            throw new InvalidDataException("备份解压大小超过 4GB 限制。");
                    }
                }

                Directory.CreateDirectory(targetDir);
                ZipFile.ExtractToDirectory(path, targetDir, overwriteFiles: true);
                NormalizeRestoredSave(targetDir, targetName);
                message = targetName;
                Log.Info("Backup", $"已从备份 {Path.GetFileName(path)} 恢复到新世界目录 {targetDir}。");
                return targetDir;
            }
            catch (Exception ex)
            {
                try { if (Directory.Exists(targetDir)) Directory.Delete(targetDir, true); } catch { }
                message = $"恢复失败：{ex.Message}";
                Log.Error("Backup", $"恢复备份失败：{ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Archives store <c>&lt;original-folder&gt;</c> + <c>SaveGameInfo</c> at the root. The server
        /// only loads <c>&lt;folder&gt;/&lt;folder&gt;</c>, so rename the data file and keep both files
        /// at the root of the restored folder (handles archives with a nested base directory too).
        /// </summary>
        private static void NormalizeRestoredSave(string targetDir, string targetName)
        {
            string expected = Path.Combine(targetDir, targetName);
            if (File.Exists(expected) || File.Exists(expected + ".xml"))
                return;

            string[] files = Directory.GetFiles(targetDir, "*", SearchOption.AllDirectories);
            string? dataFile = files
                .Where(file => !IsSaveInfoFile(file))
                .OrderByDescending(file => new FileInfo(file).Length)
                .FirstOrDefault();
            if (dataFile == null)
                throw new InvalidOperationException("备份包中没有找到存档数据文件。");

            foreach (string file in files)
            {
                if (!IsSaveInfoFile(file))
                    continue;
                string destination = Path.Combine(targetDir, Path.GetFileName(file));
                if (!string.Equals(Path.GetFullPath(file), Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
                    File.Move(file, destination, overwrite: true);
            }

            bool xml = dataFile.EndsWith(".xml", StringComparison.OrdinalIgnoreCase);
            string target = xml ? expected + ".xml" : expected;
            if (!string.Equals(Path.GetFullPath(dataFile), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
                File.Move(dataFile, target, overwrite: true);
        }

        private static bool IsSaveInfoFile(string path)
        {
            string name = Path.GetFileName(path);
            return name.Equals("SaveGameInfo", StringComparison.OrdinalIgnoreCase)
                   || name.Equals("SaveGameInfo.xml", StringComparison.OrdinalIgnoreCase);
        }

        private static string? ResolveBackupPath(string fileName)
        {
            string root = Path.GetFullPath(ResolveBackupRoot());
            if (!Directory.Exists(root) || string.IsNullOrWhiteSpace(fileName))
                return null;

            // Strip any directory component so "..\\..\\x.zip" cannot escape the backup root.
            string name = Path.GetFileName(fileName.Trim());
            if (name.Length == 0)
                return null;

            string exact = Path.Combine(root, name);
            if (File.Exists(exact))
                return exact;

            string withZip = Path.Combine(root, name + ".zip");
            if (File.Exists(withZip))
                return withZip;

            // No fuzzy substring fallback: a partial name must not silently select another world's backup.
            return null;
        }

        /// <summary>Resolves a backup name to its full path for download, or null when it does not exist.</summary>
        public static string? ResolveBackupFile(string fileName) => ResolveBackupPath(fileName);

        private static void CopyDirectorySnapshot(string source, string target)
        {
            Directory.CreateDirectory(target);
            foreach (string file in Directory.GetFiles(source))
            {
                string name = Path.GetFileName(file);
                // Skip staged temp files from an in-progress save (…tmp-<guid>).
                if (name.Contains(".tmp-", StringComparison.OrdinalIgnoreCase))
                    continue;
                File.Copy(file, Path.Combine(target, name), overwrite: true);
            }
            foreach (string directory in Directory.GetDirectories(source))
            {
                string name = Path.GetFileName(directory);
                if (name.Contains(".tmp-", StringComparison.OrdinalIgnoreCase))
                    continue;
                CopyDirectorySnapshot(directory, Path.Combine(target, name));
            }
        }

        private static void Prune(string root, string world, int keep)
        {
            try
            {
                foreach (FileInfo file in new DirectoryInfo(root)
                             .GetFiles($"{world}_*.zip")
                             .Where(file => file.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                             .OrderByDescending(file => file.LastWriteTimeUtc)
                             .Skip(keep))
                {
                    file.Delete();
                }
            }
            catch (Exception ex)
            {
                Log.Warn("Backup", $"清理旧备份失败：{ex.Message}");
            }
        }
    }
}
