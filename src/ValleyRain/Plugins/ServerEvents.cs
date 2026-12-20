#pragma warning disable SYSLIB0050

using System;
using System.Collections.Generic;

namespace ValleyRain
{
    public sealed class ServerStartedEventArgs
    {
        public int Port { get; init; }
        public string WorldFolder { get; init; } = "";
    }

    public sealed class ServerStoppingEventArgs
    {
        /// <summary>Why the server is stopping, e.g. <c>the stop command (Host)</c>.</summary>
        public string Reason { get; init; } = "";
    }

    /// <summary>Raised after the world is loaded and plugins have been initialized.</summary>
    public sealed class SaveLoadedEventArgs
    {
        public string WorldFolder { get; init; } = "";
        public string FarmName { get; init; } = "";
    }

    public class PluginLifecycleEventArgs
    {
        public string PluginName { get; init; } = "";
        public string Version { get; init; } = "";
        public string PackageName { get; init; } = "";
    }

    public sealed class PluginLoadedEventArgs : PluginLifecycleEventArgs { }
    public sealed class PluginEnabledEventArgs : PluginLifecycleEventArgs { }
    public sealed class PluginUnloadedEventArgs : PluginLifecycleEventArgs { }

    public sealed class PluginDisabledEventArgs : PluginLifecycleEventArgs
    {
        public string Reason { get; init; } = "";
    }

    /// <summary>Raised after a farmhand is approved but before it enters the world.</summary>
    public sealed class PlayerJoiningEventArgs : ICancellableEvent
    {
        public string PlayerName { get; init; } = "";
        public long PlayerId { get; init; }

        /// <summary>Remote IP address of the joining connection, when known.</summary>
        public string Address { get; init; } = "";

        /// <summary>Set to true to reject the join.</summary>
        public bool Cancel { get; set; }

        /// <summary>Optional chat line sent to the player when the join is rejected.</summary>
        public string? CancelMessage { get; set; }
    }

    public sealed class PlayerEventArgs
    {
        public string PlayerName { get; init; } = "";
        public long PlayerId { get; init; }

        /// <summary>Remote IP address of the connection, when known.</summary>
        public string Address { get; init; } = "";

        /// <summary>Why the farmhand left (for example <c>disconnect</c> or <c>kicked</c>).</summary>
        public string Reason { get; init; } = "";
    }

    /// <summary>Low-level observation of one incoming multiplayer packet.</summary>
    public sealed class PacketReceivedEventArgs
    {
        public int MessageType { get; init; }
        public long FarmerId { get; init; }
        public string Address { get; init; } = "";
        public int PayloadBytes { get; init; }
    }

    public sealed class ChatMessageEventArgs : ICancellableEvent
    {
        public string PlayerName { get; init; } = "";
        public long PlayerId { get; init; }
        public string Message { get; init; } = "";

        /// <summary>Set to true to stop the server from relaying this message.</summary>
        public bool Cancel { get; set; }
    }

    public sealed class DayStartedEventArgs
    {
        public int Year { get; init; }
        public string Season { get; init; } = "";
        public int DayOfMonth { get; init; }
    }

    /// <summary>Raised right before the night rollover (<c>OvernightCoordinator</c>).</summary>
    public sealed class DayEndingEventArgs
    {
        public int Year { get; init; }
        public string Season { get; init; } = "";
        public int DayOfMonth { get; init; }

        /// <summary>True when the day was skipped with a command instead of a sleep vote.</summary>
        public bool Forced { get; init; }
    }

    public sealed class SavingEventArgs
    {
        public string SavePath { get; init; } = "";
    }

    /// <summary>Raised when a festival's main event begins on the server.</summary>
    public sealed class FestivalEventArgs
    {
        public string FestivalName { get; init; } = "";
        public string Location { get; init; } = "";
        public int StartTime { get; init; }
    }

    public sealed class SavedEventArgs
    {
        public string SavePath { get; init; } = "";
        public bool Success { get; set; } = true;
    }

    public sealed class TimeChangedEventArgs
    {
        /// <summary>New in-game time in HHMM form.</summary>
        public int TimeOfDay { get; init; }
        public int Year { get; init; }
        public string Season { get; init; } = "";
        public int DayOfMonth { get; init; }
    }

    /// <summary>Raised when a farmhand walks onto a different map.</summary>
    public sealed class PlayerLocationChangedEventArgs
    {
        public string PlayerName { get; init; } = "";
        public long PlayerId { get; init; }
        public string FromLocation { get; init; } = "";
        public string ToLocation { get; init; } = "";
        public int TileX { get; init; }
        public int TileY { get; init; }
    }

    /// <summary>Raised after the server teleports a farmhand (plugin API or server command).</summary>
    public sealed class PlayerWarpedEventArgs
    {
        public string PlayerName { get; init; } = "";
        public long PlayerId { get; init; }
        public string FromLocation { get; init; } = "";
        public string ToLocation { get; init; } = "";
        public int TileX { get; init; }
        public int TileY { get; init; }
    }

    /// <summary>Raised once the shared team wallet changes.</summary>
    public sealed class MoneyChangedEventArgs
    {
        public int OldMoney { get; init; }
        public int NewMoney { get; init; }
        public int Delta => NewMoney - OldMoney;
    }

    /// <summary>Raised before an in-game <c>/</c> command runs; set <see cref="Cancel"/> to block it.</summary>
    public sealed class CommandEventArgs : ICancellableEvent
    {
        public string PlayerName { get; init; } = "";
        public long PlayerId { get; init; }
        public string Command { get; init; } = "";
        public string ArgumentsText { get; init; } = "";
        public string RawLine { get; init; } = "";
        public bool Cancel { get; set; }

        /// <summary>Optional message sent to the player when the command is cancelled.</summary>
        public string? CancelMessage { get; set; }

        /// <summary>Set by the host on <see cref="ServerEvents.CommandExecuted"/>.</summary>
        public bool Succeeded { get; set; }
    }

    public sealed class PlayerHealthChangedEventArgs
    {
        public string PlayerName { get; init; } = "";
        public long PlayerId { get; init; }
        public int OldHealth { get; init; }
        public int NewHealth { get; init; }
        public int OldStamina { get; init; }
        public int NewStamina { get; init; }
        public bool OldExhausted { get; init; }
        public bool NewExhausted { get; init; }
    }

    /// <summary>One item stack delta inside <see cref="PlayerInventoryChangedEventArgs"/>.</summary>
    public sealed class InventoryStackChange
    {
        public string ItemId { get; init; } = "";
        public string QualifiedId { get; init; } = "";
        public string Name { get; init; } = "";
        public int Delta { get; init; }
    }

    public sealed class PlayerInventoryChangedEventArgs
    {
        public string PlayerName { get; init; } = "";
        public long PlayerId { get; init; }
        public IReadOnlyList<InventoryStackChange> Changes { get; init; } = Array.Empty<InventoryStackChange>();
    }

    public sealed class PlayerSkillLevelChangedEventArgs
    {
        public string PlayerName { get; init; } = "";
        public long PlayerId { get; init; }

        /// <summary><c>farming</c>, <c>mining</c>, <c>foraging</c>, <c>fishing</c>, <c>combat</c> or <c>luck</c>.</summary>
        public string Skill { get; init; } = "";
        public int OldLevel { get; init; }
        public int NewLevel { get; init; }
    }

    public sealed class BuffsChangedEventArgs
    {
        public string PlayerName { get; init; } = "";
        public long PlayerId { get; init; }
        public IReadOnlyList<string> Added { get; init; } = Array.Empty<string>();
        public IReadOnlyList<string> Removed { get; init; } = Array.Empty<string>();
    }

    public sealed class QuestCompletedEventArgs
    {
        public string PlayerName { get; init; } = "";
        public long PlayerId { get; init; }
        public string QuestId { get; init; } = "";
        public string Title { get; init; } = "";
        public int MoneyReward { get; init; }
    }

    public sealed class MachineReadyEventArgs
    {
        public string Location { get; init; } = "";
        public int TileX { get; init; }
        public int TileY { get; init; }
        public string ItemId { get; init; } = "";
        public string ItemName { get; init; } = "";
    }

    public sealed class BuildingCompletedEventArgs
    {
        public string Location { get; init; } = "";
        public string BuildingType { get; init; } = "";
        public int TileX { get; init; }
        public int TileY { get; init; }
    }

    public sealed class ItemPickedUpEventArgs
    {
        public string PlayerName { get; init; } = "";
        public long PlayerId { get; init; }
        public string QualifiedItemId { get; init; } = "";
        public string ItemName { get; init; } = "";
        public int Count { get; init; }
        public string Location { get; init; } = "";
    }

    public sealed class BuildingPlacedEventArgs
    {
        public string Location { get; init; } = "";
        public string BuildingType { get; init; } = "";
        public int TileX { get; init; }
        public int TileY { get; init; }
    }

    public sealed class BuildingDemolishedEventArgs
    {
        public string Location { get; init; } = "";
        public string BuildingType { get; init; } = "";
        public int TileX { get; init; }
        public int TileY { get; init; }
    }

    public sealed class PlayerDiedEventArgs
    {
        public string PlayerName { get; init; } = "";
        public long PlayerId { get; init; }
        public string Location { get; init; } = "";
    }

    public sealed class MineLevelChangedEventArgs
    {
        public string PlayerName { get; init; } = "";
        public long PlayerId { get; init; }
        public int PreviousLevel { get; init; }
        public int CurrentLevel { get; init; }
    }

    public sealed class FriendshipChangedEventArgs
    {
        public string PlayerName { get; init; } = "";
        public long PlayerId { get; init; }
        public string NpcName { get; init; } = "";
        public int PreviousPoints { get; init; }
        public int CurrentPoints { get; init; }
    }

    public sealed class PlayerMovedEventArgs
    {
        public string PlayerName { get; init; } = "";
        public long PlayerId { get; init; }
        public string FromLocation { get; init; } = "";
        public string ToLocation { get; init; } = "";
        public int FromTileX { get; init; }
        public int FromTileY { get; init; }
        public int ToTileX { get; init; }
        public int ToTileY { get; init; }
    }

    /// <summary>Raised when a client opens a chest; cancellable for best-effort lock enforcement.</summary>
    public sealed class ContainerOpenAttemptEventArgs : ICancellableEvent
    {
        public string PlayerName { get; init; } = "";
        public long PlayerId { get; init; }
        public string Location { get; init; } = "";
        public int TileX { get; init; }
        public int TileY { get; init; }
        public bool Cancel { get; set; }
        public string? CancelMessage { get; set; }
    }

    public sealed class PlayerPassedOutEventArgs
    {
        public string PlayerName { get; init; } = "";
        public long PlayerId { get; init; }
        public string Location { get; init; } = "";
        public int TileX { get; init; }
        public int TileY { get; init; }
    }

    public sealed class FestivalEndedEventArgs
    {
        public string FestivalName { get; init; } = "";
        public string Location { get; init; } = "";
    }

    /// <summary>
    /// Server-wide event bus. Plugins subscribe in <see cref="IValleyPlugin.Initialize"/>.
    /// Every handler invocation is isolated: one failing plugin never breaks the server
    /// or other plugins.
    /// </summary>
    public static class ServerEvents
    {
        public static event Action<ServerStartedEventArgs>? ServerStarted;
        public static event Action<SaveLoadedEventArgs>? SaveLoaded;
        public static event Action<ServerStoppingEventArgs>? ServerStopping;
        public static event Action<PlayerJoiningEventArgs>? PlayerJoining;
        public static event Action<PlayerEventArgs>? PlayerJoined;
        public static event Action<PlayerEventArgs>? PlayerLeft;
        public static event Action<ChatMessageEventArgs>? ChatMessage;
        public static event Action<DayStartedEventArgs>? DayStarted;
        public static event Action<DayEndingEventArgs>? DayEnding;
        public static event Action<SavingEventArgs>? Saving;
        public static event Action<SavedEventArgs>? Saved;
        public static event Action<TimeChangedEventArgs>? TimeChanged;
        public static event Action<CommandEventArgs>? CommandExecuting;
        public static event Action<CommandEventArgs>? CommandExecuted;
        public static event Action<FestivalEventArgs>? FestivalStarted;
        public static event Action<PlayerLocationChangedEventArgs>? PlayerLocationChanged;
        public static event Action<PlayerWarpedEventArgs>? PlayerWarped;
        public static event Action<MoneyChangedEventArgs>? MoneyChanged;
        public static event Action<PlayerHealthChangedEventArgs>? PlayerHealthChanged;
        public static event Action<PlayerInventoryChangedEventArgs>? PlayerInventoryChanged;
        public static event Action<PlayerSkillLevelChangedEventArgs>? PlayerSkillLevelChanged;
        public static event Action<BuffsChangedEventArgs>? BuffsChanged;
        public static event Action<QuestCompletedEventArgs>? QuestCompleted;
        public static event Action<MachineReadyEventArgs>? MachineReady;
        public static event Action<BuildingCompletedEventArgs>? BuildingCompleted;
        public static event Action<PlayerPassedOutEventArgs>? PlayerPassedOut;
        public static event Action<FestivalEndedEventArgs>? FestivalEnded;
        public static event Action<ItemPickedUpEventArgs>? ItemPickedUp;
        public static event Action<BuildingPlacedEventArgs>? BuildingPlaced;
        public static event Action<BuildingDemolishedEventArgs>? BuildingDemolished;
        public static event Action<PlayerDiedEventArgs>? PlayerDied;
        public static event Action<MineLevelChangedEventArgs>? MineLevelChanged;
        public static event Action<FriendshipChangedEventArgs>? FriendshipChanged;
        public static event Action<PluginLoadedEventArgs>? PluginLoaded;
        public static event Action<PluginEnabledEventArgs>? PluginEnabled;
        public static event Action<PluginDisabledEventArgs>? PluginDisabled;
        public static event Action<PluginUnloadedEventArgs>? PluginUnloaded;
        public static event Action<PlayerMovedEventArgs>? PlayerMoved;
        public static event Action<ContainerOpenAttemptEventArgs>? ContainerOpenAttempt;
        public static event Action<PacketReceivedEventArgs>? PacketReceived;

        internal static void RaiseServerStarted(ServerStartedEventArgs args) => Invoke(ServerStarted, args, nameof(ServerStarted));
        internal static void RaiseSaveLoaded(SaveLoadedEventArgs args) => Invoke(SaveLoaded, args, nameof(SaveLoaded));
        internal static void RaiseServerStopping(ServerStoppingEventArgs args) => Invoke(ServerStopping, args, nameof(ServerStopping));
        internal static void RaisePlayerJoining(PlayerJoiningEventArgs args) => Invoke(PlayerJoining, args, nameof(PlayerJoining));
        internal static void RaisePlayerJoined(PlayerEventArgs args) => Invoke(PlayerJoined, args, nameof(PlayerJoined));
        internal static void RaisePlayerLeft(PlayerEventArgs args) => Invoke(PlayerLeft, args, nameof(PlayerLeft));
        internal static void RaiseChatMessage(ChatMessageEventArgs args) => Invoke(ChatMessage, args, nameof(ChatMessage));
        internal static void RaiseDayStarted(DayStartedEventArgs args) => Invoke(DayStarted, args, nameof(DayStarted));
        internal static void RaiseDayEnding(DayEndingEventArgs args) => Invoke(DayEnding, args, nameof(DayEnding));
        internal static void RaiseSaving(SavingEventArgs args) => Invoke(Saving, args, nameof(Saving));
        internal static void RaiseSaved(SavedEventArgs args) => Invoke(Saved, args, nameof(Saved));
        internal static void RaiseTimeChanged(TimeChangedEventArgs args) => Invoke(TimeChanged, args, nameof(TimeChanged));
        internal static void RaiseCommandExecuting(CommandEventArgs args) => Invoke(CommandExecuting, args, nameof(CommandExecuting));
        internal static void RaiseCommandExecuted(CommandEventArgs args) => Invoke(CommandExecuted, args, nameof(CommandExecuted));
        internal static void RaiseFestivalStarted(FestivalEventArgs args) => Invoke(FestivalStarted, args, nameof(FestivalStarted));
        internal static void RaisePlayerLocationChanged(PlayerLocationChangedEventArgs args) => Invoke(PlayerLocationChanged, args, nameof(PlayerLocationChanged));
        internal static void RaisePlayerWarped(PlayerWarpedEventArgs args) => Invoke(PlayerWarped, args, nameof(PlayerWarped));
        internal static void RaiseMoneyChanged(MoneyChangedEventArgs args) => Invoke(MoneyChanged, args, nameof(MoneyChanged));
        internal static void RaisePlayerHealthChanged(PlayerHealthChangedEventArgs args) => Invoke(PlayerHealthChanged, args, nameof(PlayerHealthChanged));
        internal static void RaisePlayerInventoryChanged(PlayerInventoryChangedEventArgs args) => Invoke(PlayerInventoryChanged, args, nameof(PlayerInventoryChanged));
        internal static void RaisePlayerSkillLevelChanged(PlayerSkillLevelChangedEventArgs args) => Invoke(PlayerSkillLevelChanged, args, nameof(PlayerSkillLevelChanged));
        internal static void RaiseBuffsChanged(BuffsChangedEventArgs args) => Invoke(BuffsChanged, args, nameof(BuffsChanged));
        internal static void RaiseQuestCompleted(QuestCompletedEventArgs args) => Invoke(QuestCompleted, args, nameof(QuestCompleted));
        internal static void RaiseMachineReady(MachineReadyEventArgs args) => Invoke(MachineReady, args, nameof(MachineReady));
        internal static void RaiseBuildingCompleted(BuildingCompletedEventArgs args) => Invoke(BuildingCompleted, args, nameof(BuildingCompleted));
        internal static void RaisePlayerPassedOut(PlayerPassedOutEventArgs args) => Invoke(PlayerPassedOut, args, nameof(PlayerPassedOut));
        internal static void RaiseFestivalEnded(FestivalEndedEventArgs args) => Invoke(FestivalEnded, args, nameof(FestivalEnded));
        internal static void RaiseItemPickedUp(ItemPickedUpEventArgs args) => Invoke(ItemPickedUp, args, nameof(ItemPickedUp));
        internal static void RaiseBuildingPlaced(BuildingPlacedEventArgs args) => Invoke(BuildingPlaced, args, nameof(BuildingPlaced));
        internal static void RaiseBuildingDemolished(BuildingDemolishedEventArgs args) => Invoke(BuildingDemolished, args, nameof(BuildingDemolished));
        internal static void RaisePlayerDied(PlayerDiedEventArgs args) => Invoke(PlayerDied, args, nameof(PlayerDied));
        internal static void RaiseMineLevelChanged(MineLevelChangedEventArgs args) => Invoke(MineLevelChanged, args, nameof(MineLevelChanged));
        internal static void RaiseFriendshipChanged(FriendshipChangedEventArgs args) => Invoke(FriendshipChanged, args, nameof(FriendshipChanged));
        internal static void RaisePluginLoaded(PluginLoadedEventArgs args) => Invoke(PluginLoaded, args, nameof(PluginLoaded));
        internal static void RaisePluginEnabled(PluginEnabledEventArgs args) => Invoke(PluginEnabled, args, nameof(PluginEnabled));
        internal static void RaisePluginDisabled(PluginDisabledEventArgs args) => Invoke(PluginDisabled, args, nameof(PluginDisabled));
        internal static void RaisePluginUnloaded(PluginUnloadedEventArgs args) => Invoke(PluginUnloaded, args, nameof(PluginUnloaded));
        internal static void RaisePlayerMoved(PlayerMovedEventArgs args) => Invoke(PlayerMoved, args, nameof(PlayerMoved));
        internal static void RaiseContainerOpenAttempt(ContainerOpenAttemptEventArgs args) => Invoke(ContainerOpenAttempt, args, nameof(ContainerOpenAttempt));
        internal static void RaisePacketReceived(PacketReceivedEventArgs args) => Invoke(PacketReceived, args, nameof(PacketReceived));

        /// <summary>
        /// Removes handlers whose declaring assembly belongs to a collectible plugin load context.
        /// Direct <c>ServerEvents.X += handler</c> subscriptions otherwise pin the ALC and keep
        /// firing old handlers after hot reload/unload.
        /// </summary>
        internal static void RemoveHandlersFromLoadContext(System.Runtime.Loader.AssemblyLoadContext? context)
        {
            if (context == null)
                return;

            foreach (System.Reflection.FieldInfo field in typeof(ServerEvents).GetFields(
                         System.Reflection.BindingFlags.Static |
                         System.Reflection.BindingFlags.Public |
                         System.Reflection.BindingFlags.NonPublic))
            {
                if (!typeof(Delegate).IsAssignableFrom(field.FieldType))
                    continue;

                if (field.GetValue(null) is not Delegate current)
                    continue;

                Delegate? kept = null;
                bool removed = false;
                foreach (Delegate handler in current.GetInvocationList())
                {
                    System.Reflection.Assembly? assembly = handler.Method.DeclaringType?.Assembly;
                    if (assembly != null &&
                        System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(assembly) == context)
                    {
                        removed = true;
                        continue;
                    }
                    kept = Delegate.Combine(kept, handler);
                }

                if (removed)
                {
                    try { field.SetValue(null, kept); } catch { }
                }
            }
        }

        private static void Invoke<T>(Delegate? handlers, T args, string eventName) where T : class
        {
            // Priority-aware plugin listeners run before the plain C# event handlers.
            PluginEventBus.Dispatch(args);
            if (handlers == null)
                return;

            foreach (Delegate handler in handlers.GetInvocationList())
            {
                try
                {
                    ((Action<T>)handler)(args);
                }
                catch (Exception ex)
                {
                    Log.Error("Plugins", $"Handler for {eventName} threw an exception", ex);
                }
            }
        }
    }
}
