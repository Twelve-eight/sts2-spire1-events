using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BaseLib.Utils.Attributes;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;

namespace Spire1Events.Events;

[CustomID("SPIRE1-FOUNTAIN_OF_CURSE_REMOVAL")]
public class FountainOfCurseRemoval : LegacyEvent
{
    protected override string PortraitFile => "fountain.jpg";

    // The original isCursed predicate excludes only the three named curses, even if a curse is bottled.
    public override bool IsAllowed(IRunState runState) =>
        runState.Players.Any(player => player.Deck.Cards.Any(IsEligibleCurse));

    protected override IReadOnlyList<EventOption> GenerateInitialOptions() =>
    [
        Owner.Deck.Cards.Any(IsEligibleCurse) ? Option(Drink) : LockedOption("DRINK_LOCKED"),
        Option(Leave),
    ];

    private static bool IsEligibleCurse(CardModel card) =>
        card.Type == CardType.Curse && !LegacyCurseRules.IsProtected(card);

    private async Task Drink()
    {
        List<CardModel> curses = Owner.Deck.Cards
            .Reverse()
            .Where(IsEligibleCurse)
            .ToList();
        await CardPileCmd.RemoveFromDeck(curses);
        SetEventFinished(PageDescription("DRINK"));
    }

    private Task Leave()
    {
        SetEventFinished(PageDescription("LEAVE"));
        return Task.CompletedTask;
    }
}

internal static class LegacyCurseRules
{
    // Preserve the original three named curses; AFTP is optional and its model ID
    // is resolved from the registered runtime type instead of a guessed prefix.
    internal static bool IsProtected(CardModel card)
    {
        if (card.Id.Entry is "ASCENDERS_BANE" or "SPIRE1-ASCENDERS_BANE" or
            "CURSE_OF_THE_BELL" or "SPIRE1-CURSE_OF_THE_BELL" or
            "NECRONOMICURSE" or "SPIRE1-NECRONOMICURSE")
            return true;

        var type = card.GetType();
        return type.FullName == "ActsFromThePast.Cards.Necronomicurse" &&
            type.Assembly.GetName().Name == "ActsFromThePast" &&
            card.Id == ModelDb.GetId(type) &&
            ModelDb.GetByIdOrNull<CardModel>(card.Id)?.GetType() == type;
    }
}
