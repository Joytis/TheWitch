#!/usr/bin/env node
/*
 * regen.js — rebuild the per-character card data (Docs/card-data/cards.json for the Witch,
 * Docs/card-data/augur.json for the Augur — see characters.js) from the card source.
 *
 *   node Docs/card-data/regen.js                      (rewrites every character's data + prints a report)
 *   node Docs/card-data/regen.js --character augur  (one character; `all` is the default)
 *   node Docs/card-data/regen.js --check              (no write; exits 1 if drift found — for CI/pre-commit)
 *
 * For each character it parses every card class under its cardsDir (recursed, e.g. + Familiar/)
 * for the mechanical fields (cost / type / rarity / target / numbers / upgrade) and the
 * localization JSON for name + text.
 *
 * PRESERVED across runs (keyed by entry): `tested`/`artFinal`/`vfxPass`/`sfxPass` flags and any
 * curated `note`. `artFinal`/`vfxPass`/`sfxPass` are manual-only and never auto-cleared.
 * If a card's mechanical fingerprint CHANGES, its `tested` flag is auto-reset to false and the
 * change is reported — that is the "clear TESTED when the design changes" rule, automated.
 */
const fs = require("fs");
const path = require("path");

// Editors re-save the localization JSON with a UTF-8 BOM on and off; JSON.parse chokes on one.
const readJson = (p) => JSON.parse(fs.readFileSync(p, "utf8").replace(/^﻿/, ""));

const ROOT = path.resolve(__dirname, "..", "..");                 // repo root
const characters = require("./characters");
const { renderLocText } = require("./loc-text");

const RAR_ORDER = ["Starter", "Common", "Uncommon", "Rare", "Special", "Token"];
const RAR_MAP = { Basic: "Starter" }; // CardRarity.Basic is the starter rarity

// ---------- helpers ----------
const pascalToSnake = (s) =>
  s.replace(/([a-z0-9])([A-Z])/g, "$1_$2").replace(/([A-Z]+)([A-Z][a-z])/g, "$1_$2").toUpperCase();
const stripPower = (s) => s.replace(/Power$/, "");
const num = (s) => Number(String(s).replace(/m$/, ""));

function listCardFiles(dir) {
  const out = [];
  if (!fs.existsSync(dir)) return out; // a character with no cards yet (or no Familiar/-style subdir)
  for (const name of fs.readdirSync(dir)) {
    const full = path.join(dir, name);
    if (fs.statSync(full).isDirectory()) { out.push(...listCardFiles(full)); continue; }
    if (name.endsWith(".cs")) out.push(full);
  }
  return out;
}

// ---------- C# parsing ----------
// Numeric constants across a character's code ("Class.Name" -> value), so a var built from a constant
// (`PowerVar<BramblesPower>(ALittleSipPower.BramblesPerStack)`) still gets its number.
function collectConsts(dir) {
  const consts = {};
  for (const f of listCardFiles(dir)) {
    const src = fs.readFileSync(f, "utf8");
    const owner = (src.match(/\b(?:class|record|struct)\s+(\w+)/) || [])[1];
    if (!owner) continue;
    for (const m of src.matchAll(/const\s+(?:int|decimal|float|double)\s+(\w+)\s*=\s*(-?\d+(?:\.\d+)?)[mMfF]?\s*;/g))
      consts[`${owner}.${m[1]}`] = Number(m[2]);
  }
  return consts;
}

// A var's value argument: a literal (`6m`) or a sum of constants (`BaseHex + BonusHex`,
// `ALittleSipPower.BramblesPerStack`). Returns null for anything else (e.g. `ValueProp.Move`).
function evalArg(expr, src, consts) {
  let ok = true;
  const e = String(expr).trim()
    .replace(/\b(\d+(?:\.\d+)?)[mMfF]\b/g, "$1")
    .replace(/[A-Za-z_][\w.]*/g, (id) => {
      const local = src.match(new RegExp(String.raw`const\s+(?:int|decimal|float|double)\s+${id}\s*=\s*(-?\d+(?:\.\d+)?)[mMfF]?\s*;`));
      if (local) return local[1];
      if (id in consts) return String(consts[id]);
      // an instance int/decimal member (Capture Soul's BonusHex): the canonical card is a fresh
      // instance, so it holds its initializer, else 0
      const member = src.match(new RegExp(String.raw`(?:public|private|protected|internal)\s+(?:int|decimal)\s+${id}\b(?:\s*=\s*(-?\d+(?:\.\d+)?)[mM]?)?`));
      if (member) return member[1] || "0";
      ok = false;
      return "0";
    });
  if (!ok || !/^[\d\s+\-*/().]+$/.test(e)) return null;
  try { const v = Function(`"use strict"; return (${e});`)(); return Number.isFinite(v) ? v : null; }
  catch { return null; }
}

function parseCanonicalVars(src, consts = {}) {
  // Grab the CanonicalVars => [ ... ]; block.
  const m = src.match(/CanonicalVars\s*=>\s*\[([\s\S]*?)\]\s*;/);
  const vars = [];
  if (!m) return vars;
  const body = m[1];
  // PowerVar<FooPower>(6m) / PowerVar<FooPower>(SomeConst + 1)
  for (const pm of body.matchAll(/new\s+PowerVar<\s*(\w+)\s*>\s*\(\s*([^,()"]+)/g)) {
    const value = evalArg(pm[2], src, consts);
    if (value != null) vars.push({ token: pm[1], name: stripPower(pm[1]), value });
  }
  // DamageVar/BlockVar/CardsVar/RepeatVar/etc(6m, ...)  — skip PowerVar (handled above) and DynamicVar
  // (below); a non-numeric first arg (CalculatedDamageVar(ValueProp.Move)) evaluates to null and is skipped
  for (const vm of body.matchAll(/new\s+(\w+)Var\s*\(\s*([^,()"]+)/g)) {
    if (vm[1] === "Power" || vm[1] === "Dynamic") continue;
    const value = evalArg(vm[2], src, consts);
    if (value != null) vars.push({ token: vm[1], name: vm[1], value });
  }
  // CardsVar("Discard", 1) / EnergyVar("EnergyNextTurnPower", 1) / IntVar("Brews", 1m) — typed vars with an
  // explicit name; the loc tokens use that name verbatim. (DynamicVar is handled below.)
  for (const nm of body.matchAll(/new\s+(\w+)Var\s*\(\s*"(\w+)"\s*,\s*([^,()"]+)/g)) {
    if (nm[1] === "Dynamic") continue;
    const value = evalArg(nm[3], src, consts);
    if (value != null) vars.push({ token: nm[2], name: nm[2], value });
  }
  // new DynamicVar("Name", 2m) / new DynamicVar(SomeVarName, 2m) — plain named vars (e.g. the Augur's
  // Foretell count, Large Pockets' PotionSlots). A constant reference resolves to its literal when the
  // class defines `const string X = "..."` or inherits it (ForetellVarName); else the identifier is used.
  for (const dm of body.matchAll(/new\s+DynamicVar\s*\(\s*(?:"(\w+)"|(\w+))\s*,\s*([^,()"]+)/g)) {
    let name = dm[1];
    if (!name) {
      const c = src.match(new RegExp(`const\\s+string\\s+${dm[2]}\\s*=\\s*"(\\w+)"`));
      name = c ? c[1] : dm[2].replace(/VarName$/, "");
    }
    const value = evalArg(dm[3], src, consts);
    if (value != null) vars.push({ token: name, name, value });
  }
  return vars;
}

function parseUpgrade(src) {
  // Capture OnUpgrade body, either `=> expr;` or `{ ... }`.
  let body = null;
  const arrow = src.match(/OnUpgrade\s*\(\s*\)\s*=>\s*([^;]+);/);
  if (arrow) body = arrow[1];
  else {
    const block = src.match(/OnUpgrade\s*\(\s*\)\s*\{([\s\S]*?)\n\s*\}/);
    if (block) body = block[1];
  }
  if (body == null) return "none";

  const parts = [];
  // DynamicVars.Name.UpgradeValueBy(n)  /  DynamicVars.Name().UpgradeValueBy(n)
  for (const m of body.matchAll(/DynamicVars\.(\w+)(?:\(\))?\.UpgradeValueBy\(\s*(-?\d+)m?\s*\)/g))
    parts.push(`${stripPower(m[1])} ${m[2] >= 0 ? "+" : ""}${num(m[2])}`);
  // DynamicVars["Name"].UpgradeValueBy(n) — stripPower keeps names consistent with `numbers`
  // regardless of whether the code uses a string key or a typed accessor.
  for (const m of body.matchAll(/DynamicVars\["(\w+)"\]\.UpgradeValueBy\(\s*(-?\d+)m?\s*\)/g))
    parts.push(`${stripPower(m[1])} ${m[2] >= 0 ? "+" : ""}${num(m[2])}`);
  // EnergyCost.UpgradeBy(n)
  for (const m of body.matchAll(/EnergyCost\.UpgradeBy\(\s*(-?\d+)\s*\)/g))
    parts.push(`Cost ${num(m[1])}`);

  return parts.length ? parts.join(", ") : "custom (see code)";
}

function parseSummary(src) {
  const m = src.match(/\/\/\/\s*<summary>([\s\S]*?)<\/summary>/); // single-line summaries have no /// before the close tag
  if (!m) return "";
  const txt = m[1].replace(/\/\/\/?/g, " ").replace(/\s+/g, " ").trim();
  const sentence = txt.split(/(?<=[.!?])\s/)[0] || txt;
  return sentence.trim();
}

const splitArgs = (s) => s.split(",").map((a) => a.trim()).filter(Boolean);

// Resolve the card ctor's ultimate base(cost, CardType.X, CardRarity.X, TargetType.X) args,
// following pass-through ctor params on intermediate bases (e.g. the Brew trio :
// OrientationBrewCard, whose ctor forwards `energyCost`/`rarity` with defaults).
function resolveCtorArgs(childSrc, parent, srcByClass) {
  const isResolved = (a) => a && a.length === 4 && a[1].startsWith("CardType.");
  const call = childSrc.match(/:\s*base\(([^)]*)\)/);
  let args = call ? splitArgs(call[1]) : null; // null = child has no ctor; use parent defaults
  for (let hops = 0; hops < 5 && !isResolved(args); hops++) {
    const p = srcByClass && srcByClass[parent];
    if (!p) return null;
    const ctor = p.src.match(
      new RegExp(String.raw`(?:protected|public)\s+${parent}\s*\(([^)]*)\)\s*:\s*base\(([^)]*)\)`)
    );
    if (!ctor) return null;
    // param map: declared defaults, overridden positionally by the child's base(...) args
    const map = {};
    splitArgs(ctor[1]).forEach((decl, i) => {
      const m = decl.match(/(\w+)\s*(?:=\s*(.+))?$/);
      if (!m) return;
      map[m[1]] = args && args[i] !== undefined ? args[i] : (m[2] || "").trim();
    });
    args = splitArgs(ctor[2]).map((a) => (a in map ? map[a] : a));
    parent = p.parent;
  }
  return isResolved(args) ? args : null;
}

// `ch` = a characters.js config; `SKIP` = its base classes / interfaces / registries — not real cards.
function parseCard(file, srcByClass, ch, SKIP, consts) {
  let src = fs.readFileSync(file, "utf8");
  const cls = src.match(/public\s+sealed\s+class\s+(\w+)\s*:\s*(\w+)/) || src.match(/public\s+class\s+(\w+)\s*:\s*(\w+)/);
  if (!cls) return null;
  const className = cls[1];
  if (SKIP.has(className)) return null;

  const ctorArgs = resolveCtorArgs(src, cls[2], srcByClass);
  if (!ctorArgs) return null; // not a card model (no card ctor)

  // A card may inherit its vars/OnUpgrade/summary from an intermediate abstract base
  // (e.g. the Brew trio : OrientationBrewCard). Append base-class source so the
  // field regexes below can fall through to it; child declarations match first.
  let parent = cls[2];
  while (parent && !SKIP.has(parent) && srcByClass && srcByClass[parent]) {
    src += "\n" + srcByClass[parent].src;
    parent = srcByClass[parent].parent;
  }

  const hasX = /HasEnergyCostX\s*=>\s*true/.test(src);
  // Cards bound to the character's spawned pool (Witch: WitchSpawnedCardPool — Wicker Bones / Consumation)
  // keep a Rare frame in-game but only ever exist as a payload of another card's execution — never
  // drafted. Doc them as "Special". Characters without such a pool (spawnedPool: null) never match.
  const spawned = !!ch.spawnedPool && new RegExp(String.raw`\[Pool\(typeof\(${ch.spawnedPool}\)\)\]`).test(src);
  const rarityRaw = spawned ? "Special" : ctorArgs[2].replace("CardRarity.", "");
  const vars = parseCanonicalVars(src, consts);

  return {
    className,
    entry: pascalToSnake(className),
    file: path.relative(ROOT, file).split(path.sep).join("/"),
    cost: hasX ? "X" : ctorArgs[0],
    type: ctorArgs[1].replace("CardType.", ""),
    rarity: RAR_MAP[rarityRaw] || rarityRaw,
    target: ctorArgs[3].replace("TargetType.", ""),
    vars,
    numbers: Object.fromEntries(vars.map((v) => [v.name, v.value])),
    upgrade: parseUpgrade(src),
    summary: parseSummary(src),
    multiplayer: /MultiplayerConstraint\s*=>\s*CardMultiplayerConstraint\.MultiplayerOnly/.test(src),
  };
}

// ---------- localization ----------
function loadLoc(ch) {
  const p = path.join(ROOT, ch.loc);
  if (!fs.existsSync(p)) { console.log(`  ! no localization file at ${ch.loc}`); return {}; }
  return readJson(p); // flat map of "<PREFIX>ENTRY.field" -> string
}

function renderText(desc, vars) {
  const byKey = {};
  for (const v of vars) { byKey[v.token] = v.value; byKey[v.name] = v.value; }
  return renderLocText(desc, byKey);
}

// ---------- build ----------
function build(ch) {
  const MOD_PREFIX = ch.prefix;
  const SKIP = new Set(ch.skipClasses);
  const loc = loadLoc(ch);
  const files = listCardFiles(path.join(ROOT, ch.cardsDir));
  // index abstract/intermediate bases by class name for ctor-inheritance fallthrough
  const srcByClass = {};
  for (const f of files) {
    const s = fs.readFileSync(f, "utf8");
    const m = s.match(/public\s+(?:abstract\s+|sealed\s+)?class\s+(\w+)\s*:\s*(\w+)/);
    if (m) srcByClass[m[1]] = { src: s, parent: m[2] };
  }
  const consts = collectConsts(path.dirname(path.join(ROOT, ch.cardsDir)));
  const parsed = files.map((f) => parseCard(f, srcByClass, ch, SKIP, consts)).filter(Boolean);

  const cards = parsed.map((p) => {
    const title = loc[`${MOD_PREFIX}${p.entry}.title`] || p.className;
    const desc = loc[`${MOD_PREFIX}${p.entry}.description`] || "";
    const note = p.multiplayer ? `Multiplayer-only. ${p.summary}`.trim() : p.summary;
    return {
      name: title,
      entry: p.entry,
      file: p.file,
      cost: /^\d+$/.test(p.cost) ? Number(p.cost) : p.cost,
      type: p.type,
      rarity: p.rarity,
      target: p.target,
      text: renderText(desc, p.vars),
      numbers: p.numbers,
      upgrade: p.upgrade,
      multiplayer: p.multiplayer,
      note,
      tested: false,
      artFinal: false,
      vfxPass: false,
      sfxPass: false,
      mechanics: [],
      role: [],
      sub: [],
      threads: [],
      _hasLoc: !!loc[`${MOD_PREFIX}${p.entry}.title`],
    };
  });

  const ri = (r) => { const i = RAR_ORDER.indexOf(r); return i < 0 ? 99 : i; };
  cards.sort((a, b) => ri(a.rarity) - ri(b.rarity) || a.name.localeCompare(b.name));
  return cards;
}

// fingerprint = the mechanical fields that, when changed, should clear TESTED.
const fingerprint = (c) =>
  JSON.stringify([c.cost, c.type, c.rarity, c.target, c.text, c.numbers, c.upgrade]);

function regenCharacter(ch, check) {
  const OUT_PATH = path.join(ROOT, ch.dataFile);
  console.log(`== ${ch.label} ==`);
  const fresh = build(ch);

  let old = { cards: [] };
  if (fs.existsSync(OUT_PATH)) { try { old = readJson(OUT_PATH); } catch {} }
  const oldByEntry = Object.fromEntries((old.cards || []).map((c) => [c.entry, c]));

  const added = [], changed = [], missingLoc = [];
  for (const c of fresh) {
    const prev = oldByEntry[c.entry];
    if (!c._hasLoc) missingLoc.push(c.entry);
    c.artFinal = !!prev && prev.artFinal; // art-final flag is independent of mechanics; always preserved
    c.vfxPass = !!prev && !!prev.vfxPass; // manual VFX/SFX pass flags — user-toggled only, always preserved
    c.sfxPass = !!prev && !!prev.sfxPass;
    // curated categorization tags — independent of mechanical fingerprint; always preserved
    if (prev && prev.mechanics) c.mechanics = prev.mechanics;
    if (prev && prev.role) c.role = prev.role;
    if (prev && prev.sub) c.sub = prev.sub;
    if (prev && prev.threads) c.threads = prev.threads;
    if (!prev) { added.push(c.name); continue; }
    // preserve curated note if the source has no summary
    if (!c.note && prev.note) c.note = prev.note;
    if (fingerprint(c) !== fingerprint(prev)) {
      changed.push(c.name);
      c.tested = false; // design changed -> clear TESTED
    } else {
      c.tested = !!prev.tested; // unchanged -> keep flag
    }
  }
  const freshEntries = new Set(fresh.map((c) => c.entry));
  const removed = (old.cards || []).filter((c) => !freshEntries.has(c.entry)).map((c) => c.name);

  for (const c of fresh) delete c._hasLoc;
  const out = { generated: new Date().toISOString().slice(0, 10), cards: fresh };

  // report
  const tested = fresh.filter((c) => c.tested).length;
  console.log(`Cards: ${fresh.length}  (tested ${tested}/${fresh.length})`);
  const byRar = {};
  for (const c of fresh) byRar[c.rarity] = (byRar[c.rarity] || 0) + 1;
  console.log("Rarity:", RAR_ORDER.filter((r) => byRar[r]).map((r) => `${r} ${byRar[r]}`).join(", "),
    Object.keys(byRar).filter((r) => !RAR_ORDER.includes(r)).map((r) => `${r} ${byRar[r]}`).join(", "));
  if (added.length) console.log("  + added:", added.join(", "));
  if (removed.length) console.log("  - removed:", removed.join(", "));
  if (changed.length) console.log("  ~ changed (TESTED cleared):", changed.join(", "));
  if (missingLoc.length) console.log("  ! missing localization title:", missingLoc.join(", "));
  if (!added.length && !removed.length && !changed.length) console.log("  up to date.");

  const drift = !!(added.length || removed.length || changed.length);
  if (check) return drift;

  fs.writeFileSync(OUT_PATH, JSON.stringify(out, null, 2) + "\n");
  console.log(`Wrote ${ch.dataFile}`);
  return drift;
}

function main() {
  const argv = process.argv.slice(2);
  const check = argv.includes("--check");
  const ci = argv.indexOf("--character");
  const which = ci >= 0 ? argv[ci + 1] : (argv.find((a) => a.startsWith("--character=")) || "").slice("--character=".length);
  let selected;
  try { selected = characters.select(which || "all"); }
  catch (e) { console.error(e.message); process.exit(2); }

  let drift = false;
  for (const ch of selected) drift = regenCharacter(ch, check) || drift;
  if (check) { process.exit(drift ? 1 : 0); }

  // keep the static art tracker page in sync with the fresh card data (all characters share one page)
  require("child_process").execFileSync(process.execPath,
    [path.join(ROOT, "Docs", "art-tracker", "regen-art-tracker.js")], { stdio: "inherit" });
  // ...and the pool-comparison report (Docs/pool-comparison.md — Witch vs base game)
  require("child_process").execFileSync(process.execPath,
    [path.join(__dirname, "compare.js")], { stdio: "inherit" });
}

main();
