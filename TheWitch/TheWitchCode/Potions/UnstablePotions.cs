using BaseLib.Patches.Saves;
using BaseLib.Utils;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rooms;

namespace TheWitch.TheWitchCode.Potions;

/// <summary>
/// Unstable: a per-instance mark on any potion (base-game included). At the end of combat the
/// potion explodes — purely thematic, it's simply removed from the belt.
/// Mark a potion right after procuring it:
/// <code>
///     var result = await PotionCmd.TryToProcure(potion, player);
///     if (result.success) UnstablePotions.Mark(result.potion);
/// </code>
/// Tooltip + belt vfx ride on the mark via Harmony patches (see UnstablePotionPatches);
/// the combat-end explosion is driven by <see cref="UnstablePotionSweeperModel" />.
/// <para>
/// The mark travels with the potion however another mod copies it: a <see cref="PotionModel.MutableClone" />
/// copies it (<see cref="SpireField{TKey,TVal}.CopyOnClone" />), and a serialize/deserialize round trip keeps it
/// (<see cref="RegisterSaves" />: run save + net serialization). A potion rebuilt from its CANONICAL model
/// (<c>ModelDb...ToMutable()</c>) is a brand-new potion and starts stable.
/// </para>
/// </summary>
public static class UnstablePotions
{
    private const string SaveId = "thewitch_unstable";

    /// <summary>Per-instance mark (a weak table under the hood: discarded/used potions don't leak).</summary>
    private static readonly SpireField<PotionModel, bool> _marks = new SpireField<PotionModel, bool>(() => false).CopyOnClone();

    public static HoverTip UnstableHoverTip => new(
        new LocString("static_hover_tips", "THEWITCH-UNSTABLE.title"),
        new LocString("static_hover_tips", "THEWITCH-UNSTABLE.description"));

    public static void Mark(PotionModel potion)
    {
        potion.AssertMutable();
        _marks.Set(potion, true);
        Patches.UnstablePotionPatches.RefreshBeltNode(potion);
        NUnstablePotionFtue.TryShow(potion);
    }

    public static void Unmark(PotionModel potion)
    {
        _marks.Set(potion, false);
        Patches.UnstablePotionPatches.RefreshBeltNode(potion);
    }

    public static bool IsUnstable(PotionModel potion) => _marks.Get(potion);

    /// <summary>
    /// Saves the mark with the potion (run save + net serialization), for any potion, base-game included.
    /// Stored as a string present only on marked potions, so stable potions add nothing to the save.
    /// Loading sets the mark quietly (no FTUE, no belt refresh): the belt node syncs its vfx when it loads.
    /// Called once from the mod initializer.
    /// </summary>
    internal static void RegisterSaves()
    {
        ExtendedSaveTypes.RegisterSavedValue<PotionModel, string>(
            SaveId,
            potion => potion.IsMutable && IsUnstable(potion) ? "1" : null,
            (potion, value) =>
            {
                if (value != null && potion.IsMutable)
                {
                    _marks.Set(potion, true);
                }
            },
            (value, writer) => writer.WriteString(value),
            reader => reader.ReadString());
    }
}

/// <summary>
/// Always-on hook listener that explodes Unstable potions when combat ends.
/// Auto-instantiated by ModelDb (like all AbstractModel subtypes in mod assemblies) and fed into
/// every run's hook iteration via ModHelper.SubscribeForRunStateHooks (registered in MainFile).
/// </summary>
public sealed class UnstablePotionSweeperModel : AbstractModel
{
    public override bool ShouldReceiveCombatHooks => true;

    public static void Register()
    {
        UnstablePotionSweeperModel? instance = null;
        ModHelper.SubscribeForRunStateHooks($"{MainFile.ModId}-UnstablePotions", _ =>
        {
            instance ??= ModelDb.GetByIdOrNull<UnstablePotionSweeperModel>(ModelDb.GetId<UnstablePotionSweeperModel>());
            return instance == null ? [] : new AbstractModel[] { instance };
        });
    }

    public async Task ExplodePotion(PotionModel potion)
    {
        // Rattle first as a tell, then blow it up and hide the bottle, remove it from the
        // belt, and beat before the next one so a full belt reads as a chain of
        // explosions rather than one pop.
        Patches.UnstablePotionPatches.ShakeBeltNode(potion);
        await Cmd.Wait(NUnstablePotionVfx.ShakeDuration);
        Patches.UnstablePotionPatches.PlayExplosion(potion);
        potion.Discard();
    }

    public override async Task AfterCombatEnd(CombatRoom room)
    {
        foreach (Player player in room.CombatState.RunState.Players)
        {
            // Snapshot: Discard() nulls out belt slots while we iterate.
            List<PotionModel> exploding = player.PotionSlots
                .Where(p => p != null && UnstablePotions.IsUnstable(p))
                .Select(p => p!)
                .ToList();

                
            List<Task> tasks = new();
            foreach (PotionModel potion in exploding)
            {
                
                tasks.Add(ExplodePotion(potion));
                await Cmd.Wait(0.15f);
            }
            await Task.WhenAll(tasks);
        }
    }
}
