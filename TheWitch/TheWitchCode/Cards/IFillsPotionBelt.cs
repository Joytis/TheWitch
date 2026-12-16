namespace TheWitch.TheWitchCode.Cards;

/// <summary>
/// Marks a card whose play creates a potion in its owner's own belt. While such a card is hovered or being played
/// and every belt slot is full, <see cref="Ui.NPotionBeltFullGlow" /> lights the belt red (the potion would be lost).
/// Cards that only transform a belt potion (Distill) or hand potions to allies (Share the Brew) are not marked.
/// </summary>
public interface IFillsPotionBelt
{
    /// <summary>False when this copy's play would not create a potion (Bottomless Cauldron only does when upgraded).</summary>
    bool CreatesPotionOnPlay => true;
}
