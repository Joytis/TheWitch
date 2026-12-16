using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.HoverTips;
using TheWitch.TheWitchCode.Character;
using TheWitch.TheWitchCode.Potions;
using TheWitch.TheWitchCode.Powers;

namespace TheWitch.TheWitchCode.Cards;

public sealed class BottomlessCauldron : WitchCard, IFillsPotionBelt
{
    protected override IEnumerable<IHoverTip> ExtraHoverTips => [
        UnstablePotions.UnstableHoverTip,
        HoverTipFactory.FromPotion<NoxiousBrew>(),
    ];

    // Only the upgrade creates a potion on play; the power's later brews are not this card's.
    bool IFillsPotionBelt.CreatesPotionOnPlay => IsUpgraded;

    public BottomlessCauldron()
        : base(2, CardType.Power, CardRarity.Rare, TargetType.Self)
    {
    }

    protected override async Task OnPlay(PlayerChoiceContext choiceContext, CardPlay cardPlay)
    {
        await CreatureCmd.TriggerAnim(Owner.Creature, "PowerUp", Owner.Character.PowerUpAnimDelay);
        await PowerCmd.Apply<BottomlessCauldronPower>(choiceContext, Owner.Creature, 1m, Owner.Creature, this);
        // Upgrade = one Noxious Brew up front (bounded tempo payback); cost stays 2, the per-potion engine is unchanged.
        if (IsUpgraded)
        {
            await Witch.ProducePotion<NoxiousBrew>(Owner, Witch.PotionMode.Unstable);
        }
    }
}
