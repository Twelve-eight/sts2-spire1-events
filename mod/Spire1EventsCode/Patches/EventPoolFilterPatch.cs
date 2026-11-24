using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Unlocks;
using Spire1Events.Config;
using Spire1Events.Events;

namespace Spire1Events.Patches;

internal static class EventPoolScope
{
    [ThreadStatic]
    internal static bool? Enabled;

    internal static List<EventModel> Filter(List<EventModel> events)
    {
        if (Enabled != false)
            return events;

        int removed = events.RemoveAll(model => model is LegacyEvent);
        if (removed != 0 && events.Count == 0)
            throw new InvalidOperationException("Spire1Events: disabling events would leave an act's event pool empty.");
        return events;
    }
}

[HarmonyPatch(typeof(ActModel), nameof(ActModel.GenerateRooms), new[] { typeof(RunState) })]
internal static class EventPoolRunScopePatch
{
    [HarmonyPrefix]
    private static void Enter(RunState runState, out bool? __state)
    {
        __state = EventPoolScope.Enabled;
        EventPoolScope.Enabled = EventRunSettings.ForRun(runState);
    }

    [HarmonyFinalizer]
    private static Exception? Leave(Exception? __exception, bool? __state)
    {
        EventPoolScope.Enabled = __state;
        return __exception;
    }
}

[HarmonyPatch(typeof(ActModel), nameof(ActModel.GenerateRooms),
    new[] { typeof(Rng), typeof(UnlockState), typeof(bool), typeof(bool) })]
internal static class EventPoolFilterPatch
{
    [HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> FilterBeforeShuffle(IEnumerable<CodeInstruction> instructions)
    {
        var result = new List<CodeInstruction>();
        int matches = 0;
        foreach (CodeInstruction instruction in instructions)
        {
            result.Add(instruction);
            if (instruction.operand is MethodInfo method && method.DeclaringType == typeof(Enumerable)
                && method.Name == nameof(Enumerable.ToList) && method.IsGenericMethod
                && method.GetGenericArguments()[0] == typeof(EventModel))
            {
                matches++;
                result.Add(new CodeInstruction(OpCodes.Call,
                    AccessTools.Method(typeof(EventPoolScope), nameof(EventPoolScope.Filter))));
            }
        }
        if (matches != 1)
            throw new InvalidOperationException($"Spire1Events: expected one event-list construction in GenerateRooms, found {matches}.");
        return result;
    }
}
