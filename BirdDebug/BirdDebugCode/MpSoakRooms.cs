using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.AutoSlay.Helpers;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Events.Custom;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.RestSite;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Bird.BirdDebug;

/// <summary>
/// Non-combat rooms for the multiplayer soak bot (<see cref="MpSoak" />). Each method is ONE step: look at
/// the room, do the next thing (or nothing while the party catches up), return. The main loop calls it
/// again on the next poll, so waits for other players' votes never block anything.
/// Logic follows the base-game AutoSlay room handlers, minus their solo-length timeouts and the event
/// handler's local enemy kill (event combats are played by <see cref="MpSoakCombat" /> like any other).
/// </summary>
internal static class MpSoakRooms
{
    private static readonly System.Reflection.MethodInfo SlotOnSelected =
        HarmonyLib.AccessTools.Method(typeof(NMerchantSlot), "OnSelected");

    private const string RoomContainer = "/root/Game/RootSceneContainer/Run/RoomContainer/";

    // ---------------------------------------------------------------- event

    public static async Task EventStepAsync(CancellationToken ct)
    {
        Node? room = MpSoak.Root.GetNodeOrNull(RoomContainer + "EventRoom");
        if (room == null)
        {
            return;
        }

        if (UiHelper.FindFirst<NAncientEventLayout>(room) is { } ancient)
        {
            NButton? dialogue = ancient.GetNodeOrNull<NButton>("%DialogueHitbox");
            if (dialogue != null && dialogue.Visible && dialogue.IsEnabled && !Options(ancient).Any())
            {
                MpSoak.Info("ancient: advancing dialogue");
                dialogue.EmitSignal(NClickableControl.SignalName.Released, dialogue);
                MpSoak.Progress("ancient dialogue");
                await Task.Delay(500, ct);
                return;
            }
        }

        if (UiHelper.FindFirst<NFakeMerchant>(room) is { } fakeMerchant
            && UiHelper.FindFirst<NProceedButton>(fakeMerchant) is { IsEnabled: true, Visible: true } leave)
        {
            await MpSoak.ClickOnceAsync(leave, "fake merchant: proceed");
            return;
        }

        // Only the CURRENT event's buttons: during a room change the previous event's room node (and its
        // "Proceed") can still be in the tree. Clicking that stale Proceed reopens the map inside the new
        // room, the party votes on before this event is played, and the late clicks on this event's options
        // then reach the host as choices for the NEXT event (seed IWN7ZIH: state divergence).
        if (RunManager.Instance.DebugOnlyGetState()?.CurrentRoom is not EventRoom { LocalMutableEvent: { } current })
        {
            return;
        }
        List<NEventOptionButton> options = Options(room)
            .Where(o => o.Event == current)
            .ToList();
        if (options.Count == 0)
        {
            return;
        }
        // Shared events are a party vote: after voting, leave the options alone while they stay the same.
        string key = string.Join("|", options.Select(o => o.Option.Title.GetFormattedText()));
        if (MpSoak.EventOptionsUnchangedSinceClick(key, TimeSpan.FromSeconds(60)))
        {
            return;
        }
        RunState? run = RunManager.Instance.DebugOnlyGetState();
        List<NEventOptionButton> safe = options
            .Where(o => o.Option.WillKillPlayer == null || o.Event.Owner == null || !o.Option.WillKillPlayer(o.Event.Owner))
            .ToList();
        NEventOptionButton choice = MpSoak.Rng.NextItem(safe.Count > 0 ? safe : options)!;
        MpSoak.Info($"event {choice.Event.Id.Entry}: '{choice.Option.Title.GetFormattedText()}'" +
                    $"{(choice.Option.IsProceed ? " (proceed)" : "")} floor {run?.TotalFloor}");
        MpSoak.NoteEventClick(key);
        await UiHelper.Click(choice);
        MpSoak.Progress("event option");
        await Task.Delay(500, ct);
    }

    private static IEnumerable<NEventOptionButton> Options(Node root) =>
        UiHelper.FindAll<NEventOptionButton>(root)
            .Where(o => !o.Option.IsLocked && o.IsEnabled && o.IsVisibleInTree());

    // ---------------------------------------------------------------- rest site

    public static async Task RestSiteStepAsync(CancellationToken ct)
    {
        NRestSiteRoom? room = MpSoak.Root.GetNodeOrNull<NRestSiteRoom>(RoomContainer + "RestSiteRoom");
        if (room == null)
        {
            return;
        }
        if (!MpSoak.RoomActed)
        {
            List<NRestSiteButton> buttons = UiHelper.FindAll<NRestSiteButton>(room)
                // Mend (heal a teammate) opens the player-targeting arrow, which the bot does not drive.
                .Where(b => b.Option.IsEnabled && b.IsVisibleInTree() && b.Option.OptionId != "MEND").ToList();
            if (buttons.Count == 0)
            {
                return;
            }
            NRestSiteButton pick = MpSoak.Rng.NextItem(buttons)!;
            MpSoak.RoomActed = true;
            MpSoak.Info($"rest site: {pick.Option.GetType().Name}");
            await UiHelper.Click(pick);
            MpSoak.Progress("rest site option");
            await Task.Delay(500, ct);
            return;
        }
        if (room.ProceedButton is { IsEnabled: true } proceed && proceed.IsVisibleInTree())
        {
            await MpSoak.ClickOnceAsync(proceed, "rest site: proceed");
        }
    }

    // ---------------------------------------------------------------- treasure

    public static async Task TreasureStepAsync(CancellationToken ct)
    {
        NTreasureRoom? room = MpSoak.Root.GetNodeOrNull<NTreasureRoom>(RoomContainer + "TreasureRoom");
        if (room == null)
        {
            return;
        }
        if (room.GetNodeOrNull<NClickableControl>("Chest") is { IsEnabled: true } chest && chest.IsVisibleInTree()
            && await MpSoak.ClickOnceAsync(chest, "treasure: open chest"))
        {
            await Task.Delay(1000, ct);
            return;
        }
        foreach (NTreasureRoomRelicHolder holder in UiHelper.FindAll<NTreasureRoomRelicHolder>(room))
        {
            if (holder.IsEnabled && holder.IsVisibleInTree() && await MpSoak.ClickOnceAsync(holder, "treasure: pick relic"))
            {
                await Task.Delay(500, ct);
                return;
            }
        }
        if (room.ProceedButton is { IsEnabled: true } proceed && proceed.IsVisibleInTree())
        {
            await MpSoak.ClickOnceAsync(proceed, "treasure: proceed");
        }
    }

    // ---------------------------------------------------------------- shop

    public static async Task ShopStepAsync(CancellationToken ct)
    {
        NMerchantRoom? room = NMerchantRoom.Instance;
        if (room == null || !room.Visible)
        {
            return;
        }
        if (MpSoak.RoomActed)
        {
            if (room.ProceedButton is { IsEnabled: true } proceed && proceed.IsVisibleInTree())
            {
                await MpSoak.ClickOnceAsync(proceed, "shop: proceed");
            }
            return;
        }
        MpSoak.RoomActed = true;
        MpSoak.Info("shop: opening inventory");
        room.OpenInventory();
        await Task.Delay(800, ct);
        for (int bought = 0; bought < 8; bought++)
        {
            // A purchase can start more purchasing on its own (Lord's Parasol buys the whole shop,
            // un-awaited) and blocks the inventory's input meanwhile: buying through that races it.
            await WaitForShopInputAsync(room, ct);
            List<NMerchantSlot> slots = room.Inventory.GetAllSlots()
                .Where(s => s is not NMerchantCardRemoval && s.Entry.IsStocked && s.Entry.EnoughGold)
                .ToList();
            if (slots.Count == 0)
            {
                break;
            }
            NMerchantSlot slot = MpSoak.Rng.NextItem(slots)!;
            MpSoak.Info($"shop: buying {slot.GetType().Name} for {slot.Entry.Cost}");
            // The merchant slot's own click handler (beta: MerchantSynchronizer.PurchaseLocalEntry; public:
            // the slot's OnTryPurchase), never the unsynchronized entry call the base bot uses. It may open a
            // screen (card/relic choices) that has to be answered before it completes.
            Task purchase = (Task)SlotOnSelected.Invoke(slot, [])!;
            await MpSoak.DrainUntilAsync(purchase, TimeSpan.FromSeconds(90), ct);
            MpSoak.Progress("shop purchase");
            await Task.Delay(300, ct);
        }
        await WaitForShopInputAsync(room, ct);
        if (UiHelper.FindFirst<NBackButton>(room.Inventory) is { IsEnabled: true } back && back.IsVisibleInTree())
        {
            MpSoak.Info("shop: closing inventory");
            await UiHelper.Click(back);
            await Task.Delay(300, ct);
        }
        else if (room.Inventory.IsOpen)
        {
            // Input never came back (a base-game purchase task failed mid-way): close the overlay itself
            // (UI only), so the proceed button is reachable.
            MpSoak.Warn("shop: inventory input stayed blocked; closing it directly");
            // Close() is public on beta only; public has no such method (then just carry on).
            HarmonyLib.AccessTools.Method(typeof(NMerchantInventory), "Close")?.Invoke(room.Inventory, null);
            await Task.Delay(300, ct);
        }
    }

    private static async Task WaitForShopInputAsync(NMerchantRoom room, CancellationToken ct)
    {
        for (int i = 0; i < 300 && room.Inventory.IsOpen
             && UiHelper.FindFirst<NBackButton>(room.Inventory) is { IsEnabled: false }; i++)
        {
            await Task.Delay(100, ct);
        }
    }
}
