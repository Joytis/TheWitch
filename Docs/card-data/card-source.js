/*
 * card-source.js — shared C# card-source parsing for regen.js (mod characters) and gen-basegame.js
 * (base-game classes from the gamedata/ decompile): a card's CanonicalVars -> [{ token, name, value }].
 * Values may be literals or sums of constants (local consts, `Class.Const` from collectConsts(),
 * or an instance int/decimal member at its initializer).
 */
const fs = require("fs");
const path = require("path");

const stripPower = (s) => s.replace(/Power$/, "");

function listCsFiles(dir) {
  const out = [];
  if (!fs.existsSync(dir)) return out;
  for (const name of fs.readdirSync(dir)) {
    const full = path.join(dir, name);
    if (fs.statSync(full).isDirectory()) { out.push(...listCsFiles(full)); continue; }
    if (name.endsWith(".cs")) out.push(full);
  }
  return out;
}
// Numeric constants across a character's code ("Class.Name" -> value), so a var built from a constant
// (`PowerVar<BramblesPower>(ALittleSipPower.BramblesPerStack)`) still gets its number.
function collectConsts(...dirs) {
  const consts = {};
  for (const f of dirs.flatMap(listCsFiles)) {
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
  // Grab the CanonicalVars block: mod source writes `=> [ ... ];`, the decompile writes
  // `=> new ...List<DynamicVar>(new FooVar(..));` / `new DynamicVar[n] { ... });`.
  const m = src.match(/CanonicalVars\s*=>\s*\[([\s\S]*?)\]\s*;/) || src.match(/CanonicalVars\s*=>([\s\S]*?);\s*\n/);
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

module.exports = { parseCanonicalVars, collectConsts, evalArg, stripPower };
