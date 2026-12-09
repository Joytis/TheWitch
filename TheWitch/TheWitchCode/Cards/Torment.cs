using System;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.ValueProps;
using TheWitch.TheWitchCode.Powers;

namespace TheWitch.TheWitchCode.Cards;

/// <summary>
/// Marker for attacks that don't burn the target's Hex — <see cref="HexPower" /> skips its
/// after-attack stack loss when the attacking card implements this. (No card implements it right now;
/// Torment did until its rework.)
/// </summary>
public interface IHexPreserving;

/// <summary>
/// Torment: a free sting whose curse escalates — applies Hex that grows each time THIS card is played this combat
/// (Rampage-style: each copy keeps its own count). The count is a plain field on the combat instance, so it dies with
/// the combat clone and is carried by in-combat copies/previews the way Rampage carries its damage; it is shown live
/// through the base-game calculated-var shape (<c>CalculationBaseVar</c> + <c>CalculationExtraVar</c> + <c>CalculatedVar</c>).
/// </summary>
public sealed class Torment : WitchCard
{
    private const string CalculatedHexKey = "CalculatedHex";

    public override Artists.Artist? ArtBy => Artists.Artist.Joytis;

    protected override IEnumerable<IHoverTip> ExtraHoverTips => [
        HoverTipFactory.FromPower<HexPower>(),
    ];

    protected override IEnumerable<DynamicVar> CanonicalVars => [
        new DamageVar(5m, ValueProp.Move),
        new CalculationBaseVar(1m),
        new CalculationExtraVar(1m),
        new CalculatedVar(CalculatedHexKey).WithMultiplier((card, _) => ((Torment)card)._timesPlayed),
    ];

    private int _timesPlayed;

    public Torment()
        : base(0, CardType.Attack, CardRarity.Uncommon, TargetType.AnyEnemy)
    {
    }

    protected override async Task OnPlay(PlayerChoiceContext choiceContext, CardPlay cardPlay)
    {
        ArgumentNullException.ThrowIfNull(cardPlay.Target);

        // Read before counting this play, so the first play applies the base amount.
        decimal hex = ((CalculatedVar)DynamicVars[CalculatedHexKey]).Calculate(cardPlay.Target);
        _timesPlayed++;

        await DamageCmd.Attack(DynamicVars.Damage.BaseValue)
            .FromCard(this, cardPlay)
            .Targeting(cardPlay.Target)
            .WithHitFx(VfxCmd.slashPath)
            .Execute(choiceContext);

        if (cardPlay.Target.IsAlive)
        {
            await PowerCmd.Apply<HexPower>(choiceContext, cardPlay.Target, hex, Owner.Creature, this);
        }
    }

    protected override void OnUpgrade() => DynamicVars.CalculationExtra.UpgradeValueBy(1m);
}
