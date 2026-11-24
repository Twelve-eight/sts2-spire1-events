using HarmonyLib;
using MegaCrit.Sts2.Core.Models;
using Spire1Events.Events;

namespace Spire1Events.Patches;

[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.InitIds))]
internal static class LegacyActRoutingPatch
{
    [HarmonyPostfix]
    [HarmonyPriority(Priority.Last)]
    private static void ResolveActs() => LegacyEvent.ResolveActs();
}
