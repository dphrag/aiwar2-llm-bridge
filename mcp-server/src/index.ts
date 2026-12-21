#!/usr/bin/env node
// MCP server (stdio) for AI War 2: wraps the LLMBridge mod's localhost socket as tools and
// logs every state read and order to a readable activity log.
import path from "node:path";
import { fileURLToPath } from "node:url";
import { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import { StdioServerTransport } from "@modelcontextprotocol/sdk/server/stdio.js";
import { z } from "zod";
import { BridgeClient, HOST } from "./bridge.js";
import { ActivityLog, type Kind } from "./log.js";

const VERSION = "0.10.0";
const here = path.dirname(fileURLToPath(import.meta.url));
const port = Number(process.env.LLMBRIDGE_PORT ?? 39871);
// from the repo (mcp-server/dist/index.js): <repo>/logs; from the release bundle: a logs folder next to it
const logDir = process.env.LLMBRIDGE_LOG_DIR ??
  (path.basename(here) === "dist" ? path.resolve(here, "..", "..", "logs") : path.join(here, "logs"));

if (!Number.isInteger(port) || port < 1024 || port > 65535) {
  process.stderr.write(`LLMBRIDGE_PORT must be 1024-65535, got ${process.env.LLMBRIDGE_PORT}\n`);
  process.exit(1);
}

const bridge = new BridgeClient(port);
const log = new ActivityLog(logDir);

const INSTRUCTIONS = `You are playing AI War 2 (a grand-strategy RTS against an AI that reacts to how threatening you are) through a mod that exposes the game as data. You only see what the player could see: unexplored planets show just their name and links, and enemy data on unwatched planets can be stale.

Conventions:
- Planets are given by index ("i" in get_game_state) or by name; fleets by id or name. Unit and entity ids come from get_planet_detail.
- Static facts are sent once: call get_map at the start (every planet's links, and the factions). get_game_state then lists explored planets in full and unexplored ones as [i, name].
- Unit types are named by "type" (display name); "type_id" appears only when it differs from the name without spaces. Orders accept either.
- Fields that would be false, zero or empty are left out.
- Planets out of sight are shown as they were when last seen (last_seen = game second; enemy "stale": true), so their numbers don't change until you see them again.
- Structures you can target show "hp" (percent) once damaged.
- Strength numbers are the game's displayed strength (raw / 1000). Metal, science and hacking are raw amounts.
- AIP (AI Progress) is how angry the AI is. Capturing planets (destroying their command station) and some hacks raise it; the AI's waves and reinforcements scale with it. Spend it deliberately.
- Capturing an AI planet: your ships do NOT shoot its command station or warp gate on their own. The simple way is attack on the station. Alternatively set_planet_flag(planet, "try_to_capture", true) makes them allowed targets, but ships in the default normal mode only shoot what comes in range, so also put the fleet in pursuit mode (set_fleet_mode) to have it go after them. get_planet_detail marks such units with "target": "needs_try_to_capture". Once the station is dead, build a command station there (a mobile fleet flagship must be at the planet).
- Fleet modes (set_fleet_mode): normal (hold and shoot what's in range; the default), pursuit (chase anything allowed on the planet), attack_move (engage what's in range while moving). A fleet's line shows "mode" when it isn't normal, and ships_not_with_flagship while its ships are spread out. move_fleet sends every ship at full speed; together: true uses the game's group move (slowest ship's speed), which can stall when ships are fighting, so prefer staging at a friendly planet to gather a fleet.
- Your command stations leave remains when destroyed and rebuild by themselves once it's safe: the planet then shows my_station: "remains" with a rebuild note, and its planetary fleet flagship_state: "remains".
- Neutral (claimable) units are claimed automatically by metal flow once the planet is yours and no AI blockers remain; there is no claim order. Their "status" in get_planet_detail says what's holding them up.
- The game runs in real time. Orders work while paused, so a good rhythm is: pause, look, give orders, then advance(seconds) to let time pass and come back paused.
- advance stops early when something happens: all of a fleet's ships arrived, a fleet was lost, a hack you started ended, a planet was explored, "lost: X" / "recovered: X" / "now yours: X" / "AI command station destroyed: X" / other owner changes, "enemies at X" (a real threat where you have units, not where your fleet is already heading; names the attacking factions), hostile threat massing next to one of your planets, "hostile stack moving" (a big visible enemy stack flying toward one of your planets: not every attack is a warned wave, e.g. Relentless AI Wave stacks roam on their own), "flagship crippled" (a crippled flagship can wander off with its ships), a new wave warning (kind, strength, target, time to launch; a "reconquest wave" comes to retake a planet you captured), a king destroyed or appearing, a faction defeated, the game ending, an attack order dropped. Quiet notes (not waking): waves launched or cancelled (killing a wave's warp gate before launch cancels it), a hack interrupted (it says so in its "hack ended" event), fleet modes put back, attacks re-issued, flagships repaired, metal near full storage. Your own units that cost AIP when they die (a claimed Major Data Center: +90) show aip_if_lost, and threat events name them. AIP changes are listed with the game's reason (e.g. "+20 AIP From Death Of AI Command Station at Bal") but don't stop it on their own. It returns those events plus every get_game_state piece that changed (resources, AIP, waves, fleets, planets). So advance generously and don't re-read get_game_state after it; use get_planet_detail when you need unit-level detail.
- Science comes from each planet's own pool (science_left) and stops when it's empty: resources show science_income_per_s and science_left_to_extract. New planets (and Science Extraction hacks) are what refill it.
- Use batch to send several orders (or reads) in one call.
- Before building economy structures, check per_s in get_buildables: some consume resources (a Matter Converter eats 500 metal/s each). scrap undoes a bad build.
- Orders are checked before they are queued; a refusal says why. A reply with "verified": false means it was queued but the effect wasn't visible yet.
- The game's camera follows what you do (orders, close looks) so a viewer can watch; use view to point it deliberately.
- People may be watching. Every 10 or so game minutes (and at the start), post a plan report with report: the camera shows the whole galaxy while the chat lists where things stand, the main threat, your plan for the next 10 minutes and why. advance adds a "reminder" when one is due. Between reports, use say for one to three sentences when the plan changes or after big moments (a capture, a lost station, a wave beaten, a nasty surprise). Plain words, planet and fleet names, not ids or field names. Don't narrate every order (those already show in the chat).
- Winning: kill the AI's king units (its Overlords; get_game_state's ai_kings, planets flagged ai_home). They can be protected: get_planet_detail says "invulnerable" while something keeps them safe (e.g. Dire guard posts anywhere in the galaxy: kill those first), "state" when they're in a state of matter that can't be targeted, and "phase_rule" for when that happens. Losing your home command station loses the game. advance reports "DESTROYED: ..." for a king and "GAME OVER: YOU WON/LOST".
- Strength is full-health strength; watch "hp" (and "shield") to see a fight's progress. Guard posts hold ships inside ("contents") that come out when attacked, so a planet is stronger than its visible ships.
- Ships the game builds to refill a fleet come in pursuit mode; after set_fleet_mode the bridge keeps the fleet in the mode you chose (advance notes when it puts ships back). If the game drops an attack order right after you give it, the bridge gives it again (quiet note "attack re-issued"); if it still stops being carried out while the target lives, advance says "attack dropped".
- Claimable units are claimed automatically once the planet is yours (with their AIP cost); the only way to decline one is not to hold the planet.
- Start with get_map and get_game_state. Use get_planet_detail before attacking or building somewhere, get_buildables / get_hacks / get_techs before spending.`;

const server = new McpServer({ name: "aiwar2-bridge", version: VERSION }, { instructions: INSTRUCTIONS });

type Args = Record<string, unknown>;

/** Calls the mod and logs the call. */
async function run(kind: Kind, op: string, args: Args = {}, timeoutMs?: number): Promise<{ ok: true; result: unknown } | { ok: false; error: string }> {
  // Drop undefined optional args so the mod sees them as absent.
  const clean: Args = {};
  for (const [k, v] of Object.entries(args ?? {})) if (v !== undefined) clean[k] = v;
  try {
    const reply = await bridge.request(op, clean, timeoutMs);
    try { log.call(kind, op, clean, reply); } catch { /* the log must never fail a call */ }
    if (!reply.ok) return { ok: false, error: `${reply.error?.code}: ${reply.error?.message}` };
    let result = reply.result;
    if ((kind === "ORDER" || kind === "SAY") && result && typeof result === "object" && reply.game_second !== undefined)
      result = { ...result, game_second: reply.game_second };
    return { ok: true, result };
  } catch (e) {
    try { log.call(kind, op, clean, null, e as Error); } catch { /* ignore */ }
    return { ok: false, error: (e as Error).message };
  }
}

/** run() as a tool result. */
async function call(kind: Kind, op: string, args: Args = {}, timeoutMs?: number) {
  const r = await run(kind, op, args, timeoutMs);
  if (!r.ok) return { isError: true, content: [{ type: "text" as const, text: r.error }] };
  return { content: [{ type: "text" as const, text: JSON.stringify(r.result) }] };
}

const planet = z.union([z.number().int(), z.string()]).describe("Planet index (\"i\" in get_game_state) or name");
const fleet = z.union([z.number().int(), z.string()]).describe("Fleet id or name (from get_game_state's fleets)");
const read = { readOnlyHint: true, openWorldHint: false } as const;
const order = { readOnlyHint: false, destructiveHint: false, openWorldHint: false } as const;

// ---------------------------------------------------------------- reads

server.registerTool("get_status", {
  title: "Bridge status",
  description: "Whether the game is reachable and in a game, paused or running, current game second, and game_over (\"won\" / \"lost\") once it has ended. Cheap; works from the main menu.",
  annotations: read,
}, () => call("READ", "status"));

server.registerTool("get_map", {
  title: "Galaxy map (static)",
  description: "Call once per game: every planet as [i, name, [linked planet indexes]], and the factions (index, name, type, stance). " +
    "This doesn't change; advance reports stance changes.",
  annotations: read,
}, () => call("READ", "get_map"));

server.registerTool("get_game_state", {
  title: "Game state overview",
  description: "Overview: time and pause state, resources (metal, energy, science, hacking), AIP, threat, incoming waves you've been warned about, " +
    "your fleets (id, planet, destination, strength), explored planets (links, intel, owner, mark, your/allied/enemy strength, capture AIP, your flags) " +
    "and unexplored planets as [i, name]. Planets flag ai_home / ai_bastion. ai_kings lists the units you must kill to win (AI Overlords) where you can see them " +
    "(planet, heading = the next planet it is flying to, hp, invulnerable/state) or where they were last seen. game_over appears once the game has ended. " +
    "advance already returns whatever changed in this, so you rarely need it after the first call.",
  annotations: read,
}, () => call("READ", "get_state"));

server.registerTool("get_planet_detail", {
  title: "Planet detail",
  description: "Everything visible at one planet: units grouped by faction, type and mark (count, strength, structure or mobile), " +
    "ids for command stations, guard posts and other targets, capturable (claimable) units with their metal cost and claim status, cloaked enemies as a count, " +
    "hacking/science still available there, and your flags for the planet (my_flags: try_to_capture, do_not_path_through). " +
    "Hostile units your ships won't shoot on their own carry \"target\": needs_try_to_capture, attack_order_only or never. " +
    "Units still self-building show \"building\": n and don't count in strength yet. " +
    "Strength is the units' full-health strength; \"hp\" (percent of the group's hull) shows when damaged, \"shield\" for a lone unit. " +
    "\"contents\" is the strength of ships stored inside (AI guard posts release theirs when attacked); it's in the faction total, as in the planet summary. " +
    "Enemy lines can carry: ids (structures, small groups, lone ships, kings), king (kill it to win), invulnerable (what protects it and how many remain), " +
    "state (a state of matter such as Solo-Phase that can't be targeted), phase_rule, warp_point (AI reinforcements warp in where it is), aip_on_death. " +
    "Friendly or neutral factions that aren't claimable are summarised (unit_count, types, top types) unless full is true.",
  inputSchema: { planet, full: z.boolean().optional().describe("List every unit type of friendly/neutral factions too (big on allied-faction planets)") },
  annotations: read,
}, (a) => call("READ", "get_planet", a));

server.registerTool("get_fleet", {
  title: "Fleet detail",
  description: "One of your fleets: location, destination, strength, mode, and its ship lines (type, mark, count, cap).",
  inputSchema: { fleet },
  annotations: read,
}, (a) => call("READ", "get_fleet", a));

server.registerTool("get_buildables", {
  title: "Build menu at a planet",
  description: "What you can build at a planet: each line's type, mark, metal each, owning fleet, built/cap, can_build with a reason, " +
    "and what one unit does: per_s (resources it makes per second; negative = consumes, e.g. a Matter Converter turns metal into energy), energy_use, desc. " +
    "Command stations appear when you have a mobile fleet flagship at a planet without one; their science/hacking per_s is extracted from that planet's pool (see per_s_note). " +
    "Without a planet: only the lines that can still be built, grouped by type, each with \"at\": [planet, built, cap, fleet] for every planet where it can go " +
    "(command stations: just [planet]); planet_names and fleets give the names. Use it when metal piles up.",
  inputSchema: { planet: planet.optional() },
  annotations: read,
}, (a) => call("READ", "get_buildables", a));

server.registerTool("get_hacks", {
  title: "Hacks at a planet",
  description: "Hacks available at a planet (hack_id, what it does in desc/detail, target id, hacking point cost or cost per second, duration, aip_on_completion, can_hack with a reason), " +
    "plus your hacks already running against it with progress. Hacks that pick a target from a menu (e.g. Sabotage) are listed once per target. " +
    "Hacks that need a choice (ship lines to steal, factions or groups to contact) have needs_choice and a choices list (with desc and AIP where the game gives them); pass one as hack's choice. " +
    "hacking_committed is what running hacks will cost when they finish.",
  inputSchema: { planet },
  annotations: read,
}, (a) => call("READ", "get_hacks", a));

server.registerTool("get_techs", {
  title: "Technologies",
  description: "Tech upgrades (tech_id, current level, science cost of the next level, can_unlock with a reason, helps: your ship lines it improves as \"name xN (mkM)\") and your science. " +
    "By default only techs that help something you have and aren't maxed.",
  inputSchema: { all: z.boolean().optional().describe("Include techs that help none of your current fleets") },
  annotations: read,
}, (a) => call("READ", "get_techs", a));

// ---------------------------------------------------------------- orders

server.registerTool("pause", {
  title: "Pause", description: "Pause the game. Orders still work while paused.", annotations: order,
}, () => call("ORDER", "pause"));

server.registerTool("unpause", {
  title: "Unpause", description: "Unpause the game (it keeps running in real time until paused).", annotations: order,
}, () => call("ORDER", "unpause"));

server.registerTool("advance", {
  title: "Let time pass",
  description: "Unpause, let the game run up to this many game seconds, then pause again. Stops early when something happens (unless wake is false). " +
    "Returns events and every overview piece that changed (same shapes as get_game_state), so it replaces a follow-up get_game_state.",
  inputSchema: {
    seconds: z.number().int().min(1).max(600).describe("Most game seconds to run (1-600)"),
    wake: z.boolean().optional().describe("Stop early on events (default true)"),
  },
  annotations: order,
}, async (a) => {
  const r = await run("ORDER", "advance", a, Math.max(30_000, a.seconds * 5_000 + 30_000));
  if (!r.ok) return { isError: true, content: [{ type: "text" as const, text: r.error }] };
  let result = r.result as any;
  const now = typeof result?.to === "number" ? result.to : undefined;
  if (now !== undefined) {
    if (lastReportSecond === null || lastReportSecond > now) lastReportSecond = now; // first advance, or a new game
    else if (now - lastReportSecond >= REPORT_EVERY_S)
      result = { ...result, reminder: `${Math.floor((now - lastReportSecond) / 60)} game minutes since your last plan report: post one with report (galaxy view + plan in the chat).` };
  }
  return { content: [{ type: "text" as const, text: JSON.stringify(result) }] };
});

server.registerTool("set_speed", {
  title: "Game speed",
  description: "Set game speed relative to normal: 0 = normal, positive = faster, negative = slower. The reply gives the allowed range.",
  inputSchema: { offset: z.number().int().describe("Speed offset from normal (0)") },
  annotations: order,
}, (a) => call("ORDER", "set_speed", a));

server.registerTool("move_fleet", {
  title: "Move a fleet",
  description: "Send every ship of one of your mobile fleets to a planet, pathing through wormholes. Ships that arrive fight whatever is hostile there. " +
    "Each ship moves at its own full speed, so a fast flagship can arrive first: to arrive together, gather at a safe planet next door, then go in. " +
    "Moving a fleet to the planet it is already at cancels its move.",
  inputSchema: { fleet, planet, together: z.boolean().optional().describe("Use the game's group move, everyone at the slowest ship's speed (default false). It can stall while ships are fighting") },
  annotations: order,
}, (a) => call("ORDER", "move_fleet", a));

server.registerTool("set_fleet_mode", {
  title: "Fleet behaviour mode",
  description: "Set how a mobile fleet's ships behave (the game's pursuit / attack-move toggles): normal = hold position and shoot what comes in range (default); " +
    "pursuit = chase anything they're allowed to shoot on the planet (with try_to_capture on, that includes the AI command station and warp gate); " +
    "attack_move = engage what's in range while moving. Stays until changed: ships the game builds later to refill the fleet (which it puts in pursuit) are switched to this mode too.",
  inputSchema: { fleet, mode: z.enum(["normal", "pursuit", "attack_move"]) },
  annotations: order,
}, (a) => call("ORDER", "set_fleet_mode", a));

server.registerTool("stop_fleet", {
  title: "Stop a fleet",
  description: "Cancel a fleet's move orders; ships in transit stop at the planet they're on.",
  inputSchema: { fleet },
  annotations: order,
}, (a) => call("ORDER", "stop_fleet", a));

server.registerTool("attack", {
  title: "Attack a unit",
  description: "Order every ship of one of your mobile fleets to attack one hostile unit (target id from get_planet_detail). Ships elsewhere travel there first. " +
    "A direct order works even on units your ships won't target on their own (command stations, warp gates, \"attack_order_only\" units), " +
    "so it also starts a capture without the try_to_capture flag.",
  inputSchema: { fleet, target: z.number().int().describe("Target unit id from get_planet_detail") },
  annotations: order,
}, (a) => call("ORDER", "attack", a));

server.registerTool("scrap", {
  title: "Scrap units",
  description: "Scrap your units of one type at a planet (all of them, or n), like the game's scrap key; some metal is refunded on friendly planets. " +
    "Use it to undo a bad build. The game won't scrap flagships, battlestations or your home command station; " +
    "scrapping another command station gives up the planet and needs confirm: true.",
  inputSchema: {
    planet,
    type: z.string().describe("Unit type (name or type_id) of yours at that planet"),
    n: z.number().int().min(1).optional().describe("How many units to scrap (default all of that type there)"),
    confirm: z.boolean().optional().describe("Required to scrap a command station"),
  },
  annotations: { readOnlyHint: false, destructiveHint: true, openWorldHint: false },
}, (a) => call("ORDER", "scrap", a));

server.registerTool("set_planet_flag", {
  title: "Set a planet flag",
  description: "Set one of your per-planet flags (the planet menu's toggles). try_to_capture: the AI command station and warp gate become allowed targets " +
    "(capturing costs the planet's capture_aip); ships only go after them in pursuit mode (set_fleet_mode), otherwise use attack. " +
    "do_not_path_through: your fleets route around the planet. The reply reads the flag back.",
  inputSchema: {
    planet,
    flag: z.enum(["try_to_capture", "do_not_path_through"]),
    on: z.boolean(),
  },
  annotations: order,
}, (a) => call("ORDER", "set_planet_flag", a));

server.registerTool("build", {
  title: "Build",
  description: "Build at a planet from its build menu (see get_buildables): fills that fleet line up to its cap, and the game picks positions; " +
    "or places a command station to claim a planet that has none. On an AI planet its command station must be destroyed first (that's what raises AIP), " +
    "with attack (or try_to_capture plus pursuit mode). A command station needs one of your mobile fleet flagships at the planet. " +
    "Units self-build as metal flows in.",
  inputSchema: {
    planet,
    type: z.string().describe("type_id (or display name) from get_buildables"),
    fleet: z.number().int().optional().describe("Fleet id, when several fleets offer the same type"),
  },
  annotations: order,
}, (a) => call("ORDER", "build", a));

server.registerTool("hack", {
  title: "Start a hack",
  description: "Start a hack at a planet (see get_hacks for hack_id, targets and costs). Spends hacking points; some hacks add AIP or provoke an AI response.",
  inputSchema: {
    planet,
    hack: z.string().describe("hack_id (or name) from get_hacks"),
    target: z.number().int().optional().describe("Target entity id, when the hack has several targets (e.g. which unit to Sabotage)"),
    choice: z.string().optional().describe("For hacks with needs_choice: the choice (its \"choice\" value, or for ship lines the name) from get_hacks"),
    hacker: z.union([z.number().int(), z.string()]).optional().describe("Fleet whose flagship or station does the hack (it also receives a granted ship line). Default: the game's pick, default_hacker in get_hacks"),
  },
  annotations: order,
}, (a) => call("ORDER", "hack", a));

server.registerTool("unlock_tech", {
  title: "Unlock a tech",
  description: "Spend science on one level of a tech (see get_techs).",
  inputSchema: { tech: z.string().describe("tech_id (or name) from get_techs") },
  annotations: order,
}, (a) => call("ORDER", "unlock_tech", a));

// ---------------------------------------------------------------- camera

server.registerTool("view", {
  title: "Point the camera",
  description: "Point the game's camera for the viewer: show a planet, follow one of your fleets as it travels, or switch the galaxy map on/off. " +
    "It holds for about 20 s before your orders move it again. Call with no arguments to hand the camera back to the auto-director " +
    "(which shows visible fights and incoming waves when you're idle). Orders and get_planet_detail already move the camera on their own; " +
    "use this when you want the viewer to watch something specific, e.g. an attack you just launched.",
  inputSchema: {
    planet: planet.optional(),
    fleet: fleet.optional(),
    galaxy_map: z.boolean().optional().describe("true = galaxy map view, false = planet view"),
    zoom: z.number().int().min(5).max(3400).optional().describe("Camera distance for this shot: 5 = closest, 3400 = furthest. Shots normally frame the whole system; go lower to show a fight up close"),
    why: z.string().optional().describe("Short reason, shown in logs (e.g. 'watching the assault on Bal')"),
  },
  annotations: order,
}, (a) => call("ORDER", "view", a));

// ---------------------------------------------------------------- talking to viewers

/** Game second of the last plan report; advance replies carry a reminder when one is due. */
let lastReportSecond: number | null = null;
const REPORT_EVERY_S = 600;

server.registerTool("say", {
  title: "Say something in the game chat",
  description: "Post a short message in the game's chat, set apart from the order lines, for people watching: your strategy, what you're about to try and why, " +
    "or what you make of something that just happened. Plain words, 1-3 sentences, at most 400 characters. Optional planet makes the message clickable to that planet.",
  inputSchema: {
    text: z.string().min(1).max(400).describe("What to tell viewers, e.g. 'Holding the line at Despair while the Nanocaust softens Tunhe; once it's down I take Tunhe and Kei for their science.'"),
    planet: planet.optional(),
  },
  annotations: order,
}, async (a) => {
  const r = await run("SAY", "say", a);
  if (!r.ok) return { isError: true, content: [{ type: "text" as const, text: r.error }] };
  const gs = (r.result as any)?.game_second;
  return { content: [{ type: "text" as const, text: JSON.stringify(r.result) }] };
});

server.registerTool("report", {
  title: "Plan report (galaxy view + chat)",
  description: "Your periodic plan report for viewers, about every 10 game minutes: the camera opens the whole galaxy map for ~30 s and the chat shows a titled block, one line per point. " +
    "Cover: where things stand (planets, strength, AIP), the main threat, your plan for the next 10 minutes and why, and what would make you change it. " +
    "4-6 short lines, separated by newlines, plain words, planet and fleet names; at most 8 lines of 300 characters.",
  inputSchema: {
    text: z.string().min(1).max(2400).describe("The report, one point per line, e.g. 'Holding 14 planets, AIP 237; the AI's Dire guard posts keep its Overlord invulnerable.\nNext: clear the 4 Dire posts at Sinzdri and Stachowiak...'"),
    title: z.string().max(60).optional().describe("Optional title; default 'plan at mm:ss'"),
  },
  annotations: order,
}, async (a) => {
  const r = await run("SAY", "report", a);
  if (!r.ok) return { isError: true, content: [{ type: "text" as const, text: r.error }] };
  const gs = (r.result as any)?.game_second;
  if (typeof gs === "number") lastReportSecond = gs;
  return { content: [{ type: "text" as const, text: JSON.stringify(r.result) }] };
});

// ---------------------------------------------------------------- batch

/** Tools batch can run: tool name -> [kind, protocol op]. */
const BATCHABLE: Record<string, [Kind, string]> = {
  get_status: ["READ", "status"], get_map: ["READ", "get_map"], get_game_state: ["READ", "get_state"],
  get_planet_detail: ["READ", "get_planet"], get_fleet: ["READ", "get_fleet"], get_buildables: ["READ", "get_buildables"],
  get_hacks: ["READ", "get_hacks"], get_techs: ["READ", "get_techs"],
  pause: ["ORDER", "pause"], unpause: ["ORDER", "unpause"], set_speed: ["ORDER", "set_speed"],
  move_fleet: ["ORDER", "move_fleet"], stop_fleet: ["ORDER", "stop_fleet"], set_fleet_mode: ["ORDER", "set_fleet_mode"], attack: ["ORDER", "attack"],
  set_planet_flag: ["ORDER", "set_planet_flag"], build: ["ORDER", "build"], scrap: ["ORDER", "scrap"], hack: ["ORDER", "hack"],
  unlock_tech: ["ORDER", "unlock_tech"], view: ["ORDER", "view"], say: ["SAY", "say"], report: ["SAY", "report"],
};

server.registerTool("batch", {
  title: "Several calls at once",
  description: "Run several tools in order in one call, e.g. three unlock_tech plus two move_fleet, or get_planet_detail for several planets. " +
    "Each item is {tool, args} with the same args the tool takes. Every item runs even if an earlier one fails; the reply lists each result or error. " +
    "Not for advance.",
  inputSchema: {
    calls: z.array(z.object({
      tool: z.enum(Object.keys(BATCHABLE) as [string, ...string[]]),
      args: z.record(z.string(), z.unknown()).optional(),
    })).min(1).max(20),
  },
  annotations: order,
}, async (a) => {
  const out: unknown[] = [];
  for (const c of a.calls) {
    const [kind, op] = BATCHABLE[c.tool];
    const r = await run(kind, op, (c.args ?? {}) as Args);
    if (r.ok && op === "report" && typeof (r.result as any)?.game_second === "number") lastReportSecond = (r.result as any).game_second;
    out.push(r.ok ? { tool: c.tool, result: r.result } : { tool: c.tool, error: r.error });
  }
  return { content: [{ type: "text" as const, text: JSON.stringify(out) }] };
});

// ---------------------------------------------------------------- run

log.write("INFO", `MCP server ${VERSION} started (bridge ${HOST}:${port}, logs in ${logDir})`);
await server.connect(new StdioServerTransport());

const shutdown = () => {
  log.write("INFO", "MCP server stopped");
  bridge.close();
  process.exit(0);
};
process.on("SIGINT", shutdown);
process.on("SIGTERM", shutdown);
process.stdin.on("close", shutdown);
