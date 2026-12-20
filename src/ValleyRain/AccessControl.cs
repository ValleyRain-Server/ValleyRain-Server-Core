#pragma warning disable SYSLIB0050

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace ValleyRain
{
    /// <summary>
    /// Whitelist, mute list and AFK tracking. Only the simulation thread mutates the
    /// activity table; the mute list is persisted to <c>muted.json</c>.
    /// </summary>
    internal static class AccessControl
    {
        private sealed class MuteFile
        {
            public List<string> Muted { get; set; } = new();
        }

        private static readonly object Sync = new();
        private static readonly Dictionary<long, long> LastActivityMs = new();
        private static readonly HashSet<string> Muted = new(StringComparer.OrdinalIgnoreCase);
        private static bool _loaded;

        public static string MutedPath =>
            InstanceContext.Resolve("muted.json");

        public static IReadOnlyList<string> MutedEntries
        {
            get
            {
                EnsureLoaded();
                lock (Sync)
                    return Muted.OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray();
            }
        }

        public static bool IsWhitelisted(long farmerId, string farmerName)
        {
            ServerConfig.AccessSection access = ServerConfig.Current.Access;
            if (!access.WhitelistEnabled)
                return true;

            return access.Whitelist.Any(entry =>
                entry.Equals(farmerId.ToString(), StringComparison.OrdinalIgnoreCase) ||
                entry.Equals(farmerName, StringComparison.OrdinalIgnoreCase));
        }

        public static void OnJoin(long farmerId)
        {
            if (farmerId != 0)
                LastActivityMs[farmerId] = Environment.TickCount64;
        }

        public static void OnLeave(long farmerId)
        {
            LastActivityMs.Remove(farmerId);
        }

        public static void NotifyActivity(long farmerId)
        {
            if (farmerId != 0)
                LastActivityMs[farmerId] = Environment.TickCount64;
        }

        /// <summary>Kicks players whose last activity is older than the configured AFK timeout.</summary>
        public static void Tick(HeadlessGameServer server, long nowMs)
        {
            int timeoutMinutes = ServerConfig.Current.Access.AfkTimeoutMinutes;
            if (timeoutMinutes <= 0)
                return;

            // OnJoin/NotifyActivity record Environment.TickCount64, so compare against the same
            // monotonic clock; the caller's Stopwatch-based elapsed time uses a different epoch.
            long now = Environment.TickCount64;
            long timeoutMs = timeoutMinutes * 60_000L;
            long[] stale;
            lock (Sync)
            {
                stale = LastActivityMs
                    .Where(pair => now - pair.Value >= timeoutMs)
                    .Select(pair => pair.Key)
                    .ToArray();
                foreach (long farmerId in stale)
                    LastActivityMs.Remove(farmerId);
            }

            foreach (long farmerId in stale)
            {
                Log.Info("Access", $"Kicking AFK farmhand {farmerId} after {timeoutMinutes} minute(s).");
                try
                {
                    string message = ServerConfig.Current.Access.AfkKickMessage;
                    if (!string.IsNullOrWhiteSpace(message))
                        ServerChat.SendTo(farmerId, message);
                }
                catch
                {
                }

                try
                {
                    server.kick(farmerId);
                }
                catch (Exception ex)
                {
                    Log.Warn("Access", $"AFK kick failed for {farmerId}: {ex.Message}");
                }
            }
        }

        public static bool IsMuted(long farmerId, string farmerName)
        {
            EnsureLoaded();
            lock (Sync)
            {
                return Muted.Contains(farmerId.ToString()) ||
                       (!string.IsNullOrWhiteSpace(farmerName) && Muted.Contains(farmerName));
            }
        }

        public static bool Mute(string identifier)
        {
            if (string.IsNullOrWhiteSpace(identifier))
                return false;

            EnsureLoaded();
            lock (Sync)
            {
                if (!Muted.Add(identifier.Trim()))
                    return false;
                SaveLocked();
            }
            return true;
        }

        public static bool Unmute(string identifier)
        {
            if (string.IsNullOrWhiteSpace(identifier))
                return false;

            EnsureLoaded();
            lock (Sync)
            {
                if (!Muted.Remove(identifier.Trim()))
                    return false;
                SaveLocked();
            }
            return true;
        }

        private static void EnsureLoaded()
        {
            if (_loaded)
                return;

            lock (Sync)
            {
                if (_loaded)
                    return;
                _loaded = true;
                try
                {
                    if (!File.Exists(MutedPath))
                        return;

                    MuteFile? loaded = JsonSerializer.Deserialize<MuteFile>(
                        File.ReadAllText(MutedPath),
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (loaded?.Muted != null)
                    {
                        foreach (string value in loaded.Muted)
                        {
                            if (!string.IsNullOrWhiteSpace(value))
                                Muted.Add(value.Trim());
                        }
                    }
                }
                catch (Exception ex)
                {
                    CorruptFileGuard.Quarantine(MutedPath, ex);
                }
            }
        }

        private static void SaveLocked()
        {
            try
            {
                var model = new MuteFile { Muted = Muted.OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToList() };
                File.WriteAllText(MutedPath, JsonSerializer.Serialize(model, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex)
            {
                Log.Warn("Access", $"Could not write {MutedPath}: {ex.Message}");
            }
        }
    }
}
