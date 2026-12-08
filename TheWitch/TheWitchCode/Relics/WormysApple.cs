using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Relics;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Vfx;
using MegaCrit.Sts2.Core.Rooms;
using TheWitch.TheWitchCode.Cards;

namespace TheWitch.TheWitchCode.Relics;

/// <summary>
/// Wormy's Apple: on pickup, gain Max HP (per base-game BigMushroom). The first few Status cards that enter
/// any of your combat piles each combat are transformed into a <see cref="Wormy" /> (same pile, same spot).
/// <para>
/// "Received" = a card entering a combat pile from nowhere: <see cref="AbstractModel.AfterCardChangedPiles" />
/// with <c>oldPileType == None</c>, which fires at the END of <c>CardPileCmd.Add</c> (after its fly-in tween),
/// so the transform never races the add's own visuals. The opening deck is placed with <c>AddInternal</c> and
/// fires no hook, and a transform reports the target pile as its old pile, so a Wormy never re-triggers.
/// </para>
/// </summary>
public sealed class WormysApple : WitchRelic
{
    private const string ReplacementsKey = "Replacements";

    /// <summary>Statuses still to be replaced this combat. Plain field: combat state is never saved.</summary>
    private int _remaining;

    private bool _inCombat;

    public override RelicRarity Rarity => RelicRarity.Shop;

    public override bool HasUponPickupEffect => true;

    public override bool ShowCounter => IsMutable && _inCombat;

    public override int DisplayAmount => IsMutable ? _remaining : 0;

    protected override IEnumerable<IHoverTip> ExtraHoverTips => [
        HoverTipFactory.FromCard<Wormy>(),
    ];

    protected override IEnumerable<DynamicVar> CanonicalVars => [
        new MaxHpVar(12m),
        new DynamicVar(ReplacementsKey, 3m),
    ];

    public override async Task AfterObtained()
    {
        await CreatureCmd.GainMaxHp(Owner.Creature, DynamicVars.MaxHp.BaseValue);
    }

    public override Task BeforeCombatStart()
    {
        _inCombat = true;
        SetRemaining(DynamicVars[ReplacementsKey].IntValue);
        return Task.CompletedTask;
    }

    public override Task AfterCombatEnd(CombatRoom room)
    {
        _inCombat = false;
        SetRemaining(0);
        Status = RelicStatus.Normal;
        return Task.CompletedTask;
    }

    public override async Task AfterCardChangedPiles(CardModel card, PileType oldPileType, AbstractModel? clonedBy)
    {
        if (_remaining <= 0
            || oldPileType != PileType.None
            || card.Owner != Owner
            || card.Type != CardType.Status
            || card is Wormy
            || card.Pile is not { IsCombatPile: true }
            || !card.IsTransformable
            || !CombatManager.Instance.IsInProgress
            || CombatManager.Instance.IsEnding)
        {
            return;
        }

        SetRemaining(_remaining - 1);
        Flash();

        NWormyImpactVfx? wormyImpact = NWormyImpactVfx.Create(Owner.Creature);
        if (wormyImpact != null)
        {
            Owner.Creature.GetVfxContainer()?.AddChildSafely(wormyImpact);
        }

        await CardCmd.TransformTo<Wormy>(card);
    }

    private void SetRemaining(int value)
    {
        _remaining = Math.Max(0, value);
        if (_inCombat)
        {
            Status = _remaining > 0 ? RelicStatus.Normal : RelicStatus.Disabled;
        }
        InvokeDisplayAmountChanged();
    }
}
