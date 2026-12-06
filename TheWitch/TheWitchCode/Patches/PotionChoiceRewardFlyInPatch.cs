using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.TestSupport;
using TheWitch.TheWitchCode.Rewards;

namespace TheWitch.TheWitchCode.Patches;

/// <summary>
/// The potion fly-in for <see cref="PotionChoiceReward" />. A claimed reward button plays the "fly from the button
/// to the belt" animation only for the base-game PotionReward (a type check inside NRewardButton.GetReward), so a
/// claimed potion choice popped into its slot with no travel. This plays the same call, starting from the chosen
/// potion's own icon on the button (the icon shows both potions side by side; the icon container is the fallback).
/// <para>
/// Timing matters: GetReward animates BEFORE emitting RewardClaimed, because the rewards screen's handler
/// (<c>RewardCollectedFrom</c> → <c>RemoveButton</c>) takes the button out of the tree immediately, after which
/// its GlobalPosition is only its local offset and the potion flew in from the screen's left edge. So this is a
/// prefix on that handler: the claim is complete (ClaimedPotion set) and the button is still laid out.
/// </para>
/// </summary>
[HarmonyPatch(typeof(NRewardsScreen), nameof(NRewardsScreen.RewardCollectedFrom))]
public static class PotionChoiceRewardFlyInPatch
{
    private static readonly AccessTools.FieldRef<NRewardButton, Control> IconContainer =
        AccessTools.FieldRefAccess<NRewardButton, Control>("_iconContainer");

    public static void Prefix(Control button)
    {
        if (TestMode.IsOn
            || button is not NRewardButton { Reward: PotionChoiceReward { ClaimedPotion: { } potion } reward } rewardButton
            || !button.IsInsideTree())
        {
            return;
        }
        Vector2 start = reward.IconGlobalPosition(potion) ?? IconContainer(rewardButton).GlobalPosition;
        NRun.Instance?.GlobalUi.TopBar.PotionContainer.AnimatePotion(potion, start);
    }
}
