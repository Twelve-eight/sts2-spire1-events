using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BaseLib.Utils.Attributes;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Runs;

namespace Spire1Events.Events;

/// <summary>
/// StS1 Face Trader (shrine; lives in the shared event pool of every act), restored to the original
/// three-step flow: <c>INTRO [Continue]</c> -> <c>MAIN [Touch] / [Trade] / [Leave]</c> -> one result page.
/// </summary>
/// <remarks>
/// <para>
/// Authority: <c>com.megacrit.cardcrawl.events.shrines.FaceTrader</c> (<c>.tmp/sts1-jar-dump/events/FaceTrader.txt</c>).
/// Constructor: <c>goldReward</c> is 75, or 50 when <c>AbstractDungeon.ascensionLevel &gt;= 15</c>;
/// <c>damage = maxHealth / 10</c> in Java integer division, raised to 1 when it would be 0.
/// <c>[Touch]</c> calls <c>player.gainGold(goldReward)</c> first and only then applies
/// <c>DamageInfo(null, damage)</c>; <c>[Trade]</c> performs nothing but <c>getRandomFace()</c> +
/// <c>spawnRelicAndObtain</c> (no Gold and no HP cost); <c>[Leave]</c> ends the event.
/// </para>
/// <para>
/// The five face relics are not part of this assembly, so they are resolved from the registered
/// models by their exact IDs (<c>SPIRE1-*</c>, the ids the Spire1 relic mod actually registers);
/// this project keeps its single hard dependency (BaseLib + host) and never references the Spire1
/// assembly. When the player holds all five, StS1 <c>getRandomFace()</c> substitutes "Circlet", and
/// so does this port (the same substitute <c>DrugDealer.IngestMutagens</c> uses), so Trade can never
/// resolve to null.
/// </para>
/// <para>
/// 0.113 caps standard ascension at 10 (<c>AscensionManager.maxAscensionAllowed</c>; 5 in Blitz), so
/// StS1's level-15 Gold cut is kept as the raw StS1 threshold - the same convention
/// <c>NoteForYourself.IsAllowed</c> already uses - instead of guessing a different S2 level.
/// </para>
/// </remarks>
[CustomID("SPIRE1-FACE_TRADER")]
public class FaceTrader : LegacyEvent
{
    protected override string PortraitFile => "facelessTrader.jpg";

    /// <summary>StS1 <c>goldReward</c> below ascension 15.</summary>
    private const int GoldReward = 75;

    /// <summary>StS1 <c>goldReward</c> at ascension 15 or above.</summary>
    private const int AscensionGoldReward = 50;

    /// <summary>StS1 gate: <c>AbstractDungeon.ascensionLevel &gt;= 15</c>.</summary>
    private const int AscensionGoldRewardLevel = 15;

    /// <summary>StS1 <c>damage = maxHealth / 10</c>.</summary>
    private const int DamageDivisor = 10;

    /// <summary>
    /// The host category every relic model id carries (<c>ModelId.SlugifyCategory&lt;RelicModel&gt;()</c>
    /// is "RELIC"; <c>ModelDb.GetCategory(typeof(RelicModel))</c> produces the same value).
    /// </summary>
    private static readonly string RelicCategory = ModelId.SlugifyCategory<RelicModel>();

    /// <summary>
    /// The five face relics, by the exact model ids the Spire1 relic mod registers. StS1
    /// <c>getRandomFace()</c> checks CultistMask / FaceOfCleric / GremlinMask / NlothsMask /
    /// SsserpentHead in this order; the port keeps that order for the candidate list, and no other
    /// relic (from this mod or any other) can enter it: there is no suffix or prefix matching.
    /// </summary>
    private static readonly ModelId[] FaceIds =
    [
        new(RelicCategory, "SPIRE1-CULTIST_HEADPIECE"),
        new(RelicCategory, "SPIRE1-FACE_OF_CLERIC"),
        new(RelicCategory, "SPIRE1-GREMLIN_VISAGE"),
        new(RelicCategory, "SPIRE1-NLOTHS_HUNGRY_FACE"),
        new(RelicCategory, "SPIRE1-SSSERPENT_HEAD"),
    ];

    /// <summary>
    /// A branch enters InProgress before its first await. Once it has started, neither the same
    /// branch nor a different branch can be selected again, even if an effect throws.
    /// </summary>
    private Stage _stage = Stage.Intro;

    private enum Stage
    {
        Intro,
        Main,
        InProgress,
        Resolved,
        Failure,
    }

    /// <summary>The owner is assigned in <c>BeginEvent</c> before any page is generated or chosen.</summary>
    private Player EventOwner => Owner ?? throw new InvalidOperationException(
        "Face Trader ran before the event owner was assigned.");

    /// <summary>
    /// Trade is only reachable when all five faces exist: with any of them unregistered the relic
    /// list is incomplete, and the event must stay out of the pool rather than fall through to a
    /// "Circlet because nothing is missing" branch. <see cref="RelicModel.IsAllowed"/> also keeps the
    /// event out of the pool while the Spire1 relic group is closed, because
    /// <c>RelicCmd.Obtain</c> does not consult that gate itself.
    /// </summary>
    public override bool IsAllowed(IRunState runState)
    {
        foreach (ModelId faceId in FaceIds)
        {
            RelicModel? face = ModelDb.GetByIdOrNull<RelicModel>(faceId);
            if (face == null || !face.IsAllowed(runState))
                return false;
        }
        return true;
    }

    protected override IEnumerable<DynamicVar> CanonicalVars =>
    [
        // IntVar, not DamageVar: StS1 prints and applies the same unmodified max-health/10 number,
        // and a DamageVar would preview hook-modified values for the option title.
        new IntVar("Damage", 1m),
        new GoldVar(GoldReward),
    ];

    /// <summary>
    /// StS1 computes both numbers once, when the event is created, and then uses them unchanged for
    /// the option text and for Touch. The host calls this once in <c>BeginEvent</c>, after the owner
    /// is assigned and before the initial page is generated.
    /// </summary>
    public override void CalculateVars()
    {
        Player owner = EventOwner;

        DynamicVars["Gold"].BaseValue = owner.RunState.AscensionLevel >= AscensionGoldRewardLevel
            ? AscensionGoldReward
            : GoldReward;
        DynamicVars["Damage"].BaseValue = Math.Max(1, owner.Creature.MaxHp / DamageDivisor);
    }

    // Acts is deliberately not overridden: LegacyEvent leaves it empty, which makes BaseLib register
    // the event through CustomContentDictionary.SharedCustomEvents - the shared pool of every act,
    // the correct home for the StS1 shrines. IsShared stays at the engine default, so each player
    // owns a separate instance and only that instance mutates its owner. The initial page and the
    // MAIN page always generate the same options in the same order on every client ("[Continue]",
    // then "Touch/Trade/Leave"), so no index-based selection can land on a different branch.
    protected override IReadOnlyList<EventOption> GenerateInitialOptions() => [Option(Continue)];

    private Task Continue()
    {
        if (_stage != Stage.Intro)
            return Task.CompletedTask;

        _stage = Stage.Main;
        SetEventState(PageDescription("MAIN"),
        [
            Option(Touch, "MAIN"),
            Option(Trade, "MAIN"),
            Option(Leave, "MAIN"),
        ]);
        return Task.CompletedTask;
    }

    private void FinishFailed()
    {
        _stage = Stage.Failure;
        try
        {
            SetEventFinished(PageDescription("FAILURE"));
        }
        catch
        {
            // Preserve the original branch exception if publishing the failure page also fails.
            // The host may already have marked the event finished before a StateChanged failure.
        }
    }

    private async Task Touch()
    {
        if (_stage != Stage.Main)
            return;
        _stage = Stage.InProgress;

        try
        {
            int gold = DynamicVars["Gold"].IntValue;
            int damage = DynamicVars["Damage"].IntValue;
            Player owner = EventOwner;

            // StS1 grants gold before applying DamageInfo(null, damage).
            await PlayerCmd.GainGold(gold, owner);
            await CreatureCmd.Damage(
                new ThrowingPlayerChoiceContext(),
                owner.Creature,
                damage,
                default,
                null,
                null);

            _stage = Stage.Resolved;
            SetEventFinished(PageDescription("TOUCH"));
        }
        catch
        {
            FinishFailed();
            throw;
        }
    }

    private async Task Trade()
    {
        if (_stage != Stage.Main)
            return;
        _stage = Stage.InProgress;

        try
        {
            Player owner = EventOwner;
            List<RelicModel> unowned = new(FaceIds.Length);
            foreach (ModelId faceId in FaceIds)
            {
                RelicModel face = ModelDb.GetByIdOrNull<RelicModel>(faceId)
                    ?? throw new InvalidOperationException(
                        $"Face Trader requires the relic {faceId}; IsAllowed must keep the event out of the pool without it.");
                if (owner.GetRelicById(face.Id) == null)
                    unowned.Add(face);
            }

            if (unowned.Count == 0)
                await RelicCmd.Obtain<Circlet>(owner);
            else
                await RelicCmd.Obtain(unowned[Rng.NextInt(unowned.Count)].ToMutable(), owner);

            _stage = Stage.Resolved;
            SetEventFinished(PageDescription("TRADE"));
        }
        catch
        {
            FinishFailed();
            throw;
        }
    }

    private Task Leave()
    {
        if (_stage != Stage.Main)
            return Task.CompletedTask;
        _stage = Stage.Resolved;

        SetEventFinished(PageDescription("LEAVE"));
        return Task.CompletedTask;
    }
}
