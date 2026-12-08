using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Potions;
using TheWitch.TheWitchCode.Potions;
using TheWitch.TheWitchCode.Potions.Brewing;

namespace TheWitch.TheWitchCode.Cards;

public sealed class WickedBrew : OrientationBrewCard
{
    public override Artists.Artist? ArtBy => Artists.Artist.Vuwa;

    protected override PotionOrientation Orientation => PotionOrientation.Offensive;

    // This list IS the card's draft pool. Weight defaults to the potion's rarity (Common 4 / Uncommon 2 /
    // Rare 1, see OrientationBrewCard.Brew); pass a number to override, e.g. Brew<FirePotion>(6).
    protected override IEnumerable<WeightedPotion> LootTable => [
        Brew<CursedBottle>(6),
        Brew<Fertilizer>(6),
        Brew<FirePotion>(3),
        Brew<ExplosiveAmpoule>(3),
        Brew<FlexPotion>(3),
        Brew<VulnerablePotion>(2),
        Brew<StrengthPotion>(2),
        Brew<AttackPotion>(2),
        Brew<PowderedDemise>(1),
        Brew<BlessingOfTheForge>(1),
    ];
}
