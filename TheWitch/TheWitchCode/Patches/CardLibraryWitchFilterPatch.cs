using HarmonyLib;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Screens.CardLibrary;
using TheWitch.TheWitchCode.Character;

namespace TheWitch.TheWitchCode.Patches;

/// <summary>
/// The Card Library's Witch filter (added by BaseLib, matching only <see cref="WitchCardPool" />) also lists the
/// Witch's secondary pools: familiar tokens (<see cref="WitchFamiliarCardPool" />, which also stay under the Misc
/// filter by their Token rarity) and the spawned Wicker chain (<see cref="WitchSpawnedCardPool" />, Rare rarity, so
/// no other filter shows it). Runs after <c>_Ready</c>, once BaseLib's transpiler has registered the filter.
/// </summary>
[HarmonyPatch(typeof(NCardLibrary), "_Ready")]
public static class CardLibraryWitchFilterPatch
{
    public static void Postfix(
        Dictionary<CharacterModel, NCardPoolFilter> ____cardPoolFilters,
        Dictionary<NCardPoolFilter, Func<CardModel, bool>> ____poolFilters)
    {
        if (!____cardPoolFilters.TryGetValue(ModelDb.Character<Witch>(), out NCardPoolFilter? filter)
            || !____poolFilters.TryGetValue(filter, out Func<CardModel, bool>? original))
        {
            MainFile.Logger.Warn("Card Library: no Witch pool filter found; familiar cards stay under Misc only.");
            return;
        }

        ____poolFilters[filter] = c => original(c) || c.Pool is WitchFamiliarCardPool or WitchSpawnedCardPool;
    }
}
