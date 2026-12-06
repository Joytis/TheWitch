using BaseLib.Abstracts;
using BaseLib.Patches.Content;
using Godot;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Factories;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Potions;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs.History;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;
using MegaCrit.Sts2.Core.TestSupport;
using TheWitch.TheWitchCode.Ui;

namespace TheWitch.TheWitchCode.Rewards;

/// <summary>
/// "Choose a Potion" (Separatory Funnel): one ordinary reward button that, when claimed, opens the Witch potion
/// overlay (<see cref="NChoosePotionScreen" />, the Brew drafts' screen) over <see cref="Potions" /> and grants the
/// pick. The base-game CardReward shape: a plain <c>NRewardButton</c> + a choice screen, so controller navigation
/// works on both (a linked reward row does not: the rewards screen only links its top-level entries).
/// <para>
/// MP: the rewards-set synchronizer runs OnSelect on every client; the owner opens the overlay and the others wait
/// for the owner's index (<see cref="PotionSelectCmd.ChooseSynced" />, the CardReward choice-id pattern).
/// </para>
/// <para>
/// Save: the potions are not saved, like the base-game PotionReward (saved as its type alone, re-rolled on load).
/// Room rewards are regenerated on load anyway and the Funnel re-links them; <see cref="Populate" /> rolls fresh
/// options only for a reward rebuilt from a save.
/// </para>
/// </summary>
public sealed class PotionChoiceReward : CustomReward
{
    [CustomEnum]
    public static RewardType PotionChoice;

    public const int Choices = 2;

    private List<PotionModel> _potions = [];

    private bool _wasTaken;

    /// <summary>Each potion's node in the reward button's icon (for the fly-in start point).</summary>
    private readonly Dictionary<PotionModel, Control> _iconNodes = [];

    /// <summary>For BaseLib's reward registration (it instantiates every CustomReward once at startup).</summary>
    private PotionChoiceReward() : base(null!)
    {
    }

    /// <param name="potions">Mutable potions, in a deterministic order (the choice syncs as an index).</param>
    public PotionChoiceReward(Player player, IEnumerable<PotionModel> potions) : base(player)
    {
        _potions = potions.ToList();
    }

    public IReadOnlyList<PotionModel> Potions => _potions;

    /// <summary>The potion granted, once claimed (for the top-bar fly-in).</summary>
    public PotionModel? ClaimedPotion { get; private set; }

    protected override RewardType RewardType => PotionChoice;

    /// <summary>Same slot in the list as the potion reward it replaces.</summary>
    public override int RewardsSetIndex => 2;

    public override LocString Description => new("static_hover_tips", "THEWITCH-POTION_CHOICE_REWARD.title");

    private static LocString Header => new("static_hover_tips", "THEWITCH-POTION_CHOICE_REWARD.description");

    public override bool IsPopulated => _potions.Count > 0;

    protected override IEnumerable<IHoverTip> ExtraHoverTips => _potions.SelectMany(p => p.HoverTips);

    public override CreateRewardFromSave<CustomReward> DeserializeMethod => CreateFromSerializable;

    public static PotionChoiceReward CreateFromSerializable(SerializableReward save, Player player) => new(player, []);

    public override SerializableReward ToSerializable() => new() { RewardType = PotionChoice };

    /// <summary>
    /// A reward rebuilt from a save (no potions): roll <see cref="Choices" /> distinct post-combat potions the way
    /// PotionReward.Populate rolls its one.
    /// </summary>
    public override void Populate()
    {
        if (IsPopulated)
        {
            return;
        }
        for (int i = 0; i < Choices; i++)
        {
            _potions.Add(PotionFactory.CreateRandomPotionOutOfCombat(
                Player, Player.PlayerRng.Rewards, _potions.Select(p => p.CanonicalInstance)).ToMutable());
        }
    }

    /// <summary>The potions side by side, each at the size the reward button gives a single potion reward.</summary>
    public override Control? CreateIcon()
    {
        if (TestMode.IsOn)
        {
            return null;
        }
        Control icon = new() { MouseFilter = Control.MouseFilterEnum.Ignore };
        float step = 26f;
        float x = -step * (_potions.Count - 1) / 2f;
        foreach (PotionModel potion in _potions)
        {
            if (NPotion.Create(potion) is { } node)
            {
                node.Scale = 0.65f * Vector2.One;
                node.Position = new Vector2(x, -2f);
                icon.AddChild(node);
                _iconNodes[potion] = node;
            }
            x += step;
        }
        return icon;
    }

    /// <summary>Where <paramref name="potion" />'s icon sits on the reward button, if the icon is still alive.</summary>
    public Vector2? IconGlobalPosition(PotionModel potion) =>
        _iconNodes.TryGetValue(potion, out Control? node) && GodotObject.IsInstanceValid(node) ? node.GlobalPosition : null;

    protected override async Task<bool> OnSelect()
    {
        // Full belt: refuse before choosing, like a potion reward's failed procure (the button re-enables).
        // Belt state is synced, so every client takes the same branch.
        if (!Player.HasOpenPotionSlots)
        {
            return false;
        }

        PotionModel? chosen = await PotionSelectCmd.ChooseSynced(_potions, Player, Header, canSkip: true);
        if (chosen == null)
        {
            return false;
        }

        PotionProcureResult result = await PotionCmd.TryToProcure(chosen, Player);
        if (!result.success && result.failureReason == PotionProcureFailureReason.TooFull)
        {
            return false;
        }

        Log.Info($"Player {Player.NetId} obtained {chosen.Id} from potion choice reward");
        ClaimedPotion = chosen;
        _wasTaken = true;
        foreach (PotionModel other in _potions.Where(p => p != chosen))
        {
            RecordChoice(other, picked: false);
        }
        return true;
    }

    public override void OnSkipped()
    {
        if (_wasTaken)
        {
            return;
        }
        foreach (PotionModel potion in _potions)
        {
            RecordChoice(potion, picked: false);
        }
    }

    public override void MarkContentAsSeen()
    {
        foreach (PotionModel potion in _potions)
        {
            SaveManager.Instance.MarkPotionAsSeen(potion);
        }
    }

    /// <summary>Run-history entry, as PotionReward.OnSkipped writes (a pick is recorded by PotionCmd.TryToProcure).</summary>
    private void RecordChoice(PotionModel potion, bool picked) =>
        Player.RunState.CurrentMapPointHistoryEntry?.GetEntry(Player.NetId).PotionChoices
            .Add(new ModelChoiceHistoryEntry(potion.Id, picked));
}
