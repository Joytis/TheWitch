using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.AutoSlay;
#if STS2_BETA
using MegaCrit.Sts2.Core.CardSelection;
#endif
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.TestSupport;

namespace Bird.BirdDebug;

/// <summary>
/// --bird-sacktest (also the last phase of --bird-testall): every familiar card x {normal, upgraded} x every enchantment, with the Witch's Sack of
/// Treats relic doing the enchanting. Witch-specific, but duck-typed like the rest of this mod (no reference
/// to the character assembly): the relic is the owned relic type named <c>SackOfTreats</c>, familiar cards are
/// owned cards deriving a type named <c>WitchFamiliarCard</c>, summons implement an interface named
/// <c>IFamiliarSummon</c>. The relic's private <c>Excluded</c> / <c>Amounts</c> / <c>IsCandidate</c> are read by
/// reflection, so the test always checks the relic's current rules, never a copy of them.
///
/// Three phases, one fresh test combat per item (CardTest's harness), any exception = item failure:
///   Matrix/&lt;Card&gt;[_U]/&lt;Enchantment&gt;   the relic is forced onto one enchantment (a Harmony postfix on its
///       IsCandidate rejects every other one), then the card is generated through the relic's real hook and
///       run through: play from hand (measured), draw from the draw pile, end the turn holding it, upgrade it
///       after the enchant, exhaust it, discard it, generate it into a full hand. Combos the relic can never
///       roll (excluded, or the enchantment's own CanEnchant refuses the card) are skipped and listed.
///       Each card variant first runs a Baseline (relic rolls nothing) on the same seed; the enchanted run's
///       measured play is compared to it to confirm the enchantment did its job (Sharp/Vigorous/Instinct: more
///       damage, Nimble/Adroit: more Block, Swift: more draw, Sown: more energy, Inky: Weak, Glam/Spiral: an
///       extra play, Steady: Retain + kept at end of turn, SoulsPower: loses Exhaust + goes to discard,
///       Slither: cost 0-3 in hand; everything else: the card ends up where the baseline's did).
///   Roll/&lt;Card&gt;[_U]       the relic's real random roll, many times: every generated copy is enchanted iff
///       the card has any candidate, always with a candidate, at the relic's amount. Logs roll coverage.
///   Summon/&lt;Card&gt;[_U]     the real-world path: play each familiar summon card, let the familiar generate its
///       tokens at turn start for two turns, check each token's roll and play it.
/// Pass a value (-bird-sacktest=Gnash) to run only cards whose type name contains it.
/// </summary>
public static class SackTest
{
    public const string Tag = "[bird-sacktest]";

    private const int RollsPerVariant = 40;
    private const int SummonTurns = 2;

    /// <summary>Set while a Matrix item runs: the only enchantment the relic may pick. Null = relic untouched.</summary>
    private static Func<EnchantmentModel, bool>? _filter;

    private static readonly Func<EnchantmentModel, bool> NoEnchantment = _ => false;

    // The relic's private rules, resolved by reflection at test start.
    private static MethodInfo _isCandidate = null!;
    private static HashSet<Type> _excluded = null!;
    private static Dictionary<Type, decimal> _amounts = null!;

    /// <summary>What a measured play did (after minus before), plus where the card went afterwards.</summary>
    private readonly record struct PlayDelta(int Damage, int Weak, int Block, int Energy, int Drawn, int Plays);

    private sealed class Observation
    {
        public PlayDelta Play;
        public PileType? PlayedPile;
        /// <summary>Still in hand after the end of turn and not redrawn (a discard can reshuffle into the next draw).</summary>
        public bool Retained;
        public bool TargetHasArtifact;
    }

    private readonly record struct Snap(int EnemyHpBlock, int EnemyWeak, int Block, int Energy, int DrawPile, int Plays);

    /// <summary>Standalone --bird-sacktest: the phase, then a summary and quit (exit 0 = all passed).</summary>
    public static async Task RunAll(string seed)
    {
        bool wasTestMode = TestMode.IsOn;
        TestMode.IsOn = true;
#if STS2_BETA
        IDisposable selectorScope = CardSelectorStack.SetTestSelector(new CardTest.FirstCardSelector());
#else
        IDisposable selectorScope = CardSelectCmd.UseSelector(new CardTest.FirstCardSelector());
#endif
        List<(string item, Exception ex)> failures = [];
        int total = 0;
        try
        {
            total = await RunPhase(seed, failures, required: true);
        }
        finally
        {
            selectorScope.Dispose();
            TestMode.IsOn = wasTestMode;
            if (failures.Count == 0)
            {
                AutoSlayLog.Action($"{Tag} all {total} items passed");
            }
            else
            {
                AutoSlayLog.Warn($"{Tag} {failures.Count}/{total} items failed:");
                foreach ((string item, Exception ex) in failures)
                {
                    AutoSlayLog.Warn($"  - {item}: {ex.Message}");
                }
            }
            NGame.Instance?.GetTree().Quit(failures.Count == 0 ? 0 : 1);
        }
    }

    /// <summary>
    /// The Sack of Treats items (logged under <see cref="Tag" />), failures appended to <paramref name="failures" />;
    /// returns the number of items run. The caller owns TestMode and the test card selector (CardTest's
    /// --bird-testall run, or <see cref="RunAll" />). <paramref name="required" /> false = a character without the
    /// relic is skipped quietly instead of failing.
    /// </summary>
    internal static async Task<int> RunPhase(string seed, List<(string item, Exception ex)> failures, bool required)
    {
        Harmony harmony = new("bird.sacktest");
        int total = 0;
        int skippedCombos = 0;
        int failedBefore = failures.Count;
        try
        {
            CharacterModel character = BirdCharacter.Model;
            RelicModel? sack = ModelDb.AllRelics.Where(BirdCharacter.Owns).FirstOrDefault(r => r.GetType().Name == "SackOfTreats");
            if (sack == null)
            {
                if (required)
                {
                    throw new InvalidOperationException($"{BirdCharacter.Key} has no relic named SackOfTreats (run with -bird-character=Witch)");
                }
                AutoSlayLog.Info($"{Tag} {BirdCharacter.Key} has no SackOfTreats relic; skipped");
                return 0;
            }
            Type sackType = sack.GetType();
            _isCandidate = AccessTools.Method(sackType, "IsCandidate")
                ?? throw new MissingMethodException(sackType.Name, "IsCandidate");
            _excluded = AccessTools.Field(sackType, "Excluded")?.GetValue(null) as HashSet<Type>
                ?? throw new MissingFieldException(sackType.Name, "Excluded");
            _amounts = AccessTools.Field(sackType, "Amounts")?.GetValue(null) as Dictionary<Type, decimal>
                ?? throw new MissingFieldException(sackType.Name, "Amounts");
            harmony.Patch(_isCandidate, postfix: new HarmonyMethod(typeof(SackTest), nameof(IsCandidatePostfix)));

            string? only = CommandLineHelper.GetValue("bird-sacktest");
            bool Selected(CardModel c) => string.IsNullOrWhiteSpace(only) || c.GetType().Name.Contains(only, StringComparison.OrdinalIgnoreCase);

            List<CardModel> familiars = ModelDb.AllCards
                .Where(BirdCharacter.Owns)
                .Where(IsFamiliarCard)
                .Where(Selected)
                .OrderBy(c => c.GetType().Name)
                .ToList();
            List<CardModel> summons = ModelDb.AllCards
                .Where(BirdCharacter.Owns)
                .Where(c => c.GetType().GetInterfaces().Any(i => i.Name == "IFamiliarSummon"))
                .Where(Selected)
                .OrderBy(c => c.GetType().Name)
                .ToList();
            List<EnchantmentModel> enchantments = ModelDb.DebugEnchantments.OrderBy(e => e.GetType().Name).ToList();
            List<RelicModel> relics = [sack];

            AutoSlayLog.Action($"{Tag} {familiars.Count} familiar cards x 2 x {enchantments.Count} enchantments, {summons.Count} summons, seed '{seed}'");
            AutoSlayLog.Info($"{Tag} relic excludes: {string.Join(", ", _excluded.Select(t => t.Name).Order())}");

            async Task<T?> Run<T>(string name, Func<CombatState, Player, Task<T>> exercise) where T : class
            {
                total++;
                AutoSlayLog.Info($"{Tag} {name}");
                try
                {
                    (CombatState combat, Player player) = await CardTest.NewCombat(character, seed, relics);
                    foreach (Creature enemy in combat.HittableEnemies)
                    {
                        enemy.SetMaxHpInternal(9999m);
                        enemy.SetCurrentHpInternal(9999m);
                    }
                    return await exercise(combat, player);
                }
                catch (Exception e)
                {
                    Exception actual = e.InnerException ?? e;
                    failures.Add(($"Sack/{name}", actual));
                    AutoSlayLog.Error($"{Tag} FAILED {name}: {actual}");
                    return null;
                }
                finally
                {
                    _filter = null;
                    CardTest.EndCombat();
                }
            }

            // --- Matrix: every card variant x every enchantment the relic can roll on it -------------------
            foreach (CardModel model in familiars)
            {
                foreach (bool upgraded in new[] { false, true })
                {
                    string variant = model.GetType().Name + (upgraded ? "_U" : "");
                    List<EnchantmentModel> candidates = [];
                    List<string> skipped = [];
                    Observation? baseline = await Run($"Matrix/{variant}/Baseline", async (combat, player) =>
                    {
                        CardModel probe = combat.CreateCard(model, player);
                        if (upgraded)
                        {
                            CardCmd.Upgrade(probe);
                        }
                        foreach (EnchantmentModel e in enchantments)
                        {
                            if (IsCandidate(e, probe))
                            {
                                candidates.Add(e);
                            }
                            else
                            {
                                skipped.Add($"{e.GetType().Name} ({SkipReason(e, probe)})");
                            }
                        }
                        _filter = NoEnchantment;
                        return await Sequence(combat, player, model, upgraded, null);
                    });
                    skippedCombos += skipped.Count;
                    AutoSlayLog.Info($"{Tag}   {variant}: {candidates.Count} rollable [{string.Join(", ", candidates.Select(e => e.GetType().Name))}]; never rolled: {string.Join(", ", skipped)}");
                    if (baseline == null)
                    {
                        continue;
                    }
                    foreach (EnchantmentModel enchantment in candidates)
                    {
                        Type forced = enchantment.GetType();
                        await Run($"Matrix/{variant}/{forced.Name}", async (combat, player) =>
                        {
                            _filter = e => e.GetType() == forced;
                            Observation obs = await Sequence(combat, player, model, upgraded, forced);
                            CheckEffect(forced, obs, baseline);
                            return obs;
                        });
                    }
                }
            }

            // --- Roll: the relic's own random pick ----------------------------------------------------------
            foreach (CardModel model in familiars)
            {
                foreach (bool upgraded in new[] { false, true })
                {
                    string variant = model.GetType().Name + (upgraded ? "_U" : "");
                    await Run($"Roll/{variant}", async (combat, player) =>
                    {
                        BlockingPlayerChoiceContext ctx = new();
                        Dictionary<string, int> seen = [];
                        for (int i = 0; i < RollsPerVariant; i++)
                        {
                            CardModel card = await Generate(combat, player, model, upgraded, PileType.Hand);
                            CheckRolled(card, combat, player, $"roll {i + 1}");
                            string key = card.Enchantment?.GetType().Name ?? "(none)";
                            seen[key] = seen.GetValueOrDefault(key) + 1;
                            await CardCmd.Exhaust(ctx, card);
                        }
                        AutoSlayLog.Info($"{Tag}   {variant} rolled: {string.Join(", ", seen.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key} x{kv.Value}"))}");
                        return seen;
                    });
                }
            }

            // --- Summon: tokens generated by the familiar powers at turn start --------------------------------
            foreach (CardModel summon in summons)
            {
                foreach (bool upgraded in new[] { false, true })
                {
                    string variant = summon.GetType().Name + (upgraded ? "_U" : "");
                    await Run($"Summon/{variant}", async (combat, player) =>
                    {
                        BlockingPlayerChoiceContext ctx = new();
                        CardModel card = combat.CreateCard(summon, player);
                        if (upgraded)
                        {
                            CardCmd.Upgrade(card);
                        }
                        await CardPileCmd.AddGeneratedCardToCombat(card, PileType.Hand, player);
                        await CardCmd.AutoPlay(ctx, card, TargetFor(card, combat));
                        List<string> tokens = [];
                        for (int turn = 0; turn < SummonTurns; turn++)
                        {
                            await CardTest.EndTurnAndWait(player);
                            List<CardModel> hand = PileType.Hand.GetPile(player).Cards.Where(IsFamiliarCard).ToList();
                            foreach (CardModel token in hand)
                            {
                                CheckRolled(token, combat, player, $"turn {turn + 2} token {token.Id.Entry}");
                                RenderText(token);
                                tokens.Add($"{token.GetType().Name}{(token.IsUpgraded ? "+" : "")}:{token.Enchantment?.GetType().Name ?? "-"}");
                            }
                            foreach (CardModel token in hand.Where(c => c.Pile?.Type == PileType.Hand))
                            {
                                await CardCmd.AutoPlay(ctx, token, TargetFor(token, combat));
                            }
                        }
                        AutoSlayLog.Info($"{Tag}   {variant} tokens: {(tokens.Count == 0 ? "(none in hand)" : string.Join(", ", tokens))}");
                        return tokens;
                    });
                }
            }
        }
        catch (Exception e)
        {
            failures.Add(("Sack/Setup", e));
            AutoSlayLog.Error($"{Tag} FAILED Setup: {e}");
        }
        finally
        {
            _filter = null;
            harmony.UnpatchAll(harmony.Id);
        }
        AutoSlayLog.Action($"{Tag} {total} items, {failures.Count - failedBefore} failed ({skippedCombos} card/enchantment combos the relic never rolls were skipped)");
        return total;
    }

    /// <summary>
    /// The scripted run for one card variant. <paramref name="forced" /> = the enchantment the relic is
    /// forced onto (null = baseline, the relic rolls nothing). Checks the enchantment after every creation.
    /// </summary>
    private static async Task<Observation> Sequence(CombatState combat, Player player, CardModel model, bool upgraded, Type? forced)
    {
        BlockingPlayerChoiceContext ctx = new();
        Observation obs = new();

        // 1. Generated into hand, played (measured). A plain Strike first, so "attacks played this turn"
        //    cards (Ferocity) have something to count.
        CardModel strike = combat.CreateCard(player.Character.StartingDeck.First(c => c.Type == CardType.Attack), player);
        await CardPileCmd.AddGeneratedCardToCombat(strike, PileType.Hand, player);
        await CardCmd.AutoPlay(ctx, strike, TargetFor(strike, combat));

        CardModel card = await Generate(combat, player, model, upgraded, PileType.Hand);
        CheckEnchant(card, forced, "generated into hand");
        CheckStatic(card, forced, "generated into hand");
        RenderText(card);
        Creature? target = TargetFor(card, combat);
        IEnumerable<Creature> hit = target != null ? [target] : combat.HittableEnemies;
        obs.TargetHasArtifact = hit.Any(c => c.GetPower<ArtifactPower>() != null);
        Snap before = Take(combat, player, card);
        await CardCmd.AutoPlay(ctx, card, target);
        Snap after = Take(combat, player, card);
        obs.Play = new PlayDelta(
            Damage: before.EnemyHpBlock - after.EnemyHpBlock,
            Weak: after.EnemyWeak - before.EnemyWeak,
            Block: after.Block - before.Block,
            Energy: after.Energy - before.Energy,
            Drawn: before.DrawPile - after.DrawPile,
            Plays: after.Plays - before.Plays);
        obs.PlayedPile = card.Pile?.Type;
        await CardTest.EndTurnAndWait(player);

        // 2. Generated into the draw pile, drawn, played.
        CardModel drawn = await Generate(combat, player, model, upgraded, PileType.Draw, CardPilePosition.Top);
        CheckEnchant(drawn, forced, "generated into the draw pile");
        await CardPileCmd.Draw(ctx, player);
        if (drawn.Pile?.Type != PileType.Hand)
        {
            throw new InvalidOperationException($"card on top of the draw pile was not drawn (in {drawn.Pile?.Type.ToString() ?? "no pile"})");
        }
        CheckEnchant(drawn, forced, "drawn");
        CheckStatic(drawn, forced, "drawn");
        await CardCmd.AutoPlay(ctx, drawn, TargetFor(drawn, combat));

        // 3. Held through the end of the turn; played next turn if it stayed.
        CardModel held = await Generate(combat, player, model, upgraded, PileType.Hand);
        CheckEnchant(held, forced, "generated into hand (held)");
        int heldDraws = CombatManager.Instance.History.Entries.OfType<CardDrawnEntry>().Count(e => e.Card == held);
        await CardTest.EndTurnAndWait(player);
        obs.Retained = held.Pile?.Type == PileType.Hand
            && CombatManager.Instance.History.Entries.OfType<CardDrawnEntry>().Count(e => e.Card == held) == heldDraws;
        if (held.Pile?.Type == PileType.Hand)
        {
            await CardCmd.AutoPlay(ctx, held, TargetFor(held, combat));
        }

        // 4. Upgraded after the enchant (in-combat upgrade effects): the enchantment must survive.
        if (!upgraded)
        {
            CardModel late = await Generate(combat, player, model, false, PileType.Hand);
            if (late.IsUpgradable)
            {
                CheckEnchant(late, forced, "before an in-combat upgrade");
                CardCmd.Upgrade(late);
                CheckEnchant(late, forced, "after an in-combat upgrade");
                CheckStatic(late, forced, "after an in-combat upgrade");
                RenderText(late);
            }
            await CardCmd.AutoPlay(ctx, late, TargetFor(late, combat));
        }

        // 5. Exhausted and discarded from hand without playing.
        CardModel exhausted = await Generate(combat, player, model, upgraded, PileType.Hand);
        CheckEnchant(exhausted, forced, "generated into hand (to exhaust)");
        await CardCmd.Exhaust(ctx, exhausted);
        CardModel discarded = await Generate(combat, player, model, upgraded, PileType.Hand);
        CheckEnchant(discarded, forced, "generated into hand (to discard)");
        await CardCmd.Discard(ctx, discarded);

        // 6. Generated into a full hand: lands in the discard pile, still enchanted.
        CardModel filler = player.Character.StartingDeck.First(c => c.Type == CardType.Attack);
        while (PileType.Hand.GetPile(player).Cards.Count < CardPile.MaxCardsInHand)
        {
            await CardPileCmd.AddGeneratedCardToCombat(combat.CreateCard(filler, player), PileType.Hand, player);
        }
        CardModel overflow = await Generate(combat, player, model, upgraded, PileType.Hand);
        CheckEnchant(overflow, forced, $"generated into a full hand (went to {overflow.Pile?.Type.ToString() ?? "no pile"})");
        return obs;
    }

    /// <summary>The measured play against the baseline: did the enchantment do what it says?</summary>
    private static void CheckEffect(Type forced, Observation obs, Observation baseline)
    {
        if (forced.Namespace != typeof(MegaCrit.Sts2.Core.Models.Enchantments.Sharp).Namespace)
        {
            return;   // another mod's enchantment: no-crash coverage only
        }
        int amount = (int)_amounts.GetValueOrDefault(forced, 1m);
        PlayDelta got = obs.Play;
        PlayDelta was = baseline.Play;
        string Fail(string what) => $"{forced.Name}: {what} (enchanted play {got}, baseline {was}; pile {obs.PlayedPile} vs {baseline.PlayedPile}, retained {obs.Retained} vs {baseline.Retained})";

        switch (forced.Name)
        {
            case "Sharp" or "Vigorous" or "Instinct":
                if (was.Damage > 0 && got.Damage <= was.Damage)
                {
                    throw new InvalidOperationException(Fail("no extra damage"));
                }
                if (was.Damage == 0)
                {
                    AutoSlayLog.Info($"{Tag}   ({forced.Name}: baseline play dealt no damage; damage not compared)");
                }
                break;
            case "Nimble" or "Adroit":
                if (got.Block < was.Block + amount)
                {
                    throw new InvalidOperationException(Fail($"expected at least {amount} extra Block"));
                }
                break;
            case "Swift":
                if (got.Drawn < was.Drawn + amount)
                {
                    throw new InvalidOperationException(Fail($"expected at least {amount} extra card drawn"));
                }
                break;
            case "Sown":
                if (got.Energy < was.Energy + amount)
                {
                    throw new InvalidOperationException(Fail($"expected at least {amount} extra energy"));
                }
                break;
            case "Inky":
                if (!obs.TargetHasArtifact && got.Weak <= was.Weak)
                {
                    throw new InvalidOperationException(Fail("no Weak applied"));
                }
                break;
            case "Glam" or "Spiral":
                if (got.Plays <= was.Plays)
                {
                    throw new InvalidOperationException(Fail("card was not played an extra time"));
                }
                break;
        }

        // Where the card ends up: only SoulsPower (loses Exhaust) and Steady (Retain) may change it.
        if (forced.Name == "SoulsPower")
        {
            if (obs.PlayedPile == PileType.Exhaust)
            {
                throw new InvalidOperationException(Fail("played card was exhausted (should have lost Exhaust)"));
            }
        }
        else if (obs.PlayedPile != baseline.PlayedPile)
        {
            throw new InvalidOperationException(Fail("played card ended in a different pile than the baseline"));
        }
        if (forced.Name == "Steady")
        {
            if (!obs.Retained)
            {
                throw new InvalidOperationException(Fail("not retained at end of turn"));
            }
        }
        else if (obs.Retained != baseline.Retained)
        {
            throw new InvalidOperationException(Fail(obs.Retained ? "retained at end of turn, baseline was not" : "not retained at end of turn, baseline was"));
        }
    }

    /// <summary>Card-state effects visible right after the enchant.</summary>
    private static void CheckStatic(CardModel card, Type? forced, string where)
    {
        switch (forced?.Name)
        {
            case "Steady" when !card.Keywords.Contains(CardKeyword.Retain):
                throw new InvalidOperationException($"Steady {where}: card has no Retain");
            case "SoulsPower" when card.Keywords.Contains(CardKeyword.Exhaust):
                throw new InvalidOperationException($"SoulsPower {where}: card still has Exhaust");
            case "Slither" when card.Pile?.Type == PileType.Hand:
                int cost = card.EnergyCost.GetWithModifiers(CostModifiers.Local);
                if (cost is < 0 or > 3)
                {
                    throw new InvalidOperationException($"Slither {where}: cost {cost} outside the 0-3 roll");
                }
                AutoSlayLog.Info($"{Tag}   (Slither {where}: cost {cost})");
                break;
        }
    }

    /// <summary>Forced-matrix check: exactly the forced enchantment (or none on the baseline), at the relic's amount.</summary>
    private static void CheckEnchant(CardModel card, Type? forced, string where)
    {
        if (forced == null)
        {
            if (card.Enchantment != null)
            {
                throw new InvalidOperationException($"baseline {where}: card got {card.Enchantment.Id.Entry} although the relic was blocked from rolling (IsCandidate patch not effective?)");
            }
            return;
        }
        if (card.Enchantment?.GetType() != forced)
        {
            throw new InvalidOperationException($"{where}: expected {forced.Name}, card has {card.Enchantment?.Id.Entry ?? "no enchantment"}");
        }
        int want = (int)_amounts.GetValueOrDefault(forced, 1m);
        if (card.Enchantment.Amount != want)
        {
            throw new InvalidOperationException($"{where}: {forced.Name} amount {card.Enchantment.Amount}, relic grants {want}");
        }
    }

    /// <summary>Random-roll check: enchanted iff the card has a candidate, with a candidate, at the relic's amount.</summary>
    private static void CheckRolled(CardModel card, CombatState combat, Player player, string where)
    {
        CardModel probe = combat.CreateCard(card.CanonicalInstance, player);
        for (int i = 0; i < card.CurrentUpgradeLevel; i++)
        {
            CardCmd.Upgrade(probe);
        }
        List<Type> candidates = ModelDb.DebugEnchantments.Where(e => IsCandidate(e, probe)).Select(e => e.GetType()).ToList();
        EnchantmentModel? got = card.Enchantment;
        if (got == null)
        {
            if (candidates.Count > 0)
            {
                throw new InvalidOperationException($"{where}: not enchanted, though {candidates.Count} enchantments can roll on it");
            }
            return;
        }
        if (!candidates.Contains(got.GetType()))
        {
            throw new InvalidOperationException($"{where}: rolled {got.Id.Entry}, which is not a candidate for this card [{string.Join(", ", candidates.Select(t => t.Name))}]");
        }
        int want = (int)_amounts.GetValueOrDefault(got.GetType(), 1m);
        if (got.Amount != want)
        {
            throw new InvalidOperationException($"{where}: {got.Id.Entry} amount {got.Amount}, relic grants {want}");
        }
    }

    /// <summary>Everything the card face and hover tips format: catches loc / formatter faults on enchanted cards.</summary>
    private static void RenderText(CardModel card)
    {
        _ = card.Title;
        _ = card.GetDescriptionForPile(PileType.Hand);
        _ = card.HoverTips.ToList();
        if (card.Enchantment is { } e)
        {
            _ = e.Title.GetFormattedText();
            _ = e.DynamicDescription.GetFormattedText();
            _ = e.DynamicExtraCardText?.GetFormattedText();
            _ = e.HoverTips.ToList();
        }
    }

    private static async Task<CardModel> Generate(CombatState combat, Player player, CardModel model, bool upgraded, PileType pile, CardPilePosition position = CardPilePosition.Bottom)
    {
        CardModel card = combat.CreateCard(model, player);
        if (upgraded)
        {
            CardCmd.Upgrade(card);
        }
        await CardPileCmd.AddGeneratedCardToCombat(card, pile, player, position);
        return card;
    }

    private static Snap Take(CombatState combat, Player player, CardModel card) => new(
        combat.HittableEnemies.Sum(e => e.CurrentHp + e.Block),
        combat.HittableEnemies.Sum(e => e.GetPowerAmount<WeakPower>()),
        player.Creature.Block,
        player.PlayerCombatState?.Energy ?? 0,
        PileType.Draw.GetPile(player).Cards.Count,
        CombatManager.Instance.History.CardPlaysFinished.Count(e => e.CardPlay.Card == card));

    private static Creature? TargetFor(CardModel card, CombatState combat) =>
        card.TargetType == TargetType.AnyEnemy ? combat.HittableEnemies.FirstOrDefault() : null;

    private static bool IsFamiliarCard(CardModel card)
    {
        for (Type? t = card.GetType(); t != null; t = t.BaseType)
        {
            if (t.Name == "WitchFamiliarCard")
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>The relic's own rule, unaffected by the test's forcing filter.</summary>
    private static bool IsCandidate(EnchantmentModel enchantment, CardModel card)
    {
        Func<EnchantmentModel, bool>? saved = _filter;
        _filter = null;
        try
        {
            return (bool)_isCandidate.Invoke(null, [enchantment, card])!;
        }
        finally
        {
            _filter = saved;
        }
    }

    private static string SkipReason(EnchantmentModel enchantment, CardModel card)
    {
        if (enchantment.GetType().Assembly != typeof(EnchantmentModel).Assembly)
        {
            return "not base game";
        }
        if (_excluded.Contains(enchantment.GetType()))
        {
            return "relic excludes it";
        }
        if (enchantment.GetType().Namespace?.EndsWith(".Mocks", StringComparison.Ordinal) == true)
        {
            return "test mock";
        }
        return enchantment.CanEnchant(card) ? "relic rule" : "can't enchant this card";
    }

    private static void IsCandidatePostfix(EnchantmentModel enchantment, ref bool __result)
    {
        if (__result && _filter != null && !_filter(enchantment))
        {
            __result = false;
        }
    }
}
