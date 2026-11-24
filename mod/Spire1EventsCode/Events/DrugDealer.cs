using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BaseLib.Utils.Attributes;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Acts;
using MegaCrit.Sts2.Core.Models.CardPools;
using MegaCrit.Sts2.Core.Models.Relics;
using Spire1Events.Rewards;

namespace Spire1Events.Events;

[CustomID("SPIRE1-DRUG_DEALER")]
public class DrugDealer : LegacyEvent
{
    public override ActModel[] Acts => Act2;
    protected override string PortraitFile => "drugDealer.jpg";

    protected override IReadOnlyList<EventOption> GenerateInitialOptions() =>
    [
        Option(TestJax, HoverTipFactory.FromCardWithCardHoverTips<JAX>()),
        Owner.Deck.Cards.Count(IsEligibleForTransformation) >= 2
            ? Option(TransformCards)
            : LockedOption("TRANSFORM_CARDS_LOCKED"),
        Option(IngestMutagens, HoverTipFactory.FromRelic<MutagenicStrength>()),
    ];

    private async Task TestJax()
    {
        await CardPileCmd.Add(Owner.RunState.CreateCard<JAX>(Owner), PileType.Deck);
        SetEventFinished(PageDescription("JAX"));
    }

    private static bool IsEligibleForTransformation(CardModel card) =>
        card.Type != CardType.Quest && card.IsTransformable && !LegacyCurseRules.IsProtected(card);

    private async Task TransformCards()
    {
        CardSelectorPrefs prefs = new(L10NLookup($"{Id.Entry}.pages.TRANSFORM.selectionScreenPrompt"), 2)
        {
            Cancelable = false,
            RequireManualConfirmation = true,
        };
        List<CardModel> selected = (await CardSelectCmd.FromDeckGeneric(Owner, prefs, IsEligibleForTransformation)).ToList();
        if (selected.Count != 2)
            throw new InvalidOperationException("The Augmenter requires exactly two selected cards.");

        foreach (CardModel card in selected)
        {
            List<CardModel> candidates = GetReplacementCandidates(card);
            if (candidates.Count == 0)
                throw new InvalidOperationException($"No eligible transformation exists for {card.Id}.");

            CardModel replacement = Owner.RunState.CreateCard(
                candidates[Owner.PlayerRng.Transformations.NextInt(candidates.Count)], Owner);
            await CardCmd.Transform(card, replacement);
        }
        SetEventFinished(PageDescription("TRANSFORM"));
    }

    private List<CardModel> GetReplacementCandidates(CardModel card)
    {
        bool isCurse = card.Type == CardType.Curse;
        CardPoolModel pool = isCurse ? ModelDb.CardPool<CurseCardPool>()
            : IsOriginalColorless(card) || card.Pool.IsColorless ? ModelDb.CardPool<ColorlessCardPool>()
            : Owner.Character.CardPool;
        return pool.GetUnlockedCards(Owner.UnlockState, Owner.RunState.CardMultiplayerConstraint)
            .Where(candidate => candidate.Id != card.Id && candidate.IsAllowedInRun(Owner.RunState))
            .Where(candidate => isCurse
                ? candidate.Type == CardType.Curse && candidate.CanBeGeneratedByModifiers
                    && !LegacyCurseRules.IsProtected(candidate)
                    && candidate.Id.Entry is not ("PRIDE" or "SPIRE1-PRIDE")
                : candidate.Rarity is CardRarity.Common or CardRarity.Uncommon or CardRarity.Rare)
            .ToList();
    }

    // These StS1 status cards are COLORLESS even though the host has a separate status pool.
    private static bool IsOriginalColorless(CardModel card) => card.Id.Entry is
        "WOUND" or "BURN" or "DAZED" or "SLIMED" or
        "SPIRE1-WOUND" or "SPIRE1-BURN" or "SPIRE1-DAZED" or "SPIRE1-SLIMED";

    private async Task IngestMutagens()
    {
        if (Owner.GetRelic<MutagenicStrength>() == null)
            await RelicCmd.Obtain<MutagenicStrength>(Owner);
        else
            await RelicCmd.Obtain<Circlet>(Owner);
        SetEventFinished(PageDescription("MUTAGENS"));
    }
}
