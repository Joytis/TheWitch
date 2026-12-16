using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Ancients;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Audio;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.HoverTips;
using MegaCrit.Sts2.Core.Nodes.Screens.CardLibrary;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace Bird.BirdDebug;

/// <summary>
/// <c>-bird-verify=&lt;scenario&gt; -bird-verify-out=&lt;dir&gt;</c>: scripted, screenshotted checks of UI behavior that
/// needs a rendered window (not --headless). Each scenario drives the game to a state, logs the relevant
/// values under <see cref="Tag" /> and writes numbered PNGs of the full window into the out dir, then quits
/// (exit 1 on failure). Hover is simulated by emitting the hand holder's focus signals, the same path the
/// mouse takes, with GUI input disabled so the real cursor can't interfere.
///
/// Scenarios: <c>combat</c> (potion-belt-full glow, Wicker gold glow, Swarm+ text), <c>library</c> (Card Library
/// character filter incl. secondary pools), <c>orobas</c> (the character's first Orobas dialogue).
/// </summary>
public static class VerifyShots
{
    public const string Tag = "[bird-verify]";
    private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(4);

    private static string _scenario = "";
    private static string _dir = "";
    private static int _shot;
    private static bool _started;

    public static bool TryApply(Harmony harmony)
    {
        string? scenario = CommandLineHelper.GetValue("bird-verify");
        if (string.IsNullOrWhiteSpace(scenario))
        {
            return false;
        }
        _scenario = scenario.Trim().ToLowerInvariant();
        _dir = CommandLineHelper.GetValue("bird-verify-out")?.Trim('"') ?? "";
        if (string.IsNullOrWhiteSpace(_dir))
        {
            throw new InvalidOperationException("-bird-verify needs -bird-verify-out=<dir>");
        }
        Directory.CreateDirectory(_dir);
        BirdDebug.Logger.Info($"{Tag} scenario '{_scenario}' for {BirdCharacter.Key}, shots to {_dir}");

        harmony.Patch(AccessTools.Method(typeof(SaveManager), nameof(SaveManager.SeenFtue)),
            prefix: new HarmonyMethod(typeof(VerifyShots), nameof(SeenFtuePrefix)));
        harmony.Patch(AccessTools.Method(typeof(NMainMenu), "_Ready"),
            postfix: new HarmonyMethod(typeof(VerifyShots), nameof(MainMenuReadyPostfix)));
        if (_scenario == "orobas")
        {
            harmony.Patch(AccessTools.Method(typeof(AncientDialogueSet), nameof(AncientDialogueSet.GetValidDialogues)),
                prefix: new HarmonyMethod(typeof(VerifyShots), nameof(FirstVisitPrefix)));
        }
        return true;
    }

    private static bool SeenFtuePrefix(ref bool __result)
    {
        __result = true;
        return false;
    }

    // Always the character's first-visit dialogue, whatever the copied profile has seen.
    private static void FirstVisitPrefix(ref int charVisits) => charVisits = 0;

    private static void MainMenuReadyPostfix(NMainMenu __instance)
    {
        if (_started)
        {
            return;
        }
        _started = true;
        TaskHelper.RunSafely(Run(() => _scenario switch
        {
            "combat" => Combat(),
            "library" => Library(__instance),
            "orobas" => Orobas(),
            _ => throw new ArgumentException($"unknown scenario '{_scenario}' (combat | library | orobas)"),
        }));
    }

    // ---- combat: belt glow, Wicker glow, Swarm+ -------------------------------------------------

    private static async Task Combat()
    {
        (CombatState combat, Player player) = await EnterCombat();
        BlockingPlayerChoiceContext ctx = new();
        Game.GetViewport().GuiDisableInput = true;
        Input.WarpMouse(new Vector2(-200, -200));

        // Belt-full glow.
        await DiscardHand(ctx, player);
        CardModel hasty = await AddToHand(combat, player, "HastyBrew");
        CardModel cauldron = await AddToHand(combat, player, "BottomlessCauldron");
        CardModel cauldronPlus = await AddToHand(combat, player, "BottomlessCauldron", upgraded: true);
        CardModel distill = await AddToHand(combat, player, "Distill");
        CardModel strike = await AddToHand(combat, player, ModelDb.AllCards
            .First(c => BirdCharacter.Owns(c) && c.Rarity == CardRarity.Basic && c.Type == CardType.Attack
                        && c.GetType().GetInterfaces().All(i => i.Name != "IFillsPotionBelt")).GetType().Name);
        CardModel harvest = await AddToHand(combat, player, "Harvest");
        await Seconds(1.0);

        await Hover(hasty);
        Log($"belt {Belt(player)}; hover Hasty Brew -> glow {GlowAlpha():0.00} (expect 0, slots open)");
        await Shot("belt-open-hover-hasty-brew");
        await Unhover();

        string[] fill = ["FIRE_POTION", "BLOCK_POTION", "ENERGY_POTION", "SWIFT_POTION"];
        for (int i = 0; player.HasOpenPotionSlots && i < 10; i++)
        {
            await PotionCmd.TryToProcure(ModelDb.GetById<PotionModel>(new ModelId(ModelId.SlugifyCategory<PotionModel>(), fill[i % fill.Length])).ToMutable(), player);
        }
        await Seconds(1.0);
        Log($"belt {Belt(player)}; no hover -> glow {GlowAlpha():0.00} (expect 0)");
        await Shot("belt-full-no-hover");

        foreach ((CardModel card, bool expect) in new[] { (hasty, true), (strike, false), (harvest, true), (cauldron, false), (cauldronPlus, true), (distill, false) })
        {
            await Hover(card);
            float a = GlowAlpha();
            Log($"belt full; hover {Name(card)} -> glow {a:0.00} (expect {(expect ? ">0" : "0")}) {(expect == a > 0.05f ? "OK" : "MISMATCH")}");
            if (card == hasty || card == strike || card == cauldronPlus)
            {
                await Shot($"belt-full-hover-{card.GetType().Name}");
            }
            await Unhover();
        }

        // Dragging (a card play in progress, no hover focus): the play's own holder drives the glow.
        {
            NPlayerHand hand = NPlayerHand.Instance!;
            NHandCardHolder holder = hand.ActiveHolders.First(h => h.CardModel == hasty);
            AccessTools.Method(typeof(NPlayerHand), "StartCardPlay").Invoke(hand, [holder, false]);
            await Seconds(0.8);
            float a = GlowAlpha();
            Log($"belt full; dragging HastyBrew (focused={hand.FocusedHolder?.CardModel.GetType().Name ?? "none"}, inPlay={hand.InCardPlay}) -> glow {a:0.00} (expect >0) {(a > 0.05f ? "OK" : "MISMATCH")}");
            await Shot("belt-full-drag-hasty-brew");
            hand.CancelAllCardPlay();
            await Seconds(0.8);
            Log($"drag cancelled -> glow {GlowAlpha():0.00} (expect 0)");
        }

        // Wicker gold glow.
        await DiscardHand(ctx, player);
        CardModel heart = await AddToHand(combat, player, "WickerHeart");
        CardModel bones = await AddToHand(combat, player, "WickerBones");
        CardModel consumation = await AddToHand(combat, player, "WickerConsumation");
        CardModel swarm = await AddToHand(combat, player, "Swarm");
        CardModel swarmPlus = await AddToHand(combat, player, "Swarm", upgraded: true);
        await Seconds(1.0);
        PowerModel brambles = ModelDb.AllPowers.First(p => p.GetType().Name == "BramblesPower");
        decimal have = 0m;
        foreach (decimal target in new[] { 0m, 4m, 30m, 50m })
        {
            if (target > have)
            {
                await PowerCmd.Apply(ctx, brambles.ToMutable(), player.Creature, target - have, player.Creature, null);
                have = target;
            }
            await Seconds(1.0);
            Log($"Brambles {player.Creature.GetPower(brambles.Id)?.Amount ?? 0}: " +
                string.Join(", ", new[] { heart, bones, consumation }.Select(c => $"{Name(c)} gold={c.ShouldGlowGold}")));
            await Shot($"wicker-brambles-{target}");
        }

        // Swarm+ text.
        await Hover(swarmPlus);
        await Seconds(0.8);
        await Shot("swarm-plus-hover");
        await Unhover();
        await Hover(swarm);
        await Seconds(0.8);
        await Shot("swarm-hover");
        await Unhover();
    }

    private static async Task<(CombatState, Player)> EnterCombat()
    {
        await Frames(2);
        await GameCompat.StartSingleplayerRun(Game, BirdCharacter.Model, "BIRDVERIFY");
        EncounterModel encounter = ModelDb.GetById<EncounterModel>(new ModelId(ModelId.SlugifyCategory<EncounterModel>(), "CULTISTS_NORMAL")).ToMutable();
        encounter.DebugRandomizeRng();
        await RunManager.Instance.EnterRoomDebug(RoomType.Monster, MapPointType.Unassigned, encounter);

        Stopwatch sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(30))
        {
            if (CombatManager.Instance.DebugOnlyGetState() is { } state
                && LocalContext.GetMe(state) is { PlayerCombatState.Phase: PlayerTurnPhase.Play } me)
            {
                await Seconds(2);   // turn-start banner + opening draw
                return (state, me);
            }
            await Frames(1);
        }
        throw new InvalidOperationException("combat never reached the play phase");
    }

    private static async Task DiscardHand(PlayerChoiceContext ctx, Player player)
    {
        await CardCmd.Discard(ctx, player.PlayerCombatState!.Hand.Cards.ToList());
        await Seconds(0.5);
    }

    private static async Task<CardModel> AddToHand(CombatState combat, Player player, string typeName, bool upgraded = false)
    {
        CardModel canonical = ModelDb.AllCards.FirstOrDefault(c => c.GetType().Name == typeName)
            ?? throw new InvalidOperationException($"no card type {typeName}");
        CardModel card = combat.CreateCard(canonical, player);
        if (upgraded)
        {
            CardCmd.Upgrade(card);
        }
        await CardPileCmd.AddGeneratedCardToCombat(card, PileType.Hand, player);
        return card;
    }

    private static NHandCardHolder? _hovered;

    private static async Task Hover(CardModel card)
    {
        NPlayerHand hand = NPlayerHand.Instance ?? throw new InvalidOperationException("no hand");
        _hovered = hand.ActiveHolders.FirstOrDefault(h => h.CardModel == card)
            ?? throw new InvalidOperationException($"{Name(card)} has no hand holder");
        _hovered.EmitSignal(NHandCardHolder.SignalName.HolderFocused, _hovered);
        await Seconds(0.6);   // glow fade-in + hand layout
    }

    private static async Task Unhover()
    {
        if (_hovered != null && GodotObject.IsInstanceValid(_hovered))
        {
            _hovered.EmitSignal(NHandCardHolder.SignalName.HolderUnfocused, _hovered);
        }
        _hovered = null;
        NHoverTipSet.Clear();
        await Seconds(0.5);
    }

    private static float GlowAlpha() =>
        Descendants<Control>(Game.GetTree().Root).FirstOrDefault(c => c.Name == "WitchBeltFullGlow") is { } glow && glow.Visible
            ? glow.Modulate.A
            : 0f;

    private static string Belt(Player player) =>
        "[" + string.Join(", ", player.PotionSlots.Select(p => p?.Id.Entry ?? "-")) + "]";

    private static string Name(CardModel card) => card.GetType().Name + (card.IsUpgraded ? "+" : "");

    // ---- library: the character's Card Library filter --------------------------------------------

    private static async Task Library(NMainMenu menu)
    {
        await Frames(10);
        NMainMenuSubmenuStack stack = menu.SubmenuStack;
        stack.PushSubmenuType<NCompendiumSubmenu>();
        await Frames(10);
        NCardLibrary library = stack.GetSubmenuType<NCardLibrary>();
        library.Initialize(null!);
        stack.Push(library);
        await Seconds(1.5);
        Game.GetViewport().GuiDisableInput = true;
        Input.WarpMouse(new Vector2(-200, -200));

        var characterFilters = (Dictionary<CharacterModel, NCardPoolFilter>)AccessTools.Field(typeof(NCardLibrary), "_cardPoolFilters").GetValue(library)!;
        NCardPoolFilter filter = characterFilters[BirdCharacter.Model];
        filter.IsSelected = true;
        filter.EmitSignal(NCardPoolFilter.SignalName.Toggled, filter);
        await Seconds(1.5);

        NCardLibraryGrid grid = Descendants<NCardLibraryGrid>(library).First();
        List<CardModel> visible = grid.VisibleCards.ToList();
        foreach (IGrouping<string, CardModel> pool in visible.GroupBy(c => c.Pool.GetType().Name))
        {
            Log($"{BirdCharacter.Key} filter, pool {pool.Key}: {pool.Count()} cards: {string.Join(", ", pool.Select(c => c.GetType().Name))}");
        }
        await Shot("library-top");

        // The secondary-pool cards sort to the end; search instead of scrolling (the grid only lays out holders on
        // real scroll input).
        NSearchBar search = Descendants<NSearchBar>(library).First();
        foreach (string query in new[] { "Wicker", "Familiar" })
        {
            search.TextArea.Text = query;
            search.EmitSignal(NSearchBar.SignalName.QuerySubmitted, query);
            await Seconds(1.5);
            Log($"search '{query}': {string.Join(", ", grid.VisibleCards.Select(c => c.GetType().Name))}");
            await Shot($"library-search-{query.ToLowerInvariant()}");
        }
    }

    // ---- orobas: first-visit dialogue ------------------------------------------------------------

    private static async Task Orobas()
    {
        await Frames(2);
        await GameCompat.StartSingleplayerRun(Game, BirdCharacter.Model, "BIRDVERIFY");
        EventModel orobas = ModelDb.AncientEvent<MegaCrit.Sts2.Core.Models.Events.Orobas>();
        await RunManager.Instance.EnterRoomDebug(RoomType.Event, MapPointType.Ancient, orobas);
        RunManager.Instance.ActionExecutor.Unpause();
        await Seconds(5);
        await Shot("orobas-first-line");
    }

    // ---- shared ------------------------------------------------------------------------------------

    private static async Task Run(Func<Task> scenario)
    {
        NAudioManager.Instance?.SetMasterVol(0f);
        DisplayServer.WindowSetMode(DisplayServer.WindowMode.Windowed);
        DisplayServer.WindowSetSize(new Vector2I(1920, 1080));

        Task work = scenario();
        Task finished = await Task.WhenAny(work, Task.Delay(Watchdog));
        int code = 0;
        if (finished != work)
        {
            BirdDebug.Logger.Error($"{Tag} FAILED {_scenario}: timed out after {Watchdog.TotalMinutes} minutes");
            code = 1;
        }
        else if (work.Exception is { } e)
        {
            BirdDebug.Logger.Error($"{Tag} FAILED {_scenario}: {e.InnerException ?? e}");
            code = 1;
        }
        else
        {
            Log($"done: {_shot} shots");
        }
        Game.GetTree().Quit(code);
    }

    private static void Log(string text) => BirdDebug.Logger.Info($"{Tag} {text}");

    private static async Task Shot(string name)
    {
        await Frames(2);
        await Game.ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        Image image = Game.GetViewport().GetTexture().GetImage();
        string path = Path.Combine(_dir, $"{++_shot:00}-{name}.png");
        Error err = image.SavePng(path);
        if (err != Error.Ok)
        {
            throw new InvalidOperationException($"SavePng({path}) failed: {err}");
        }
        Log($"wrote {path}");
    }

    private static IEnumerable<T> Descendants<T>(Node root) where T : Node
    {
        foreach (Node child in root.GetChildren())
        {
            if (child is T t)
            {
                yield return t;
            }
            foreach (T nested in Descendants<T>(child))
            {
                yield return nested;
            }
        }
    }

    private static NGame Game => NGame.Instance ?? throw new InvalidOperationException("NGame.Instance is null");

    private static async Task Frames(int n)
    {
        SceneTree tree = Game.GetTree();
        for (int i = 0; i < n; i++)
        {
            await Game.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }
    }

    private static async Task Seconds(double s) =>
        await Game.ToSignal(Game.GetTree().CreateTimer(s), SceneTreeTimer.SignalName.Timeout);
}
