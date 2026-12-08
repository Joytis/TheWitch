/*
 * loc-text.js — flatten a card's localization string (SmartFormat subset the mods use) to the plain
 * design-doc text stored in cards.json `text`. Brace-aware, so nested tokens resolve:
 *
 *   {Name} / {Name:diff()}                -> the var's value (unknown names are kept verbatim, so a
 *                                            var regen.js failed to parse stays visible)
 *   {Name:plural:one|many}                -> by value; `{:diff()}` inside a branch is that value
 *   {Name:energyIcons()} / (N)            -> "[E]" per point ("[E] [E]"), else "<n> [E]"
 *   {Name:starIcons()} / (N)              -> "★" per point (Regent stars), else "<n> ★"
 *   {Name:choose(2|3):a|b|default}        -> SmartFormat ChooseFormatter: branch of the matching value, else the last
 *   {Name:cond:>0?shown|else}             -> SmartFormat ConditionalFormatter (==, !=, >, <, >=, <=);
 *   {Name:cond:shown|hidden}              -> truthy value -> first branch, else the second;
 *                                            an unparsed var takes the else branch
 *   {IfUpgraded:show:upgraded|base}       -> the base branch ("" when there is none)
 *   {InCombat:...} / {IsTargeting:...}    -> dropped (combat-only / targeting-only line)
 *   {singleStarIcon}                      -> "★"
 *   Calculated* vars                      -> the out-of-combat value, CalculationBase
 *
 * Markup tags ([gold]...[/gold]) are stripped except the [E] energy icon; whitespace is collapsed.
 */
function splitTop(s, sep) {
  const out = []; let depth = 0, cur = "";
  for (const ch of s) {
    if (ch === "{") depth++; else if (ch === "}") depth--;
    if (ch === sep && depth === 0) { out.push(cur); cur = ""; } else cur += ch;
  }
  out.push(cur);
  return out;
}

function condPick(options, v) {
  // plain "shown|hidden" (bool / presence, the mods' usual shape): truthy -> first, else second
  if (!options.some((o) => /^(==|!=|>=|<=|>|<|=)?-?\d+(?:\.\d+)?\?/.test(o)))
    return v != null && v !== 0 && v !== false && v !== "" ? options[0] : options[1] ?? "";
  let fallback = "";
  for (const opt of options) {
    const m = opt.match(/^(==|!=|>=|<=|>|<|=)?(-?\d+(?:\.\d+)?)\?([\s\S]*)$/);
    if (!m) { fallback = opt; continue; }
    if (v == null) continue;
    const n = Number(m[2]), op = m[1] || "==";
    const hit = op === ">" ? v > n : op === "<" ? v < n : op === ">=" ? v >= n : op === "<=" ? v <= n : op === "!=" ? v !== n : v === n;
    if (hit) return m[3];
  }
  return fallback;
}

function expand(src, vals, self) {
  const val = (name) => name === "" ? self
    : name in vals ? vals[name]
    : /^Calculated/.test(name) && "CalculationBase" in vals ? vals.CalculationBase
    : undefined;
  let out = "", i = 0;
  while (i < src.length) {
    if (src[i] !== "{") { out += src[i++]; continue; }
    let depth = 0, j = i;
    for (; j < src.length; j++) { if (src[j] === "{") depth++; else if (src[j] === "}" && --depth === 0) break; }
    if (j >= src.length) { out += src.slice(i); break; } // unbalanced: keep the rest verbatim
    const whole = src.slice(i, j + 1), body = src.slice(i + 1, j);
    i = j + 1;
    const parts = splitTop(body, ":");
    const name = parts[0], fmt = parts[1] || "", rest = parts.slice(2).join(":");
    const v = val(name);
    if (name === "IfUpgraded" && fmt === "show") { out += expand(splitTop(rest, "|")[1] ?? "", vals, self); continue; }
    if (name === "InCombat" || name === "IsTargeting") continue;
    if (name === "singleStarIcon" && !fmt) { out += "★"; continue; }
    if (fmt.startsWith("energyIcons")) {
      const arg = (fmt.match(/energyIcons\((\d*)\)/) || [])[1] || "";
      const n = arg !== "" ? Number(arg) : v != null ? Number(v) : 1;
      out += Number.isInteger(n) && n >= 1 && n <= 4 ? Array(n).fill("[E]").join(" ") : `${v ?? n} [E]`;
      continue;
    }
    if (fmt.startsWith("starIcons")) { // Regent stars: "★" per point, like energyIcons' [E]
      const arg = (fmt.match(/starIcons\((\d*)\)/) || [])[1] || "";
      const n = arg !== "" ? Number(arg) : v != null ? Number(v) : 1;
      out += Number.isInteger(n) && n >= 1 && n <= 4 ? "★".repeat(n) : `${v ?? n} ★`;
      continue;
    }
    if (fmt.startsWith("choose(")) { // SmartFormat ChooseFormatter: choose(2|3):a|b|default
      const keys = ((fmt.match(/^choose\(([^)]*)\)/) || [])[1] || "").split("|");
      const opts = splitTop(rest, "|");
      const i = keys.findIndex((k) => v != null && String(v) === k.trim());
      out += expand(i >= 0 && i < opts.length ? opts[i] : opts[opts.length - 1], vals, v);
      continue;
    }
    if (fmt === "plural") { const [one, many = one] = splitTop(rest, "|"); out += expand(v === 1 ? one : many, vals, v); continue; }
    if (fmt === "cond") { out += expand(condPick(splitTop(rest, "|"), v), vals, v); continue; }
    out += v != null ? String(v) : whole;
  }
  return out;
}

// desc = raw loc string; vals = { varName: value } (both the loc token and the stripped name).
function renderLocText(desc, vals) {
  if (!desc) return "";
  return expand(desc, vals || {}, undefined)
    .replace(/\[(?!E\])[^\]]*\]/g, "")
    .replace(/\s+/g, " ")
    .trim();
}

module.exports = { renderLocText };
