using HarmonyLib;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using Spire1Events.Events;

namespace Spire1Events.Patches;

// The host allows repetition after one unsuccessful pass and does not recheck IsAllowed.
// Restrict only our own event models; other events retain the host's fallback semantics.
[HarmonyPatch(typeof(RoomSet), nameof(RoomSet.EnsureNextEventIsValid))]
internal static class LegacyEventFallbackPatch
{
    [HarmonyPostfix]
    private static void KeepLegacyEventsEligible(RoomSet __instance, RunState runState)
    {
        if (__instance.events.Count == 0 || __instance.NextEvent is not LegacyEvent first
            || IsEligible(first, runState))
            return;

        int originalPosition = __instance.eventsVisited;
        try
        {
            for (int i = 1; i < __instance.events.Count; i++)
            {
                __instance.eventsVisited++;
                EventModel candidate = __instance.NextEvent;
                if (candidate is not LegacyEvent legacy || IsEligible(legacy, runState))
                    return;
            }
        }
        catch
        {
            __instance.eventsVisited = originalPosition;
            throw;
        }

        __instance.eventsVisited = originalPosition;
        throw new InvalidOperationException(
            "Spire1Events: no eligible event remains; refusing to repeat or enter an unavailable legacy event.");
    }

    private static bool IsEligible(LegacyEvent model, RunState runState) =>
        !runState.VisitedEventIds.Contains(model.Id) && model.IsAllowed(runState);
}
