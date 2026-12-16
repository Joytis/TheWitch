using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Potions;
using TheWitch.TheWitchCode.Cards;

namespace TheWitch.TheWitchCode.Ui;

/// <summary>
/// Lights the potion belt red while the local player hovers, selects or drags a potion-creating card
/// (<see cref="IFillsPotionBelt" />) and every belt slot is full: the potion that card makes would be lost.
/// Draws a copy of the game's own "potions full" background (<c>PotionErrorBg</c>, the red flash
/// <see cref="NPotionContainer" /> plays when a potion fails to fit), so the base flash keeps its own node and tween.
/// Added to every potion container by <see cref="PotionBeltFullGlowPatch" />; inert outside combat.
/// </summary>
public partial class NPotionBeltFullGlow : Node
{
    private const string NodeName = "WitchBeltFullGlow";

    /// <summary>Peak alpha of the glow, and how deep the pulse dips below it.</summary>
    private const float PeakAlpha = 0.9f, PulseDepth = 0.3f;

    /// <summary>Fade speed, in alpha per second.</summary>
    private const float FadeSpeed = 6f;

    private static readonly AccessTools.FieldRef<NPotionContainer, Player?> ContainerPlayer =
        AccessTools.FieldRefAccess<NPotionContainer, Player?>("_player");

    private static readonly AccessTools.FieldRef<NPlayerHand, NCardPlay?> CurrentCardPlay =
        AccessTools.FieldRefAccess<NPlayerHand, NCardPlay?>("_currentCardPlay");

    private NPotionContainer _container = null!;
    private Control _glow = null!;
    private float _alpha;
    private double _t;

    public static void Attach(NPotionContainer container)
    {
        if (container.GetNodeOrNull<Control>("PotionErrorBg") is not { } errorBg
            || container.HasNode(NodeName))
        {
            return;
        }

        var glow = (Control)errorBg.Duplicate();
        glow.Name = NodeName;
        glow.MouseFilter = Control.MouseFilterEnum.Ignore;
        glow.Modulate = Colors.Transparent;
        glow.Visible = false;
        errorBg.AddSibling(glow);

        container.AddChild(new NPotionBeltFullGlow { Name = NodeName + "Driver", _container = container, _glow = glow });
    }

    public override void _Process(double delta)
    {
        if (!IsInstanceValid(_glow))
        {
            return;
        }
        _t += delta;

        float target = ShouldGlow() ? PeakAlpha - PulseDepth * (0.5f + 0.5f * Mathf.Sin((float)_t * 5f)) : 0f;
        _alpha = Mathf.MoveToward(_alpha, target, FadeSpeed * (float)delta);
        _glow.Visible = _alpha > 0f;
        _glow.Modulate = new Color(1f, 1f, 1f, _alpha);
    }

    private bool ShouldGlow()
    {
        if (NPlayerHand.Instance is not { } hand || ContainerPlayer(_container) is not { } player || player.HasOpenPotionSlots)
        {
            return false;
        }

        NCardPlay? play = CurrentCardPlay(hand);
        CardModel? card = (IsInstanceValid(play) ? play!.Holder?.CardModel : null) ?? hand.FocusedHolder?.CardModel;
        return card is IFillsPotionBelt { CreatesPotionOnPlay: true } && card.Owner == player;
    }
}

[HarmonyPatch(typeof(NPotionContainer), nameof(NPotionContainer._Ready))]
public static class PotionBeltFullGlowPatch
{
    public static void Postfix(NPotionContainer __instance) => NPotionBeltFullGlow.Attach(__instance);
}
