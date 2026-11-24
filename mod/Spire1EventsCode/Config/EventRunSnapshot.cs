using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;
using Spire1Events.Patches;

namespace Spire1Events.Config;

// The marker is serialized in the run, but is removed before the active modifier list is built.
public sealed class EventRunSnapshot : ModifierModel
{
    [SavedProperty]
    public bool EventsEnabled { get; set; } = true;

    // Historical marker only: kept so old saves keep parsing and keep the value they captured;
    // no runtime consumer reads it, and new runs always record false.
    [SavedProperty]
    public bool LegacyEndingEnabled { get; set; }

    public override bool ShouldReceiveCombatHooks => false;
}

internal readonly record struct EventRunOptions(bool EventsEnabled, bool LegacyEndingEnabled);

internal static class EventRunSettings
{
    private sealed class Binding(EventRunOptions options)
    {
        internal EventRunOptions Options { get; } = options;
    }

    private static readonly ConditionalWeakTable<RunState, Binding> Bindings = new();

    // The retired legacy-ending path has no runtime switch any more: new runs always record false,
    // while markers loaded from old saves keep their captured value untouched.
    internal static EventRunOptions Current() => new(EventsConfig.EnableEventsNextRun, false);

    internal static EventRunOptions FromMarker(EventRunSnapshot marker) =>
        new(marker.EventsEnabled, marker.LegacyEndingEnabled);

    internal static void Bind(RunState run, EventRunOptions options) => Bindings.Add(run, new Binding(options));

    internal static EventRunOptions ForRunSettings(RunState run) => Bindings.TryGetValue(run, out Binding? binding)
        ? binding.Options
        : throw new InvalidOperationException("Spire1Events: this run has no event settings snapshot.");

    internal static bool ForRun(RunState run) => ForRunSettings(run).EventsEnabled;

    internal static EventRunOptions FromSave(SerializableRun save)
    {
        ModelId id = ModelDb.Modifier<EventRunSnapshot>().Id;
        SerializableModifier[] markers = save.Modifiers.Where(modifier => modifier.Id == id).ToArray();
        if (markers.Length == 0)
            return new EventRunOptions(true, false); // Runs without our marker retain the defaults.
        if (markers.Length != 1)
            throw new InvalidOperationException("Spire1Events: the run contains duplicate event settings snapshots.");

        var marker = (EventRunSnapshot)ModelDb.Modifier<EventRunSnapshot>().ToMutable();
        markers[0].Props?.Fill(marker);
        return FromMarker(marker);
    }

    internal static void Attach(SerializableRun save, EventRunOptions options)
    {
        ModelId id = ModelDb.Modifier<EventRunSnapshot>().Id;
        save.Modifiers.RemoveAll(modifier => modifier.Id == id);
        var marker = (EventRunSnapshot)ModelDb.Modifier<EventRunSnapshot>().ToMutable();
        marker.EventsEnabled = options.EventsEnabled;
        marker.LegacyEndingEnabled = options.LegacyEndingEnabled;
        save.Modifiers.Add(marker.ToSerializable());
    }
}

[HarmonyPatch(typeof(RunState), nameof(RunState.CreateForNewRun))]
internal static class EventSettingsNewRunPatch
{
    [HarmonyPostfix]
    private static void Bind(RunState __result, IReadOnlyList<ModifierModel> modifiers, IReadOnlyList<Player> players)
    {
        EventRunSnapshot[] markers = modifiers.OfType<EventRunSnapshot>().ToArray();
        if (markers.Length > 1 || (players.Count > 1 && markers.Length == 0 && EventLobbySettings.CurrentScope is null))
            throw new InvalidOperationException("Spire1Events: multiplayer run is missing a unique host event setting.");
        EventRunSettings.Bind(__result, markers.Length == 1 ? EventRunSettings.FromMarker(markers[0]) : EventLobbySettings.ForNewRun());
    }
}

[HarmonyPatch(typeof(RunState), nameof(RunState.CreateForTest))]
internal static class EventSettingsTestRunPatch
{
    [HarmonyPostfix]
    private static void Bind(RunState __result) => EventRunSettings.Bind(__result, EventRunSettings.Current());
}

[HarmonyPatch(typeof(RunState), "CreateShared")]
internal static class EventSettingsModifierFilterPatch
{
    [HarmonyPrefix]
    private static void Filter(ref IReadOnlyList<ModifierModel> modifiers)
    {
        if (modifiers.Any(modifier => modifier is EventRunSnapshot))
            modifiers = modifiers.Where(modifier => modifier is not EventRunSnapshot).ToArray();
    }
}

[HarmonyPatch(typeof(RunState), nameof(RunState.FromSerializable))]
internal static class EventSettingsLoadPatch
{
    [HarmonyPostfix]
    private static void Bind(RunState __result, SerializableRun save) =>
        EventRunSettings.Bind(__result, EventRunSettings.FromSave(save));
}

[HarmonyPatch(typeof(RunManager), nameof(RunManager.ToSave))]
internal static class EventSettingsSavePatch
{
    [HarmonyPrefix]
    private static void Capture(RunManager __instance, out RunState __state) =>
        __state = __instance.DebugOnlyGetState() ??
            throw new InvalidOperationException("Spire1Events: cannot save without a run state.");

    [HarmonyPostfix]
    private static void Attach(SerializableRun __result, RunState __state) =>
        EventRunSettings.Attach(__result, EventRunSettings.ForRunSettings(__state));
}

[HarmonyPatch(typeof(RunManager), nameof(RunManager.CanonicalizeSave))]
internal static class EventSettingsCanonicalizePatch
{
    [HarmonyPostfix]
    [HarmonyPriority(Priority.Last)]
    private static void Attach(SerializableRun __result, SerializableRun save)
    {
        EventRunOptions options = EventRunSettings.FromSave(save);
        ModelId markerId = ModelDb.Modifier<EventRunSnapshot>().Id;
        if (save.Modifiers.Any(modifier => modifier.Id == markerId))
        {
            __result.IsCustomGame = save.IsCustomGame;
            EventRunSettings.Attach(__result, options);
        }
    }
}
