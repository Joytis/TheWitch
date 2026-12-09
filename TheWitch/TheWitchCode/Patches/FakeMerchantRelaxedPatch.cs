using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Events.Custom;

namespace TheWitch.TheWitchCode.Patches;

/// <summary>
/// The Fake Merchant event shows each player's combat visuals and plays <c>relaxed_loop</c> on them
/// (<c>NFakeMerchant.StartCharacterAnimation</c>). Base-game combat rigs carry that animation; the
/// Witch's lives on her shop rig instead, so for her visuals this swaps the combat SpineSprite onto the
/// shop skeleton before the game starts the animation. The shop rig's origin is the PSD canvas centre
/// (feet ~1316 skeleton units below it), so the body is lifted to stand on the combat feet line, at the
/// combat rig's scale (both PSDs share the same character scale).
/// </summary>
[HarmonyPatch(typeof(NFakeMerchant), "StartCharacterAnimation")]
public static class FakeMerchantRelaxedPatch
{
    private const string CombatSkelData = "res://TheWitch/animation/combat/witch_combat_skel_data.tres";
    private const string ShopSkelData = "res://TheWitch/animation/shop/witch_shop_skel_data.tres";
    private const float ShopFeetY = 1316f;

    [HarmonyPrefix]
    private static void Prefix(NCreatureVisuals visuals)
    {
        if (visuals.Body is not { } body || body.Get("skeleton_data_res").As<Resource>()?.ResourcePath != CombatSkelData)
        {
            return;
        }

        body.Set("skeleton_data_res", ResourceLoader.Load<Resource>(ShopSkelData));
        body.Position = new Vector2(0f, -ShopFeetY * body.Scale.Y);
    }
}
