using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Potions;
using TheWitch.TheWitchCode.Potions;
using TheWitch.TheWitchCode.Potions.Brewing;

namespace TheWitch.TheWitchCode.Cards;

public sealed class StonyBrew : OrientationBrewCard
{
    public override Artists.Artist? ArtBy => Artists.Artist.Vuwa;

    protected override PotionOrientation Orientation => PotionOrientation.Defensive;

    // This list IS the card's draft pool. Weight defaults to the potion's rarity (Common 4 / Uncommon 2 /
    // Rare 1, see OrientationBrewCard.Brew); pass a number to override, e.g. Brew<FirePotion>(6).
    protected override IEnumerable<WeightedPotion> LootTable => [
        Brew<BlockPotion>(4),
        Brew<SpeedPotion>(3),
        Brew<DexterityPotion>(2),
        Brew<SkillPotion>(2),
        Brew<WeakPotion>(2),
        Brew<HeartOfIron>(1),
        Brew<LiquidBronze>(1),
        Brew<ShacklingPotion>(1),
        Brew<ShipInABottle>(1),
    ];
}
