using System.Linq;
using MegaCrit.Sts2.Core.AutoSlay;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;

namespace TheWitch.TheWitchCode.Ui;

/// <summary>
/// The potion analog of the base game's RelicSelectCmd: MP-synced pick-one over
/// <see cref="NChoosePotionScreen" />. The choice syncs as a plain list index
/// (PlayerChoiceSynchronizer), so <paramref name="potions" /> must be built in the same order on every
/// client (ModelDb registration order is — never shuffle it). Wrapped in the
/// SignalPlayerChoiceBegun/Ended bracket like CardSelectCmd's in-combat screens.
/// </summary>
public static class PotionSelectCmd
{
    private static bool ShouldSelectLocal(Player player) =>
        LocalContext.IsMe(player) && RunManager.Instance.NetService.Type != NetGameType.Replay;

    public static async Task<PotionModel?> FromChoosePotionScreen(
        PlayerChoiceContext context, IReadOnlyList<PotionModel> potions, Player player, LocString header)
    {
        if (potions.Count <= 1)
        {
            // Zero or one option: no overlay, no sync (every client short-circuits identically).
            return potions.Count == 0 ? null : potions[0];
        }

        await context.SignalPlayerChoiceBegun(player, PlayerChoiceOptions.None);
        PotionModel? potion = await ChooseSynced(potions, player, header);
        await context.SignalPlayerChoiceEnded();
        return potion;
    }

    /// <summary>
    /// The synced pick itself, without the action-queue bracket: for choices made outside a game action, such as
    /// a reward's OnSelect on the rewards screen (base-game CardReward reserves / syncs its choice the same way).
    /// Every client calls this; the owner shows the overlay, the others wait for the owner's index.
    /// </summary>
    /// <param name="canSkip">Offer the Skip button (a reward that stays claimable); a skip returns null on every client.</param>
    public static async Task<PotionModel?> ChooseSynced(
        IReadOnlyList<PotionModel> potions, Player player, LocString header, bool canSkip = false)
    {
        if (potions.Count <= 1 && !canSkip)
        {
            return potions.Count == 0 ? null : potions[0];
        }

        uint choiceId = RunManager.Instance.PlayerChoiceSynchronizer.ReserveChoiceId(player);
        PotionModel? potion;
        if (ShouldSelectLocal(player))
        {
            // The AutoSlay smoke-test bot has no handler for this Witch overlay (it stalled a run on
            // Distill until the 300s room timeout); resolve like TestMode instead of opening it.
            NChoosePotionScreen? screen = AutoSlayer.IsActive ? null : NChoosePotionScreen.ShowScreen(potions, header, canSkip);
            // TestMode has no UI — resolve deterministically to the first option.
            potion = screen == null ? potions.FirstOrDefault() : await screen.PotionSelected();
            int index = potion == null ? -1 : potions.ToList().IndexOf(potion);
            RunManager.Instance.PlayerChoiceSynchronizer.SyncLocalChoice(player, choiceId, PlayerChoiceResult.FromIndex(index));
        }
        else
        {
            int index = (await RunManager.Instance.PlayerChoiceSynchronizer.WaitForRemoteChoice(player, choiceId)).AsIndex();
            potion = index < 0 ? null : potions[index];
        }
        return potion;
    }
}
