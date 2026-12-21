// Activity log for humans (and stream overlays). Three files in the log directory:
//   activity-YYYY-MM-DD.log    one readable line per state read / order, appended
//   activity-YYYY-MM-DD.jsonl  the same events with full args and the bridge's reply
//   overlay.txt                the last few readable lines, rewritten after each event
import fs from "node:fs";
import path from "node:path";
import type { BridgeReply } from "./bridge.js";

const OVERLAY_LINES = 8;

export type Kind = "READ" | "ORDER" | "SAY" | "INFO";

export interface Names { planets: Map<number, string>; fleets: Map<number, string> }

const pad2 = (n: number) => String(n).padStart(2, "0");
const localDate = (d: Date) => `${d.getFullYear()}-${pad2(d.getMonth() + 1)}-${pad2(d.getDate())}`;
const localTime = (d: Date) => `${pad2(d.getHours())}:${pad2(d.getMinutes())}:${pad2(d.getSeconds())}`;

export class ActivityLog {
  private overlay: string[] = [];
  readonly names: Names = { planets: new Map(), fleets: new Map() };

  constructor(readonly dir: string) {
    fs.mkdirSync(dir, { recursive: true });
  }

  private file(ext: string, d: Date) { return path.join(this.dir, `activity-${localDate(d)}.${ext}`); }

  /** One event: a readable line plus the JSONL record. Never throws. */
  write(kind: Kind, text: string, record: Record<string, unknown> = {}) {
    const now = new Date();
    const line = `${localTime(now)}  ${kind.padEnd(5)}  ${text}`;
    try {
      fs.appendFileSync(this.file("log", now), line + "\n");
      fs.appendFileSync(this.file("jsonl", now), JSON.stringify({ ts: now.toISOString(), kind, text, ...record }) + "\n");
      this.overlay.push(line);
      if (this.overlay.length > OVERLAY_LINES) this.overlay.shift();
      const tmp = path.join(this.dir, "overlay.txt.tmp");
      fs.writeFileSync(tmp, this.overlay.join("\n") + "\n");
      fs.renameSync(tmp, path.join(this.dir, "overlay.txt"));
    } catch (e) {
      process.stderr.write(`activity log write failed: ${(e as Error).message}\n`);
    }
  }

  planet(p: unknown): string {
    if (typeof p === "number") return this.names.planets.get(p) ?? `planet ${p}`;
    if (typeof p === "string" && /^\d+$/.test(p)) return this.names.planets.get(Number(p)) ?? `planet ${p}`;
    return String(p);
  }

  fleet(f: unknown): string {
    if (typeof f === "number") return this.names.fleets.get(f) ?? `fleet ${f}`;
    if (typeof f === "string" && /^\d+$/.test(f)) return this.names.fleets.get(Number(f)) ?? `fleet ${f}`;
    return String(f);
  }

  /** Remember planet and fleet names from any reply that carries them, for readable lines later. */
  learn(op: string, result: any) {
    // best effort: a reply shape this doesn't expect must never fail the call
    try {
      if (!result || typeof result !== "object") return;
      const src = op === "advance" ? result.changes ?? {} : result;
      if (Array.isArray(src.planets))
        for (const p of src.planets) if (typeof p?.i === "number" && p.name) this.names.planets.set(p.i, p.name);
      if (Array.isArray(src.fleets)) {
        for (const f of src.fleets) if (typeof f?.id === "number" && f.name) this.names.fleets.set(f.id, f.name);
      } else if (src.fleets && typeof src.fleets === "object") { // get_buildables: {id: name}
        for (const [id, name] of Object.entries(src.fleets)) if (typeof name === "string") this.names.fleets.set(Number(id), name);
      }
      if (src.planet_names && typeof src.planet_names === "object") // get_buildables without a planet: {i: name}
        for (const [i, name] of Object.entries(src.planet_names)) if (typeof name === "string") this.names.planets.set(Number(i), name);
      if (typeof result.planet === "number" && typeof result.planet_name === "string") this.names.planets.set(result.planet, result.planet_name);
      if (op === "get_planet" && typeof result.i === "number" && result.name) this.names.planets.set(result.i, result.name);
    } catch { /* names are cosmetic */ }
  }

  /** Log a bridge call with a one-line summary of what happened. */
  call(kind: Kind, op: string, args: Record<string, unknown>, reply: BridgeReply | null, err?: Error) {
    let text: string;
    if (err) text = `${describe(this, op, args)}  FAILED: ${err.message}`;
    else if (!reply!.ok) text = `${describe(this, op, args)}  REFUSED ${reply!.error?.code}: ${reply!.error?.message}`;
    else {
      this.learn(op, reply!.result);
      try { text = summarize(this, op, args, reply!.result); }
      catch (e) { text = `${describe(this, op, args)}  (log summary failed: ${(e as Error).message})`; }
      if (reply!.result?.verified === false) text += "  (not confirmed yet)";
    }
    const extra = reply?.ms !== undefined ? `  [${reply.ms} ms${reply.game_second !== undefined ? `, t=${fmtGameTime(reply.game_second)}` : ""}]` : "";
    this.write(kind, text + extra, { op, args, reply: reply ?? undefined, error: err?.message });
  }
}

export function fmtGameTime(s: number): string {
  const h = Math.floor(s / 3600), m = Math.floor((s % 3600) / 60), sec = s % 60;
  return h > 0 ? `${h}:${pad2(m)}:${pad2(sec)}` : `${m}:${pad2(sec)}`;
}

const fmtNum = (n: number) =>
  n >= 1e6 ? `${+(n / 1e6).toFixed(2)}M` : n >= 1e5 ? `${Math.round(n / 1e3)}k` : n >= 1e4 ? `${+(n / 1e3).toFixed(1)}k` : String(n);

/** What was asked, for refusals and failures. */
function describe(log: ActivityLog, op: string, a: Record<string, any>): string {
  switch (op) {
    case "move_fleet": return `move ${log.fleet(a.fleet)} to ${log.planet(a.planet)}`;
    case "stop_fleet": return `stop ${log.fleet(a.fleet)}`;
    case "set_fleet_mode": return `set ${log.fleet(a.fleet)} to ${a.mode} mode`;
    case "attack": return `attack #${a.target} with ${log.fleet(a.fleet)}`;
    case "scrap": return `scrap ${a.n ?? "all"} ${a.type} at ${log.planet(a.planet)}`;
    case "set_planet_flag": return `set ${a.flag} ${a.on ? "on" : "off"} at ${log.planet(a.planet)}`;
    case "build": return `build ${a.type} at ${log.planet(a.planet)}${a.fleet !== undefined ? ` (${log.fleet(a.fleet)})` : ""}`;
    case "hack": return `hack ${a.hack} at ${log.planet(a.planet)}${a.target !== undefined ? ` on #${a.target}` : ""}${a.choice ? ` for ${a.choice}` : ""}`;
    case "unlock_tech": return `unlock ${a.tech}`;
    case "advance": return `advance ${a.seconds}s`;
    case "set_speed": return `set speed ${a.offset}`;
    case "get_planet": case "get_buildables": case "get_hacks": return a.planet === undefined ? op : `${op} ${log.planet(a.planet)}`;
    case "get_fleet": return `get_fleet ${log.fleet(a.fleet)}`;
    case "say": return `Claude: ${a.text}`;
    case "report": return `Claude's plan report: ${String(a.text ?? "").replace(/\s*\n\s*/g, " | ")}`;
    case "view": return `camera to ${a.fleet !== undefined ? log.fleet(a.fleet) : a.planet !== undefined ? log.planet(a.planet) : a.galaxy_map ? "galaxy map" : "auto"}`;
    default: return op;
  }
}

/** What happened, for successes. */
function summarize(log: ActivityLog, op: string, a: Record<string, any>, r: any): string {
  switch (op) {
    case "get_map": return `read the galaxy map: ${(r.planets ?? []).length} planets, ${(r.factions ?? []).length} factions`;
    case "get_state": {
      const explored = (r.planets ?? []).length;
      const waves = (r.waves ?? []).length;
      return `looked at the galaxy: ${explored}/${explored + (r.unexplored ?? []).length} planets explored, metal ${fmtNum(r.resources?.metal ?? 0)}, ` +
        `science ${fmtNum(r.resources?.science ?? 0)}, AIP ${r.aip?.current}${waves ? `, ${waves} wave(s) incoming` : ""}`;
    }
    case "get_planet": {
      const name = r.name ?? log.planet(a.planet);
      const factions = (r.factions ?? []).map((f: any) => `${f.name} ${f.strength}`).join(", ");
      return `looked at ${name}${r.intel ? ` (${r.intel})` : ""}${factions ? `: ${factions}` : ""}`;
    }
    case "get_fleet": return `looked at fleet ${r.name}: ${(r.lines ?? []).length} lines, strength ${r.strength}`;
    case "get_buildables": {
      if (r.lines) return `checked what's buildable everywhere: ${r.lines.length} types on ${Object.keys(r.planet_names ?? {}).length} planets`;
      const ok = (r.items ?? []).filter((i: any) => i.can_build).length;
      return `checked the build menu at ${r.planet_name}: ${ok}/${(r.items ?? []).length} buildable`;
    }
    case "get_hacks": {
      const ok = (r.options ?? []).filter((h: any) => h.can_hack).length;
      return `checked hacks at ${r.planet_name}: ${ok}/${(r.options ?? []).length} possible, ${r.hacking_points} hacking points`;
    }
    case "get_techs": {
      const ok = (r.techs ?? []).filter((t: any) => t.can_unlock).length;
      return `checked techs: ${ok} affordable, ${fmtNum(r.science ?? 0)} science`;
    }
    case "status": return r.in_game ? `status: in game, ${r.paused ? "paused" : "running"}` : `status: not in a game (${r.reason})`;
    case "pause": return r.changed ? "paused the game" : "pause (already paused)";
    case "unpause": return r.changed ? "unpaused the game" : "unpause (already running)";
    case "advance": {
      const ev = (r.events ?? []) as string[];
      return `let the game run ${fmtGameTime(r.from)} -> ${fmtGameTime(r.to)}${r.woke_early ? " (stopped early)" : ""}` +
        `${ev.length ? `: ${ev.slice(0, 4).join("; ")}${ev.length > 4 ? ` +${ev.length - 4} more` : ""}` : ""}${r.note ? ` (${r.note})` : ""}`;
    }
    case "set_speed": return `set game speed to ${r.speed_offset >= 0 ? "+" : ""}${r.speed_offset}`;
    case "move_fleet": {
      const parts = [`sent ${log.fleet(r.fleet)} to ${r.to_name}`];
      if (r.ships) parts.push(`${r.ships} ships, ${r.hops} hop${r.hops === 1 ? "" : "s"}`);
      if (r.together) parts.push("together");
      if (r.kept_at_target) parts.push(`${r.kept_at_target} already there kept`);
      return parts.join(", ");
    }
    case "stop_fleet": return `stopped ${log.fleet(r.fleet)}${r.planet_name ? ` at ${r.planet_name}` : ""}`;
    case "set_fleet_mode": return `${log.fleet(r.fleet)} now in ${r.mode} mode (${r.ships_in_mode}/${r.ships} ships)`;
    case "scrap": return `scrapped ${r.units} ${r.type} at ${r.planet_name}`;
    case "attack": return `${log.fleet(r.fleet)} attacking ${r.target} at ${r.planet_name} (${r.ships} ships, ${r.already_there} already there)`;
    case "set_planet_flag": return `${r.flag} ${r.on ? "on" : "off"} at ${r.planet_name}${r.changed ? "" : " (already)"}`;
    case "build":
      if (r.type_id && r.cap !== undefined)
        return `ordered ${r.type} at ${log.planet(r.planet)}: ${r.before} -> ${r.now} of ${r.cap} (${fmtNum(r.metal_each)} metal each)`;
      return `ordered a ${r.type} command station at ${log.planet(r.planet)} (${fmtNum(r.metal ?? 0)} metal)`;
    case "hack": {
      const cost = r.hacking_cost !== undefined ? `${r.hacking_cost} hacking points` : `${r.hacking_per_s} hacking/s`;
      return `started hack "${r.hack}" at ${log.planet(r.planet)}${r.target !== undefined ? ` on ${r.target}` : ""}${r.choice_name ? ` for ${r.choice_name}` : ""} by ${r.hacker} (${cost}, ${r.duration_s}s)`;
    }
    case "view": {
      if (r.following_fleet !== undefined) return `camera: following ${log.fleet(r.following_fleet)}${r.planet_name ? ` (at ${r.planet_name})` : ""}`;
      if (a.planet === undefined && a.fleet === undefined && a.galaxy_map === undefined) return "camera: back to the auto-director";
      return `camera: ${r.galaxy_map ? "galaxy map" : r.planet_name ?? "?"}${a.zoom ? `, zoom ${a.zoom}` : ""}${a.why ? ` (${a.why})` : ""}`;
    }
    case "say": return `Claude: ${a.text}`;
    case "report": return `Claude's plan report: ${String(a.text ?? "").replace(/\s*\n\s*/g, " | ")}`;
    case "unlock_tech": return `unlocked ${r.tech} level ${r.level} (${fmtNum(r.cost)} science, ${fmtNum(r.science_left)} left)`;
    default: return op;
  }
}
