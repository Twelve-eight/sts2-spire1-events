using System.Collections.Generic;
using System.Threading.Tasks;
using BaseLib.Abstracts;
using BaseLib.Utils;
using BaseLib.Utils.Attributes;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Relics;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Models.RelicPools;

namespace Spire1Events.Rewards;

[CustomID("SPIRE1-MUTAGENIC_STRENGTH")]
[Pool(typeof(EventRelicPool))]
public class MutagenicStrength : CustomRelicModel
{
    public override RelicRarity Rarity => RelicRarity.Event;
    public override string PackedIconPath => EventArt.RelicIconPath("mutagen.png");
    protected override string PackedIconOutlinePath => EventArt.RelicOutlinePath("mutagen.png");
    protected override string BigIconPath => EventArt.RelicLargeIconPath("mutagen.png");

    protected override IEnumerable<DynamicVar> CanonicalVars => [new PowerVar<StrengthPower>(3m)];
    protected override IEnumerable<IHoverTip> ExtraHoverTips => [HoverTipFactory.FromPower<StrengthPower>()];

    public override async Task BeforeCombatStart()
    {
        Flash();
        ThrowingPlayerChoiceContext context = new();
        // StS1 queues both actions on top; the loss debuff is applied first and can be blocked.
        await PowerCmd.Apply<MutagenicStrengthLossPower>(context, Owner.Creature,
            DynamicVars.Strength.BaseValue, Owner.Creature, null);
        await PowerCmd.Apply<StrengthPower>(context, Owner.Creature,
            DynamicVars.Strength.BaseValue, Owner.Creature, null);
    }
}
