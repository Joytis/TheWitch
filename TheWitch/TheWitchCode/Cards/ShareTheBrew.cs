using System.Linq;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Factories;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Random;
using TheWitch.TheWitchCode.Potions.Brewing;
using TheWitch.TheWitchCode.Character;
using TheWitch.TheWitchCode.Potions;

namespace TheWitch.TheWitchCode.Cards;

/// <summary>Co-op (MP-only): pass a round of brews — you and every ally each gain a random Unstable potion.</summary>
public sealed class ShareTheBrew : WitchCard
{
    public override CardMultiplayerConstraint MultiplayerConstraint => CardMultiplayerConstraint.MultiplayerOnly;

    protected override IEnumerable<IHoverTip> ExtraHoverTips => [ UnstablePotions.UnstableHoverTip ];

    public ShareTheBrew()
        : base(2, CardType.Skill, CardRarity.Uncommon, TargetType.AllAllies)
    {
    }

    protected override async Task OnPlay(PlayerChoiceContext choiceContext, CardPlay cardPlay)
    {
        await CreatureCmd.TriggerAnim(Owner.Creature, "Cast", Owner.Character.CastAnimDelay);
        IEnumerable<Creature> allies = CombatState!.GetTeammatesOf(Owner.Creature)
            .Where(c => c != null && c.IsAlive && c.IsPlayer);
        foreach (Creature ally in allies)
        {
            await Brew(ally.Player!);
        }
    }

    private static async Task Brew(Player player)
    {
        Rng rng = player.RunState.Rng.CombatPotionGeneration;
        // The factory rolls each player's own color pool (right for MP), so healing potions (and Entropic
        // Brew, see PotionCatalog.IsCombatCreatable) are filtered by bounded re-roll rather than a pool query.
        PotionModel? potion = PotionFactory.CreateRandomPotionInCombat(player, rng);
        for (int i = 0; i < 20 && !PotionCatalog.IsCombatCreatable(potion); i++)
        {
            potion = PotionFactory.CreateRandomPotionInCombat(player, rng);
        }
        if (potion != null)
        {
            await Witch.ProducePotion(potion, player, Witch.PotionMode.Unstable);
        }
    }

    protected override void OnUpgrade() => EnergyCost.UpgradeBy(-1);
}
