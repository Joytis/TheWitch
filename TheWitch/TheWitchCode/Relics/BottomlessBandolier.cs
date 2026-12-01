using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Relics;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using TheWitch.TheWitchCode.Potions;

namespace TheWitch.TheWitchCode.Relics;

/// <summary>
/// Bottomless Bandolier: whenever you discard a stable (not Unstable) potion, gain a potion slot, up to a belt of
/// <c>MaxSlots</c> slots in total. Ancient rarity: not a random drop — it is the Touch of Orobas upgrade of Large
/// Pockets (see <see cref="TouchOfOrobasWitchPatch" />). Listens to <c>AfterPotionDiscarded</c>, which only
/// <c>PotionCmd.Discard</c> fires (the player's Discard button, discard effects); the end-of-combat Unstable
/// explosions call <c>PotionModel.Discard</c> directly and never reach it.
/// </summary>
public sealed class BottomlessBandolier : WitchRelic
{
    public override RelicRarity Rarity => RelicRarity.Ancient;

    protected override IEnumerable<DynamicVar> CanonicalVars => [
        new DynamicVar("PotionSlots", 1m),
        new DynamicVar("MaxSlots", 10m),
    ];

    protected override IEnumerable<IHoverTip> ExtraHoverTips => [
        UnstablePotions.UnstableHoverTip,
    ];

    public override async Task AfterPotionDiscarded(PotionModel potion)
    {
        if (potion.Owner != Owner
            || UnstablePotions.IsUnstable(potion)
            || Owner.MaxPotionCount >= DynamicVars["MaxSlots"].IntValue)
        {
            return;
        }

        Flash();
        int gain = Math.Min(DynamicVars["PotionSlots"].IntValue, DynamicVars["MaxSlots"].IntValue - Owner.MaxPotionCount);
        await PlayerCmd.GainMaxPotionCount(gain, Owner);
    }
}
