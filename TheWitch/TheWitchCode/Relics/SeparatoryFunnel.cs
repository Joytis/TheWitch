using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Relics;
using MegaCrit.Sts2.Core.Factories;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using TheWitch.TheWitchCode.Rewards;

namespace TheWitch.TheWitchCode.Relics;

/// <summary>
/// Separatory Funnel: every potion reward after a combat becomes a choice of two. Each top-level
/// <see cref="PotionReward" /> is swapped for a <see cref="PotionChoiceReward" /> (one reward button that opens the
/// Witch potion-choice overlay) holding the original potion plus a second, different one. Runs in
/// <see cref="TryModifyRewardsLate" /> so potion rewards other relics add are converted too; rewards are already
/// populated at that point (RewardsSet populates before the modify hooks), so the original's potion is known and
/// blacklisted from the second roll.
/// </summary>
public sealed class SeparatoryFunnel : WitchRelic
{
    public override RelicRarity Rarity => RelicRarity.Rare;

    public override bool TryModifyRewardsLate(Player player, List<Reward> rewards, AbstractRoom? room)
    {
        if (player != Owner || room?.RoomType is not (RoomType.Monster or RoomType.Elite or RoomType.Boss))
        {
            return false;
        }

        bool modified = false;
        for (int i = 0; i < rewards.Count; i++)
        {
            if (rewards[i] is not PotionReward { Potion: { } potion })
            {
                continue;
            }

            PotionModel other = PotionFactory.CreateRandomPotionOutOfCombat(
                player, player.PlayerRng.Rewards, [potion.CanonicalInstance]).ToMutable();
            rewards[i] = new PotionChoiceReward(player, [potion, other]);
            modified = true;
        }

        if (modified)
        {
            Flash();
        }
        return modified;
    }
}
