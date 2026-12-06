using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Relics;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Saves.Runs;
using TheWitch.TheWitchCode.Potions;

namespace TheWitch.TheWitchCode.Relics;

/// <summary>
/// Bottomless Bandolier: whenever you discard a stable (not Unstable) potion, gain a potion slot, up to
/// <c>MaxSlots</c> slots from this relic over the run. The cap is the relic's own <see cref="SlotsGained" /> counter
/// (saved with the run, shown on the icon; the relic greys out once spent), independent of the belt's size, so
/// slots from other sources neither eat into it nor get topped up by it. Ancient rarity: not a random drop — it
/// is the Touch of Orobas upgrade of Large Pockets (see <see cref="TouchOfOrobasWitchPatch" />). Listens to
/// <c>AfterPotionDiscarded</c>, which only <c>PotionCmd.Discard</c> fires (the player's Discard button, discard
/// effects); the end-of-combat Unstable explosions call <c>PotionModel.Discard</c> directly and never reach it.
/// </summary>
public sealed class BottomlessBandolier : WitchRelic
{
    private int _slotsGained;

    public override RelicRarity Rarity => RelicRarity.Ancient;

    public override bool ShowCounter => true;

    public override int DisplayAmount => SlotsGained;

    public override bool IsUsedUp => SlotsGained >= MaxSlots;

    private int MaxSlots => DynamicVars["MaxSlots"].IntValue;

    protected override IEnumerable<DynamicVar> CanonicalVars => [
        new DynamicVar("PotionSlots", 1m),
        new DynamicVar("MaxSlots", 7m),
    ];

    protected override IEnumerable<IHoverTip> ExtraHoverTips => [
        UnstablePotions.UnstableHoverTip,
    ];

    [SavedProperty]
    public int SlotsGained
    {
        get => _slotsGained;
        set
        {
            AssertMutable();
            _slotsGained = value;
            Status = IsUsedUp ? RelicStatus.Disabled : RelicStatus.Normal;
            InvokeDisplayAmountChanged();
        }
    }

    public override async Task AfterPotionDiscarded(PotionModel potion)
    {
        if (potion.Owner != Owner || UnstablePotions.IsUnstable(potion) || IsUsedUp)
        {
            return;
        }

        Flash();
        int gain = Math.Min(DynamicVars["PotionSlots"].IntValue, MaxSlots - SlotsGained);
        SlotsGained += gain;
        await PlayerCmd.GainMaxPotionCount(gain, Owner);
    }
}
