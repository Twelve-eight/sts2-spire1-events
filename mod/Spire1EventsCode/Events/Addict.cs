using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using BaseLib.Patches.Saves;
using BaseLib.Utils.Attributes;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Gold;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Relics;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Factories;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Acts;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace Spire1Events.Events;

[CustomID("SPIRE1-ADDICT")]
public class Addict : LegacyEvent
{
    private static readonly FieldInfo RelicDequesField = AccessTools.Field(typeof(RelicGrabBag), "_deques")
        ?? throw new MissingFieldException(typeof(RelicGrabBag).FullName, "_deques");
    private static readonly FieldInfo OriginalRelicsField = AccessTools.Field(typeof(RelicGrabBag), "_originalRelics")
        ?? throw new MissingFieldException(typeof(RelicGrabBag).FullName, "_originalRelics");

    private const int GoldCost = 85;

    public override ActModel[] Acts => Act2;
    protected override string PortraitFile => "addict.jpg";
    protected override IEnumerable<DynamicVar> CanonicalVars => [new GoldVar(GoldCost)];

    protected override IReadOnlyList<EventOption> GenerateInitialOptions() =>
    [
        Owner.Gold >= GoldCost ? Option(OfferGold) : LockedOption("OFFER_GOLD_LOCKED"),
        Option(Rob, "INITIAL", HoverTipFactory.FromCardWithCardHoverTips<Shame>().ToArray()),
        Option(Leave),
    ];

    private async Task OfferGold()
    {
        RelicModel relic = PullScreenlessRelic();
        await PlayerCmd.LoseGold(GoldCost, Owner, GoldLossType.Spent);
        await RelicCmd.Obtain(relic.ToMutable(), Owner);
        SetEventFinished(PageDescription("OFFER"));
    }

    private async Task Rob()
    {
        RelicModel relic = PullScreenlessRelic();
        await CardPileCmd.AddCurseToDeck<Shame>(Owner);
        await RelicCmd.Obtain(relic.ToMutable(), Owner);
        SetEventFinished(PageDescription("ROB"));
    }

    private RelicModel PullScreenlessRelic()
    {
        EnsureRelicBagReady();
        // The original rolls one tier, then consumes excluded relics and retries without another roll.
        int roll = Rng.NextInt(100);
        RelicRarity rarity = roll < 50 ? RelicRarity.Common : roll < 83 ? RelicRarity.Uncommon : RelicRarity.Rare;
        RelicModel relic;
        do
        {
            relic = PullRelicKey(rarity);
        }
        while (IsScreenedRelic(relic));
        return relic;
    }
    private RelicModel PullRelicKey(RelicRarity initialRarity)
    {
        RelicGrabBag bag = Owner.RelicGrabBag;

        var deques = (Dictionary<RelicRarity, List<RelicModel>>)RelicDequesField.GetValue(bag)!;
        RelicRarity rarity = initialRarity;
        bool fromBack = false;
        while (true)
        {
            if (!deques.TryGetValue(rarity, out List<RelicModel>? deque) || deque.Count == 0)
            {
                rarity = rarity switch
                {
                    RelicRarity.Common => RelicRarity.Uncommon,
                    RelicRarity.Uncommon => RelicRarity.Rare,
                    RelicRarity.Rare => RelicRarity.None,
                    _ => throw new InvalidOperationException($"Unexpected screenless relic rarity: {rarity}."),
                };
                if (rarity == RelicRarity.None)
                    return RelicFactory.FallbackRelic;
                // The original falls forward to the next rarity even when the failed draw was from the back.
                fromBack = false;
                continue;
            }

            int index = fromBack ? deque.Count - 1 : 0;
            RelicModel relic = deque[index];
            deque.RemoveAt(index);
            Owner.RunState.SharedRelicGrabBag.Remove(relic);
            if (relic.IsAllowed(Owner.RunState))
                return relic;

            // canSpawn failure retries from the back of the same rarity, consuming each rejected relic.
            fromBack = true;
        }
    }

    private void EnsureRelicBagReady()
    {
        if (!IsRelicBagInitialized(Owner))
            throw new InvalidOperationException("The relic grab bag has no initialized pool state.");
    }

    internal static object? OriginalRelics(RelicGrabBag bag) => OriginalRelicsField.GetValue(bag);

    internal static bool IsRelicBagInitialized(Player player) =>
        AddictBagRunState.IsInitialized(player);

    internal static bool MatchesSavedBag(RelicGrabBag bag, SerializableRelicGrabBag save)
    {
        var deques = (Dictionary<RelicRarity, List<RelicModel>>)RelicDequesField.GetValue(bag)!;
        if (deques.Count != save.RelicIdLists.Count) return false;
        foreach (var entry in save.RelicIdLists)
        {
            if (!deques.TryGetValue(entry.Key, out List<RelicModel>? models) ||
                models.Count != entry.Value.Count || !models.Select(model => model.Id).SequenceEqual(entry.Value))
                return false;
        }
        return true;
    }


    private static bool IsScreenedRelic(RelicModel relic) => relic.Id.Entry is
        "BOTTLED_FLAME" or "SPIRE1-BOTTLED_FLAME" or
        "BOTTLED_LIGHTNING" or "SPIRE1-BOTTLED_LIGHTNING" or
        "BOTTLED_TORNADO" or "SPIRE1-BOTTLED_TORNADO" or
        "WHETSTONE" or "SPIRE1-WHETSTONE";

    private Task Leave()
    {
        SetEventFinished(PageDescription("INITIAL"));
        return Task.CompletedTask;
    }
}

// BaseLib persists this independent value with the real player, leaving the host
// relic bag, its serialized tier lists, and both Populate overloads unchanged.
public static class AddictBagRunState
{
    private const string SaveKey = "Spire1Events.AddictRelicBagInitialized";
    private const string Initialized = "1";
    private const string Unknown = "unknown";
    private static readonly object SyncLock = new();
    private static readonly ConditionalWeakTable<RelicGrabBag, Knowledge> Bags = new();
    private static bool _initialized;

    private sealed class Knowledge(Player owner, IRunState? run, bool ready, bool conflict, object? original)
    {
        internal readonly Player Owner = owner;
        internal IRunState? Run = run;
        internal readonly bool Ready = ready;
        internal readonly bool Conflict = conflict;
        internal readonly object? Original = original;
    }

    public static void Initialize()
    {
        lock (SyncLock)
        {
            if (_initialized) return;
            var metadataReady = typeof(ExtendedSaveHandlers<Player, SerializablePlayer>).GetField("_initializedSaveProps", BindingFlags.NonPublic | BindingFlags.Static)
                ?? throw new InvalidOperationException("Cannot inspect BaseLib player save registration state.");
            if (metadataReady.GetValue(null) is not bool alreadyInitialized || alreadyInitialized)
                throw new InvalidOperationException("Addict bag state was registered after player save metadata initialization.");
            ExtendedSaveHandlers<Player, SerializablePlayer>.RegisterSave<string>(SaveKey, Encode,
                (player, value) => Import(player, value),
                (value, writer) => writer.WriteString(value), reader => reader.ReadString());
            _initialized = true;
        }
    }

    internal static bool IsInitialized(Player player)
    {
        RelicGrabBag bag = player.RelicGrabBag;
        object? original = Addict.OriginalRelics(bag);
        lock (SyncLock)
        {
            if (Bags.TryGetValue(bag, out Knowledge? knowledge))
            {
                if (!ReferenceEquals(knowledge.Owner, player))
                {
                    if (original != null && !ReferenceEquals(knowledge.Original, original))
                    {
                        Record(player, true, false);
                        return true;
                    }
                    return false;
                }
                if (player.RunState is not NullRunState)
                {
                    knowledge.Run ??= player.RunState;
                    if (!ReferenceEquals(knowledge.Run, player.RunState))
                    {
                        if (original != null && !ReferenceEquals(knowledge.Original, original))
                        {
                            Record(player, true, false);
                            return true;
                        }
                        return false;
                    }
                }
                else if (knowledge.Run != null) return false;
                if (ReferenceEquals(knowledge.Original, original)) return knowledge.Ready;
            }
            bool ready = bag.IsPopulated || original != null;
            Record(player, ready, false);
            return ready;
        }
    }

    private static string? Encode(Player player)
    {
        RelicGrabBag bag = player.RelicGrabBag;
        if (IsInitialized(player)) return Initialized;
        return Bags.TryGetValue(bag, out Knowledge? knowledge) &&
            (knowledge.Conflict || !ReferenceEquals(knowledge.Owner, player) ||
             knowledge.Run != null && !ReferenceEquals(knowledge.Run, player.RunState)) ? Unknown : null;
    }

    private static void Record(Player player, bool ready, bool conflict)
    {
        lock (SyncLock)
        {
            RelicGrabBag bag = player.RelicGrabBag;
            IRunState? run = player.RunState is NullRunState ? null : player.RunState;
            Bags.Remove(bag);
            Bags.Add(bag, new Knowledge(player, run, ready, conflict, Addict.OriginalRelics(bag)));
        }
    }

    private static void Import(Player player, string? value)
    {
        if (value is not (Initialized or Unknown))
            throw new InvalidOperationException("Invalid saved Addict bag state.");
        Record(player, value == Initialized, value == Unknown);
    }

    internal static void Reconcile(Player player, SerializablePlayer save)
    {
        var data = ExtendedSaveHandlers<Player, SerializablePlayer>.ExtendedData[save].DictForType<string>();
        data.TryGetValue(SaveKey, out string? value);
        if (value != null && value is not (Initialized or Unknown))
            throw new InvalidOperationException("Invalid saved Addict bag state.");
        bool matches = Addict.MatchesSavedBag(player.RelicGrabBag, save.RelicGrabBag);
        bool ready = matches && value != Unknown && (value == Initialized || save.RelicGrabBag.RelicIdLists.Count > 0);
        Record(player, ready, !matches || value == Unknown);
    }

    internal static void BeforeSync(Player player) => Record(player, false, true);
}

[HarmonyPatch(typeof(Player), nameof(Player.FromSerializable))]
internal static class AddictBagLoadPatch
{
    [HarmonyPostfix, HarmonyAfter("BaseLib")]
    private static void Postfix(SerializablePlayer save, Player __result) => AddictBagRunState.Reconcile(__result, save);
}

[HarmonyPatch(typeof(Player), nameof(Player.SyncWithSerializedPlayer))]
internal static class AddictBagSyncPatch
{
    [HarmonyPrefix]
    private static void Prefix(Player __instance) => AddictBagRunState.BeforeSync(__instance);
    [HarmonyPostfix, HarmonyAfter("BaseLib")]
    private static void Postfix(Player __instance, SerializablePlayer player) => AddictBagRunState.Reconcile(__instance, player);
}
