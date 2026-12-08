# TODO

Work queue for TheWitch mod. New items come from [TODO_STAGING.md](TODO_STAGING.md); protocol lives in the `todo-loop` skill (`.claude/skills/todo-loop/SKILL.md`). Statuses: `TODO` · `BLOCKED (reason)`; done items → [DONE.md](DONE.md).

## Witch combat animation feedback (Kitsu, vua — 2026-11-16)

All in `TheWitch/TheWitch/animation/raw/witch_combat.spine`; re-export with `tools/export-spine.ps1 -Character Witch -Only witch_combat`. Praised, keep: potion bottle bounce on hit, chest spring on the hurt hop-back, summon animation overall.

### 1. Add `relaxed_loop` for the Shop and the Fake Shop
- **Rule:** Give the Witch a `relaxed_loop` animation in both rigs that need it:
  - **Shop (merchant):** the shop rig (`animation/shop/`, still a static sprite) needs `relaxed_loop` on child 0 for `NMerchantCharacter`. When it lands, delete `Patches/StaticMerchantPosePatch.cs`.
  - **Fake Shop (Fake Merchant event):** `NFakeMerchant.StartCharacterAnimation` plays `relaxed_loop` on the **combat** rig (`witch_combat.spine`). Every base-game combat skeleton has this animation; the Witch's does not, so the game logs `Can not find animation: relaxed_loop` and the Witch keeps her current pose.
- **Acceptance:** export with `tools/export-spine.ps1 -Character Witch`. Neither a shop visit nor the Fake Merchant event logs the error.
