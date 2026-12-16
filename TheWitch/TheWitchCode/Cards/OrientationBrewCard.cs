using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Models;
using TheWitch.TheWitchCode.Character;
using TheWitch.TheWitchCode.Extensions;
using TheWitch.TheWitchCode.Potions;
using TheWitch.TheWitchCode.Potions.Brewing;
using TheWitch.TheWitchCode.Powers;

namespace TheWitch.TheWitchCode.Cards;

/// <summary>
/// Shared base for the "brew a potion of orientation X" trio (Wicked / Stony / Herbal Brew). Each card
/// drafts an Unstable potion from its HARD-CODED loot table (hand-tuned per card — trim/add freely):
/// choose 1 of <see cref="PotionCatalog.DraftChoices" /> random entries (<see cref="PotionCatalog.Draft" />). The card Exhausts; upgrading removes Exhaust.
/// The Gather Herbs next-is-Rare buff restricts the roll to the table's Rare entries (consumed only
/// when the table has any — inert while tables are all-Common).
/// </summary>
public abstract class OrientationBrewCard : WitchCard, IFillsPotionBelt
{
    protected abstract PotionOrientation Orientation { get; }

    /// <summary>The card's roll pool: canonical potions with relative weights. Build entries with <see cref="Brew{T}" />.</summary>
    protected abstract IEnumerable<WeightedPotion> LootTable { get; }

    /// <summary>Default weight per potion rarity: generic potions show up often, strong ones rarely.</summary>
    public const int CommonWeight = 4, UncommonWeight = 2, RareWeight = 1;

    /// <summary>
    /// A loot-table entry for <typeparamref name="T" />. Without <paramref name="weight" />, the weight follows the
    /// potion's rarity (<see cref="CommonWeight" /> / <see cref="UncommonWeight" /> / <see cref="RareWeight" />;
    /// Event/Token potions count as Uncommon). Pass a weight to override it.
    /// </summary>
    protected static WeightedPotion Brew<T>(int? weight = null) where T : PotionModel
    {
        PotionModel potion = ModelDb.Potion<T>();
        return new WeightedPotion(potion, weight ?? potion.Rarity switch
        {
            PotionRarity.Common => CommonWeight,
            PotionRarity.Rare => RareWeight,
            _ => UncommonWeight,
        });
    }

    protected override IEnumerable<IHoverTip> ExtraHoverTips => [
        UnstablePotions.UnstableHoverTip,
    ];

    public override IEnumerable<CardKeyword> CanonicalKeywords => [CardKeyword.Exhaust];

    protected OrientationBrewCard(int energyCost = 1, CardRarity rarity = CardRarity.Common)
        : base(energyCost, CardType.Skill, rarity, TargetType.Self)
    {
    }

    protected override void OnUpgrade() => RemoveKeyword(CardKeyword.Exhaust);

    protected override async Task OnPlay(PlayerChoiceContext choiceContext, CardPlay cardPlay)
    {
        await CreatureCmd.TriggerAnim(Owner.Creature, "Cast", Owner.Character.CastAnimDelay);

        List<WeightedPotion> pool = LootTable.ToList();
        List<WeightedPotion> rares = pool.Where(e => e.Potion.Rarity == PotionRarity.Rare).ToList();
        if (rares.Count > 0 && await NextPotionRarePower.TryConsume(Owner))
        {
            pool = rares;
        }

        PotionModel? potion = await PotionCatalog.Draft(
            pool, choiceContext, Owner, Owner.RunState.Rng.CombatPotionGeneration);

        if (potion != null)
        {
            // Orientation-coded splash: red = offensive, blue = defensive, green = utility.
            WitchFx.Splash(Owner.Creature, Orientation switch
            {
                PotionOrientation.Offensive => new Godot.Color("d04545"),
                PotionOrientation.Defensive => new Godot.Color("4a7bd0"),
                _ => WitchFx.WitchGreen,
            });

            await Witch.ProducePotion(potion, Owner, Witch.PotionMode.Unstable);
        }
    }
}
