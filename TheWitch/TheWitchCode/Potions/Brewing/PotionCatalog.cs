using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.PotionPools;
using MegaCrit.Sts2.Core.Models.Potions;
using MegaCrit.Sts2.Core.Random;
using TheWitch.TheWitchCode.Character;
using TheWitch.TheWitchCode.Ui;

namespace TheWitch.TheWitchCode.Potions.Brewing;

/// <summary>
/// Query layer over every registered potion (<see cref="ModelDb.AllPotions" />), filtering by
/// <see cref="PotionOrientation" /> and <see cref="PotionRarity" />.
/// Returns canonical potion models; call <c>.ToMutable()</c> + <c>PotionCmd.TryToProcure</c> to actually grant one.
/// </summary>
public static class PotionCatalog
{
    /// <summary>Every registered potion, canonical instances.</summary>
    public static IEnumerable<PotionModel> All => ModelDb.AllPotions;

    /// <summary>
    /// The potions the Witch character can actually roll: the mod's own <see cref="WitchPotionPool" /> plus the
    /// base-game <see cref="SharedPotionPool" />. Excludes other characters' pools (Defect/Ironclad/Silent/...) and
    /// the Event/Token/Deprecated pools and the mod's own <see cref="WitchTokenPotionPool" /> — mirrors how
    /// <c>PotionFactory.GetPotionOptions</c> builds a character's
    /// options. Use this for any "make a potion" effect so off-color potions never leak in.
    /// </summary>
    public static IEnumerable<PotionModel> WitchAndShared =>
        All.Where(p => p.Pool is WitchPotionPool or SharedPotionPool);

    /// <summary>
    /// Potions that can legitimately appear as a normal random result for the Witch: <see cref="WitchAndShared" />
    /// (so off-character potions never leak in) restricted to Common/Uncommon/Rare (so Token/Event payload-only
    /// potions are excluded). This is the pool every "make / brew / upgrade a potion" effect draws from.
    /// </summary>
    public static IEnumerable<PotionModel> Randomizable =>
        WitchAndShared.Where(p => p.Rarity is PotionRarity.Common or PotionRarity.Uncommon or PotionRarity.Rare);

    /// <summary>Master filter. All arguments are optional and AND-ed together.</summary>
    /// <param name="orientation">Restrict to this orientation if set.</param>
    /// <param name="rarity">Restrict to this rarity if set.</param>
    /// <param name="randomizableOnly">When true, exclude Token/Event payload-only potions.</param>
    /// <param name="excludeHealing">
    /// When true (default), exclude everything <see cref="IsCombatCreatable" /> rejects: potions that can heal the
    /// player, plus Entropic Brew. Every Query caller is an in-combat "create a potion" effect, and the design
    /// rule is that combat-created potions can never heal — only pass false for a non-creation query.
    /// </param>
    public static IEnumerable<PotionModel> Query(
        PotionOrientation? orientation = null,
        PotionRarity? rarity = null,
        bool randomizableOnly = true,
        bool excludeHealing = true)
    {
        IEnumerable<PotionModel> q = randomizableOnly ? Randomizable : All;

        if (orientation.HasValue) q = q.Where(p => PotionTraits.OrientationOf(p) == orientation.Value);
        if (rarity.HasValue) q = q.Where(p => p.Rarity == rarity.Value);
        if (excludeHealing) q = q.Where(IsCombatCreatable);

        return q;
    }

    /// <summary>
    /// Whether an in-combat "create a potion" effect may hand this potion out. Healing potions never; nor Entropic
    /// Brew: used mid-combat it fills every empty slot from the OUT-of-combat pool (Fruit Juice, Blood Potion, ...),
    /// and those results are stable, so an Unstable brew would turn potion generation into a healing source.
    /// </summary>
    public static bool IsCombatCreatable(PotionModel potion) =>
        potion is not EntropicBrew && !PotionTraits.IsHealing(potion);

    /// <summary>Pick a random potion from <paramref name="pool" />, or null if empty.</summary>
    public static PotionModel? Random(IEnumerable<PotionModel> pool, Rng rng)
    {
        List<PotionModel> list = pool.ToList();
        return list.Count == 0 ? null : rng.NextItem(list);
    }

    /// <summary>Size of a built-in potion draft (<see cref="Draft" />).</summary>
    public const int DraftChoices = 2;

    /// <summary>
    /// Built-in potion draft (the Brew trio): the player chooses 1 of <see cref="DraftChoices" /> distinct
    /// potions drawn from <paramref name="pool" /> by weight, without replacement (each pick is removed before
    /// the next, so a heavy entry can't fill both slots). <paramref name="pool" /> must enumerate in the same
    /// order on every client (it is a hard-coded table), so the synced <paramref name="rng" /> rolls the same
    /// options everywhere and the choice syncs as a list index.
    /// </summary>
    public static async Task<PotionModel?> Draft(
        IEnumerable<WeightedPotion> pool, PlayerChoiceContext context, Player player, Rng rng)
    {
        List<WeightedPotion> list = pool.Where(e => e.Weight > 0).ToList();
        List<PotionModel> options = [];
        for (int i = 0; i < DraftChoices && list.Count > 0; i++)
        {
            int roll = rng.NextInt(list.Sum(e => e.Weight));
            int index = 0;
            while (roll >= list[index].Weight)
            {
                roll -= list[index].Weight;
                index++;
            }
            options.Add(list[index].Potion);
            list.RemoveAt(index);
        }
        return await PotionSelectCmd.FromChoosePotionScreen(context, options, player, DraftPrompt);
    }

    private static LocString DraftPrompt => new("static_hover_tips", "THEWITCH-BREW_PROMPT.title");
}

/// <summary>A loot-table entry: a canonical potion and its relative draw weight (see <see cref="PotionCatalog.Draft" />).</summary>
public readonly record struct WeightedPotion(PotionModel Potion, int Weight);
