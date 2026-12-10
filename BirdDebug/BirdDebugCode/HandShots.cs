using System;
using System.Collections.Generic;
using System.IO;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.TreasureRelicPicking;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;

namespace Bird.BirdDebug;

/// <summary>
/// <c>-bird-handshots=DIR</c>: screenshots of the multiplayer treasure-room hands (<see cref="NHandImage" />),
/// so an unattended party (tools/mp-soak.ps1 -HandShots) can show what each character's point / rock /
/// paper / scissors art looks like in game. Composable with any launch mode; needs a real window (not
/// --headless), since it reads the rendered viewport.
///
/// Each texture change on a hand (pointing once it is shown, every rock-paper-scissors move, the grab) is
/// captured a moment later, once the tween has settled: the full window plus a crop around that hand,
/// saved as <c>DIR/p&lt;local net id&gt;-&lt;character&gt;-&lt;texture&gt;-&lt;n&gt;[-crop].png</c>. At most <see cref="PerTexture" />
/// shots per character and texture per process.
/// </summary>
public static class HandShots
{
    private const int PerTexture = 2;
    private const double SettleSeconds = 0.35;

    private static string _dir = "";
    private static readonly Dictionary<string, int> Counts = new();
    private static readonly HashSet<ulong> PointShot = new();

    public static void TryApply(Harmony harmony)
    {
        string? dir = CommandLineHelper.GetValue("bird-handshots");
        if (string.IsNullOrWhiteSpace(dir))
        {
            return;
        }
        _dir = dir.Trim('"');
        Directory.CreateDirectory(_dir);
        BirdDebug.Logger.Info($"--bird-handshots: saving treasure-room hand screenshots to {_dir}");

        if (AccessTools.Method(typeof(NHandImage), "SetTextureToFightMove") is { } fightMove)
        {
            harmony.Patch(fightMove, postfix: new HarmonyMethod(typeof(HandShots), nameof(FightMovePostfix)));
        }
        else
        {
            BirdDebug.Logger.Warn("--bird-handshots: NHandImage.SetTextureToFightMove not found; only pointing shots");
        }
        harmony.Patch(
            AccessTools.Method(typeof(NHandImage), nameof(NHandImage.SetPointingPosition)),
            postfix: new HarmonyMethod(typeof(HandShots), nameof(PointingPostfix)));
    }

    private static void FightMovePostfix(NHandImage __instance, RelicPickingFightMove move) =>
        Schedule(__instance, move.ToString().ToLowerInvariant());

    // The first pointing update after the hand is shown: the arm has animated in and points at a relic.
    private static void PointingPostfix(NHandImage __instance)
    {
        if (__instance.IsShown && PointShot.Add(__instance.Player.NetId))
        {
            Schedule(__instance, "point", delay: 1.0);
        }
    }

    private static void Schedule(NHandImage hand, string texture, double delay = SettleSeconds)
    {
        // Per seat: every party member saves its own view (its own hand comes up from the bottom, the others'
        // from the sides), so the local net id prefixes the name.
        string character = hand.Player.Character.Id.Entry.ToLowerInvariant();
        string key = $"p{LocalContext.NetId}-{character}-{texture}";
        Counts.TryGetValue(key, out int n);
        if (n >= PerTexture)
        {
            return;
        }
        Counts[key] = n + 1;
        hand.GetTree().CreateTimer(delay).Timeout += () => Capture(hand, $"{key}-{n + 1}");
    }

    private static void Capture(NHandImage hand, string name)
    {
        try
        {
            if (!GodotObject.IsInstanceValid(hand) || !hand.IsInsideTree())
            {
                return;
            }
            Viewport viewport = hand.GetViewport();
            Image image = viewport.GetTexture().GetImage();
            image.SavePng(Path.Combine(_dir, name + ".png"));

            // Bounding box of the (rotated) arm texture in viewport coordinates, then to window pixels (the
            // root viewport renders at window size under content scale).
            Control arm = hand.GetNode<Control>("TextureRect");
            Transform2D xf = arm.GetGlobalTransformWithCanvas();
            Vector2 size = arm.Size;
            Vector2[] corners = [xf * Vector2.Zero, xf * new Vector2(size.X, 0f), xf * new Vector2(0f, size.Y), xf * size];
            Vector2 min = corners[0], max = corners[0];
            foreach (Vector2 c in corners)
            {
                min = min.Min(c);
                max = max.Max(c);
            }
            Vector2 scale = new Vector2(image.GetWidth(), image.GetHeight()) / viewport.GetVisibleRect().Size;
            Rect2 box = new Rect2(min, max - min).Grow(40f);
            Rect2I crop = new Rect2I((Vector2I)(box.Position * scale), (Vector2I)(box.Size * scale))
                .Intersection(new Rect2I(0, 0, image.GetWidth(), image.GetHeight()));
            if (crop.Size.X > 0 && crop.Size.Y > 0)
            {
                image.GetRegion(crop).SavePng(Path.Combine(_dir, name + "-crop.png"));
            }
            BirdDebug.Logger.Info($"--bird-handshots: saved {name}");
        }
        catch (Exception e)
        {
            BirdDebug.Logger.Warn($"--bird-handshots: {name} failed: {e.Message}");
        }
    }
}
