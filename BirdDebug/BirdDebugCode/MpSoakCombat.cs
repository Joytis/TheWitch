using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Runs;

namespace Bird.BirdDebug;

/// <summary>
/// Combat for the multiplayer soak bot (<see cref="MpSoak" />). One <see cref="StepAsync" /> call plays this
/// player's current turn when it is theirs to play: potions, then random playable cards, then end turn, all
/// through the synchronized entry points (see MpSoak's summary). In-hand card selections ("Exhaust a card",
/// upgrade-in-hand) are answered through NPlayerHand's own holder/confirm handlers, so the selection
/// resolves through CardSelectCmd's normal local path, which syncs the choice to the party.
/// </summary>
internal static class MpSoakCombat
{
    private const int MaxCardsPerTurn = 60;

    private static readonly MethodInfo OnHolderPressed = AccessTools.Method(typeof(NPlayerHand), "OnHolderPressed");
    private static readonly MethodInfo OnConfirmPressed = AccessTools.Method(typeof(NPlayerHand), "OnSelectModeConfirmButtonPressed");
    private static readonly AccessTools.FieldRef<NPlayerHand, CardSelectorPrefs> Prefs =
        AccessTools.FieldRefAccess<NPlayerHand, CardSelectorPrefs>("_prefs");
    private static readonly AccessTools.FieldRef<NPlayerHand, TaskCompletionSource<IEnumerable<CardModel>>?> Completion =
        AccessTools.FieldRefAccess<NPlayerHand, TaskCompletionSource<IEnumerable<CardModel>>?>("_selectionCompletionSource");

    public static bool InHandSelection => NPlayerHand.Instance?.IsInCardSelection == true;

    public static async Task StepAsync(CancellationToken ct)
    {
        if (InHandSelection)
        {
            await HandleHandSelectionAsync(ct);
            return;
        }
        Player? me = MpSoak.Me;
        PlayerCombatState? state = me?.PlayerCombatState;
        // The player's own Phase reads Play before the turn has really opened (turn-start hooks still
        // running) and through the enemy turn: gate on the action synchronizer's play phase, or the plays are
        // deferred (ActionQueueSynchronizer "during the enemy turn") and cancelled later for lack of energy.
        if (me == null || state == null || !me.Creature.IsAlive || state.Phase != PlayerTurnPhase.Play || !InPlayPhase(me))
        {
            return;
        }
        int turn = state.TurnNumber;
        if (CombatManager.Instance.IsPlayerReadyToEndTurn(me))
        {
            return;
        }
        if (turn <= MpSoak.LastPlayedTurn)
        {
            // Already played this turn, yet no longer ready: a card selection opened after the end-turn
            // request (CardSelectCmd un-readies the player, UndoEndTurnIfNecessary). Once things are idle,
            // play on and end the turn again, or the whole party waits on this seat forever.
            bool idle = RunManager.Instance.ActionQueueSet.IsEmpty && RunManager.Instance.ActionExecutor.CurrentlyRunningAction == null;
            if (idle && DateTime.UtcNow - _endRequestedAt > TimeSpan.FromSeconds(5))
            {
                MpSoak.Info($"turn {turn}: end turn was undone (selection); playing on");
                await PlayCardsAsync(me, turn, ct);
                EndTurn(me, turn);
            }
            return;
        }
        MpSoak.LastPlayedTurn = turn;
        MpSoak.Progress($"combat turn {turn}");
        MpSoak.Info($"turn {turn}: hp {me.Creature.CurrentHp}/{me.Creature.MaxHp}, hand {PileType.Hand.GetPile(me).Cards.Count}");

        await UsePotionsAsync(me, turn, ct);
        await PlayCardsAsync(me, turn, ct);

        EndTurn(me, turn);
    }

    private static DateTime _endRequestedAt = DateTime.MinValue;

    private static void EndTurn(Player me, int turn)
    {
        if (!StillMyTurn(me, turn) || CombatManager.Instance.IsPlayerReadyToEndTurn(me))
        {
            return;
        }
        MpSoak.Info($"turn {turn}: end turn");
        _endRequestedAt = DateTime.UtcNow;
        RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(me, turn));
        MpSoak.Progress($"ended turn {turn}");
    }

    private static bool InPlayPhase(Player me) =>
        me.Creature.CombatState?.CurrentSide == CombatSide.Player
        && RunManager.Instance.ActionQueueSynchronizer.CombatState == ActionSynchronizerCombatState.PlayPhase;

    private static bool StillMyTurn(Player me, int turn) =>
        CombatManager.Instance.IsInProgress
        && me.Creature.IsAlive
        && InPlayPhase(me)
        && me.PlayerCombatState is { Phase: PlayerTurnPhase.Play } s
        && s.TurnNumber == turn;

    private static async Task UsePotionsAsync(Player me, int turn, CancellationToken ct)
    {
        foreach (PotionModel potion in me.Potions.ToList())
        {
            if (!StillMyTurn(me, turn))
            {
                return;
            }
            if (potion.IsQueued || !potion.PassesCustomUsabilityCheck
                || potion.Usage is not (PotionUsage.CombatOnly or PotionUsage.AnyTime))
            {
                continue;
            }
            Creature? target = PotionTarget(potion, me);
            if (target == null && potion.TargetType is TargetType.AnyEnemy or TargetType.AnyAlly or TargetType.TargetedNoCreature)
            {
                continue;
            }
            MpSoak.Info($"potion {potion.Id.Entry} -> {target?.ToString() ?? "-"}");
            potion.EnqueueManualUse(target);
            // On a client the request round-trips through the host before anything is queued locally, so
            // "queue idle" alone says nothing yet: wait for the potion to actually leave the belt.
            await SettleAsync(me, () => !me.Potions.Contains(potion), ct);
        }
    }

    private static async Task PlayCardsAsync(Player me, int turn, CancellationToken ct)
    {
        HashSet<CardModel> attempted = [];
        for (int played = 0; played < MaxCardsPerTurn; played++)
        {
            ct.ThrowIfCancellationRequested();
            if (!StillMyTurn(me, turn))
            {
                return;
            }
            List<CardModel> playable = PileType.Hand.GetPile(me).Cards
                .Where(c => !attempted.Contains(c) && c.CanPlay(out _, out _))
                .ToList();
            if (playable.Count == 0)
            {
                return;
            }
            CardModel card = MpSoak.Rng.NextItem(playable)!;
            attempted.Add(card);
            Creature? target = CardTarget(card, me);
            if (!card.TryManualPlay(target))
            {
                continue;
            }
            MpSoak.Info($"play {card.Id.Entry}{(card.IsUpgraded ? "+" : "")} -> {target?.ToString() ?? "-"}");
            await SettleAsync(me, () => card.Pile?.Type != PileType.Hand, ct);
            MpSoak.Progress($"turn {turn}: played {card.Id.Entry}");
        }
    }

    /// <summary>
    /// Waits for what the bot just enqueued to resolve, answering any selection it opens meanwhile: done
    /// once <paramref name="done" /> holds (card left the hand / potion left the belt) and the local queue is
    /// idle, or after a short idle grace when the play was refused (card still in hand).
    /// </summary>
    private static async Task SettleAsync(Player me, Func<bool> done, CancellationToken ct)
    {
        DateTime end = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        DateTime idleSince = DateTime.MaxValue;
        while (DateTime.UtcNow < end && CombatManager.Instance.IsInProgress)
        {
            ct.ThrowIfCancellationRequested();
            if (NOverlayStack.Instance is { ScreenCount: > 0 })
            {
                await MpSoak.HandleTopScreenAsync(ct);
                end = DateTime.UtcNow + TimeSpan.FromSeconds(20);
                continue;
            }
            if (InHandSelection)
            {
                await HandleHandSelectionAsync(ct);
                end = DateTime.UtcNow + TimeSpan.FromSeconds(20);
                continue;
            }
            bool idle = RunManager.Instance.ActionQueueSet.IsEmpty && RunManager.Instance.ActionExecutor.CurrentlyRunningAction == null;
            if (idle)
            {
                if (idleSince == DateTime.MaxValue)
                {
                    idleSince = DateTime.UtcNow;
                }
                if (done() || DateTime.UtcNow - idleSince > TimeSpan.FromMilliseconds(1500))
                {
                    break;
                }
            }
            else
            {
                idleSince = DateTime.MaxValue;
            }
            await Task.Delay(50, ct);
        }
        await Task.Delay(100, ct);
    }

    /// <summary>
    /// Answers an in-hand selection by pressing random eligible holders through NPlayerHand.OnHolderPressed
    /// (the click path), then the confirm button's handler if the selection is still open.
    /// </summary>
    public static async Task HandleHandSelectionAsync(CancellationToken ct)
    {
        NPlayerHand? hand = NPlayerHand.Instance;
        if (hand == null || !hand.IsInCardSelection)
        {
            return;
        }
        CardSelectorPrefs prefs = Prefs(hand);
        List<NHandCardHolder> holders = hand.ActiveHolders.Where(h => h.CardNode != null).ToList();
        int max = Math.Min(prefs.MaxSelect, holders.Count);
        int min = Math.Clamp(prefs.MinSelect, 0, max);
        int count = max <= min ? max : MpSoak.Rng.NextInt(min, max + 1);
        MpSoak.Info($"hand selection: {count} of {holders.Count} (min {prefs.MinSelect}, max {prefs.MaxSelect}, mode {hand.CurrentMode})");
        foreach (NHandCardHolder holder in holders.OrderBy(_ => MpSoak.Rng.NextInt()).Take(count))
        {
            if (!hand.IsInCardSelection || Completion(hand)?.Task.IsCompleted == true)
            {
                break;
            }
            OnHolderPressed.Invoke(hand, [holder]);
            await Task.Delay(150, ct);
        }
        if (hand.IsInCardSelection && Completion(hand) is { Task.IsCompleted: false })
        {
            OnConfirmPressed.Invoke(hand, [null]);
        }
        MpSoak.Progress("hand selection");
        await Task.Delay(300, ct);
    }

    private static Creature? CardTarget(CardModel card, Player me) => card.TargetType switch
    {
        TargetType.AnyEnemy => RandomEnemy(me),
        TargetType.AnyAlly => RandomAlly(me),
        _ => null,
    };

    private static Creature? PotionTarget(PotionModel potion, Player me) => potion.TargetType switch
    {
        TargetType.AnyEnemy => RandomEnemy(me),
        TargetType.AnyAlly => RandomAlly(me),
        TargetType.AnyPlayer or TargetType.Self => me.Creature,
        _ => null,
    };

    private static Creature? RandomEnemy(Player me)
    {
        List<Creature> enemies = me.Creature.CombatState?.HittableEnemies.Where(e => e.IsAlive).ToList() ?? [];
        return enemies.Count == 0 ? null : MpSoak.Rng.NextItem(enemies);
    }

    private static Creature? RandomAlly(Player me)
    {
        List<Creature> allies = me.Creature.CombatState?.PlayerCreatures
            .Where(c => c.IsAlive && c != me.Creature).ToList() ?? [];
        return allies.Count == 0 ? null : MpSoak.Rng.NextItem(allies);
    }
}
