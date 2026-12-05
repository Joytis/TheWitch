using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.AutoSlay;
#if STS2_BETA
using MegaCrit.Sts2.Core.CardSelection;
#endif
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;
using MegaCrit.Sts2.Core.TestSupport;
using MegaCrit.Sts2.Core.Unlocks;

namespace Bird.BirdDebug;

/// <summary>
/// Headless smoke tests, one fresh throwaway test combat (TestMode on, no scene) per item, any
/// exception logged as a failure:
///   --bird-cardtest    plays every card the mod defines (all pools): play from hand, draw it,
///                       exhaust it, discard it, then play Strike+Defend alongside it — the shape
///                       of Downfall's TestCode harness.
///   --bird-potiontest  procures + uses every mod potion (target auto-resolved by TargetType),
///                       then procures + discards it.
///   --bird-relictest   obtains EVERY mod relic on the player before the combat is built, then
///                       runs the card exercise for every card and the potion exercise for every
///                       potion with the whole relic set equipped.
///   --bird-menutest    main-menu screen sweep (MenuTest) — no combat; opens every menu
///                       screen + renders every mod hover tip.
///   --bird-testall     menu sweep, then cards, potions, relics, Sack of Treats (SackTest) in one process; one combined
///                       pass/fail summary + exit code.
/// Selection prompts auto-pick the first eligible cards.
/// "The mod" = the selected character's assembly (<see cref="BirdCharacter.Owns"/>).
/// </summary>
public static class CardTest
{
    public enum Mode { Cards, Potions, Relics, Menu, All, Hex, Shop, Sack }

    public static string TagFor(Mode mode) => mode switch
    {
        Mode.Potions => "[bird-potiontest]",
        Mode.Relics => "[bird-relictest]",
        Mode.Menu => MenuTest.Tag,
        Mode.All => "[bird-testall]",
        Mode.Hex => HexMpTest.Tag,
        Mode.Shop => "[bird-shoptest]",
        Mode.Sack => SackTest.Tag,
        _ => "[bird-cardtest]",
    };

    /// <param name="priorTotal">Items already run by an earlier phase in this process (the menu sweep
    /// under --bird-testall); folded into the summary + exit code.</param>
    public static async Task RunAll(string seed, Mode mode = Mode.Cards, int priorTotal = 0, List<(string item, Exception ex)>? priorFailures = null)
    {
        string tag = TagFor(mode);
        bool wasTestMode = TestMode.IsOn;
        TestMode.IsOn = true;
#if STS2_BETA
        IDisposable selectorScope = CardSelectorStack.SetTestSelector(new FirstCardSelector());   // 0.113: moved off CardSelectCmd
#else
        IDisposable selectorScope = CardSelectCmd.UseSelector(new FirstCardSelector());
#endif
        List<(string item, Exception ex)> failures = priorFailures ?? [];
        int total = priorTotal;
        try
        {
            CharacterModel character = BirdCharacter.Model;
            if (!Godot.FileAccess.FileExists($"{BirdCharacter.ResPath}/localization/eng/cards.json"))
            {
                AutoSlayLog.Warn($"{tag} mod .pck not loaded (no {BirdCharacter.ResPath}/localization) — localization-dependent content will fail; run with Build=Publish");
            }

            // Every card the character's assembly defines, whatever pool it sits in: the main
            // pool, shared token pools (Witch familiars), and StatusCardPool strays (Ash, Wormy).
            List<CardModel> cards = ModelDb.AllCards
                .Where(BirdCharacter.Owns)
                .OrderBy(c => c.GetType().Name)
                .ToList();
            List<PotionModel> potions = ModelDb.AllPotions
                .Where(BirdCharacter.Owns)
                .OrderBy(p => p.GetType().Name)
                .ToList();
            List<RelicModel> allRelics = ModelDb.AllRelics
                .Where(BirdCharacter.Owns)
                .OrderBy(r => r.GetType().Name)
                .ToList();

            Mode[] phases = mode == Mode.All ? [Mode.Cards, Mode.Potions, Mode.Relics] : [mode];
            foreach (Mode phase in phases)
            {
                List<RelicModel> relics = phase == Mode.Relics ? allRelics : [];

                async Task Run(string name, Func<CombatState, Player, Task> exercise)
                {
                    total++;
                    AutoSlayLog.Info($"{tag} {name}");
                    try
                    {
                        (CombatState combat, Player player) = await NewCombat(character, seed, relics);
                        await exercise(combat, player);
                    }
                    catch (Exception e)
                    {
                        Exception actual = e.InnerException ?? e;
                        failures.Add(($"{phase}/{name}", actual));
                        AutoSlayLog.Error($"{tag} FAILED {name}: {actual}");
                    }
                    finally
                    {
                        EndCombat();
                    }
                }

                switch (phase)
                {
                    case Mode.Cards:
                        AutoSlayLog.Action($"{tag} {cards.Count} cards, seed '{seed}'");
                        break;
                    case Mode.Potions:
                        AutoSlayLog.Action($"{tag} {potions.Count} potions, seed '{seed}'");
                        break;
                    case Mode.Relics:
                        AutoSlayLog.Action($"{tag} {relics.Count} relics equipped ({string.Join(", ", relics.Select(r => r.GetType().Name))}) for {cards.Count} cards + {potions.Count} potions, seed '{seed}'");
                        break;
                }
                if (phase is Mode.Cards or Mode.Relics)
                {
                    foreach (CardModel model in cards)
                    {
                        await Run(model.GetType().Name, (combat, player) => ExerciseCard(model, combat, player));
                    }
                }
                if (phase is Mode.Potions or Mode.Relics)
                {
                    foreach (PotionModel model in potions)
                    {
                        await Run(model.GetType().Name, (combat, player) => ExercisePotion(model, combat, player));
                    }
                }
            }
            if (mode == Mode.All)
            {
                // Witch Sack of Treats matrix (SackTest); a character without the relic skips it.
                total += await SackTest.RunPhase(seed, failures, required: false);
            }
        }
        finally
        {
            selectorScope.Dispose();
            TestMode.IsOn = wasTestMode;
            if (failures.Count == 0)
            {
                AutoSlayLog.Action($"{tag} all {total} items passed");
            }
            else
            {
                AutoSlayLog.Warn($"{tag} {failures.Count}/{total} items failed:");
                foreach ((string item, Exception ex) in failures)
                {
                    AutoSlayLog.Warn($"  - {item}: {ex.Message}");
                }
            }
            // Same contract as AutoSlay: quit with 0 = all passed, 1 = failures, so a headless
            // launch (launch.ps1 -Headless) propagates the result as its exit code.
            NGame.Instance?.GetTree().Quit(failures.Count == 0 ? 0 : 1);
        }
    }

    private static async Task ExerciseCard(CardModel model, CombatState combat, Player player)
    {
        BlockingPlayerChoiceContext ctx = new();
        Creature? Target(CardModel c) => c.TargetType == TargetType.AnyEnemy ? combat.HittableEnemies.FirstOrDefault() : null;

        CardModel card = combat.CreateCard(model, player);
        await CardPileCmd.AddGeneratedCardToCombat(card, PileType.Hand, player);
        Creature? target = Target(card);
        if (target != null)
        {
            target.SetMaxHpInternal(9999m);
            target.SetCurrentHpInternal(9999m);
        }
        await CardCmd.AutoPlay(ctx, card, target);
        await EndTurnAndWait(player);

        CardModel card2 = combat.CreateCard(model, player);
        await CardPileCmd.AddGeneratedCardToCombat(card2, PileType.Draw, player, CardPilePosition.Top);
        await CardPileCmd.Draw(ctx, player);
        await EndTurnAndWait(player);

        CardModel card3 = combat.CreateCard(model, player);
        await CardPileCmd.AddGeneratedCardToCombat(card3, PileType.Hand, player);
        await CardCmd.Exhaust(ctx, card3);
        await EndTurnAndWait(player);

        CardModel card4 = combat.CreateCard(model, player);
        await CardPileCmd.AddGeneratedCardToCombat(card4, PileType.Hand, player);
        await CardCmd.Discard(ctx, card4);
        await EndTurnAndWait(player);

        CardModel strike = combat.CreateCard(player.Character.StartingDeck.First(c => c.Type == CardType.Attack), player);
        CardModel defend = combat.CreateCard(player.Character.StartingDeck.First(c => c.Type == CardType.Skill), player);
        CardModel card5 = combat.CreateCard(model, player);
        await CardPileCmd.AddGeneratedCardToCombat(strike, PileType.Hand, player);
        await CardPileCmd.AddGeneratedCardToCombat(defend, PileType.Hand, player);
        await CardPileCmd.AddGeneratedCardToCombat(card5, PileType.Hand, player);
        await CardCmd.AutoPlay(ctx, strike, Target(strike));
        await CardCmd.AutoPlay(ctx, defend, Target(defend));
        await CardCmd.AutoPlay(ctx, card5, Target(card5));
    }

    /// <summary>
    /// Procure the potion into the belt and use it (the real OnUseWrapper path: use-hooks, history,
    /// removal from the belt), end the turn, then procure it again and discard it.
    /// </summary>
    private static async Task ExercisePotion(PotionModel model, CombatState combat, Player player)
    {
        BlockingPlayerChoiceContext ctx = new();
        if (model.Usage == PotionUsage.None)
        {
            AutoSlayLog.Info("  (Usage=None; skipping use)");
            return;
        }

        PotionModel potion = await Procure(model, player);
        Creature? target = model.TargetType switch
        {
            TargetType.AnyEnemy => combat.HittableEnemies.FirstOrDefault(),
            TargetType.Self or TargetType.AnyPlayer or TargetType.AnyAlly => player.Creature,
            _ => null,
        };
        if (target != null && !target.IsPlayer)
        {
            target.SetMaxHpInternal(9999m);
            target.SetCurrentHpInternal(9999m);
        }
        // Regression (Witch's Bottled Message, duck-typed so this dev mod references no character
        // assembly). A bottled card must come back as it went in, including what it gained in combat,
        // and identically from the three forms a bottle exists in: the owner's in-memory potion, the
        // net form (other players' potions are rebuilt from it every combat start) and the JSON save.
        // The run's PACKET serialization is exercised too (combat replay / MP sync): the old
        // SavedProperties path threw "could not be mapped to any net ID" and hung return-to-menu, and
        // TestMode disables the replay writer.
        System.Reflection.MethodInfo? bottleMethod = potion.GetType().GetMethod("Bottle", [typeof(CardModel)]);
        if (bottleMethod != null && player.PlayerCombatState?.Hand.Cards.FirstOrDefault(c => !c.EnergyCost.CostsX) is { } toBottle)
        {
            toBottle.EnergyCost.SetUntilPlayed(0);
            toBottle.BaseReplayCount += 1;
            toBottle.AddKeyword(CardKeyword.Ethereal);
            string want = BottledCardState(toBottle);
            bottleMethod.Invoke(potion, [toBottle]);

            PacketWriter writer = new() { WarnOnGrow = false };
            writer.Write(RunManager.Instance.ToSave(null));

            SerializablePotion entry = potion.ToSerializable(0);
            PacketWriter entryWriter = new() { WarnOnGrow = false };
            entry.Serialize(entryWriter);
            PacketReader entryReader = new();
            entryReader.Reset(entryWriter.Buffer);
            SerializablePotion fromNet = new();
            fromNet.Deserialize(entryReader);
            System.Text.Json.Serialization.Metadata.JsonTypeInfo<SerializablePotion> json = JsonSerializationUtility.GetTypeInfo<SerializablePotion>();
            SerializablePotion fromSave = System.Text.Json.JsonSerializer.Deserialize(System.Text.Json.JsonSerializer.Serialize(entry, json), json)!;

            (string form, PotionModel bottle)[] forms =
            [
                ("as bottled", potion),
                ("after a net round trip", PotionModel.FromSerializable(fromNet)),
                ("after a save round trip", PotionModel.FromSerializable(fromSave)),
            ];
            foreach ((string form, PotionModel bottle) in forms)
            {
                // The potion's own preview of its card: built the way the card that comes out is, without
                // the combat's hooks (the relic test equips everything) touching it.
                string got = bottle.ExtraHoverTips.OfType<CardHoverTip>().Select(tip => BottledCardState(tip.Card)).FirstOrDefault() ?? "<no card>";
                if (got != want)
                {
                    throw new InvalidOperationException($"bottled card changed {form}: bottled [{want}], holds [{got}]");
                }
            }
            AutoSlayLog.Info($"  bottled [{want}]; same in all {forms.Length} forms; run packet {writer.BytePosition} bytes");
        }
        await potion.OnUseWrapper(ctx, target);
        await EndTurnAndWait(player);

        PotionModel potion2 = await Procure(model, player);
        await PotionCmd.Discard(potion2);
    }

    /// <summary>Everything about a card that a bottle is expected to keep, as one comparable string.</summary>
    private static string BottledCardState(CardModel card)
    {
        string keywords = string.Join(",", card.GetKeywordsWithSources(KeywordSources.Local).Select(k => k.ToString()).Order());
        string vars = string.Join(",", card.DynamicVars.Select(v => $"{v.Key}={v.Value.BaseValue:0.##}").Order());
        return $"{card.Id.Entry}+{card.CurrentUpgradeLevel} enchant={card.Enchantment?.Id.Entry}:{card.Enchantment?.Amount} "
             + $"replay={card.BaseReplayCount} keywords=[{keywords}] vars=[{vars}] cost={card.EnergyCost.GetWithModifiers(CostModifiers.Local)}";
    }

    private static async Task<PotionModel> Procure(PotionModel model, Player player)
    {
        PotionProcureResult result = await PotionCmd.TryToProcure(model.ToMutable(), player);
        if (!result.success)
        {
            throw new InvalidOperationException($"could not procure {model.GetType().Name}: {result.failureReason}");
        }
        return result.potion;
    }

    /// <summary>
    /// PlayerCmd.EndTurn only flags the player ready; the enemy turn runs on its own queued task.
    /// Wait for the round-trip back to the Play phase so the next step (and the combat Reset in
    /// EndCombat) doesn't race it — otherwise EndPlayerTurnPhaseTwoInternal NREs on a null state.
    /// </summary>
    internal static async Task EndTurnAndWait(Player player)
    {
        PlayerCmd.EndTurn(player, false);
        System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
        while (player.PlayerCombatState?.Phase == PlayerTurnPhase.Play && sw.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Yield();
        }
        while (player.PlayerCombatState?.Phase != PlayerTurnPhase.Play && sw.Elapsed < TimeSpan.FromSeconds(20))
        {
            await Task.Yield();
        }
        if (player.PlayerCombatState?.Phase != PlayerTurnPhase.Play)
        {
            throw new InvalidOperationException("turn never came back to the Play phase after EndTurn");
        }
    }

    internal static async Task<(CombatState, Player)> NewCombat(CharacterModel character, string seed, IReadOnlyList<RelicModel> relics)
    {
        if (CombatManager.Instance.DebugOnlyGetState() != null)
        {
            CombatManager.Instance.Reset(true);
        }

        Player player = Player.CreateForNewRun(character, UnlockState.all, 1UL);
        RunState run = RunState.CreateForTest(players: [player], seed: seed);

        RunManager.Instance.SetUpTest(run, new NetSingleplayerGameService(), shouldSave: false);
        LocalContext.NetId = RunManager.Instance.NetService.NetId;
        player = run.Players[0];

        // Relic mode: equip the whole set before the combat exists so BeforeCombatStart / turn
        // hooks all see it. Starting relics (Large Pockets) are already on the player — skip dupes.
        foreach (RelicModel relic in relics)
        {
            if (player.Relics.All(r => r.Id != relic.Id))
            {
                await RelicCmd.Obtain(relic.ToMutable(), player);
            }
        }

        EncounterModel encounter = ModelDb.AllEncounters.First().ToMutable();
        encounter.DebugRandomizeRng();
        CombatState combat = GameCompat.NewCombatState(encounter, run);
        combat.AddPlayer(player);

        if (!encounter.HaveMonstersBeenGenerated)
        {
            encounter.GenerateMonstersWithSlots(run);
        }
        foreach ((MonsterModel monster, string? slot) in encounter.MonstersWithSlots)
        {
            combat.AddCreature(combat.CreateCreature(monster, CombatSide.Enemy, slot));
        }
        combat.SortEnemiesBySlotName();
        CombatManager.Instance.SetUpCombat(combat);
        CombatManager.Instance.AfterCombatRoomLoaded();

        System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
        while (!CombatManager.Instance.IsInProgress && sw.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Yield();
        }
        if (!CombatManager.Instance.IsInProgress)
        {
            throw new InvalidOperationException("combat never reached IsInProgress");
        }
        while (player.PlayerCombatState?.Phase != PlayerTurnPhase.Play && sw.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Yield();
        }
        return (combat, player);
    }

    internal static void EndCombat()
    {
        try { CombatManager.Instance.Reset(true); } catch { /* best effort */ }
        try
        {
            // RunManager.State is private-set; clear it so the next test run can SetUpTest again.
            AccessTools.PropertySetter(typeof(RunManager), "State").Invoke(RunManager.Instance, [null]);
            LocalContext.NetId = null;
        }
        catch { /* best effort */ }
    }

    /// <summary>Auto-picks the first eligible cards for any selection prompt.</summary>
    internal sealed class FirstCardSelector : ICardSelector
    {
        public Task<IEnumerable<CardModel>> GetSelectedCards(IEnumerable<CardModel> options, int minSelect, int maxSelect)
            => Task.FromResult<IEnumerable<CardModel>>(options.Take(maxSelect).ToList());

        public CardRewardSelection GetSelectedCardReward(IReadOnlyList<CardCreationResult> options, IReadOnlyList<CardRewardAlternative> alternatives)
            => new() { card = options.FirstOrDefault()?.Card };
    }
}
