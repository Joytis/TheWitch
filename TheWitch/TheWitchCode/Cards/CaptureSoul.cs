using System;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Saves.Runs;
using MegaCrit.Sts2.Core.ValueProps;
using TheWitch.TheWitchCode.Extensions;
using TheWitch.TheWitchCode.Powers;

namespace TheWitch.TheWitchCode.Cards;

/// <summary>
/// Capture Soul: each kill is bottled forever — this copy permanently applies +<see cref="HexPerKill" /> Hex per
/// enemy it has killed (on top of <see cref="BaseHex" />), across combats and save/load (<c>[SavedProperty]</c> + DeckVersion propagation, the base-game
/// GeneticAlgorithm pattern — the setter mutates the var's BaseValue so deck previews render it too).
/// </summary>
public sealed class CaptureSoul : WitchCard
{
    public override Artists.Artist? ArtBy => Artists.Artist.Joytis;

    private const int BaseHex = 2;

    private const string HexPerKillKey = "HexPerKill";

    private int _bonusHex;

    [SavedProperty]
    public int BonusHex
    {
        get => _bonusHex;
        set
        {
            AssertMutable();
            _bonusHex = value;
            DynamicVars.Hex().BaseValue = BaseHex + _bonusHex;
        }
    }

    public override IEnumerable<CardKeyword> CanonicalKeywords => [CardKeyword.Exhaust];

    protected override IEnumerable<IHoverTip> ExtraHoverTips => [
        HoverTipFactory.FromPower<HexPower>(),
        HoverTipFactory.Static(StaticHoverTip.Fatal),
    ];

    protected override IEnumerable<DynamicVar> CanonicalVars => [
        new DamageVar(10m, ValueProp.Move),
        new PowerVar<HexPower>(BaseHex + BonusHex),
        new DynamicVar(HexPerKillKey, 2m),
    ];

    public CaptureSoul()
        : base(0, CardType.Attack, CardRarity.Rare, TargetType.AnyEnemy)
    {
    }

    protected override async Task OnPlay(PlayerChoiceContext choiceContext, CardPlay cardPlay)
    {
        ArgumentNullException.ThrowIfNull(cardPlay.Target);

        decimal hex = DynamicVars.Hex().BaseValue;

        await DamageCmd.Attack(DynamicVars.Damage.BaseValue)
            .FromCard(this, cardPlay)
            .Targeting(cardPlay.Target)
            .WithHitFx(VfxCmd.slashPath, null, "heavy_attack.mp3")
            .Execute(choiceContext);

        if (cardPlay.Target.IsAlive)
        {
            await PowerCmd.Apply<HexPower>(choiceContext, cardPlay.Target, hex, Owner.Creature, this);
        }
        else
        {
            // Kill: this copy grows permanently — buff the combat instance AND its deck version so the
            // bonus survives the combat and the run save (GeneticAlgorithm pattern).
            int perKill = DynamicVars[HexPerKillKey].IntValue;
            BonusHex += perKill;
            if (DeckVersion is CaptureSoul deckCopy)
            {
                deckCopy.BonusHex += perKill;
            }
        }
    }

    protected override void OnUpgrade() => DynamicVars.Damage.UpgradeValueBy(3m);
}
