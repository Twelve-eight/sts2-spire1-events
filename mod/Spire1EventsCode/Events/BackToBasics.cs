using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BaseLib.Utils.Attributes;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Acts;
using MegaCrit.Sts2.Core.Nodes.CommonUi;

namespace Spire1Events.Events;

[CustomID("SPIRE1-BACK_TO_BASICS")]
public class BackToBasics : LegacyEvent
{
    public override ActModel[] Acts => Act2;
    protected override string PortraitFile => "backToBasics.jpg";

    protected override IReadOnlyList<EventOption> GenerateInitialOptions() =>
    [
        Option(RemoveCard),
        Option(UpgradeCards),
    ];

    private async Task RemoveCard()
    {
        if (!Owner.Deck.Cards.Any(IsEligibleForRemoval))
        {
            SetEventFinished(PageDescription("INITIAL"));
            return;
        }

        CardSelectorPrefs prefs = new(L10NLookup($"{Id.Entry}.pages.ELEGANCE.selectionScreenPrompt"), 1)
        {
            Cancelable = false,
            RequireManualConfirmation = true,
        };
        List<CardModel> selected = (await CardSelectCmd.FromDeckForRemoval(Owner, prefs, IsEligibleForRemoval)).ToList();
        if (selected.Count != 1)
            throw new InvalidOperationException("Ancient Writing requires exactly one selected card.");
        await CardPileCmd.RemoveFromDeck(selected[0]);
        SetEventFinished(PageDescription("ELEGANCE"));
    }

    private static bool IsEligibleForRemoval(CardModel card) =>
        card.IsRemovable && !LegacyCurseRules.IsProtected(card);

    private Task UpgradeCards()
    {
        List<CardModel> cards = Owner.Deck.Cards
            .Where(card => card.IsBasicStrikeOrDefend && card.IsUpgradable)
            .ToList();
        CardCmd.Upgrade(cards, CardPreviewStyle.MessyLayout);
        SetEventFinished(PageDescription("SIMPLICITY"));
        return Task.CompletedTask;
    }
}
