using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using TheWitch.TheWitchCode.Extensions;
using WitchCharacter = TheWitch.TheWitchCode.Character.Witch;

namespace TheWitch.TheWitchCode.Patches;

/// <summary>
/// Multiplayer treasure room: a hand that wins a relic grabs it with the Paper texture, then switches to
/// Rock and pulls back holding it (<see cref="NHandImage.GrabRelic" />). The Witch has a dedicated
/// palm-side "clasp" fist for carrying the relic. The game has no texture slot for it, so this swaps the
/// texture when the relic holder is reparented onto the hand: <c>GrabRelic</c> sets Rock, then calls
/// <c>holder.Reparent(this)</c>, whose child_entered_tree fires synchronously in the same frame.
/// </summary>
[HarmonyPatch(typeof(NHandImage), nameof(NHandImage._Ready))]
public static class WitchHandClaspPatch
{
    public static readonly string ClaspTexturePath = "multiplayer_hand_witch_clasp.png".CharacterUiPath();

    [HarmonyPostfix]
    private static void Postfix(NHandImage __instance)
    {
        if (__instance.Player?.Character is not WitchCharacter) return;

        TextureRect textureRect = __instance.GetNode<TextureRect>("TextureRect");
        __instance.ChildEnteredTree += node =>
        {
            if (node is NTreasureRoomRelicHolder)
            {
                textureRect.Texture = PreloadManager.Cache.GetTexture2D(ClaspTexturePath);
            }
        };
    }
}
