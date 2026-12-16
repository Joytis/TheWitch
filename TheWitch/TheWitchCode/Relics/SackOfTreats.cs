using System.Runtime.CompilerServices;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Relics;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Enchantments;
using MegaCrit.Sts2.Core.Nodes.Cards;
using WitchFamiliarCard = TheWitch.TheWitchCode.Cards.WitchFamiliarCard;
using TheWitch.TheWitchCode.Powers;

namespace TheWitch.TheWitchCode.Relics;

/// <summary>
/// Sack of Treats: every familiar card created for you comes with a random enchantment. Listens to
/// <c>AfterCardGeneratedForCombat</c>, so every creation path counts: familiar turn-start tokens, Command,
/// Call the Pack, Swarm, Refuse Pile, random familiar cards. Enchants the card where it landed (the base-game
/// Blade of Ink shape: enchanting a card already in hand).
///
/// The pool is every base-game enchantment MINUS <see cref="Excluded" />, the ones that do nothing or harm on a
/// one-shot, Exhaust, generated-into-hand token. Other mods' enchantments are never rolled: they can't be vetted
/// (or excluded) without access to them. Each candidate must also pass
/// its own <see cref="EnchantmentModel.CanEnchant" /> (Sharp only on attacks, Nimble only on Block cards, ...).
/// Rolled on the synced combat card-generation rng over the candidates sorted by id (never raw ModelDb order,
/// which depends on each client's mod load order), so every MP client picks the same one.
/// </summary>
public sealed class SackOfTreats : WitchRelic
{
    /// <summary>Enchantments that never go on a familiar token.</summary>
    private static readonly HashSet<Type> Excluded =
    [
        typeof(Clone),              // Rest Site duplication: tokens never reach the deck
        typeof(Corrupted),          // costs HP
        typeof(Goopy),              // permanent Block growth on a card that exhausts
        typeof(Imbued),             // autoplays at combat start only
        typeof(Momentum),           // grows on repeat plays; tokens are played once
        typeof(PerfectFit),         // shuffle placement
        typeof(SlumberingEssence),  // marginal end-of-turn cost discount
        typeof(TezcatarasEmber),    // Eternal + free: an Ancient's signature, not a sack treat
        typeof(RoyallyApproved),    // Innate is meaningless on a token; Retain is Steady's job
        typeof(SoulsPower),         // Breaks the game in half
        typeof(DeprecatedEnchantment),
    ];

    /// <summary>Amount per enchantment that has one; everything else gets 1.</summary>
    private static readonly Dictionary<Type, decimal> Amounts = new()
    {
        [typeof(Sharp)] = 3m,
        [typeof(Vigorous)] = 5m,
        [typeof(Nimble)] = 3m,
        [typeof(Adroit)] = 3m,
        [typeof(Swift)] = 1m,
        [typeof(Sown)] = 1m,
    };

    public override RelicRarity Rarity => RelicRarity.Uncommon;

    protected override IEnumerable<IHoverTip> ExtraHoverTips => [
        Familiars.HoverTip,
    ];

    public override Task AfterCardGeneratedForCombat(CardModel card, Player? creator)
    {
        if (card is WitchFamiliarCard && card.Owner == Owner && card.Enchantment == null)
        {
            Enchant(card);
        }
        return Task.CompletedTask;
    }

    private void Enchant(CardModel card)
    {
        // Sorted by id: DebugEnchantments follows reflection order (base game, then each mod in the local load
        // order), and peers may load the same mods in different orders (the handshake compares mod SETS), so the
        // same rng roll would index a different enchantment on each client -> state divergence.
        List<EnchantmentModel> options = ModelDb.DebugEnchantments
            .Where(e => IsCandidate(e, card))
            .OrderBy(e => e.Id)
            .ToList();
        if (Owner.RunState.Rng.CombatCardGeneration.NextItem(options) is not { } pick)
        {
            return;
        }

        Flash();
        CardCmd.Enchant(pick.ToMutable(), card, Amounts.GetValueOrDefault(pick.GetType(), 1m));

        // Slither randomizes the cost when the card is DRAWN, which a card generated straight into hand never
        // is: roll it now instead (same rng, range and animation as Slither). Cards created into the draw
        // pile (Swarm) roll on their own when drawn.
        if (card.Enchantment is Slither && card.Pile?.Type == PileType.Hand)
        {
            card.EnergyCost.SetThisCombat(Owner.RunState.Rng.CombatEnergyCosts.NextInt(4));
            NCard.FindOnTable(card)?.PlayRandomizeCostAnim();
        }
    }

    // NoInlining: BirdDebug's SackTest Harmony-patches this method; once the caller tiers up in a Release
    // build the JIT inlines it and the patch no longer applies.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsCandidate(EnchantmentModel enchantment, CardModel card)
    {
        Type type = enchantment.GetType();
        // Base game only: another mod's enchantment can't be vetted for a one-shot token.
        if (type.Assembly != typeof(EnchantmentModel).Assembly)
        {
            return false;
        }
        if (Excluded.Contains(type) || type.Namespace?.EndsWith(".Mocks", StringComparison.Ordinal) == true)
        {
            return false;
        }
        // Inky applies Weak to the card's target: only on cards that hit enemies.
        if (enchantment is Inky && card.TargetType is not (TargetType.AnyEnemy or TargetType.AllEnemies))
        {
            return false;
        }
        return enchantment.CanEnchant(card);
    }
}
