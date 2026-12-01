using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.ValueProps;
using TheWitch.TheWitchCode.Extensions;
using TheWitch.TheWitchCode.Powers;

namespace TheWitch.TheWitchCode.Cards;

/// <summary>
/// Incant (starter): block, plus Hex if you have already drunk a potion this turn — the second half of the
/// starting deck's potion loop (Harvest generates, Incant pays off). The condition reads combat history
/// (<see cref="PotionUsedEntry" /> + <c>HappenedThisTurn</c>) rather than instance state, so nothing needs
/// serializing. Potion-first sequencing is the point: the Hex is the reward for leading with the potion.
/// The card only asks for a target once the Hex is live (base-game Shiv / Mad Science dynamic TargetType). MP-safe:
/// the condition reads lockstep combat history, so every client agrees at execution. A target-less play queued
/// behind a still-pending potion use fails PlayCardAction's IsValidTarget once the potion resolves and is
/// cancelled on every client alike (card stays in hand, no energy spent).
/// </summary>
public sealed class Incant : WitchCard
{
    public override Artists.Artist? ArtBy => Artists.Artist.Vuwa;

    public override bool GainsBlock => true;

    protected override IEnumerable<IHoverTip> ExtraHoverTips => [
        HoverTipFactory.FromPower<HexPower>(),
    ];

    protected override IEnumerable<DynamicVar> CanonicalVars => [
        new BlockVar(7m, ValueProp.Move),
        new PowerVar<HexPower>(1m)
    ];

    private bool UsedPotionThisTurn => CombatManager.Instance.History.Entries
        .OfType<PotionUsedEntry>()
        .Any(e => e.Actor == Owner.Creature && e.HappenedThisTurn(CombatState));

    protected override bool ShouldGlowGoldInternal => UsedPotionThisTurn;

    public override TargetType TargetType =>
        CombatState != null && UsedPotionThisTurn ? TargetType.AnyEnemy : TargetType.Self;

    public Incant()
        : base(1, CardType.Skill, CardRarity.Basic, TargetType.Self)
    {
    }

    protected override async Task OnPlay(PlayerChoiceContext choiceContext, CardPlay cardPlay)
    {
        await CreatureCmd.GainBlock(Owner.Creature, DynamicVars.Block.BaseValue, ValueProp.Move, cardPlay);

        if (UsedPotionThisTurn && cardPlay.Target != null)
        {
            await PowerCmd.Apply<HexPower>(choiceContext, cardPlay.Target, DynamicVars.Hex().BaseValue, Owner.Creature, this);
        }
    }

    protected override void OnUpgrade() 
    {
        DynamicVars.Block.UpgradeValueBy(3m);
    }
}
