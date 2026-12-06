using System;
using System.Collections.Generic;
using System.Linq;
using Bird.Common;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace Bird.BirdDebug;

/// <summary>
/// Extra starting relics / cards for a NEW run, for run-testing specific content (AutoSlay, Bootstrap or a
/// manual run alike):
///   -bird-start-relics=SeparatoryFunnel,TastyHerbs
///   -bird-start-cards=WickedBrew,WickedBrew+,Distill
/// Names are comma-separated and resolve against the model's class name or its id entry (with or without the
/// mod prefix), case-insensitive: <c>SeparatoryFunnel</c>, <c>SEPARATORY_FUNNEL</c> and
/// <c>THEWITCH-SEPARATORY_FUNNEL</c> all work. Repeat a card for copies; a trailing <c>+</c> upgrades it.
/// Applied in a prefix on <see cref="RunManager.FinalizeStartingRelics" /> (new runs only, never on load), the
/// same way the character's own starting relics/deck are populated: added silently, then the game runs every
/// relic's AfterObtained. Every player in the run gets them. An unknown name logs an error and is skipped.
/// </summary>
public static class StartingLoadout
{
    private const string RelicsArg = "bird-start-relics";
    private const string CardsArg = "bird-start-cards";

    private static MegaCrit.Sts2.Core.Logging.Logger Logger => BirdDebug.Logger;

    public static void TryApply(Harmony harmony)
    {
        if (!CommandLineHelper.HasArg(RelicsArg) && !CommandLineHelper.HasArg(CardsArg))
        {
            return;
        }
        Logger.Info($"-{RelicsArg}='{CommandLineHelper.GetValue(RelicsArg)}' -{CardsArg}='{CommandLineHelper.GetValue(CardsArg)}': "
            + "adding them to every new run");
        harmony.Patch(
            AccessTools.Method(typeof(RunManager), nameof(RunManager.FinalizeStartingRelics)),
            prefix: new HarmonyMethod(typeof(StartingLoadout), nameof(FinalizeStartingRelicsPrefix)));
    }

    private static void FinalizeStartingRelicsPrefix(RunManager __instance)
    {
        try
        {
            RunState? state = __instance.DebugOnlyGetState();
            if (state == null)
            {
                return;
            }
            List<RelicModel> relics = Names(RelicsArg)
                .Select(n => Resolve(n, ModelDb.AllRelics, "relic"))
                .OfType<RelicModel>()
                .ToList();
            List<(CardModel card, bool upgraded)> cards = Names(CardsArg)
                .Select(n => (card: Resolve(n.TrimEnd('+'), ModelDb.AllCards, "card"), upgraded: n.EndsWith('+')))
                .Where(c => c.card != null)
                .Select(c => (c.card!, c.upgraded))
                .ToList();

            foreach (Player player in state.Players)
            {
                foreach (RelicModel canonical in relics)
                {
                    RelicModel relic = canonical.ToMutable();
                    relic.FloorAddedToDeck = 1;
                    SaveManager.Instance.MarkRelicAsSeen(relic);
                    player.AddRelicInternal(relic);
                    // RelicCmd.Obtain's bookkeeping: an owned relic must not drop again (the grab bags are
                    // populated with the RunState, before this runs).
                    player.RelicGrabBag.Remove(canonical);
                    state.SharedRelicGrabBag.Remove(canonical);
                    Logger.Info($"start loadout: {player.Character.Id.Entry} +relic {relic.Id.Entry}");
                }
                foreach ((CardModel canonical, bool upgraded) in cards)
                {
                    CardModel card = state.CreateCard(canonical, player);
                    card.FloorAddedToDeck = 1;
                    if (upgraded && card.IsUpgradable)
                    {
                        card.UpgradeInternal();
                        card.FinalizeUpgradeInternal();
                    }
                    player.Deck.AddInternal(card);
                    Logger.Info($"start loadout: {player.Character.Id.Entry} +card {card.Id.Entry}{(upgraded ? "+" : "")}");
                }
            }
        }
        catch (Exception e)
        {
            Logger.Error($"start loadout failed: {e}");
        }
    }

    private static IEnumerable<string> Names(string arg) =>
        (CommandLineHelper.GetValue(arg) ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static T? Resolve<T>(string name, IEnumerable<T> all, string kind) where T : AbstractModel
    {
        string key = Normalize(name);
        List<T> matches = all
            .Where(m => Normalize(m.GetType().Name) == key
                || Normalize(m.Id.Entry) == key
                || Normalize(m.Id.Entry[(m.Id.Entry.IndexOf('-') + 1)..]) == key)
            .ToList();
        if (matches.Count == 1)
        {
            return matches[0];
        }
        // Prefer the selected character's own content when a name exists in several mods / the base game.
        T? own = matches.FirstOrDefault(BirdCharacter.Owns);
        if (own != null)
        {
            return own;
        }
        Logger.Error(matches.Count == 0
            ? $"start loadout: no {kind} named '{name}'"
            : $"start loadout: {kind} '{name}' is ambiguous: {string.Join(", ", matches.Select(m => m.Id))}");
        return null;
    }

    // "SeparatoryFunnel", "SEPARATORY_FUNNEL" and "separatory-funnel" all normalize to "separatoryfunnel".
    private static string Normalize(string s) =>
        new(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
}
