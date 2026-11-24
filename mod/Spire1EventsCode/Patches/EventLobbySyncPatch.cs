using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes;
using Spire1Events.Config;

namespace Spire1Events.Patches;

internal static class EventLobbySettings
{
    private sealed class Binding(EventRunOptions options)
    {
        internal EventRunOptions Options { get; } = options;
    }

    private static readonly ConditionalWeakTable<StartRunLobby, Binding> Bindings = new();
    private static readonly AsyncLocal<EventRunOptions?> Ambient = new();

    internal static EventRunOptions? CurrentScope
    {
        get => Ambient.Value;
        set => Ambient.Value = value;
    }

    internal static EventRunOptions ForNewRun() => CurrentScope ?? EventRunSettings.Current();

    internal static EventRunSnapshot Marker(EventRunOptions options)
    {
        var marker = (EventRunSnapshot)ModelDb.Modifier<EventRunSnapshot>().ToMutable();
        marker.EventsEnabled = options.EventsEnabled;
        marker.LegacyEndingEnabled = options.LegacyEndingEnabled;
        return marker;
    }

    internal static void Bind(StartRunLobby lobby, EventRunOptions options) => Bindings.Add(lobby, new Binding(options));

    internal static EventRunOptions ForLobby(StartRunLobby lobby) => Bindings.TryGetValue(lobby, out Binding? binding)
        ? binding.Options
        : throw new InvalidOperationException("Spire1Events: multiplayer lobby has no host event setting.");
}

// The game's begin-run packet already serializes this modifier list. Copy it so the lobby UI's
// selected modifiers are not mutated, and send the host's setting along the same path as the seed.
[HarmonyPatch(typeof(StartRunLobby), "BeginRunForAllPlayers")]
internal static class EventLobbyBroadcastPatch
{
    [HarmonyPrefix]
    private static void AddHostSetting(ref List<ModifierModel> modifiers)
    {
        if (modifiers.Any(modifier => modifier is EventRunSnapshot))
            throw new InvalidOperationException("Spire1Events: the lobby already contains an event settings marker.");
        modifiers = new List<ModifierModel>(modifiers) { EventLobbySettings.Marker(EventRunSettings.Current()) };
    }
}

// Standard, Blitz and Dread screens reject non-empty modifier lists. Consume the transport marker
// before the screen sees the list, retaining its value by lobby across the asynchronous transition.
[HarmonyPatch(typeof(StartRunLobby), "BeginRunLocally")]
internal static class EventLobbyReceivePatch
{
    [HarmonyPrefix]
    private static void Capture(StartRunLobby __instance, ref List<ModifierModel> modifiers, out EventRunOptions? __state)
    {
        __state = EventLobbySettings.CurrentScope;
        EventRunSnapshot[] markers = modifiers.OfType<EventRunSnapshot>().ToArray();
        if (markers.Length != 1)
            throw new InvalidOperationException("Spire1Events: the lobby begin message has no unique event settings marker.");
        EventRunOptions options = EventRunSettings.FromMarker(markers[0]);
        EventLobbySettings.Bind(__instance, options);
        EventLobbySettings.CurrentScope = options;
        modifiers = modifiers.Where(modifier => modifier is not EventRunSnapshot).ToList();
    }

    [HarmonyFinalizer]
    private static Exception? Restore(Exception? __exception, EventRunOptions? __state)
    {
        EventLobbySettings.CurrentScope = __state;
        return __exception;
    }
}

[HarmonyPatch(typeof(NGame), nameof(NGame.StartNewMultiplayerRun))]
internal static class EventLobbyRunPatch
{
    [HarmonyPrefix]
    private static void Supply(StartRunLobby lobby, ref IReadOnlyList<ModifierModel> modifiers)
    {
        if (modifiers.Any(modifier => modifier is EventRunSnapshot))
            throw new InvalidOperationException("Spire1Events: the multiplayer start already contains an event settings marker.");
        modifiers = modifiers.Append(EventLobbySettings.Marker(EventLobbySettings.ForLobby(lobby))).ToArray();
    }
}
