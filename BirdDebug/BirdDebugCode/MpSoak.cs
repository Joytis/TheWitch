using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.AutoSlay;
using MegaCrit.Sts2.Core.AutoSlay.Handlers;
using MegaCrit.Sts2.Core.AutoSlay.Handlers.Screens;
using MegaCrit.Sts2.Core.AutoSlay.Helpers;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
#if STS2_BETA
using MegaCrit.Sts2.Core.Nodes.Vfx;
#endif
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Settings;

namespace Bird.BirdDebug;

/// <summary>
/// Multiplayer soak bot (<c>-bird-mpsoak</c>): drives ONE instance of a local fastmp party through a full
/// Standard run. Every instance of the party runs its own copy (launched together by
/// <c>tools/mp-soak.ps1</c>: host <c>-fastmp host_standard</c>, clients <c>-fastmp join -clientId N</c>).
///
/// Unlike the base-game AutoSlay (singleplayer only: it auto-plays cards, applies buffs and ends turns on
/// its own machine, buys through the unsynchronized merchant path and answers every player's card choice
/// with a static test selector), everything here goes through the same synchronized entry points the UI
/// uses, so the party stays in lockstep and the game's checksum tracker is a real desync detector:
///   cards    <c>CardModel.TryManualPlay</c> (PlayCardAction via the ActionQueueSynchronizer)
///   potions  <c>PotionModel.EnqueueManualUse</c>
///   end turn <c>EndPlayerTurnAction</c> via the ActionQueueSynchronizer (the end-turn button's path)
///   choices  no test selector: the real selection screens open and are answered by clicking them
///            (base-game screen handlers) or, for in-hand selection, through NPlayerHand's own handlers
///   shop     <c>MerchantSynchronizer.PurchaseLocalEntry</c> (the merchant slot's path)
///   map/event/rest/treasure: UI clicks, i.e. the game's votes.
/// The loop is state-driven (look at the screen, act, repeat) rather than a scripted room sequence, so
/// it tolerates the waits for slower party members.
///
/// Flags (all instances): <c>-bird-mpsoak</c>; <c>-bird-mpsoak-players=N</c> (host waits for N players
/// before readying); <c>-bird-mpsoak-character=KEY</c> (this instance's pick: any character's type name or
/// id entry; default the <c>-bird-character</c> one); <c>-bird-mpsoak-log=PATH</c> (bot log);
/// <c>-bird-mpsoak-start-room=TYPE</c> (the host jumps the party into a room type at run start, e.g.
/// Treasure; see <c>StartRoomAsync</c>; add <c>-bird-mpsoak-stop-after-start-room</c> to end the run, exit 0,
/// once the party leaves it); <c>-bird-mpsoak-god</c> (see <see cref="MpSoakGodMode"/>; must be on every instance or off on every
/// instance); <c>-bird-mpsoak-minutes=M</c> (run cap, default 90); <c>-seed=S</c> (host: run seed;
/// everyone: bot decisions).
/// Exit code: 0 = the run reached the game over screen (victory or defeat); 1 = the bot failed, stalled,
/// timed out or was dropped back to the main menu (e.g. kicked after a state divergence).
/// Runs are never saved (<c>shouldSave</c> forced off: all local instances share one save folder).
/// </summary>
public static class MpSoak
{
    public const string Tag = "[MpSoak]";

    private static readonly TimeSpan StallTimeout = TimeSpan.FromMinutes(4);
    private static readonly TimeSpan LobbyTimeout = TimeSpan.FromMinutes(3);
    private const int PollMs = 100;

    private static bool _started;
    private static string _seed = "";
    private static Rng _rng = new();
    private static int _exitCode = 1;

    // Progress tracking for the stall detector.
    private static DateTime _lastProgress = DateTime.UtcNow;
    private static string _lastActivity = "starting";
    private static long _actionsExecuted;

    // Per-room bookkeeping (reset when the current room instance changes).
    private static AbstractRoom? _room;
    private static bool _roomActed;
    private static readonly HashSet<Node> _clicked = [];
    private static DateTime _lastEventClick = DateTime.MinValue;
    private static string _lastEventOptions = "";

    // Map vote bookkeeping.
    private static MapCoord? _votedCoord;
    private static bool _mapClosedSinceRoomEntered;

    private static DateTime _votedAt;

    private static int _lastPlayedTurn;
    private static object? _lastCombat;

    private static readonly Dictionary<Type, IScreenHandler> ScreenHandlers = BuildScreenHandlers();

    public static bool TryApply(Harmony harmony)
    {
        if (!CommandLineHelper.HasArg("bird-mpsoak"))
        {
            return false;
        }
        BirdDebug.Logger.Info($"{Tag} -bird-mpsoak: multiplayer soak bot armed");
        harmony.Patch(
            AccessTools.Method(typeof(NMainMenu), "_Ready"),
            postfix: new HarmonyMethod(typeof(MpSoak), nameof(MainMenuReadyPostfix)));
        // All local instances share one user folder: never write a run save.
        harmony.Patch(
            AccessTools.Method(typeof(NGame), nameof(NGame.StartNewMultiplayerRun)),
            prefix: new HarmonyMethod(typeof(MpSoak), nameof(NoSavePrefix)));
        if (CommandLineHelper.HasArg("bird-mpsoak-god"))
        {
            MpSoakGodMode.Apply(harmony);
        }
        return true;
    }

    private static void NoSavePrefix(ref bool shouldSave) => shouldSave = false;

    private static void MainMenuReadyPostfix(NMainMenu __instance)
    {
        if (_started)
        {
            return;
        }
        _started = true;
        TaskHelper.RunSafely(RunAsync(__instance));
    }

    private static async Task RunAsync(NMainMenu menu)
    {
        string? logPath = CommandLineHelper.GetValue("bird-mpsoak-log");
        if (!string.IsNullOrWhiteSpace(logPath))
        {
            AutoSlayLog.OpenLogFile(logPath.Trim('"'));
        }
        _seed = CommandLineHelper.GetValue("bird-mpsoak-seed") is { Length: > 0 } s ? s
            : CommandLineHelper.GetValue("seed") is { Length: > 0 } s2 ? s2
            : SeedHelper.GetRandomSeed();
        int minutes = int.TryParse(CommandLineHelper.GetValue("bird-mpsoak-minutes"), out int m) && m > 0 ? m : 90;
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(minutes));
        string outcome = "unknown";
        try
        {
            Info($"start: seed={_seed} cap={minutes}min god={CommandLineHelper.HasArg("bird-mpsoak-god")}");
            outcome = await PlayAsync(menu, cts.Token);
            _exitCode = 0;
            Info($"RESULT ok outcome={outcome}");
        }
        catch (Exception e)
        {
            _exitCode = 1;
            string reason = cts.IsCancellationRequested ? $"run cap of {minutes} min reached" : e.Message;
            AutoSlayLog.Error($"{Tag} RESULT failed: {reason}\nstate: {DescribeState()}", e);
        }
        finally
        {
            AutoSlayLog.CloseLogFile();
            await Task.Delay(1000);
            NGame.Instance?.GetTree().Quit(_exitCode);
        }
    }

    private static async Task<string> PlayAsync(NMainMenu menu, CancellationToken ct)
    {
        SceneTree tree = menu.GetTree();
        for (int i = 0; i < 5; i++)
        {
            await menu.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }
        SaveManager.Instance.PrefsSave.FastMode = FastModeType.Fast;
        SaveManager.Instance.SetFtuesEnabled(enabled: false);
        SaveManager.Instance.MarkFtueAsComplete("accept_tutorials_ftue");

        await LobbyAsync(ct);

        await WaitHelper.Until(() => RunManager.Instance.DebugOnlyGetState()?.CurrentRoom != null, ct,
            TimeSpan.FromMinutes(2), "Run did not start after everyone readied up");
        RunState run = RunManager.Instance.DebugOnlyGetState()!;
        Player me = LocalContext.GetMe(run) ?? throw new InvalidOperationException("No local player in the run");
        _rng = new Rng(StringHelper.GetDeterministicHashCode($"{_seed}/{me.NetId}"));
        Info($"run started: seed={run.Rng.StringSeed} players={run.Players.Count} " +
             $"[{string.Join(", ", run.Players.Select(p => $"{p.NetId}:{p.Character.Id.Entry}"))}] me={me.NetId}");
        RunManager.Instance.ActionExecutor.AfterActionExecuted += _ => Interlocked.Increment(ref _actionsExecuted);

        await StartRoomAsync(run, ct);
        return await RunLoopAsync(ct);
    }

    // -bird-mpsoak-start-room=TYPE (a RoomType name, e.g. Treasure): the host jumps the whole party into that
    // room right after the run starts, through the networked dev-console `room` command (a
    // ConsoleCmdGameAction, so every seat enters it in lockstep). Every seat waits here, acting on nothing,
    // until the room is entered; the normal loop takes over from there.
    private static async Task StartRoomAsync(RunState run, CancellationToken ct)
    {
        string? arg = CommandLineHelper.GetValue("bird-mpsoak-start-room");
        if (string.IsNullOrWhiteSpace(arg))
        {
            return;
        }
        if (!Enum.TryParse(arg.Trim(), ignoreCase: true, out RoomType type))
        {
            throw new InvalidOperationException($"-bird-mpsoak-start-room={arg}: unknown room type; known: {string.Join(", ", Enum.GetNames<RoomType>())}");
        }
        if (RunManager.Instance.NetService.Type == NetGameType.Host)
        {
            // Give every client a moment to finish loading into the run before the action reaches it.
            await Task.Delay(3000, ct);
            var console = new MegaCrit.Sts2.Core.DevConsole.DevConsole(shouldAllowDebugCommands: true);
            var result = console.ProcessCommand($"room {type}");
            Info($"start room: host issued 'room {type}' ({(result.success ? "ok" : "failed")}: {result.msg})");
        }
        await WaitHelper.Until(() => run.CurrentRoom?.RoomType == type, ct, TimeSpan.FromSeconds(60),
            $"start room {type} was never entered");
        _startRoom = run.CurrentRoom;
        Info($"start room: in {type}");
    }

    // The room entered by -bird-mpsoak-start-room; with -bird-mpsoak-stop-after-start-room the run ends
    // (outcome "start room done", exit 0) as soon as the party moves on from it.
    private static object? _startRoom;

    // ---------------------------------------------------------------- lobby

    private static async Task LobbyAsync(CancellationToken ct)
    {
        Node root = Root;
        NCharacterSelectScreen? screen = null;
        await WaitHelper.Until(() =>
        {
            DismissModal();
            screen = UiHelper.FindFirst<NCharacterSelectScreen>(root);
            return screen != null && screen.IsVisibleInTree() && screen.Lobby != null && screen.Lobby.NetService.IsConnected
                   && screen.Lobby.Players.Any(p => p.id == screen.Lobby.NetService.NetId);
        }, ct, LobbyTimeout, "Character select (fastmp lobby) did not open; is -fastmp host_standard / join set?");
        StartRunLobby lobby = screen!.Lobby;
        bool isHost = lobby.NetService.Type == NetGameType.Host;
        Info($"lobby joined as {lobby.NetService.Type} (net id {lobby.NetService.NetId})");

        CharacterModel wanted = ResolveCharacter();
        NCharacterSelectButton? button = UiHelper.FindAll<NCharacterSelectButton>(screen)
            .FirstOrDefault(b => !b.IsRandom && b.Character?.Id == wanted.Id);
        if (button == null || button.IsLocked)
        {
            throw new InvalidOperationException($"No {(button == null ? "" : "unlocked ")}character select button for {wanted.Id}");
        }
        button.Select();
        Info($"picked {wanted.Id.Entry}");

        if (isHost)
        {
            NGame.Instance!.DebugSeedOverride = _seed;
            int players = int.TryParse(CommandLineHelper.GetValue("bird-mpsoak-players"), out int n) && n > 0 ? n : 1;
            Info($"host: waiting for {players} player(s)");
            await WaitHelper.Until(() => { DismissModal(); return lobby.Players.Count >= players; }, ct, LobbyTimeout,
                () => $"Only {lobby.Players.Count}/{players} players joined");
            // Let the last joiner's character pick reach us before readying.
            await Task.Delay(1500, ct);
        }

        NConfirmButton embark = AccessTools.FieldRefAccess<NCharacterSelectScreen, NConfirmButton>("_embarkButton")(screen);
        await WaitHelper.Until(() => { DismissModal(); return embark.IsEnabled; }, ct, TimeSpan.FromSeconds(30), "Embark button never enabled");
        Info("ready (embark)");
        await UiHelper.Click(embark);
    }

    private static CharacterModel ResolveCharacter()
    {
        string? key = CommandLineHelper.GetValue("bird-mpsoak-character");
        if (string.IsNullOrWhiteSpace(key))
        {
            return BirdCharacter.Model;
        }
        key = key.Trim();
        return ModelDb.AllCharacters.FirstOrDefault(c =>
                   string.Equals(c.GetType().Name, key, StringComparison.OrdinalIgnoreCase)
                   || string.Equals(c.Id.Entry, key, StringComparison.OrdinalIgnoreCase))
               ?? throw new InvalidOperationException(
                   $"-bird-mpsoak-character={key}: unknown; known: {string.Join(", ", ModelDb.AllCharacters.Select(c => c.GetType().Name))}");
    }

    // ---------------------------------------------------------------- main loop

    private static async Task<string> RunLoopAsync(CancellationToken ct)
    {
        bool gameOverSeen = false;
        Progress("run loop");
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            CheckStall();

            RunState? run = RunManager.Instance.DebugOnlyGetState();
            if (run == null || MainMenuVisible)
            {
                if (gameOverSeen)
                {
                    return "game over";
                }
                await Task.Delay(500, ct);
                if (RunManager.Instance.DebugOnlyGetState() == null && MainMenuVisible)
                {
                    throw new InvalidOperationException("Back at the main menu without a game over (disconnected / kicked?)");
                }
                continue;
            }

            if (!ReferenceEquals(run.CurrentRoom, _room))
            {
                if (_startRoom != null && ReferenceEquals(_room, _startRoom) && CommandLineHelper.HasArg("bird-mpsoak-stop-after-start-room"))
                {
                    return "start room done";
                }
                _room = run.CurrentRoom;
                _roomActed = false;
                _clicked.Clear();
                _lastEventOptions = "";
                _votedCoord = null;
                _mapClosedSinceRoomEntered = false;
                if (_room != null)
                {
                    Progress($"entered {_room.RoomType} (act {run.CurrentActIndex + 1}, floor {run.ActFloor}, total {run.TotalFloor})");
                    AutoSlayLog.EnterRoom(_room.RoomType, run.CurrentActIndex, run.ActFloor);
                }
            }

            if (NMapScreen.Instance is not { IsOpen: true })
            {
                _mapClosedSinceRoomEntered = true;
            }

            NOverlayStack? overlays = NOverlayStack.Instance;
            // After "proceed" the rewards screen stays on the stack under the opened map (the base bot's
            // drain loop exits on the same condition): go vote instead of re-handling it.
            if (overlays?.Peek() is NRewardsScreen && NMapScreen.Instance is { IsOpen: true } mapOverRewards)
            {
                await TravelAsync(mapOverRewards, run, ct);
                await Task.Delay(PollMs, ct);
                continue;
            }
            if (overlays != null && overlays.ScreenCount > 0)
            {
                if (overlays.Peek() is NGameOverScreen)
                {
                    gameOverSeen = true;
                    Info($"game over screen (act {run.CurrentActIndex + 1}, floor {run.TotalFloor})");
                }
                await HandleTopScreenAsync(ct);
                continue;
            }
            if (DismissModal())
            {
                await Task.Delay(300, ct);
                continue;
            }

            if (CombatManager.Instance.IsInProgress)
            {
                await MpSoakCombat.StepAsync(ct);
                await Task.Delay(PollMs, ct);
                continue;
            }

            if (NMapScreen.Instance is { IsOpen: true } map)
            {
                await TravelAsync(map, run, ct);
                await Task.Delay(PollMs, ct);
                continue;
            }

            switch (run.CurrentRoom?.RoomType)
            {
                case RoomType.Event:
                    await MpSoakRooms.EventStepAsync(ct);
                    break;
                case RoomType.RestSite:
                    await MpSoakRooms.RestSiteStepAsync(ct);
                    break;
                case RoomType.Treasure:
                    await MpSoakRooms.TreasureStepAsync(ct);
                    break;
                case RoomType.Shop:
                    await MpSoakRooms.ShopStepAsync(ct);
                    break;
            }
            await Task.Delay(PollMs, ct);
        }
    }

    // ---------------------------------------------------------------- map

    private static async Task TravelAsync(NMapScreen map, RunState run, CancellationToken ct)
    {
        if (!map.IsTravelEnabled)
        {
            return;
        }
        // The map screen can still read open + travel-enabled for a moment after the party arrives in the
        // next room. Voting then skips that room's event unplayed, and the event options the seats click
        // anyway reach the host as choices for the NEXT event (seed IWN7ZIH: Self-Help Book picks applied to
        // Reflections, state divergence). Only vote once the map has closed in this room and opened again.
        // (Act start is the exception: there the map itself is the room and never closes first.)
        if (!_mapClosedSinceRoomEntered && run.CurrentRoom?.RoomType != RoomType.Map)
        {
            return;
        }
        if (_votedCoord != null && DateTime.UtcNow - _votedAt < TimeSpan.FromSeconds(90))
        {
            return; // waiting for the rest of the party's votes
        }
        List<NMapPoint> points = UiHelper.FindAll<NMapPoint>(map);
        List<MapPoint> candidates;
        if (run.VisitedMapCoords.Count == 0)
        {
            candidates = points.Select(p => p.Point).Where(p => p.coord.row == 0).ToList();
        }
        else
        {
            MapCoord last = run.VisitedMapCoords[^1];
            candidates = points.FirstOrDefault(p => p.Point.coord.Equals(last))?.Point.Children.ToList() ?? [];
        }
        candidates = candidates.OrderBy(p => p.coord.col).ToList();
        if (candidates.Count == 0)
        {
            return;
        }
        // Same pick on every instance (seeded by run seed + position), so the party agrees on the vote.
        Rng pathRng = new(StringHelper.GetDeterministicHashCode($"{_seed}/map/{run.CurrentActIndex}/{run.VisitedMapCoords.Count}"));
        MapPoint target = pathRng.NextItem(candidates)!;
        NMapPoint? node = points.FirstOrDefault(p => p.Point.coord.Equals(target.coord));
        if (node == null || !node.IsEnabled)
        {
            return;
        }
        Info($"map: voting for ({target.coord.row},{target.coord.col}) {target.PointType}");
        _votedCoord = target.coord;
        _votedAt = DateTime.UtcNow;
        await UiHelper.Click(node);
        Progress("map vote");
    }

    // ---------------------------------------------------------------- overlays

    private static Dictionary<Type, IScreenHandler> BuildScreenHandlers()
    {
        Dictionary<Type, IScreenHandler> map = new()
        {
            [typeof(NRewardsScreen)] = new RewardsScreenHandler(),
            [typeof(NCardRewardSelectionScreen)] = new CardRewardScreenHandler(),
            [typeof(NDeckUpgradeSelectScreen)] = new DeckUpgradeScreenHandler(),
            [typeof(NDeckTransformSelectScreen)] = new DeckTransformScreenHandler(),
            [typeof(NDeckEnchantSelectScreen)] = new DeckEnchantScreenHandler(),
            [typeof(NDeckCardSelectScreen)] = new DeckCardSelectScreenHandler(),
            [typeof(NSimpleCardSelectScreen)] = new SimpleCardSelectScreenHandler(),
            [typeof(NChooseACardSelectionScreen)] = new ChooseACardScreenHandler(),
            [typeof(NChooseABundleSelectionScreen)] = new ChooseABundleScreenHandler(),
            [typeof(NChooseARelicSelection)] = new ChooseARelicScreenHandler(),
            [typeof(NGameOverScreen)] = new GameOverScreenHandler(),
            [typeof(NCrystalSphereScreen)] = new CrystalSphereScreenHandler(),
        };
#if STS2_BETA
        map[typeof(NByrdEvolutionVfx)] = new RestSiteOverlayScreenHandler<NByrdEvolutionVfx>();
        map[typeof(NWuppyReviveVfx)] = new RestSiteOverlayScreenHandler<NWuppyReviveVfx>();
#endif
        return map;
    }

    private static Node? _stuckScreen;
    private static int _stuckCount;

    /// <summary>Handles the overlay on top of the stack once (base-game handler, or a generic click for mod screens).</summary>
    public static async Task HandleTopScreenAsync(CancellationToken ct)
    {
        NOverlayStack? stack = NOverlayStack.Instance;
        if (stack?.Peek() is not Node screen)
        {
            return;
        }
        int before = stack.ScreenCount;
        if (ScreenHandlers.TryGetValue(screen.GetType(), out IScreenHandler? handler))
        {
            // Party waits (rewards proceed, game over summary) take longer than the solo timeouts.
            TimeSpan timeout = handler.Timeout + TimeSpan.FromMinutes(2);
            try
            {
                await WaitHelper.WithTimeout(token => handler.HandleAsync(_rng, token), timeout, ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                // A base handler's own short wait gave up (e.g. "Enchant screen did not close after
                // confirmation" while the party catches up). Retry; a screen that truly never closes still
                // fails below after the attempt limit.
                Warn($"{screen.GetType().Name} handler: {e.Message}");
            }
        }
        else if (screen is NCardGridSelectionScreen grid)
        {
            await CardGridAsync(grid, ct);
        }
        else
        {
            await ClickSomethingAsync(screen, ct);
        }
        // Screens close with an animation: give the stack a moment before calling it stuck.
        for (int i = 0; i < 15 && NOverlayStack.Instance is { } s && s.ScreenCount == before && s.Peek() == screen; i++)
        {
            await Task.Delay(100, ct);
        }

        NOverlayStack? after = NOverlayStack.Instance;
        bool mapOverRewards = screen is NRewardsScreen && NMapScreen.Instance is { IsOpen: true };
        if (after != null && after.ScreenCount == before && after.Peek() == screen && !mapOverRewards)
        {
            _stuckCount = _stuckScreen == screen ? _stuckCount + 1 : 1;
            _stuckScreen = screen;
            if (_stuckCount >= 5)
            {
                throw new InvalidOperationException($"Screen {screen.GetType().Name} not closing after {_stuckCount} attempts");
            }
            Warn($"screen {screen.GetType().Name} still open after handling (attempt {_stuckCount})");
            await Task.Delay(1000, ct);
        }
        else
        {
            _stuckScreen = null;
            _stuckCount = 0;
            Progress($"handled {screen.GetType().Name}");
        }
    }

    /// <summary>
    /// Any card-grid selection screen without its own handler (combat pile picks such as "choose a card from
    /// your Draw Pile", mod grids): the base SimpleCardSelectScreenHandler's logic, for every grid screen.
    /// Select random cards through the grid's HolderPressed signal until confirm enables (or the screen
    /// closes by itself), then confirm.
    /// </summary>
    private static async Task CardGridAsync(NCardGridSelectionScreen screen, CancellationToken ct)
    {
        NCardGrid? grid = UiHelper.FindFirst<NCardGrid>(screen);
        if (grid == null)
        {
            await ClickSomethingAsync(screen, ct);
            return;
        }
        NConfirmButton? confirm = screen.GetNodeOrNull<NConfirmButton>("%Confirm");
        HashSet<NGridCardHolder> selected = [];
        for (int i = 0; i < 12; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (!GodotObject.IsInstanceValid(screen) || !screen.IsVisibleInTree())
            {
                return;
            }
            if (confirm is { IsEnabled: true } && (selected.Count > 0 || _rng.NextBool()))
            {
                Info($"{screen.GetType().Name}: confirm after {selected.Count} card(s)");
                await UiHelper.Click(confirm);
                return;
            }
            List<NGridCardHolder> holders = UiHelper.FindAll<NGridCardHolder>(screen).Where(h => !selected.Contains(h)).ToList();
            if (holders.Count == 0)
            {
                if (confirm is { IsEnabled: true })
                {
                    await UiHelper.Click(confirm);
                }
                return;
            }
            NGridCardHolder pick = _rng.NextItem(holders)!;
            selected.Add(pick);
            Info($"{screen.GetType().Name}: select {pick.CardNode?.Model?.Id.Entry ?? "card"}");
            grid.EmitSignal(NCardGrid.SignalName.HolderPressed, pick);
            await Task.Delay(300, ct);
        }
    }

    /// <summary>
    /// Fallback for overlay screens with no base-game handler (mod screens such as the Witch's potion
    /// choice): click a random enabled, visible clickable that is not a back/peek button.
    /// </summary>
    private static async Task ClickSomethingAsync(Node screen, CancellationToken ct)
    {
        List<NClickableControl> clickables = UiHelper.FindAll<NClickableControl>(screen)
            .Where(c => c.IsEnabled && c.IsVisibleInTree()
                        && c is not NBackButton
                        && !c.GetType().Name.Contains("Peek", StringComparison.Ordinal))
            .ToList();
        if (clickables.Count == 0)
        {
            Warn($"no handler and nothing clickable on {screen.GetType().Name}");
            return;
        }
        NClickableControl pick = _rng.NextItem(clickables)!;
        Info($"generic click on {screen.GetType().Name}: {pick.GetType().Name} '{pick.Name}'");
        await UiHelper.Click(pick);
    }

    /// <summary>Drains overlays (and in-hand selections) until <paramref name="pending" /> completes.</summary>
    public static async Task DrainUntilAsync(Task pending, TimeSpan timeout, CancellationToken ct)
    {
        DateTime end = DateTime.UtcNow + timeout;
        while (!pending.IsCompleted)
        {
            ct.ThrowIfCancellationRequested();
            if (DateTime.UtcNow > end)
            {
                throw new TimeoutException("Pending action did not complete while draining screens");
            }
            if (NOverlayStack.Instance is { ScreenCount: > 0 })
            {
                await HandleTopScreenAsync(ct);
            }
            else if (MpSoakCombat.InHandSelection)
            {
                await MpSoakCombat.HandleHandSelectionAsync(ct);
            }
            await Task.Delay(50, ct);
        }
        await pending;
    }

    /// <summary>Clicks the first enabled button of an open modal popup (FTUE, info popups). True when one was open.</summary>
    private static bool DismissModal()
    {
        if (NModalContainer.Instance?.OpenModal is not Node modal)
        {
            return false;
        }
        NClickableControl? button = UiHelper.FindAll<NClickableControl>(modal)
            .FirstOrDefault(b => b.IsEnabled && b.IsVisibleInTree());
        if (button == null)
        {
            return true;
        }
        Info($"dismissing modal {modal.GetType().Name} via {button.Name}");
        TaskHelper.RunSafely(UiHelper.Click(button));
        return true;
    }

    // ---------------------------------------------------------------- shared helpers

    public static Rng Rng => _rng;

    public static Node Root => ((SceneTree)Engine.GetMainLoop()).Root;

    public static bool MainMenuVisible =>
        Root.GetNodeOrNull<Control>("/root/Game/RootSceneContainer/MainMenu")?.IsVisibleInTree() ?? false;

    public static Player? Me => RunManager.Instance.DebugOnlyGetState() is { } run ? LocalContext.GetMe(run) : null;

    /// <summary>Per-room "already did the one-shot action" flag (shop visit, rest choice).</summary>
    public static bool RoomActed
    {
        get => _roomActed;
        set => _roomActed = value;
    }

    /// <summary>Clicks <paramref name="control" /> at most once per room.</summary>
    public static async Task<bool> ClickOnceAsync(NClickableControl control, string what)
    {
        if (!_clicked.Add(control))
        {
            return false;
        }
        Info(what);
        await UiHelper.Click(control);
        Progress(what);
        return true;
    }

    public static bool EventOptionsUnchangedSinceClick(string optionsKey, TimeSpan wait) =>
        optionsKey == _lastEventOptions && DateTime.UtcNow - _lastEventClick < wait;

    public static void NoteEventClick(string optionsKey)
    {
        _lastEventOptions = optionsKey;
        _lastEventClick = DateTime.UtcNow;
    }

    public static int LastPlayedTurn
    {
        get
        {
            // TurnNumber restarts each combat: forget the last turn when a new combat begins.
            if (CombatManager.Instance.DebugOnlyGetState() is { } combat && !ReferenceEquals(combat, _lastCombat))
            {
                _lastCombat = combat;
                _lastPlayedTurn = 0;
            }
            return _lastPlayedTurn;
        }
        set => _lastPlayedTurn = value;
    }

    public static void Progress(string activity)
    {
        _lastProgress = DateTime.UtcNow;
        _lastActivity = activity;
    }

    private static long _lastSeenActions;

    private static void CheckStall()
    {
        long actions = Interlocked.Read(ref _actionsExecuted);
        if (actions != _lastSeenActions)
        {
            _lastSeenActions = actions;
            _lastProgress = DateTime.UtcNow;
        }
        if (DateTime.UtcNow - _lastProgress > StallTimeout)
        {
            throw new TimeoutException($"No progress for {StallTimeout.TotalMinutes} min (last: {_lastActivity})");
        }
    }

    public static string DescribeState()
    {
        try
        {
            RunState? run = RunManager.Instance.DebugOnlyGetState();
            Player? me = Me;
            return $"room={run?.CurrentRoom?.RoomType} act={run?.CurrentActIndex + 1} floor={run?.TotalFloor} " +
                   $"overlay={NOverlayStack.Instance?.Peek()?.GetType().Name ?? "none"} " +
                   $"modal={NModalContainer.Instance?.OpenModal?.GetType().Name ?? "none"} " +
                   $"map={(NMapScreen.Instance?.IsOpen == true ? (NMapScreen.Instance.IsTravelEnabled ? "open+travel" : "open") : "closed")} " +
                   $"combat={CombatManager.Instance.IsInProgress} phase={me?.PlayerCombatState?.Phase} turn={me?.PlayerCombatState?.TurnNumber} " +
                   $"handSelect={MpSoakCombat.InHandSelection} queueEmpty={RunManager.Instance.ActionQueueSet?.IsEmpty} " +
                   $"executing={RunManager.Instance.ActionExecutor?.CurrentlyRunningAction?.GetType().Name ?? "none"} " +
                   $"last={_lastActivity}";
        }
        catch (Exception e)
        {
            return $"(state dump failed: {e.Message})";
        }
    }

    public static void Info(string message) => AutoSlayLog.Info($"{Tag} {message}");

    public static void Warn(string message) => AutoSlayLog.Warn($"{Tag} {message}");
}

/// <summary>
/// <c>-bird-mpsoak-god</c>: keeps a random-playing bot party alive for a full run, like the base-game
/// AutoSlay's buffs (999 Plating + 999 Regen on turn 1, +200 Strength from turn 3), but applied inside the
/// <c>Hook.AfterPlayerTurnStart</c> dispatch that every client runs for every player in lockstep, so all
/// instances apply identical buffs at the identical point and the checksums still match. (The base bot
/// applies them from its own machine only, which is exactly what desyncs a party.) Every instance of a
/// party must pass the flag, or none.
/// </summary>
public static class MpSoakGodMode
{
    public static void Apply(Harmony harmony)
    {
        BirdDebug.Logger.Info($"{MpSoak.Tag} -bird-mpsoak-god: lockstep survival buffs on");
        harmony.Patch(
            AccessTools.Method(typeof(Hook), nameof(Hook.AfterPlayerTurnStart)),
            postfix: new HarmonyMethod(typeof(MpSoakGodMode), nameof(AfterPlayerTurnStartPostfix)));
    }

    private static void AfterPlayerTurnStartPostfix(ref Task __result, PlayerChoiceContext choiceContext, Player player)
    {
        __result = BuffAfter(__result, choiceContext, player);
    }

    private static async Task BuffAfter(Task original, PlayerChoiceContext context, Player player)
    {
        await original;
        Creature creature = player.Creature;
        int turn = player.PlayerCombatState?.TurnNumber ?? 0;
        if (!creature.IsAlive || !CombatManager.Instance.IsInProgress)
        {
            return;
        }
        if (turn == 1)
        {
            await PowerCmd.Apply<PlatingPower>(context, creature, 999m, creature, null);
            await PowerCmd.Apply<RegenPower>(context, creature, 999m, creature, null);
        }
        else if (turn >= 3)
        {
            await PowerCmd.Apply<StrengthPower>(context, creature, 200m, creature, null);
        }
    }
}
