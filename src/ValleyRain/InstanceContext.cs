#pragma warning disable SYSLIB0050

using System;
using System.Collections.Generic;
using System.IO;

namespace ValleyRain
{
    /// <summary>
    /// Resolves per-instance vs shared program paths. A server process runs one instance under
    /// <c>instances/&lt;id&gt;/</c>; the executable directory holds shared assets (Content, webui,
    /// frp binaries) and the <c>instances/</c> root managed by the panel.
    /// </summary>
    internal static class InstanceContext
    {
        /// <summary>Program directory (beside the executable): shared Content, webui and tools.</summary>
        public static string SharedRoot { get; } = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory);

        private static string _root = SharedRoot;
        private static string _id = "default";
        private static string _name = "默认实例";
        private static bool _isInitialized;

        [ThreadStatic]
        private static List<SavedState>? _scopeStack;

        /// <summary>True while the current thread is serving an offline panel instance scope.</summary>
        internal static bool IsThreadScoped => _scopeStack is { Count: > 0 };

        private static SavedState CurrentState =>
            _scopeStack is { Count: > 0 } ? _scopeStack[^1] : new SavedState(_id, _name, _root, _isInitialized);

        /// <summary>Instance folder; equals <see cref="SharedRoot"/> until initialization completes.</summary>
        public static string Root => CurrentState.Root;

        /// <summary>Instance id (folder name under <c>instances/</c>).</summary>
        public static string Id => CurrentState.Id;

        /// <summary>Display name shown by the panel and logs.</summary>
        public static string Name => CurrentState.Name;

        public static bool IsInitialized => CurrentState.IsInitialized;

        public static void Initialize(string id, string name, string root)
        {
            string resolvedId = string.IsNullOrWhiteSpace(id) ? "default" : id.Trim();
            var state = new SavedState(
                resolvedId,
                string.IsNullOrWhiteSpace(name) ? resolvedId : name.Trim(),
                Path.GetFullPath(root),
                true);

            if (_scopeStack is { Count: > 0 })
            {
                _scopeStack[^1] = state;
            }
            else
            {
                _id = state.Id;
                _name = state.Name;
                _root = state.Root;
                _isInitialized = true;
            }
        }

        public readonly record struct SavedState(string Id, string Name, string Root, bool IsInitialized);

        /// <summary>Captures the current instance state so tools can temporarily scope file operations.</summary>
        public static SavedState Capture() => CurrentState;

        public static void Restore(SavedState state)
        {
            if (_scopeStack is { Count: > 0 })
            {
                _scopeStack[^1] = state;
                return;
            }
            _id = state.Id;
            _name = state.Name;
            _root = state.Root;
            _isInitialized = state.IsInitialized;
        }

        /// <summary>
        /// Pushes a thread-local instance scope so concurrent offline panel requests for
        /// different instances never clobber each other's paths.
        /// </summary>
        internal static void PushScope()
        {
            _scopeStack ??= new List<SavedState>();
            _scopeStack.Add(CurrentState);
        }

        internal static void PopScope()
        {
            if (_scopeStack is { Count: > 0 })
                _scopeStack.RemoveAt(_scopeStack.Count - 1);
        }

        /// <summary>Resolves a path relative to the current instance root.</summary>
        public static string Resolve(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return Root;
            return Path.IsPathRooted(path) ? Path.GetFullPath(path) : Path.GetFullPath(Path.Combine(Root, path));
        }

        /// <summary>Resolves a path relative to the shared program directory.</summary>
        public static string ResolveShared(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return SharedRoot;
            return Path.IsPathRooted(path) ? Path.GetFullPath(path) : Path.GetFullPath(Path.Combine(SharedRoot, path));
        }
    }
}
