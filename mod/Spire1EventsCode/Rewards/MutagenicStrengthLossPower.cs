using System.Threading.Tasks;
using BaseLib.Abstracts;
using BaseLib.Utils.Attributes;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Powers;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models.Powers;

namespace Spire1Events.Rewards;

[CustomID("SPIRE1_EVENTS-MUTAGENIC_STRENGTH_LOSS_POWER")]
public class MutagenicStrengthLossPower : CustomPowerModel
{
    public override PowerType Type => PowerType.Debuff;
    public override PowerStackType StackType => PowerStackType.Counter;
    public override string? CustomPackedIconPath => EventArt.PowerIconPath("flex");
    public override string? CustomBigIconPath => EventArt.PowerLargeIconPath("flex");

    public override async Task BeforeFlush(PlayerChoiceContext choiceContext, Player player)
    {
        if (player.Creature != Owner)
            return;

        Flash();
        await PowerCmd.Apply<StrengthPower>(choiceContext, Owner, -Amount, Owner, null);
        await PowerCmd.Remove(this);
    }
}
