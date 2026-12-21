# AI War 2 LLM bridge

Lets an LLM (Claude) play AI War 2 through structured data instead of screenshots: an
in-game mod exposes the game state and takes orders over a localhost socket, and
an MCP server wraps that as tools.

```
Claude ──stdio── MCP server ──TCP 127.0.0.1:39871── LLMBridge mod (in the game)
                                        one JSON object per line
```

- **Fair play:** fog of war is respected. Claude only sees what a player would see in the game's own UI.
- **The game's own rules:** orders go through the game's command queue with the same payloads the UI sends,
  and anything the game would refuse is refused with a reason.
- **Local only:** the mod listens on `127.0.0.1` and nothing leaves your computer except what your MCP client
  sends to its model.
- **Watchable:** the camera follows Claude's orders, every order appears in the in-game message log, and
  Claude posts its plan to the chat with the galaxy map on screen. Every read and order is also written to a
  readable activity log (handy for stream overlays).
- **Balance-of-power overlay:** an OBS page that shows viewers the true strength of each side next to what
  Claude can actually see. Claude is never sent those numbers.

## Install (players)

1. Download the latest `aiwar2-llm-bridge-v*.zip` from
   [Releases](https://github.com/dphrag/aiwar2-llm-bridge/releases) and unzip it.
2. Copy the `LLMBridge` folder into your game's `XMLMods` folder, e.g.
   `C:\Program Files (x86)\Steam\steamapps\common\AI War 2\XMLMods\LLMBridge`.
3. Start AI War 2, open the mod list, turn on **LLM Bridge**, and let the game restart.
4. Install [Node.js](https://nodejs.org) 20 or newer.
5. Register the MCP server (`mcp-server/aiwar2-mcp.mjs` from the zip, a single file with no dependencies):
   - **Claude Code:** `claude mcp add aiwar2 -- node "C:\path\to\mcp-server\aiwar2-mcp.mjs"`
   - **Claude Desktop:** Settings → Developer → Edit Config, then inside `"mcpServers"`:
     `"aiwar2": { "command": "node", "args": ["C:\\path\\to\\mcp-server\\aiwar2-mcp.mjs"] }`
6. Start or load a game (single player), then ask Claude to play.

Tested with AI War 2 6.017 on Windows; the base game is enough. The mod's settings are under
Settings → Game → LLM Bridge (see below). The activity log goes to `mcp-server/logs/` next to the server.

## Layout

```
mod/LLMBridge.csproj     builds LLMBridge.dll against the game's own DLLs
mod/src/                 C# source
mod/xml/                 mod folder contents (ModDetails.txt, hook/setting XML)
scripts/deploy.sh        build + install into <game>/XMLMods/LLMBridge
scripts/package.sh       build the release zip (mod folder + one-file MCP server)
mcp-server/              MCP server (Node/TypeScript, stdio)
.mcp.json                registers it for Claude Code started in this folder
tools/bridge.py          send one request from the command line
```

## Building from source

**Requirements:** AI War 2 (Steam, base game is enough; tested on 6.017), WSL, and a .NET SDK
in WSL. The SDK only compiles the mod; the game runs it on its own Mono runtime.

```bash
# .NET SDK into ~/.dotnet (no sudo)
curl -sSfL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel LTS --install-dir ~/.dotnet

# build and install the mod
scripts/deploy.sh             # --dry-run to see what it would copy
```

`deploy.sh` writes only to `<game>/XMLMods/LLMBridge/` and backs up a previous install to
`.deploy-backups/` (last 5). Set `AIW2_ROOT` if the game isn't in the default Steam folder.
Copying works while the game is running, but the game only picks up a new DLL when you restart it.

**Enable the mod:** in the game, open the mod list, turn on **LLM Bridge**, and let it restart.
Then start or load a game. Check that it's running:

```bash
tools/bridge.py status
cat "/mnt/c/Program Files (x86)/Steam/steamapps/common/AI War 2/PlayerData/LLMBridge/bridge.log"
```

**Settings** (Settings → Game → LLM Bridge, applied within ~2 s, no restart):

| Setting | Default | |
|---|---|---|
| Enable LLM Bridge | on | opens/closes the socket |
| LLM Bridge Port | 39871 | localhost only |
| Snapshot Interval (s) | 10 | writes `PlayerData/LLMBridge/state.json`; 0 = off |
| Hide 'Game Not In Focus' Notice | on | hides the red notice at the top right while the game window isn't focused |
| Camera Follows Claude | on | the view jumps to Claude's orders and close looks, follows fleets it sends, and Claude can point it (`view`) |
| Camera Auto-Director | on | when Claude is quiet, shows the biggest visible fight involving you, or a planet a wave is about to hit |
| Auto-Director After (s) | 10 | how long Claude must be quiet first |
| Leave My Camera Alone For (s) | 30 | after you move the view yourself, the bridge keeps its hands off |
| Show Claude's Orders In The Message Log | on | every order (and refusal) appears in the message log, bottom left, plus Claude's own comments from `say`, marked "(thinking)"; click a line to jump to its planet |
| Balance Overlay Update Every (s) | 2 | writes the viewers' overlay (`balance.html`, `observer.js`, see below); 0 = off |
| Camera Zoom When It Moves | 3400 | when the bridge moves to a planet it centres the view and zooms out this far (5-3400); 0 = leave the zoom alone |

### Camera

So a viewer sees what matters, the mod moves the game's camera with the same calls as clicking a
notification. Each move has a priority: Claude pointing it (`view`) holds ~20 s, an order ~4 s,
a close look (`get_planet`, `get_buildables`, `get_hacks`) ~3 s, an auto-director shot ~10 s
(sooner if a much bigger fight starts). A fleet Claude sends is followed hop by hop until it
arrives; on a trip of two or more hops it's followed on the galaxy map, and the camera drops into
the destination when it gets there (setting "Follow Long Trips On The Galaxy Map"). When there's
no fight or wave to show, the auto-director opens the galaxy map over your territory for ~10 s,
at most every 90 s ("Galaxy Overview Every (s)", 0 = never); any planet shot closes it again.
The auto-director only considers planets you can see right now. If you switch planets or open or
close the galaxy map yourself, it backs off. Camera moves are logged in `bridge.log`.

### Claude's orders in the message log

Every order Claude gives appears in the game's message log (bottom left, and the log window) as
"Claude: sending Classic Fleet to Bal (33 ships, 1 hop)", "Claude: hacking Sabotage on Warp Gate at Bal",
and so on. So do orders the game refused, with the reason, and why an `advance` stopped early.
Click a line to jump to its planet. Tech unlocks already show as the game's own "Unlocked …" line.
Setting: "Show Claude's Orders In The Message Log".

### Balance-of-power overlay (for viewers)

![The overlay, with sample data](docs/balance-overlay.png)

*Sample data.*

While a game runs, the mod writes `PlayerData/LLMBridge/balance.html` and, every 2 s,
`observer.js` next to it. In OBS add a **Browser** source, tick **Local file**, pick
`balance.html` and set it to 560 × 420. It shows:

- **True military strength:** each side's total (you and friendly factions against everything hostile
  to you), from the game's own per-planet strength counts, plus planets owned.
- **What Claude can see:** on the same scale, Claude's forces, the enemy strength Claude has been shown
  (explored planets, frozen as last seen when out of sight), and hatched, the part it hasn't seen.
- **Claude's share of all strength** over the game: the true share and the share as Claude sees it.
- The biggest factions, AIP, game time, and a banner when the game ends.

These numbers ignore fog of war, so they are for viewers only. They never go over the socket or into any
MCP tool. If Claude can run shell commands (Claude Code), tell it not to read files in `PlayerData`.
Options go in the URL (use the Browser source's URL field with a `file:///` path, or a browser):
`?us=Claude&them=AI` (side names), `?compact` (bars only, about 220 px tall), `?bg=0` (no panel
background), `?scale=1.25`.

## Connecting Claude (MCP server)

The MCP server runs where your MCP client runs and talks to the mod over
`127.0.0.1:39871`. It speaks MCP over stdio only and opens no listening port of its own.
To run it in WSL, WSL needs mirrored networking (`networkingMode=mirrored` in `.wslconfig`)
to reach the game's localhost.

```bash
cd mcp-server && npm install && npm run build && cd ..
```

**Claude Code, in this folder:** `.mcp.json` already registers it as `aiwar2`; start `claude`
here and approve the server when asked. Check with `/mcp`.

**Claude Code, from anywhere:**

```bash
claude mcp add --scope user aiwar2 -- node /path/to/aiwar2-llm-bridge/mcp-server/dist/index.js
```

**Claude Desktop (Windows):** the server also runs on Windows Node (20 or newer), since it only
needs `127.0.0.1`. Build it there and add to `claude_desktop_config.json`:
`"aiwar2": {"command": "node", "args": ["C:\\path\\to\\mcp-server\\dist\\index.js"]}`.

Environment: `LLMBRIDGE_PORT` (default 39871), `LLMBRIDGE_LOG_DIR` (default `logs/` in this repo).

**Tools:** `get_status`, `get_map`, `get_game_state`, `get_planet_detail`, `get_fleet`, `get_buildables`,
`get_hacks`, `get_techs` (reads); `pause`, `unpause`, `advance`, `set_speed`, `move_fleet`,
`stop_fleet`, `set_fleet_mode`, `attack`, `set_planet_flag`, `build`, `scrap`, `hack`, `unlock_tech` (orders); `view` (camera); `say` (Claude's comments in the game chat, when the plan changes or after big moments); `report` (a plan report every ~10 game minutes: galaxy map on screen, plan in the chat; `advance` replies carry a `reminder` when one is due); `batch` (up to 20 of the others in one call, each result or error listed; not `advance`). They map one-to-one onto the protocol
ops below. The server also sends Claude a short briefing (fog of war, strength units, AIP, the
pause / order / advance rhythm, and that taking an AI planet needs `try_to_capture` or an attack order).

### Activity log (for humans and stream overlays)

Every state read and order is logged to `logs/`:

| File | |
|---|---|
| `activity-YYYY-MM-DD.log` | one readable line per call, appended |
| `activity-YYYY-MM-DD.jsonl` | the same events with full arguments and the game's reply |
| `overlay.txt` | the last 8 readable lines, rewritten after each call: point an OBS *Text (GDI+)* source at it with "Read from file" |

```
18:52:33  READ   looked at Bal (permanently_watched): Natural Objects 1, AI Sentinels 3.7, Nanocaust 5.9  [4.8 ms, t=0:24]
18:52:33  ORDER  build Engineer at Ahnit (Ahnit Cmd)  REFUSED cannot_build: Engineer: FactionDoesNotHaveEnoughCap
18:52:33  ORDER  stopped Classic Fleet at Ahnit  [292.8 ms, t=0:24]
```

Times are local; `t=` is game time. Planet and fleet names come from the last `get_game_state`.
The mod keeps its own log of orders and refusals in `PlayerData/LLMBridge/bridge.log`.

## Protocol

Newline-delimited JSON over `127.0.0.1:39871`. Every request gets one reply line with the same
`id`. Up to 4 connections; many requests can be sent on one connection.

```jsonc
→ {"id": 1, "op": "get_planet", "planet": "Bal"}
← {"id": 1, "ok": true, "op": "get_planet", "result": {...}, "game_second": 412, "ms": 0.3}
← {"id": 2, "ok": false, "op": "get_planet", "error": {"code": "unknown_planet", "message": "no planet named 'Ball'"}}
```

| op | args | returns |
|---|---|---|
| `ping` | | `{pong, version}` |
| `status` | | in game?, paused, game second, `game_over` (`won` / `lost`) once the game has ended, snapshot file. Works from the main menu. |
| `get_state` | | the compact overview (below), plus `ai_kings` (hostile king units, i.e. AI Overlords: planet, `heading` (the next planet it's flying to), hp/shield, `invulnerable`, `state` while visible; `last_seen_planet` / `last_seen` otherwise; never-seen ones aren't listed) and `game_over` once the game has ended. Planets carry `ai_home` / `ai_bastion` |
| `get_map` | | static facts, sent once: every planet as `[i, name, [links]]`, and the factions (index, name, type, stance) |
| `get_planet` | `planet`: index or name, optional `full` | visible units grouped by faction, type and mark, plus hacking/science left. Units still self-building are counted as `building` and add no strength yet. Friendly/neutral factions that aren't claimable are summarised (`unit_count`, `types`, `top` 4 types with marks merged) unless `full` is true. `my_station: "remains"` + `rebuild` when your destroyed command station is waiting to rebuild. Your flags show as `try_to_capture` / `avoid` when on. With claimable units, `claiming` says whether the game is claiming them (`automatic`) or what blocks it (`planet_not_yours`, `ai_units_block_claiming`), and each has its `wait_s`; hostile units your ships won't shoot unprompted have `target`: `needs_try_to_capture`, `attack_order_only` or `never`. Strength is full-health strength; `hp` (percent of the group's hull) appears on any damaged group, `shield` on a lone enemy unit. `contents` is the strength of ships stored inside (AI guard post reinforcements, transported ships), counted in the faction total as the planet summary counts it. Enemy lines also get `ids` for lone ships (≤3) and kings, `king`, `invulnerable` (what grants it, region and how many are left, as the unit tooltip says), `state` (a state of matter such as Solo-Phase, and whether it can be targeted), `phase_rule` (an Overlord's Solo-Phase rule on AI homeworlds and bastions), `warp_point`, `aip_on_death` (negative for Data Centers: killing one lowers AIP). Your own units that cost AIP if destroyed (a claimed Major Data Center) carry `aip_if_lost` |
| `get_fleet` | `fleet`: id or name | the fleet header (as in `get_state`) plus its lines: type, mark, count, cap. The header has `flagship_hp` when damaged, `fleet_behavior` when the game runs the fleet (warden / hunter), `mode` (`pursuit`, `attack_move`, or `mixed: …` counts) and `ships_not_with_flagship` (on another planet, or heading somewhere the flagship isn't) |
| `snapshot_now` | | writes `state.json` now |
| `get_buildables` | optional `planet` | without a planet: only lines that can still be built, grouped by type, each with `at`: `[planet, built, cap, fleet]` per planet where it can go (command stations: `[planet]`), plus `planet_names` and `fleets`. With one: what the planet's build menu offers you: `fleets` (id → name) once, then items: type, mark, metal each, fleet id, built/cap, `can_build` + `reason`, and per unit `per_s` (resources made per second, negative = consumed), `energy_use`, `desc` (first sentence of the game's description). Command stations' science/hacking `per_s` comes with a `per_s_note`: it is extracted from that planet's pool and stops when it's empty |
| `get_hacks` | `planet` | hacks the sidebar offers there: `hack_id`, name with the target filled in, `desc` (the tooltip's description) and `detail` (its dynamic part, e.g. who an Outguard beacon contacts and for how much AIP), target id, hacking cost (or per second), duration, `aip_on_completion` (scaled by the galaxy's AIP multiplier), `can_hack` + `reason`; plus your hacks running against that planet (from any hacker) with progress. Target-menu hacks (Sabotage) are listed once per target; ship-line grant hacks have `needs_choice` and `choices` (ship line, ships, strength, `aip_on_completion`, `can`) for `default_hacker`; menu hacks' choices carry the menu label (`info`) and the item's tooltip (`desc`) |
| `get_techs` | `all`: include maxed techs and techs that help none of your fleets | `tech_id`, name, level, science cost, `can_unlock` + `reason`, `helps` (your ship lines it improves, `"name xN (mkM)"`); maxed techs show `maxed` instead of a cost |

Commands (all go through the game's own command queue, the same payloads its UI sends):

| op | args | does |
|---|---|---|
| `pause` / `unpause` | | |
| `advance` | `seconds` (1-600), optional `wake` (default true) | unpauses, runs up to that many game seconds, pauses again. With `wake` it stops at the end of the first game second something happened: all of a fleet's ships arrived (or stopped), a fleet was lost, a hack Claude started ended (not the game's own), a planet was explored, a planet changed hands (`lost: X` with the remains' rebuild note, `recovered: X`, `now yours: X`, `AI command station destroyed: X`, or `owner changed: X (now …)`), `enemies at X (Relentless AI Wave 8.9, …)` (mobile threat of at least 1 strength where you have units, and at least a fifth of your and your allies' strength there or 50+; not on a planet a fleet of yours is heading to; once per fight, again only after 30 quiet seconds), hostile threat of 10+ massing on a visible planet next to yours at half or more of that planet's defence (again only after 90 quiet seconds), `hostile stack moving: …` (10+ visible hostile strength on a watched planet flying to one of your planets; only the next hop, which the player sees, never the final destination; again only after 60 quiet seconds), `flagship crippled: X at P`, a new wave warning (`new wave warning: reconquest wave 12.4 at Windsor in 90 s (from Tyr-Mirith)`), a hostile king destroyed (`DESTROYED: AI Overlord at Trill`) or appearing, a faction defeated, `GAME OVER: YOU WON` / `YOU LOST`, `attack dropped: …` (no ship is carrying out an `attack` Claude ordered while the target lives; one the game drops within 30 s is first re-issued, up to twice, with a quiet `attack re-issued` note). Quiet notes that don't wake it: `wave launched at X`, `wave to X cancelled before launch` (its source died), fleet modes put back, `attack re-issued`, `flagship repaired`, metal at 90%+ of storage (at most every 5 game minutes), AIP changes (a death where you had no ships says another faction made the kill). Threat events name your units there that cost AIP if they die. `hack ended` events use the hack's display name and planet, and say `interrupted at N%` (hacker destroyed or crippled) when it didn't finish. AIP changes are listed with the game's own reason from its AIP history (`+20 AIP From Death Of AI Command Station at Bal (now 30)`) but don't wake it. Events from the last moments before the pause are included too. Replies `{from, to, woke_early, events, changes}`; `changes` holds every `get_state` piece that changed (resources, aip, threat, waves, factions, fleets + `fleets_gone`, planets) in the same shapes |
| `set_speed` | `offset` (0 = normal; range in the reply) | game speed |
| `move_fleet` | `fleet`, `planet`, optional `together` (default false) | sends every ship of the fleet that can move, pathing through wormholes, each at full speed; with `together` they form one speed group (the game's group move) and travel at the slowest ship's speed. That can stall while ships are fighting, and attacks given soon after such a move were often dropped, so it's off by default. Ships already at `planet` but heading away are told to stay (`kept_at_target` in the reply). Ships orders can't reach are counted in `left_out` by reason (e.g. `crippled`); a flagship still being claimed, built or crippled is refused when it's the only ship, otherwise noted |
| `set_fleet_mode` | `fleet`, `mode` (`normal` / `pursuit` / `attack_move`) | the game's behaviour toggles for the fleet's ships: normal holds position and shoots what comes in range; pursuit chases anything allowed on the planet (with `try_to_capture`, the AI command station and warp gate too); attack-move engages what's in range while moving. The mode sticks: ships that later leave it (the game builds replacements in pursuit) are switched back, with a quiet note in `advance` |
| `stop_fleet` | `fleet` | cancels the fleet's move orders (ships in transit stop where they are) |
| `attack` | `fleet`, `target` (unit id) | every movable ship attacks that unit; ships elsewhere get a path there with the attack queued after it (the game's own planet-order redirect). A direct order also works on units that need `try_to_capture` or are manual-target only |
| `set_planet_flag` | `planet`, `flag` (`try_to_capture` / `do_not_path_through`), `on` | the planet menu's per-planet toggles; read back to verify. `try_to_capture` makes an AI command station and warp gate allowed targets, but ships in normal mode only shoot what comes in range: put the fleet in pursuit mode, or use `attack` |
| `build` | `planet`, `type` (`type_id` or name), optional `fleet` | fills that fleet line up to its cap at the planet (the game picks positions, like double-clicking the build button), or places a command station (needs a mobile fleet flagship of yours there; the refusal says when it's missing, or when your old station's remains are rebuilding) |
| `scrap` | `planet`, `type`, optional `n`, `confirm` | scraps your units of that type there (all or n; stacks go whole), like the game's scrap key. Refuses what the game refuses (flagships, battlestations, home command station); another command station needs `confirm: true` |
| `hack` | `planet`, `hack`, optional `target` (entity id), `choice` (ship line for grant hacks), `hacker` (fleet id or name) | starts the hack; by default with the hacker the game would pick |
| `unlock_tech` | `tech` | one level of a tech |
| `view` | `planet`, or `fleet` (follow it), and/or `galaxy_map` (bool), `zoom` (5-3400, this shot only); optional `why`; none = back to the auto-director | points the camera |
| `say` | `text` (≤400 chars, one paragraph; `<`/`>` are replaced), optional `planet` (makes the line clickable) | posts it in the message log as "Claude (thinking): …" and logs it as a `SAY` line in the activity log and overlay. Replies `{posted, chars}` |
| `report` | `text` (lines separated by newlines; up to 8 lines of 300 chars), optional `title` (default `plan at mm:ss`) | Claude's plan report: opens the galaxy map centred on your territory and holds it ~30 s (orders and the auto-director wait), then posts "Claude's plan at mm:ss" and one chat line per point. Logged as a `SAY` line. The MCP server's `advance` adds a `reminder` 10 game minutes after the last report |
| `camera` | | where the camera is and why |

A command is checked first (the reply is an error with a reason if the game would refuse it),
then queued. The reply waits until the effect shows in the game (destination set, units placed,
hack running, level up), at most 3 s (8 s for `build`), and says `"verified": true`; `false` plus a `note` means it
was queued but nothing changed yet. Of the hacks that need a submenu choice, target menus (Sabotage),
ship-line grants and the game's generic item menus (contacting Outguard or a beacon faction, and any
hack built the same way) are supported; picking a planet, a necropolis or an Apkallu structure isn't yet.
`build` waits until the game stops placing units (up to 8 s) and reports how many it placed.
Claiming neutral units needs no command: the game claims them by metal flow once the planet is yours
and no AI unit there blocks it. Commands are applied while the game is paused too. Every command and every refusal goes to `bridge.log`.

Error codes: `bad_json`, `bad_request`, `unknown_op`, `missing_argument`, `bad_argument`,
`not_in_game`, `not_now`, `busy`, `unknown_planet`, `unknown_fleet`, `unknown_tech`,
`already_there`, `cannot_move`, `no_path`, `not_buildable`, `cannot_build`, `not_hackable`,
`cannot_hack`, `cannot_unlock`, `cannot_scrap`, `not_found`, `confirm_needed`, `no_target`, `bad_target`, `ambiguous`, `too_many_clients`, `line_too_long`,
`internal_error`.

### `get_state`

About 3 KB for an 80-planet galaxy early on (links of unexplored planets and the factions are in `get_map`); under 1 ms on the game's main thread.

To save tokens, fields that would be false, zero or empty are left out, and `type_id` appears only when it isn't the
display name without spaces (orders accept either).

- `time`: `game_second`, `paused`, `speed_offset` (0 = default speed)
- `me`: your faction index and name
- `resources`: metal (stored, storage, income/spend per second), energy (net, produced, used), science, `science_income_per_s`, `science_left_to_extract` (what's left in the pools of the planets being extracted), hacking, `hacking_income_per_s`, `hacking_committed` (what running hacks cost when they finish)
- `aip`: current, total, floor, reduction
- `threat`: the top bar's Threat counter, plus `in_sight` (`[planet, threat]` on planets you can see now) and `out_of_sight` (the rest)
- `waves`: incoming AI waves you've been warned about: target planet, launch countdown, strength
- `fleets`: your fleets: id, name, kind, planet, destination, flagship id, strength; `mode` when not normal, `ships_not_with_flagship` while a mobile fleet is spread out, `flagship_state: "remains"` + `rebuild` for a destroyed command station
- `planets`: explored planets: `i`, `name`, `links`, `intel`, `owner` (faction index), `mark` (AI planets),
  `last_seen` (game second, when the data is old), `mine` / `allied` / `enemy` strengths, `capture_aip`,
  `try_to_capture` / `avoid` when those flags are on, `my_station: "remains"` + `rebuild` while your destroyed command station waits to rebuild
- `unexplored`: `[i, name]` pairs

Strengths are divided by 1000, like the game displays them.

### Fog of war

Only what the player could see in the game's UI:
- Every planet's name, position and links are on the galaxy map. Owner, mark and strength
  appear once a planet is explored (`intel` other than `unexplored`).
- Explored planets out of sight are reported as they were when last seen (`last_seen`, enemy `stale`):
  owner, strengths, capture AIP and the unit list are frozen when vision is lost. The game's own planet
  tooltip keeps counting remembered units at their current strength; the bridge doesn't. With the galaxy
  setting Minimal Fog of War everything stays live, as the game shows it.
- Units are listed only if the game says the player can see them. Hostile cloaked ships
  appear only as a `cloaked` count and strength, like the planet sidebar shows them.
- Waves appear only once the game is warning you about them.
- Capturable units (owned by Natural Objects) carry `claimable`: metal still needed, AIP cost,
  and a wait time if there is one. The game claims them automatically once you have ships
  there and no enemies.

## Troubleshooting

- **`could not listen ... Only one usage of each socket address` in bridge.log while nothing
  else uses the port:** with WSL's mirrored networking, Windows reserves WSL's Linux port range
  (`cat /proc/sys/net/ipv4/ip_local_port_range`, often 44620–48715). Use a port outside it and
  below 49152.
- **Nothing in bridge.log:** the mod isn't loaded. Check it's enabled in the mod list. The
  game's log `PlayerData/ArcenDebugLog.txt` lists enabled mods (`Mods: LLMBridge`).
- **Single player only:** in multiplayer every request returns `not_in_game`.

## How it works

- The mod registers several code hooks plus a world-info class. The first one that runs on
  Unity's main thread creates a GameObject (in practice `LoadExternalData` at startup).
  Its `Update()` runs every frame, paused or not, and is the only code that reads the game.
- The socket threads never touch game state: they queue request lines and send replies.
- Reads copy the game's own UI logic (planet tooltip, ships sidebar, resource bar, wave
  warnings), so the numbers match what the game shows.
- Nothing is written into save files.

## License

MIT, see [LICENSE](LICENSE). AI War 2 is © Arcen Games; this mod is unofficial and not affiliated with them.
