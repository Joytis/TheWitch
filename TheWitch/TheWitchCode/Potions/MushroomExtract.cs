using System.Linq;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Random;
using TheWitch.TheWitchCode.Patches;

namespace TheWitch.TheWitchCode.Potions;

/// <summary>
/// Mushroom Extract: discard your hand and draw 6 cards. Those 6 cards are "mushroomed" for the rest of the
/// combat — they cost 0 (<see cref="CardModel.SetToFreeThisCombat" />) and render with random gibberish
/// names/descriptions + mystery art (see <see cref="MushroomedCards" />). They're your real cards, so the
/// chaos sticks for the fight. AnyPlayer (base-game Swift Potion shape): in multiplayer it can be thrown at an
/// ally, and everything (hand, draw pile, rng) is the TARGET player's.
/// </summary>
public sealed class MushroomExtract : WitchPotion
{
    public override PotionRarity Rarity => PotionRarity.Rare;

    public override PotionUsage Usage => PotionUsage.CombatOnly;

    public override TargetType TargetType => TargetType.AnyPlayer;

    protected override async Task OnUse(PlayerChoiceContext choiceContext, Creature? target)
    {
        AssertValidForTargetedPotion(target);
        Player player = target!.Player!;
        List<CardModel> hand = PileType.Hand.GetPile(player).Cards.ToList();
        if (hand.Count > 0)
        {
            await CardCmd.Discard(choiceContext, hand);
        }

        Rng rng = player.RunState.Rng.CombatCardGeneration;
        CardPile drawPile = PileType.Draw.GetPile(player);
        for (int i = 0; i < 6; i++)
        {
            // Mark the next card BEFORE drawing it, so its gibberish name/desc + mystery art are already
            // applied during the draw flight animation — the player never sees the real card face.
            await CardPileCmd.ShuffleIfNecessary(choiceContext, player);
            CardModel? next = drawPile.Cards.FirstOrDefault();
            if (next == null)
            {
                break;
            }
            MushroomedCards.Mark(next, rng);

            CardModel? drawn = await CardPileCmd.Draw(choiceContext, player);
            if (drawn != next)
            {
                // The draw was prevented (No Draw) or gave a different card: don't leave a disguised,
                // full-price card sitting in the draw pile.
                MushroomedCards.Unmark(next);
            }
            if (drawn == null)
            {
                break;
            }
            MushroomedCards.Mark(drawn, rng); // no-op unless the draw gave a different card
            drawn.SetToFreeThisCombat();
            CardCmd.Preview(drawn);
        }
    }
}
