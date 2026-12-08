using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using TheWitch.TheWitchCode.Powers;
using TheWitch.TheWitchCode.Extensions;

namespace TheWitch.TheWitchCode.Cards;

/// <summary>Cursed Spellbook: a free surge of power with the curse baked in — Energy, cards and Hex on an enemy now, Hex on
/// yourself to pay for it.</summary>
public sealed class CursedSpellbook : WitchCard
{
    /// <summary>Hex applied to the target. The "HexPower" var is the Hex the Witch gains herself.</summary>
    private const string EnemyHexKey = "EnemyHex";

    public override Artists.Artist? ArtBy => Artists.Artist.Vuwa;

    protected override IEnumerable<IHoverTip> ExtraHoverTips => [
        HoverTipFactory.FromPower<HexPower>(),
    ];

    public override IEnumerable<CardKeyword> CanonicalKeywords => [CardKeyword.Exhaust];

    protected override IEnumerable<DynamicVar> CanonicalVars => [
        new EnergyVar(2),
        new CardsVar(3),
        new DynamicVar(EnemyHexKey, 3m),
        new PowerVar<HexPower>(3m)
    ];

    public CursedSpellbook()
        : base(0, CardType.Skill, CardRarity.Rare, TargetType.AnyEnemy)
    {
    }

    protected override async Task OnPlay(PlayerChoiceContext choiceContext, CardPlay cardPlay)
    {
        await CreatureCmd.TriggerAnim(Owner.Creature, "Cast", Owner.Character.CastAnimDelay);
        await PlayerCmd.GainEnergy(DynamicVars.Energy.BaseValue, Owner);
        await CardPileCmd.Draw(choiceContext, DynamicVars.Cards.IntValue, Owner);
        ArgumentNullException.ThrowIfNull(cardPlay.Target);
        await PowerCmd.Apply<HexPower>(choiceContext, cardPlay.Target, DynamicVars[EnemyHexKey].BaseValue, Owner.Creature, this);
        await PowerCmd.Apply<HexPower>(choiceContext, Owner.Creature, DynamicVars.Hex().BaseValue, Owner.Creature, this);
    }

    // Upgrade softens the curse: gain 2 Hex instead of 3.
    protected override void OnUpgrade()
    {
        DynamicVars.Energy.UpgradeValueBy(1);
        DynamicVars.Cards.UpgradeValueBy(1);
    }
}
