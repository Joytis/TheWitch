using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Relics;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.HoverTips;
using TheWitch.TheWitchCode.Cards;
using TheWitch.TheWitchCode.Powers;

namespace TheWitch.TheWitchCode.Relics;

/// <summary>
/// Cozy Nest: at the start of combat, summon a Crow Familiar+ — one UPGRADED stack of
/// <see cref="CrowFamiliarPower" />, same as playing an upgraded Crow Familiar (the power
/// spawns the pet and produces upgraded turn-start token cards; mirrors WitchCard.GainFamiliar).
/// </summary>
public sealed class CozyNest : WitchRelic
{
    public override RelicRarity Rarity => RelicRarity.Rare;

    protected override IEnumerable<IHoverTip> ExtraHoverTips => [
        Familiars.HoverTip,
        HoverTipFactory.FromPower<CrowFamiliarPower>(),
        HoverTipFactory.FromCard<DarkOmen>(true),
        HoverTipFactory.FromCard<Shiny>(true),
    ];

    public override async Task BeforeCombatStart()
    {
        Flash();
        await PowerCmd.Apply<CrowFamiliarPower>(new ThrowingPlayerChoiceContext(), Owner.Creature, 1m, Owner.Creature, null);
        if (Owner.Creature.GetPower<CrowFamiliarPower>() is { } power)
        {
            power.UpgradedStacks++;
        }
    }
}
