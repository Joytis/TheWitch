using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Potions;
using TheWitch.TheWitchCode.Potions.Brewing;

namespace TheWitch.TheWitchCode.Cards;

public sealed class HerbalBrew : OrientationBrewCard
{
    public override Artists.Artist? ArtBy => Artists.Artist.Vuwa;

    protected override PotionOrientation Orientation => PotionOrientation.Utility;

    public HerbalBrew() : base(1, CardRarity.Uncommon)
    {
    }

    // This list IS the card's draft pool. Weight defaults to the potion's rarity (Common 4 / Uncommon 2 /
    // Rare 1, see OrientationBrewCard.Brew); pass a number to override, e.g. Brew<FirePotion>(6).
    protected override IEnumerable<WeightedPotion> LootTable => [
        Brew<SwiftPotion>(4),
        Brew<CureAll>(3),
        Brew<Clarity>(3),
        Brew<ColorlessPotion>(2),
        Brew<PowerPotion>(2),
        Brew<StableSerum>(2),
        Brew<Duplicator>(1),
        Brew<RadiantTincture>(1),
        Brew<TouchOfInsanity>(1),
        Brew<GlowwaterPotion>(1),
        Brew<GamblersBrew>(1),
    ];
}
