#pragma warning disable SYSLIB0050

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ValleyRain
{
    /// <summary>
    /// Background snapshot of every instance's status. Health probes run on this worker thread
    /// (in parallel) so the panel HTTP API and the TUI never block on a sleepy instance.
    /// </summary>
    internal static class PanelInstanceCache
    {
        private const int RefreshIntervalMs = 1000;

        private static readonly object Sync = new();
        private static readonly AutoResetEvent Wake = new(false);

        private static IReadOnlyList<PanelInstanceInfo> _instances = Array.Empty<PanelInstanceInfo>();
        private static Thread? _thread;
        private static volatile bool _running;
        private static int _generation;

        public static void Start()
        {
            lock (Sync)
            {
                if (_running)
                    return;
                _running = true;
                int generation = ++_generation;
                RefreshAll(generation);
                _thread = new Thread(() => Loop(generation))
                {
                    IsBackground = true,
                    Name = "PanelInstanceCache"
                };
                _thread.Start();
            }
        }

        public static void Stop()
        {
            Thread? thread;
            lock (Sync)
            {
                if (!_running)
                    return;
                _running = false;
                _generation++;
                thread = _thread;
                _thread = null;
            }
            Wake.Set();
            try { thread?.Join(3000); } catch { }
        }

        /// <summary>Requests an immediate refresh after a lifecycle action.</summary>
        public static void RefreshNow() => Wake.Set();

        public static IReadOnlyList<PanelInstanceInfo> Snapshot()
        {
            lock (Sync)
                return _instances;
        }

        private static void Loop(int generation)
        {
            while (_running)
            {
                // AutoResetEvent consumes exactly one signal; unlike Wait+Reset it cannot lose a
                // RefreshNow() call that arrives between Wait returning and Reset.
                Wake.WaitOne(RefreshIntervalMs);

                if (!_running)
                    break;
                try
                {
                    RefreshAll(generation);
                }
                catch
                {
                }
            }
        }

        private static void RefreshAll(int generation)
        {
            List<string> ids = InstanceStore.ListIds();
            var results = new PanelInstanceInfo[ids.Count];
            if (ids.Count > 0)
            {
                Parallel.For(0, ids.Count, new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Min(8, ids.Count)
                }, index =>
                {
                    try
                    {
                        results[index] = PanelHost.BuildInstanceInfo(ids[index]);
                    }
                    catch
                    {
                        results[index] = new PanelInstanceInfo
                        {
                            Id = ids[index],
                            Name = InstanceStore.DisplayName(ids[index])
                        };
                    }
                });
            }

            lock (Sync)
            {
                // A stopped/restarted cache must never let an older worker overwrite the new snapshot.
                if (generation == _generation && _running)
                    _instances = results;
            }
        }
    }
}
