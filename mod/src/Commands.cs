using System;
using Arcen.AIW2.Core;
using Arcen.AIW2.External;
using Arcen.Universal;
using SCG = System.Collections.Generic;

namespace LLMBridge
{
    /// <summary>
    /// A response that waits for the game to act on a queued command. BridgeBehaviour checks
    /// Done every frame (main thread) and answers when it's true or the timeout passes.
    /// </summary>
    public sealed class Deferred
    {
        public Func<bool> Done;
        /// <summary>Writes the result object. The bool is true when the timeout passed first.</summary>
        public Action<JsonWriter, bool> Write;
        public float TimeoutSeconds = 3f;
        /// <summary>Called (once) when the request is dropped, e.g. the client went away.</summary>
        public Action OnAbandon;
    }

    /// <summary>
    /// Player commands. Everything goes through the game's own command queue
    /// (World_AIW2.QueueGameCommand) with the same payloads the UI builds, so the game
    /// validates and applies them exactly as if the player had clicked.
    /// All methods run on the main thread.
    /// </summary>
    public static class Commands
    {
        private const GameCommandSource Source = GameCommandSource.IsLiterallyFromDirectClickOfLocalPlayer;
        private const string PathRequester = "LLMBridge";

        private static Faction Me => StateExporter.Me;
        private static Faction QueueAs => World_AIW2.Instance.GetLocalPlayerFactionOrNaturalObjectsNeverNull();

        private static void Queue( GameCommand cmd ) => World_AIW2.Instance.QueueGameCommand( QueueAs, cmd, true );
        private static void Queue( Faction f, GameCommand cmd ) => World_AIW2.Instance.QueueGameCommand( f, cmd, true );

        private static GameCommand Create( BaseGameCommand.Code code ) =>
            GameCommand.Create( BaseGameCommand.CommandsByCode[code], Source );

        private static string Name( GameEntityTypeData t ) => StateExporter.Clean( t.DisplayName );

        private static bool Matches( string want, string internalName, string displayName )
        {
            if ( string.IsNullOrEmpty( want ) ) return false;
            return string.Equals( want, internalName, StringComparison.OrdinalIgnoreCase ) ||
                   string.Equals( want, StateExporter.Clean( displayName ), StringComparison.OrdinalIgnoreCase );
        }

        private static void RequireLive()
        {
            if ( World_AIW2.Instance.IsOutsideOfNormalGameplay )
                throw new BridgeError( "not_now", "the game is not in normal gameplay (e.g. game over or loading)" );
        }

        // ================================================================ time

        public static Deferred Pause( bool pause )
        {
            bool already = World.Instance.IsPaused == pause;
            if ( !already )
            {
                Queue( Create( pause ? BaseGameCommand.Code.PauseOnly : BaseGameCommand.Code.UnpauseOnly ) );
                BridgeBehaviour.Log( "cmd " + ( pause ? "pause" : "unpause" ) );
            }
            return new Deferred
            {
                Done = () => World.Instance.IsPaused == pause,
                Write = ( w, timedOut ) => w.BeginObject()
                    .Prop( "paused", World.Instance.IsPaused )
                    .Prop( "changed", !already )
                    .Prop( "verified", !timedOut )
                    .EndObject(),
            };
        }

        private static bool advanceRunning;

        /// <summary>Hackers running a hack Claude started (advance reports only those ending).</summary>
        private static readonly SCG.HashSet<int> ClaudeHackers = new SCG.HashSet<int>();
        /// <summary>Planet -> last game second it was contested; "enemies at" fires again only after this many quiet seconds.</summary>
        private static readonly SCG.Dictionary<int, int> ContestedAt = new SCG.Dictionary<int, int>();
        private const int ContestedQuietSeconds = 30;
        /// <summary>Planet -> last game second hostile threat was massing there next to a planet of yours.</summary>
        private static readonly SCG.Dictionary<int, int> GatheringAt = new SCG.Dictionary<int, int>();
        private static readonly SCG.Dictionary<string, string> WaveTexts = new SCG.Dictionary<string, string>(); // wave key -> warning text, built once
        private const int GatheringQuietSeconds = 90;
        /// <summary>"from>to" -> last game second a visible hostile stack was seen moving toward a planet of yours.</summary>
        private static readonly SCG.Dictionary<string, int> MovingAt = new SCG.Dictionary<string, int>();
        private const int MovingQuietSeconds = 60;
        /// <summary>Planet -> your units there that cost AIP if they die ("Major Data Center +90 AIP"), refreshed every 10 s.</summary>
        private static readonly SCG.Dictionary<int, string> AipRisk = new SCG.Dictionary<int, string>();
        private static int aipRiskAt = -1000, metalNoteAt = -1000;
        private const int MetalNoteEverySeconds = 300;
        /// <summary>Wave key -> (target, launch second), to tell a launched wave from a cancelled one when it leaves the list.</summary>
        private static readonly SCG.Dictionary<string, SCG.KeyValuePair<string, int>> WaveMeta = new SCG.Dictionary<string, SCG.KeyValuePair<string, int>>();
        /// <summary>Fleet -> the mode Claude set; ships that drift out of it (rebuilt ships come in pursuit) are put back.</summary>
        private static readonly SCG.Dictionary<int, EntityBehaviorType> DesiredMode = new SCG.Dictionary<int, EntityBehaviorType>();
        private static readonly SCG.Dictionary<int, int> ModeFixedAt = new SCG.Dictionary<int, int>();
        /// <summary>Fleet -> the attack Claude ordered, until the target dies or Claude gives the fleet another order.</summary>
        private sealed class AttackOrder { public int Target; public string Fleet, TargetName, Planet; public int IssuedAt, Retries, DroppedAt = -1; }
        private static readonly SCG.Dictionary<int, AttackOrder> ClaudeAttacks = new SCG.Dictionary<int, AttackOrder>();
        /// <summary>Notes from the per-second watch that aren't changes between two takes (mode put back, attack dropped).</summary>
        private static readonly SCG.List<Ev> WatchNotes = new SCG.List<Ev>();
        /// <summary>Planets that have been yours this session (so getting one back reads "recovered").</summary>
        private static readonly SCG.HashSet<int> EverMine = new SCG.HashSet<int>();
        private static World eventsFor;

        /// <summary>An advance event; only waking ones stop the advance early.</summary>
        public struct Ev { public string Text; public bool Wakes; }

        /// <summary>Cheap per-second facts advance watches to wake early (no JSON).</summary>
        private sealed class Watch
        {
            public readonly SCG.Dictionary<int, int> FleetDest = new SCG.Dictionary<int, int>();   // fleet -> where its ships are heading, -1 = none moving
            public readonly SCG.Dictionary<int, string> Hacks = new SCG.Dictionary<int, string>(); // hacker -> hack
            public readonly SCG.Dictionary<int, int> Owner = new SCG.Dictionary<int, int>();       // explored planet -> controlling faction
            public readonly SCG.HashSet<int> Contested = new SCG.HashSet<int>();                    // planets with my units facing a real hostile threat
            public readonly SCG.Dictionary<int, string> Gathering = new SCG.Dictionary<int, string>(); // planet -> "threat X at P next to Q"
            public readonly SCG.HashSet<int> Remains = new SCG.HashSet<int>();                      // planets with my command station's remains
            public readonly SCG.Dictionary<string, string> Waves = new SCG.Dictionary<string, string>(); // wave key -> readable warning
            public int AipRecords;
            public string Outcome;
            public readonly SCG.Dictionary<int, string> Kings = new SCG.Dictionary<int, string>();   // visible hostile king -> "Type at Planet"
            public readonly SCG.HashSet<int> KingsAlive = new SCG.HashSet<int>();                    // every hostile king still alive
            public readonly SCG.HashSet<int> Defeated = new SCG.HashSet<int>();                      // hostile factions defeated
            public readonly SCG.Dictionary<int, int[]> HackProgress = new SCG.Dictionary<int, int[]>(); // hacker -> {done s, total s}
            public readonly SCG.Dictionary<int, string> Crippled = new SCG.Dictionary<int, string>();  // mobile fleet with a crippled flagship -> "Name at Planet"
            public readonly SCG.Dictionary<string, string> Moving = new SCG.Dictionary<string, string>(); // "from>to" -> readable warning

            public static Watch Take( Faction me )
            {
                var x = new Watch();
                World_AIW2 world = World_AIW2.Instance;
                if ( eventsFor != World.Instance ) { eventsFor = World.Instance; EverMine.Clear(); ContestedAt.Clear(); GatheringAt.Clear(); ClaudeHackers.Clear(); WaveTexts.Clear(); WaveMeta.Clear(); DesiredMode.Clear(); ModeFixedAt.Clear(); ClaudeAttacks.Clear(); WatchNotes.Clear(); MovingAt.Clear(); AipRisk.Clear(); aipRiskAt = -1000; metalNoteAt = -1000; }
                bool minimalFog = AIWar2GalaxySettingQuickAccess.GalaxyMinimalFogOfWar;
                var heading = new SCG.HashSet<int>(); // planets a fleet of mine is on its way to
                foreach ( Fleet fleet in world.Fleets( me, FleetStatus.CenterpieceMustLive ) )
                {
                    if ( !StateExporter.IsListedFleet( fleet ) ) continue;
                    GameEntity_Squad c = fleet.Centerpiece.GetSquad();
                    if ( c == null ) continue;
                    if ( fleet.Category != FleetCategory.PlayerPlanetaryCommand && fleet.Category != FleetCategory.PlayerCustomCity &&
                         c.GetIsCrippled() && c.Planet != null )
                        x.Crippled[fleet.FleetID] = StateExporter.Clean( fleet.GetName() ) + " at " + c.Planet.Name;
                    // a fleet has arrived when all its ships have, not just the flagship
                    int dest = -1;
                    Planet fd = c.GetDestinationPlanet();
                    if ( fd != null && fd != c.Planet ) dest = fd.Index;
                    foreach ( GameEntity_Squad sq in MovableShips( fleet, me ) )
                    {
                        Planet d = sq.GetDestinationPlanet();
                        if ( d == null || d == sq.Planet ) continue;
                        if ( dest < 0 ) dest = d.Index;
                        heading.Add( d.Index );
                    }
                    x.FleetDest[fleet.FleetID] = dest;
                    if ( dest >= 0 ) heading.Add( dest );
                    if ( fleet.Category == FleetCategory.PlayerPlanetaryCommand && c.SecondsSpentAsRemains >= 0 && c.Planet != null ) x.Remains.Add( c.Planet.Index );
                    // only hacks Claude started; the game runs some on its own (e.g. the home station's exploration hack)
                    if ( c.ActiveHack != null && ClaudeHackers.Contains( c.PrimaryKeyID ) )
                    {
                        GameEntity_Squad ht = world.GetEntityByID_Squad( c.ActiveHack_Target );
                        Planet hp = world.GetPlanetByIndex( (short)c.ActiveHack_Planet );
                        x.Hacks[c.PrimaryKeyID] = StateExporter.Clean( c.ActiveHack.GetDisplayName( ht?.TypeData, false ) ) + ( hp != null ? " at " + hp.Name : "" );
                        int total = 0;
                        try { if ( hp != null ) total = c.ActiveHack.GetEffectiveHackDuration( ht, hp ); } catch { }
                        x.HackProgress[c.PrimaryKeyID] = new[] { (int)c.ActiveHack_DurationThusFar, total };
                    }
                }
                RefreshAipRisk( me, world.GameSecond );
                var mineTotal = new SCG.Dictionary<int, int>();
                var threatAt = new SCG.Dictionary<int, int>();
                foreach ( Planet p in world.Planets( false ) )
                {
                    if ( !StateExporter.Explored( p ) ) continue;
                    int owner = p.GetControllingFaction()?.FactionIndex ?? -1;
                    x.Owner[p.Index] = owner;
                    if ( owner == me.FactionIndex ) EverMine.Add( p.Index );
                    // the same fog-respecting numbers get_state shows
                    Window_InGameHoverPlanetInfo.GetPlanetFactionalData( p,
                        out int threat, out int guard, out int myTotal, out int _, out int myAlliedTotal, out int _,
                        out Faction _, out Faction _, out Faction _, minimalFog );
                    if ( owner == me.FactionIndex ) mineTotal[p.Index] = myAlliedTotal;
                    if ( StateExporter.Watched( p ) && threat > 0 ) threatAt[p.Index] = threat;
                    // a real fight: mobile threat of at least 1 strength where you have units, that is a fifth of
                    // what you and your allies have there or 50+ strength; not where a fleet of yours is already
                    // heading (its arrival is the event)
                    if ( myTotal > 0 && threat >= 1000 && ( threat * 5 >= myAlliedTotal || threat >= 50000 ) && !heading.Contains( p.Index ) )
                        x.Contested.Add( p.Index );
                }
                // hostile threat massing next to a planet of yours, at least 10 strength and half of what defends it
                foreach ( var kv in threatAt )
                {
                    if ( mineTotal.ContainsKey( kv.Key ) || kv.Value < 10000 ) continue;
                    Planet p = world.GetPlanetByIndex( (short)kv.Key );
                    foreach ( Planet n in p.LinkedNeighbors( false ) )
                        if ( mineTotal.TryGetValue( n.Index, out int defence ) && kv.Value * 2 >= defence )
                        {
                            x.Gathering[kv.Key] = "threat " + StateExporter.Str( kv.Value ) + " at " + p.Name + WhoAttacks( kv.Key, me ) + ", next to your " + n.Name +
                                " (" + StateExporter.Str( defence ) + " there" + AipRiskNote( n.Index ) + ")";
                            break;
                        }
                }
                // a visible hostile stack flying toward a planet of yours: only its next hop, which the player sees it head for
                foreach ( var kv in threatAt )
                {
                    if ( kv.Value < 10000 ) continue;
                    Planet p = world.GetPlanetByIndex( (short)kv.Key );
                    int total = 0;
                    var toward = new SCG.Dictionary<int, int>();
                    foreach ( GameEntity_Squad sq in p.Squads() )
                    {
                        if ( sq == null || sq.TypeData == null || !sq.TypeData.IsMobile ) continue;
                        if ( sq.HasBeenRemovedFromSim || sq.SecondsSpentAsRemains >= 0 || !sq.GetShouldBeVisibleBasedOnPlanetIntel() ) continue;
                        Faction sf = sq.GetFactionOrNull_Safe();
                        if ( sf == null || sf == me || !sf.GetIsHostileTowards( me ) ) continue;
                        if ( sq.GetCurrentCloakingPoints() > 0 && !sf.GetIsFriendlyToLocalFaction() ) continue;
                        int str = sq.GetStrengthOfSelfAndContents();
                        total += str;
                        short hop = sq.CalculateNextHopPlanetIndex_Safe();
                        if ( hop >= 0 && hop != p.Index ) toward[hop] = ( toward.TryGetValue( hop, out int t0 ) ? t0 : 0 ) + str;
                    }
                    foreach ( var tw in toward )
                    {
                        if ( tw.Value < 10000 || tw.Value * 3 < total ) continue;
                        if ( !mineTotal.ContainsKey( tw.Key ) ) continue; // only toward planets of yours
                        x.Moving[kv.Key + ">" + tw.Key] = "hostile stack moving: " + StateExporter.Str( tw.Value ) + " strength leaving " + p.Name +
                            WhoAttacks( kv.Key, me ) + " toward your " + PlanetName( tw.Key ) +
                            " (" + StateExporter.Str( mineTotal[tw.Key] ) + " there" + AipRiskNote( tw.Key ) + ")";
                    }
                }
                foreach ( PlannedWave wave in WaveUtils.KnownWavesAgainstHumanWorlds )
                {
                    string key = wave.SendingFactionIndex + ":" + wave.targetPlanetIdx + ":" + wave.gameTimeInSecondsForLaunchWave;
                    if ( x.Waves.ContainsKey( key ) ) continue;
                    if ( !WaveTexts.TryGetValue( key, out string text ) )
                    {
                        WaveTexts[key] = text = WaveText( wave );
                        WaveMeta[key] = new SCG.KeyValuePair<string, int>( PlanetName( wave.targetPlanetIdx ), wave.gameTimeInSecondsForLaunchWave );
                    }
                    x.Waves[key] = text;
                }
                x.AipRecords = GlobalAIWorldBaseInfo.Instance?.AIPChangeHistory.Count ?? 0;
                x.Outcome = StateExporter.Outcome();
                foreach ( GameEntity_Squad k in world.Squads( EntityRollupType.KingUnitsOnly ) )
                {
                    if ( k == null || k.TypeData == null || k.HasBeenRemovedFromSim || k.GetHasBeenDestroyed() ) continue;
                    Faction kf = k.GetFactionOrNull_Safe();
                    if ( kf == null || kf == me || !kf.GetIsHostileTowards( me ) ) continue;
                    x.KingsAlive.Add( k.PrimaryKeyID );
                    if ( k.Planet != null && k.GetShouldBeVisibleBasedOnPlanetIntel() )
                        x.Kings[k.PrimaryKeyID] = StateExporter.Clean( k.TypeData.DisplayName ) + " at " + k.Planet.Name;
                }
                for ( int i = 0; i < world.Factions.Count; i++ )
                {
                    Faction f = world.Factions[i];
                    if ( f != null && f != me && f.FactionIsDefeated && f.GetIsHostileTowards( me ) ) x.Defeated.Add( f.FactionIndex );
                }
                KeepModes( me, world.GameSecond );
                WatchAttacks( me );
                MetalNote( me, world.GameSecond );
                return x;
            }

            /// <summary>"new wave warning: reconquest 12.4 at Windsor in 90 s (from Tyr-Mirith)"; the text is built when first seen.</summary>
            private static string WaveText( PlannedWave wave )
            {
                try
                {
                    Faction from = World_AIW2.Instance.GetFactionByIndex( wave.SendingFactionIndex );
                    string kind = wave.isActuallyACrossPlanetAttack ? "cross-planet attack" : wave.isReconquestWave ? "reconquest wave" :
                        wave.isExogalacticWormholeWave ? "exogalactic wave" : wave.IsAstroTrainWave ? "astro train" : "wave";
                    string str = !wave.isActuallyACrossPlanetAttack && from != null ? " " + StateExporter.Str( wave.CalculateStrengthOfWave( from ) ) : "";
                    int inS = Math.Max( 0, wave.gameTimeInSecondsForLaunchWave - World_AIW2.Instance.GameSecond );
                    string src = !wave.isActuallyACrossPlanetAttack && wave.planetWithWarpGateIdx >= 0 ? " (from " + PlanetName( wave.planetWithWarpGateIdx ) + ")" : "";
                    return "new wave warning: " + kind + str + " at " + PlanetName( wave.targetPlanetIdx ) + " in " + inS + " s" + src;
                }
                catch { return "new wave warning"; }
            }

            /// <summary>Puts ships back into the mode Claude set for their fleet (the game builds replacements in pursuit mode).</summary>
            private static void KeepModes( Faction me, int gs )
            {
                if ( DesiredMode.Count == 0 ) return;
                World_AIW2 world = World_AIW2.Instance;
                var dead = new SCG.List<int>();
                foreach ( var kv in DesiredMode )
                {
                    Fleet fleet = world.GetFleetByID( kv.Key );
                    if ( fleet == null || fleet.Centerpiece.GetSquad() == null ) { dead.Add( kv.Key ); continue; }
                    if ( ModeFixedAt.TryGetValue( kv.Key, out int last ) && gs - last < 5 ) continue;
                    GameCommand cmd = null;
                    foreach ( GameEntity_Squad sq in MovableShips( fleet, me ) )
                    {
                        if ( sq.TypeData.IsMobileOrbiter || sq.TypeData.IsPlanetaryOrbiter || sq.Orders.Behavior == kv.Value ) continue;
                        if ( cmd == null ) cmd = Create( BaseGameCommand.Code.SetBehavior_FromPlayer );
                        cmd.RelatedEntityIDs.Add( sq.PrimaryKeyID );
                    }
                    if ( cmd == null ) continue;
                    cmd.RelatedBools.Add( false );
                    cmd.RelatedMagnitude = (int)kv.Value;
                    int n = cmd.RelatedEntityIDs.Count;
                    Queue( cmd );
                    ModeFixedAt[kv.Key] = gs;
                    string fname = StateExporter.Clean( fleet.GetName() );
                    BridgeBehaviour.Log( "kept mode " + ModeName( kv.Value ) + " for " + n + " ships of " + fname );
                    WatchNotes.Add( new Ev { Text = fname + ": " + n + " ships had left " + ModeName( kv.Value ) + " mode (the game builds replacements in pursuit); put back", Wakes = false } );
                }
                foreach ( int id in dead ) { DesiredMode.Remove( id ); ModeFixedAt.Remove( id ); }
            }

            /// <summary>An attack Claude ordered that no ship is carrying out any more while the target lives.</summary>
            private static void WatchAttacks( Faction me )
            {
                if ( ClaudeAttacks.Count == 0 ) return;
                World_AIW2 world = World_AIW2.Instance;
                var done = new SCG.List<int>();
                foreach ( var kv in ClaudeAttacks )
                {
                    GameEntity_Squad t = world.GetEntityByID_Squad( kv.Value.Target );
                    Fleet fleet = world.GetFleetByID( kv.Key );
                    if ( t == null || t.HasBeenRemovedFromSim || t.ToBeRemovedAtEndOfThisFrame || t.GetHasBeenDestroyed() || t.GetIsRemains() || fleet == null ) { done.Add( kv.Key ); continue; }
                    bool any = false;
                    foreach ( GameEntity_Squad sq in MovableShips( fleet, me ) )
                        if ( sq.Orders.GetTargetOfAnyAttackOrder() == t ) { any = true; break; }
                    if ( any ) { kv.Value.DroppedAt = -1; continue; }
                    int gs = world.GameSecond;
                    if ( gs <= kv.Value.IssuedAt ) continue; // a fresh (re-)order may still be in the command queue
                    // The game drops some attack orders given soon after a fleet arrives (within ~20 s), and the same
                    // order given again sticks. Re-issue it quietly a couple of times before telling Claude.
                    if ( kv.Value.Retries < 2 && gs - kv.Value.IssuedAt <= 30 && StateExporter.Invulnerability( t ) == null &&
                         IssueAttack( fleet, t, me ) > 0 )
                    {
                        kv.Value.Retries++;
                        kv.Value.IssuedAt = gs;
                        BridgeBehaviour.Log( "re-issued attack " + kv.Key + " -> " + kv.Value.Target + " (dropped by the game)" );
                        WatchNotes.Add( new Ev { Text = "attack re-issued: the game dropped " + kv.Value.Fleet + "'s attack on " + kv.Value.TargetName + " at " + kv.Value.Planet + " right away; ordered again", Wakes = false } );
                        continue;
                    }
                    // the target may be dying this very second: report only if it's still standing a game second later
                    if ( kv.Value.DroppedAt < 0 ) { kv.Value.DroppedAt = gs; continue; }
                    if ( gs == kv.Value.DroppedAt ) continue;
                    done.Add( kv.Key );
                    WatchNotes.Add( new Ev { Text = "attack dropped: " + kv.Value.Fleet + " is no longer attacking " + kv.Value.TargetName + " at " + kv.Value.Planet +
                        " (still alive" + ( StateExporter.Invulnerability( t ) != null ? ", and invulnerable" : "" ) + "); order it again if you still want it", Wakes = true } );
                }
                foreach ( int id in done ) ClaudeAttacks.Remove( id );
            }

            /// <summary>Which of your units cost AIP if they die, by planet (a claimed Major Data Center: +90). Every 10 s.</summary>
            private static void RefreshAipRisk( Faction me, int gs )
            {
                if ( gs - aipRiskAt < 10 && gs >= aipRiskAt ) return;
                aipRiskAt = gs;
                AipRisk.Clear();
                try
                {
                    foreach ( GameEntity_Squad s in me.Squads() )
                    {
                        if ( s == null || s.TypeData == null || s.Planet == null || s.SecondsSpentAsRemains >= 0 ) continue;
                        if ( s.TypeData.AIPOnDeath <= 0 || s.TypeData.AIPOnDeathOnlyWhenOwnedByAI ) continue;
                        int aip = s.TypeData.AIPOnDeath * AIWar2GalaxySettingQuickAccess.AIPMultiplier / 100;
                        string text = StateExporter.Clean( s.TypeData.DisplayName ) + " (+" + aip + " AIP if lost)";
                        AipRisk[s.Planet.Index] = AipRisk.TryGetValue( s.Planet.Index, out string prev ) ? prev + ", " + text : text;
                    }
                }
                catch { }
            }

            private static string AipRiskNote( int planet ) => AipRisk.TryGetValue( planet, out string r ) ? "; your " + r + " is there" : "";

            /// <summary>Quiet reminder when metal sits near full storage (at most every 5 game minutes).</summary>
            private static void MetalNote( Faction me, int gs )
            {
                if ( gs - metalNoteAt < MetalNoteEverySeconds && gs >= metalNoteAt ) return;
                long storage = me.MetalStorage, stored = me.StoredMetal.IntValue;
                if ( storage <= 0 || stored * 10 < storage * 9 ) return;
                metalNoteAt = gs;
                WatchNotes.Add( new Ev { Text = "metal at " + ( 100 * stored / storage ) + "% of storage (" + stored + "); get_buildables() with no planet lists every line you can still build", Wakes = false } );
            }

            /// <summary>" (Relentless AI Wave 8.9, AI Sentinels 2.1)": the hostile factions with visible threat there.</summary>
            private static string WhoAttacks( int planetIndex, Faction me )
            {
                try
                {
                    World_AIW2 world = World_AIW2.Instance;
                    Planet p = world.GetPlanetByIndex( (short)planetIndex );
                    if ( p == null ) return "";
                    var parts = new SCG.List<SCG.KeyValuePair<string, int>>();
                    for ( int i = 0; i < world.Factions.Count; i++ )
                    {
                        Faction f = world.Factions[i];
                        if ( f == null || f == me || !f.GetIsHostileTowards( me ) ) continue;
                        PlanetFaction pf = p.GetPlanetFactionForFaction( f );
                        int v = pf?.DataByStance[FactionStance.Self]?.ThreatStrengthVisible ?? 0;
                        if ( v >= 1000 ) parts.Add( new SCG.KeyValuePair<string, int>( StateExporter.Clean( f.GetDisplayName() ), v ) );
                    }
                    if ( parts.Count == 0 ) return "";
                    parts.Sort( ( x, y ) => y.Value.CompareTo( x.Value ) );
                    if ( parts.Count > 3 ) parts.RemoveRange( 3, parts.Count - 3 );
                    return " (" + string.Join( ", ", parts.ConvertAll( kv => kv.Key + " " + StateExporter.Str( kv.Value ).ToString( "0.#", System.Globalization.CultureInfo.InvariantCulture ) ) ) + ")";
                }
                catch { return ""; }
            }

            private static string PlanetName( int i ) => World_AIW2.Instance.GetPlanetByIndex( (short)i )?.Name ?? ( "planet " + i );

            private static FactionType TypeOf( int faction ) =>
                faction < 0 ? FactionType.NaturalObject : ( World_AIW2.Instance.GetFactionByIndex( faction )?.Type ?? FactionType.NaturalObject );

            /// <summary>What happened between two takes, as short readable events.</summary>
            public static SCG.List<Ev> Events( Watch a, Watch b, Faction me )
            {
                var ev = new SCG.List<Ev>();
                void Add( string t, bool wakes = true ) => ev.Add( new Ev { Text = t, Wakes = wakes } );
                World_AIW2 world = World_AIW2.Instance;
                foreach ( var kv in a.FleetDest )
                {
                    Fleet f = world.GetFleetByID( kv.Key );
                    string name = f != null ? StateExporter.Clean( f.GetName() ) : "fleet " + kv.Key;
                    if ( !b.FleetDest.TryGetValue( kv.Key, out int now ) ) { Add( "fleet lost: " + name ); continue; }
                    if ( kv.Value >= 0 && now < 0 )
                    {
                        Planet at = f?.Centerpiece.GetSquad()?.Planet;
                        Add( ( at != null && at.Index == kv.Value ? "fleet arrived: " : "fleet stopped: " ) + name + ( at != null ? " at " + at.Name : "" ) );
                    }
                }
                foreach ( var kv in a.Hacks )
                    if ( !b.Hacks.TryGetValue( kv.Key, out string h ) || h != kv.Value )
                    {
                        string how = "";
                        if ( a.HackProgress.TryGetValue( kv.Key, out int[] pr ) && pr[1] > 0 && pr[0] < pr[1] - 2 )
                        {
                            GameEntity_Squad hacker = world.GetEntityByID_Squad( kv.Key );
                            how = " (interrupted at " + ( 100 * pr[0] / pr[1] ) + "%" +
                                  ( hacker == null ? ": the hacker was destroyed" : hacker.GetIsCrippled() ? ": the hacker was crippled" : "" ) + "; it did not take effect)";
                        }
                        Add( "hack ended: " + kv.Value + how );
                        ClaudeHackers.Remove( kv.Key );
                    }
                int mine = me.FactionIndex;
                foreach ( var kv in b.Owner )
                {
                    string name = PlanetName( kv.Key );
                    if ( !a.Owner.TryGetValue( kv.Key, out int was ) ) { Add( "explored: " + name ); continue; }
                    if ( was == kv.Value ) continue;
                    if ( was == mine )
                        Add( "lost: " + name + ( b.Remains.Contains( kv.Key ) ? " (command station destroyed; " + StateExporter.RemainsNote( StateExporter.MyStationRemains( world.GetPlanetByIndex( (short)kv.Key ) ) ) + ")" : "" ) );
                    else if ( kv.Value == mine )
                        Add( ( a.Remains.Contains( kv.Key ) ? "recovered: " + name + " (command station rebuilt)" : "now yours: " + name ) );
                    else if ( TypeOf( was ) == FactionType.AI && TypeOf( kv.Value ) != FactionType.AI )
                        Add( "AI command station destroyed: " + name );
                    else
                    {
                        Faction f = world.GetFactionByIndex( kv.Value );
                        Add( "owner changed: " + name + ( f != null && f.Type != FactionType.NaturalObject ? " (now " + StateExporter.Clean( f.GetDisplayName() ) + ")" : " (now unowned)" ) );
                    }
                }
                int gs = world.GameSecond;
                foreach ( int i in b.Contested )
                {
                    // once per fight: only again after the planet has been clear for a while
                    bool seenRecently = ContestedAt.TryGetValue( i, out int lastGs ) && gs - lastGs <= ContestedQuietSeconds;
                    ContestedAt[i] = gs;
                    if ( !a.Contested.Contains( i ) && !seenRecently ) Add( "enemies at " + PlanetName( i ) + WhoAttacks( i, me ) + ( AipRisk.TryGetValue( i, out string risk ) ? "; at risk here: your " + risk : "" ) );
                }
                foreach ( var kv in b.Gathering )
                {
                    bool seenRecently = GatheringAt.TryGetValue( kv.Key, out int lastGs ) && gs - lastGs <= GatheringQuietSeconds;
                    GatheringAt[kv.Key] = gs;
                    if ( !a.Gathering.ContainsKey( kv.Key ) && !seenRecently ) Add( kv.Value );
                }
                foreach ( var w in b.Waves )
                    if ( !a.Waves.ContainsKey( w.Key ) ) Add( w.Value );
                foreach ( var w in a.Waves )
                {
                    if ( b.Waves.ContainsKey( w.Key ) || !WaveMeta.TryGetValue( w.Key, out var meta ) ) continue;
                    // gone from the list: launched if its time had come, otherwise called off (e.g. its warp gate died)
                    if ( gs >= meta.Value - 1 ) Add( "wave launched at " + meta.Key, false );
                    else Add( "wave to " + meta.Key + " cancelled before launch (its source is gone, e.g. the warp gate died)", false );
                    WaveMeta.Remove( w.Key );
                }
                foreach ( var kv in b.Moving )
                {
                    bool seenRecently = MovingAt.TryGetValue( kv.Key, out int lastGs ) && gs - lastGs <= MovingQuietSeconds;
                    MovingAt[kv.Key] = gs;
                    if ( !a.Moving.ContainsKey( kv.Key ) && !seenRecently ) Add( kv.Value );
                }
                foreach ( var kv in b.Crippled )
                    if ( !a.Crippled.ContainsKey( kv.Key ) )
                        Add( "flagship crippled: " + kv.Value + "; a crippled flagship can wander off on its own and its ships go with it, so check get_fleet before relying on that fleet" );
                foreach ( var kv in a.Crippled )
                    if ( !b.Crippled.ContainsKey( kv.Key ) && b.FleetDest.ContainsKey( kv.Key ) ) Add( "flagship repaired: " + kv.Value.Split( new[] { " at " }, StringSplitOptions.None )[0], false );
                foreach ( var kv in a.Kings )
                    if ( !b.KingsAlive.Contains( kv.Key ) ) Add( "DESTROYED: " + kv.Value );
                foreach ( var kv in b.Kings )
                    if ( !a.KingsAlive.Contains( kv.Key ) ) Add( "new king unit appeared: " + kv.Value + " (kill it to win; see get_planet_detail for whether it can be hurt)" );
                    else if ( !a.Kings.ContainsKey( kv.Key ) ) Add( "AI king spotted: " + kv.Value, false );
                foreach ( int fi in b.Defeated )
                    if ( !a.Defeated.Contains( fi ) ) Add( "faction defeated: " + StateExporter.Clean( world.GetFactionByIndex( fi )?.GetDisplayName() ?? ( "faction " + fi ) ) );
                if ( b.Outcome != null && a.Outcome == null ) Add( b.Outcome == "won" ? "GAME OVER: YOU WON" : "GAME OVER: YOU LOST" );
                if ( WatchNotes.Count > 0 ) { ev.AddRange( WatchNotes ); WatchNotes.Clear(); }
                // AIP changes with the game's own reason (its AIP history); they don't wake on their own
                GlobalAIWorldBaseInfo ai = GlobalAIWorldBaseInfo.Instance;
                if ( ai != null )
                    for ( int i = a.AipRecords; i < b.AipRecords && i < ai.AIPChangeHistory.Count; i++ )
                    {
                        AIPChange r = ai.AIPChangeHistory[i];
                        if ( r == null || r.Change == FInt.Zero || r.Reason == AIPChangeReason.InitialValue ) continue;
                        string where = r.PlanetIndex >= 0 ? " at " + PlanetName( r.PlanetIndex ) : "";
                        string desc = StateExporter.Clean( r.GetDescription() );
                        // kills by other factions (e.g. an allied Nanocaust) raise AIP too
                        string notMine = "";
                        if ( r.PlanetIndex >= 0 && desc.IndexOf( "Death Of", StringComparison.OrdinalIgnoreCase ) >= 0 )
                        {
                            PlanetFaction myPf = world.GetPlanetByIndex( (short)r.PlanetIndex )?.GetPlanetFactionForFaction( me );
                            if ( myPf != null && myPf.DataByStance[FactionStance.Self].TotalStrength <= 0 ) notMine = "; none of your ships were there, so another faction made the kill";
                        }
                        Add( desc + where + " (now " + FactionUtilityMethods.Instance.GetCurrentAIP().IntValue + notMine + ")", false );
                    }
                return ev;
            }
        }

        /// <summary>
        /// Unpause, let the game run for N game seconds, pause again. With wake (default) it stops early,
        /// at the end of the game second something happened. Replies with the events and what changed
        /// in the overview (get_state's pieces), so no follow-up read is needed for those.
        /// </summary>
        public static Deferred Advance( JsonArgs a )
        {
            RequireLive();
            int seconds = a.Int( "seconds" );
            if ( seconds < 1 || seconds > 600 )
                throw new BridgeError( "bad_argument", "'seconds' must be 1-600" );
            if ( advanceRunning )
                throw new BridgeError( "busy", "an advance is already running" );
            bool wake = a.Bool( "wake", true );

            var world = World_AIW2.Instance;
            Faction me = Me;
            int from = world.GameSecond;
            int target = from + seconds;
            bool wasPaused = World.Instance.IsPaused;
            var before = StateExporter.Pieces();
            Watch start = Watch.Take( me ), last = start;
            var events = new SCG.List<string>();
            var wakeReasons = new SCG.List<string>();
            if ( wasPaused ) Queue( Create( BaseGameCommand.Code.UnpauseOnly ) );
            advanceRunning = true;
            BridgeBehaviour.Log( "cmd advance " + seconds + "s from game second " + from + ( wake ? "" : " (no wake)" ) );
            GameChat.Say( "letting " + seconds + " s pass" + ( wake ? " (or until something happens)" : "" ) );

            bool sawRunning = !wasPaused, pauseQueued = false, interrupted = false, woke = false;
            int lastChecked = from;
            return new Deferred
            {
                // Game speed can be slow and sim steps can lag, so allow plenty of real time.
                TimeoutSeconds = Math.Max( 30f, seconds * 5f + 10f ),
                Done = () =>
                {
                    bool paused = World.Instance.IsPaused;
                    if ( !paused ) sawRunning = true;
                    if ( pauseQueued ) return paused;
                    if ( sawRunning && paused ) { interrupted = true; return true; } // someone else paused
                    if ( world.GameSecond != lastChecked )
                    {
                        lastChecked = world.GameSecond;
                        Watch now = Watch.Take( me );
                        foreach ( Ev e in Watch.Events( last, now, me ) )
                        {
                            events.Add( e.Text );
                            if ( e.Wakes ) { wakeReasons.Add( e.Text ); if ( wake ) woke = true; }
                        }
                        last = now;
                    }
                    if ( woke || world.GameSecond >= target )
                    {
                        Queue( Create( BaseGameCommand.Code.PauseOnly ) );
                        pauseQueued = true;
                    }
                    return false;
                },
                Write = ( w, timedOut ) =>
                {
                    advanceRunning = false;
                    if ( timedOut && !World.Instance.IsPaused )
                        Queue( Create( BaseGameCommand.Code.PauseOnly ) ); // don't leave it running
                    // what happened between the last check and the pause (e.g. a station dying in the final second)
                    foreach ( Ev e in Watch.Events( last, Watch.Take( me ), me ) ) events.Add( e.Text );
                    w.BeginObject()
                        .Prop( "from", from )
                        .Prop( "to", world.GameSecond )
                        .Prop( "paused", World.Instance.IsPaused );
                    if ( woke ) w.Prop( "woke_early", true );
                    if ( woke && wakeReasons.Count > 0 )
                        GameChat.Say( "paused: " + string.Join( "; ", wakeReasons.GetRange( 0, Math.Min( 3, wakeReasons.Count ) ) ) + ( wakeReasons.Count > 3 ? " …" : "" ) );
                    if ( events.Count > 0 ) { w.Key( "events" ).BeginArray(); foreach ( string e in events ) w.Value( e ); w.EndArray(); }
                    w.Key( "changes" ); StateExporter.WriteChanges( w, before, StateExporter.Pieces() );
                    if ( interrupted ) w.Prop( "note", StateExporter.Outcome() != null ? "the game is over" : "paused by someone else before the time was up" );
                    if ( timedOut ) w.Prop( "note", "timed out waiting for the game; a pause was requested" );
                    w.EndObject();
                },
                OnAbandon = () => { advanceRunning = false; if ( !World.Instance.IsPaused ) Queue( Create( BaseGameCommand.Code.PauseOnly ) ); },
            };
        }

        public static Deferred SetSpeed( JsonArgs a )
        {
            int count = GameSpeedTypeTable.Instance.SortedGameSpeeds.Count;
            int def = GameSpeedTypeTable.Instance.DefaultSpeedIndex;
            int min = -def, max = count - 1 - def;
            int offset = a.Int( "offset" );
            if ( offset < min || offset > max )
                throw new BridgeError( "bad_argument", "'offset' must be " + min + " to " + max + " (0 = normal speed)" );
            GameCommand cmd = Create( BaseGameCommand.Code.ChangeGameSpeed );
            cmd.RelatedMagnitude = offset;
            Queue( cmd );
            BridgeBehaviour.Log( "cmd set_speed " + offset );
            return new Deferred
            {
                Done = () => World_AIW2.Instance.GameSpeedDifferentialFromDefault == offset,
                Write = ( w, timedOut ) => w.BeginObject()
                    .Prop( "speed_offset", (int)World_AIW2.Instance.GameSpeedDifferentialFromDefault )
                    .Prop( "min", min ).Prop( "max", max )
                    .Prop( "verified", !timedOut )
                    .EndObject(),
            };
        }

        // ================================================================ movement

        public static Deferred MoveFleet( JsonArgs a )
        {
            RequireLive();
            Faction me = Me;
            Fleet fleet = StateExporter.FindMyFleet( a );
            Planet target = StateExporter.FindPlanet( a, "planet" );
            ClaudeAttacks.Remove( fleet.FleetID ); // a new order replaces the attack

            if ( fleet.Category == FleetCategory.PlayerPlanetaryCommand || fleet.Category == FleetCategory.PlayerCustomCity )
                throw new BridgeError( "cannot_move", "fleet " + fleet.FleetID + " is a planetary fleet and can't move" );
            if ( target.IsBlockedToPlayerTravelViaWormholes )
                throw new BridgeError( "cannot_move", target.Name + " is blocked to player travel" );

            // Same filter as the game's own "send selection to planet" (EndpointFunctions.BringRemoteShipsToPlanet).
            var byPlanet = new SCG.Dictionary<Planet, SCG.List<int>>();
            var stopIds = new SCG.List<int>(); // already at the target but heading elsewhere: stop them
            int movers = 0;
            foreach ( GameEntity_Squad s in MovableShips( fleet, me ) )
            {
                if ( s.Planet == target )
                {
                    if ( Destination( s ) != target ) stopIds.Add( s.PrimaryKeyID );
                    continue;
                }
                if ( !byPlanet.TryGetValue( s.Planet, out var ids ) ) byPlanet[s.Planet] = ids = new SCG.List<int>();
                ids.Add( s.PrimaryKeyID );
                movers++;
            }
            if ( movers == 0 && stopIds.Count == 0 )
            {
                GameEntity_Squad c = fleet.Centerpiece.GetSquad();
                if ( c != null && c.Planet == target )
                    throw new BridgeError( "already_there", "fleet " + fleet.FleetID + " is already at " + target.Name );
                throw new BridgeError( "cannot_move", "fleet " + fleet.FleetID + " has no ships that can move" );
            }
            var leftOut = LeftOut( fleet, me );
            // a flagship still being claimed or built (or crippled) doesn't move, though the order is accepted
            GameEntity_Squad lead = fleet.Centerpiece.GetSquad();
            string leadStuck = null;
            if ( lead != null && lead.Planet != target )
            {
                if ( lead.GetMetalToClaimRemaining() > 0 ) leadStuck = "is still being claimed (" + lead.GetMetalToClaimRemaining() + " metal to go)";
                else if ( lead.SelfBuildingMetalRemaining > FInt.Zero ) leadStuck = "is still being built";
                else if ( lead.GetIsCrippled() ) leadStuck = "is crippled";
                if ( leadStuck != null && movers <= 1 )
                    throw new BridgeError( "cannot_move", StateExporter.Clean( fleet.GetName() ) + "'s flagship " + leadStuck + " and can't move until then" +
                        ( leftOut.Count > 0 ? "; the fleet's other ships can't take orders either (" + string.Join( ", ", new SCG.List<string>( Describe( leftOut ) ) ) + ")" : "" ) );
            }
            if ( stopIds.Count > 0 ) QueueStop( stopIds );

            // together (formerly the default): one speed group, so every ship moves at the slowest one's speed, like the
            // game's group-move toggle (EndpointFunctions.ToggleSpeedGroupForPlayerShipsONLY)
            bool together = a.Bool( "together", false ); // the game's group move stalled fleets whose ships were fighting (session 5)
            if ( movers > 1 )
            {
                GameCommand sg = Create( BaseGameCommand.Code.CreateSpeedGroup_Player );
                sg.RelatedString = together ? "PlayerStyle" : "DestroySpeedGroups";
                foreach ( var kv in byPlanet ) foreach ( int id in kv.Value ) sg.RelatedEntityIDs.Add( id );
                Queue( sg );
            }

            int pathLength = 0;
            var noPath = new SCG.List<string>();
            PerFactionPathCache cache = PerFactionPathCache.GetCacheForTemporaryUse_MustReturnToPoolAfterUseOrLeaksMemory();
            try
            {
                PathingMode mode = PathingHelper.GetPathingModeForLocalPlayer();
                foreach ( var kv in byPlanet )
                {
                    PathBetweenPlanetsForFaction path = PathingHelper.FindPathFreshOrFromCache( me, PathRequester, kv.Key, target, mode,
                        Engine_AIW2.Instance.MainThreadContext_ClientOrHost, cache );
                    if ( path == null || path.PathToReadOnly.Count <= 0 ) { noPath.Add( kv.Key.Name ); continue; }

                    GameCommand cmd = Create( BaseGameCommand.Code.SetWormholePath_Player );
                    cmd.RelatedString = PathRequester;
                    cmd.RelatedMagnitude = 0;
                    cmd.PlanetOrderWasIssuedFrom = -1;
                    cmd.ToBeQueued = false;
                    foreach ( int id in kv.Value ) cmd.RelatedEntityIDs.Add( id );
                    for ( int j = 0; j < path.PathToReadOnly.Count; j++ )
                        cmd.RelatedIntegers.Add( path.PathToReadOnly[j].Index );
                    pathLength = Math.Max( pathLength, path.PathToReadOnly.Count );
                    Queue( cmd );
                }
            }
            finally { cache.ReturnToPool(); }

            if ( byPlanet.Count > 0 && noPath.Count == byPlanet.Count && stopIds.Count == 0 )
                throw new BridgeError( "no_path", "no route to " + target.Name + " from " + string.Join( ", ", noPath ) );

            CameraDirector.Follow( fleet, ShotKind.Order, StateExporter.Clean( fleet.GetName() ) + " heading to " + target.Name, pathLength );
            BridgeBehaviour.Log( "cmd move_fleet " + fleet.FleetID + " (" + StateExporter.Clean( fleet.GetName() ) + ") -> " + target.Name + " [" + target.Index + "], " + movers + " ships, " + pathLength + " hops" +
                                 ( together && movers > 1 ? ", together" : "" ) +
                                 ( stopIds.Count > 0 ? ", " + stopIds.Count + " stopped" : "" ) );
            GameChat.Say( "sending " + StateExporter.Clean( fleet.GetName() ) + " to " + target.Name +
                ( movers > 0 ? " (" + GameChat.Plural( movers, "ship" ) + ", " + GameChat.Plural( pathLength, "hop" ) + ")" : "" ), target );

            int fleetId = fleet.FleetID;
            Func<GameEntity_Squad> flagship = () => World_AIW2.Instance.GetFleetByID( fleetId )?.Centerpiece.GetSquad();
            return new Deferred
            {
                Done = () => { var f = flagship(); return f == null || leadStuck != null || Destination( f ) == target; },
                Write = ( w, timedOut ) =>
                {
                    w.BeginObject()
                        .Prop( "fleet", fleetId )
                        .Prop( "to", target.Index ).Prop( "to_name", target.Name )
                        .Prop( "ships", movers );
                    if ( stopIds.Count > 0 ) w.Prop( "kept_at_target", stopIds.Count ); // already there but heading elsewhere: told to stay
                    if ( leftOut.Count > 0 ) { w.Key( "left_out" ).BeginObject(); foreach ( var kv in leftOut ) w.Prop( kv.Key, kv.Value ); w.EndObject(); }
                    w.Prop( "hops", pathLength )
                        .Prop( "together", together && movers > 1 )
                        .Prop( "verified", !timedOut );
                    if ( noPath.Count > 0 ) { w.Key( "no_path_from" ).BeginArray(); foreach ( string n in noPath ) w.Value( n ); w.EndArray(); }
                    if ( leadStuck != null ) w.Prop( "note", "the flagship " + leadStuck + ", so it stays behind; the other ships go" );
                    else if ( timedOut ) w.Prop( "note", "queued, but the flagship's destination didn't change within 3 s" );
                    w.EndObject();
                },
            };
        }

        /// <summary>Where the ship is heading; its own planet when it has no move order.</summary>
        private static Planet Destination( GameEntity_Squad s ) => s.GetDestinationPlanet() ?? s.Planet;

        /// <summary>The fleet's ships that orders don't reach, counted by reason (MovableShips' filters).</summary>
        private static SCG.SortedDictionary<string, int> LeftOut( Fleet fleet, Faction me )
        {
            var r = new SCG.SortedDictionary<string, int>();
            foreach ( GameEntity_Squad s in fleet.Entities )
            {
                if ( s == null || s.PlanetFaction?.Faction != me || s.TypeData == null ) continue;
                if ( s.TypeData.FleetMembershipStyle == FleetMembershipStyle.Planetary || s.TypeData.HasCustomMoveOrderAndNoOtherDirectCommandsCanBeGivenFromPlayer ) continue;
                string why = null;
                if ( s.GetIsNonFlagshipInLoadingModeMode() ) why = "inside the flagship (transport loading mode)";
                else if ( s.DataForMark == null || s.DataForMark.Speed <= 0 ) why = "can't move (speed 0)";
                else if ( !s.GetMayBeSelected( UnitSelectionType.SelectedBecauseFleetSelected ) )
                    why = s.GetIsCrippled() ? "crippled" : s.SelfBuildingMetalRemaining > FInt.Zero ? "still being built" : s.GetMetalToClaimRemaining() > 0 ? "still being claimed" : "can't be given orders right now";
                if ( why == null ) continue;
                int n = 1 + Math.Max( 0, (int)s.ExtraStackedSquadsInThis );
                r[why] = ( r.TryGetValue( why, out int c ) ? c : 0 ) + n;
            }
            return r;
        }

        private static SCG.IEnumerable<string> Describe( SCG.SortedDictionary<string, int> leftOut )
        {
            foreach ( var kv in leftOut ) yield return kv.Value + " " + kv.Key;
        }

        private static SCG.List<GameEntity_Squad> MovableShips( Fleet fleet, Faction me )
        {
            var list = new SCG.List<GameEntity_Squad>();
            foreach ( GameEntity_Squad s in fleet.Entities )
            {
                if ( s == null || s.PlanetFaction?.Faction != me ) continue;
                if ( !s.GetMayBeSelected( UnitSelectionType.SelectedBecauseFleetSelected ) ) continue;
                if ( s.DataForMark.Speed <= 0 ) continue;
                if ( s.TypeData.FleetMembershipStyle == FleetMembershipStyle.Planetary ) continue;
                if ( s.TypeData.HasCustomMoveOrderAndNoOtherDirectCommandsCanBeGivenFromPlayer ) continue;
                if ( s.GetIsNonFlagshipInLoadingModeMode() ) continue;
                list.Add( s );
            }
            return list;
        }

        private static void QueueStop( SCG.List<int> ids )
        {
            GameCommand cmd = Create( BaseGameCommand.Code.Stop );
            foreach ( int id in ids ) cmd.RelatedEntityIDs.Add( id );
            Queue( cmd );
        }

        /// <summary>Cancels the fleet's orders: ships in transit stop at the planet they're on.</summary>
        public static Deferred StopFleet( JsonArgs a )
        {
            RequireLive();
            Faction me = Me;
            Fleet fleet = StateExporter.FindMyFleet( a );
            ClaudeAttacks.Remove( fleet.FleetID );
            var ids = new SCG.List<int>();
            foreach ( GameEntity_Squad s in MovableShips( fleet, me ) ) ids.Add( s.PrimaryKeyID );
            if ( ids.Count == 0 ) throw new BridgeError( "cannot_move", "fleet " + fleet.FleetID + " has no ships that can move" );
            QueueStop( ids );
            GameEntity_Squad stoppedAt = fleet.Centerpiece.GetSquad();
            if ( stoppedAt != null ) CameraDirector.Request( stoppedAt.Planet, ShotKind.Order, StateExporter.Clean( fleet.GetName() ) + " stopping" );
            BridgeBehaviour.Log( "cmd stop_fleet " + fleet.FleetID + " (" + StateExporter.Clean( fleet.GetName() ) + "), " + ids.Count + " ships" );
            GameChat.Say( "stopping " + StateExporter.Clean( fleet.GetName() ), stoppedAt?.Planet );
            int fleetId = fleet.FleetID;
            Func<GameEntity_Squad> flagship = () => World_AIW2.Instance.GetFleetByID( fleetId )?.Centerpiece.GetSquad();
            return new Deferred
            {
                Done = () => { var f = flagship(); return f == null || Destination( f ) == f.Planet; },
                Write = ( w, timedOut ) =>
                {
                    var f = flagship();
                    w.BeginObject().Prop( "fleet", fleetId ).Prop( "ships", ids.Count );
                    if ( f != null ) w.Prop( "planet", f.Planet.Index ).Prop( "planet_name", f.Planet.Name );
                    w.Prop( "verified", !timedOut );
                    if ( timedOut ) w.Prop( "note", "queued, but the flagship still had a destination after 3 s" );
                    w.EndObject();
                },
            };
        }

        // ================================================================ fleet mode

        private static EntityBehaviorType ParseMode( string m )
        {
            switch ( ( m ?? "" ).ToLowerInvariant().Replace( "-", "_" ).Replace( " ", "_" ) )
            {
                case "normal": case "stationary": return EntityBehaviorType.Stationary;
                case "pursuit": case "pursue": return EntityBehaviorType.Attacker_Full;
                case "attack_move": case "attackmove": return EntityBehaviorType.Attacker_PursueOnlyInRange;
                default: throw new BridgeError( "bad_argument", "'mode' must be normal, pursuit or attack_move" );
            }
        }

        private static string ModeName( EntityBehaviorType b ) =>
            b == EntityBehaviorType.Attacker_Full ? "pursuit" : b == EntityBehaviorType.Attacker_PursueOnlyInRange ? "attack_move" : "normal";

        /// <summary>
        /// The game's behaviour modes for the fleet's ships (EndpointFunctions.TogglePursuitMode_FromPlayer / ToggleAttackMove_FromPlayer):
        /// normal = hold position and shoot what comes in range; pursuit = chase anything allowed on the planet
        /// (with try_to_capture, the command station and warp gate too); attack_move = engage what's in range while moving.
        /// </summary>
        public static Deferred SetFleetMode( JsonArgs a )
        {
            RequireLive();
            Faction me = Me;
            Fleet fleet = StateExporter.FindMyFleet( a );
            EntityBehaviorType mode = ParseMode( a.Str( "mode" ) );
            var ids = new SCG.List<int>();
            foreach ( GameEntity_Squad s in MovableShips( fleet, me ) )
            {
                if ( s.TypeData.IsMobileOrbiter || s.TypeData.IsPlanetaryOrbiter ) continue;
                ids.Add( s.PrimaryKeyID );
            }
            if ( ids.Count == 0 ) throw new BridgeError( "cannot_move", "fleet " + fleet.FleetID + " has no ships that can move" );
            GameCommand cmd = Create( BaseGameCommand.Code.SetBehavior_FromPlayer );
            foreach ( int id in ids ) cmd.RelatedEntityIDs.Add( id );
            cmd.RelatedBools.Add( false ); // not queued: now
            cmd.RelatedMagnitude = (int)mode;
            Queue( cmd );
            DesiredMode[fleet.FleetID] = mode;
            ModeFixedAt[fleet.FleetID] = World_AIW2.Instance.GameSecond;

            string fname = StateExporter.Clean( fleet.GetName() );
            GameEntity_Squad flag = fleet.Centerpiece.GetSquad();
            BridgeBehaviour.Log( "cmd set_fleet_mode " + fleet.FleetID + " (" + fname + ") " + ModeName( mode ) + ", " + ids.Count + " ships" );
            GameChat.Say( fname + ": " + ( mode == EntityBehaviorType.Attacker_Full ? "pursuit mode (chasing targets on the planet)"
                : mode == EntityBehaviorType.Attacker_PursueOnlyInRange ? "attack-move mode" : "normal mode (holding position)" ), flag?.Planet );
            Func<int> set = () =>
            {
                int n = 0;
                foreach ( int id in ids ) { var s = World_AIW2.Instance.GetEntityByID_Squad( id ); if ( s != null && s.Orders.Behavior == mode ) n++; }
                return n;
            };
            int fleetId = fleet.FleetID;
            return new Deferred
            {
                Done = () => set() >= ids.Count,
                Write = ( w, timedOut ) =>
                {
                    int n = set();
                    w.BeginObject().Prop( "fleet", fleetId ).Prop( "mode", ModeName( mode ) ).Prop( "ships", ids.Count ).Prop( "ships_in_mode", n ).Prop( "verified", n > 0 );
                    if ( n < ids.Count ) w.Prop( "note", ( ids.Count - n ) + " ships hadn't switched within 3 s" );
                    w.EndObject();
                },
            };
        }

        // ================================================================ scrap

        /// <summary>Why the game would refuse to scrap this (GameCommand_ScrapUnits), or null.</summary>
        private static string ScrapRefusal( GameEntity_Squad s )
        {
            switch ( s.TypeData.SpecialType )
            {
                case SpecialEntityType.HumanHomeCommand: return "your home command station can't be scrapped";
                case SpecialEntityType.BattlestationBasic:
                case SpecialEntityType.BattlestationCitadel: return "battlestations can't be scrapped";
                case SpecialEntityType.CityCenter: return "city centers can't be scrapped";
                case SpecialEntityType.MobileOfficerCombatFleetFlagship:
                case SpecialEntityType.MobileStrikeCombatFleetFlagship:
                case SpecialEntityType.MobileCustomUnattachedFleetFlagship:
                case SpecialEntityType.MobileSupportFleetFlagship:
                case SpecialEntityType.MobileCustomCityFedFleetFlagship: return "flagships can't be scrapped";
                case SpecialEntityType.LoneGolem: return "golems can't be scrapped";
            }
            if ( s.TypeData.IsScrappingByPlayerDisallowed && !s.TypeData.IsScrappingByPlayerToTurnUnclaimed ) return "the game doesn't allow scrapping it";
            return null;
        }

        /// <summary>Scraps your units of one type at a planet (all, or n of them), like the game's scrap key.</summary>
        public static Deferred Scrap( JsonArgs a )
        {
            RequireLive();
            Faction me = Me;
            Planet planet = StateExporter.FindPlanet( a );
            string want = a.Str( "type" );
            if ( string.IsNullOrEmpty( want ) ) throw new BridgeError( "missing_argument", "'type' is required (a unit type of yours at the planet)" );
            int n = a.Int( "n", int.MaxValue );
            if ( n < 1 ) throw new BridgeError( "bad_argument", "'n' must be at least 1" );

            var ids = new SCG.List<int>();
            int units = 0;
            string refused = null; GameEntityTypeData type = null;
            foreach ( GameEntity_Squad s in planet.Squads() )
            {
                if ( s == null || s.PlanetFaction?.Faction != me || s.HasBeenRemovedFromSim || s.ToBeRemovedAtEndOfThisFrame ) continue;
                if ( !Matches( want, s.TypeData.InternalName, s.TypeData.DisplayName ) ) continue;
                type = s.TypeData;
                string why = ScrapRefusal( s );
                if ( why != null ) { refused = why; continue; }
                if ( units >= n ) break;
                ids.Add( s.PrimaryKeyID );
                units += 1 + s.ExtraStackedSquadsInThis; // stacks go whole
            }
            if ( ids.Count == 0 )
                throw new BridgeError( refused != null ? "cannot_scrap" : "not_found",
                    refused ?? "you have no '" + want + "' at " + planet.Name );
            if ( type.IsCommandStation && !a.Bool( "confirm", false ) )
                throw new BridgeError( "confirm_needed", "scrapping a command station gives up control of " + planet.Name + "; pass confirm: true if you mean it" );

            GameCommand cmd = Create( BaseGameCommand.Code.ScrapUnits );
            foreach ( int id in ids ) cmd.RelatedEntityIDs.Add( id );
            Queue( cmd );

            string tname = Name( type );
            int refund = AIWar2GalaxySettingTable.GetIsIntValueFromSettingByName_DuringGame( "ScrapRefundsOnFriendlyPlanets" );
            CameraDirector.Request( planet, ShotKind.Order, "scrapping " + tname + " at " + planet.Name );
            BridgeBehaviour.Log( "cmd scrap " + type.InternalName + " at " + planet.Name + " [" + planet.Index + "], " + units + " units in " + ids.Count + " squads" );
            GameChat.Say( "scrapping " + GameChat.Plural( units, tname ) + " at " + planet.Name, planet );
            return new Deferred
            {
                Done = () => ids.TrueForAll( id => { var s = World_AIW2.Instance.GetEntityByID_Squad( id ); return s == null || s.HasBeenRemovedFromSim || s.ToBeRemovedAtEndOfThisFrame; } ),
                Write = ( w, timedOut ) =>
                {
                    w.BeginObject().Prop( "type", tname ).Prop( "planet", planet.Index ).Prop( "planet_name", planet.Name )
                        .Prop( "units", units ).Prop( "refund_pct_on_friendly_planets", refund ).Prop( "verified", !timedOut );
                    if ( timedOut ) w.Prop( "note", "queued, but the units were still there after 3 s" );
                    w.EndObject();
                },
            };
        }

        // ================================================================ planet flags

        private static PlanetFactionBooleanFlag ParseFlag( string name )
        {
            switch ( ( name ?? "" ).ToLowerInvariant() )
            {
                case "try_to_capture": case "trytocapture": case "capture": return PlanetFactionBooleanFlag.TryToCapture;
                case "do_not_path_through": case "donotpaththrough": case "avoid": return PlanetFactionBooleanFlag.DoNotPathThrough;
                default: throw new BridgeError( "bad_argument", "'flag' must be try_to_capture or do_not_path_through" );
            }
        }

        private static string FlagName( PlanetFactionBooleanFlag f ) =>
            f == PlanetFactionBooleanFlag.TryToCapture ? "try_to_capture" : "do_not_path_through";

        /// <summary>The planet's per-faction toggles, as the planet action menu sets them (EndpointFunctions.TogglePlanetFactionBooleanFlag).</summary>
        public static Deferred SetPlanetFlag( JsonArgs a )
        {
            RequireLive();
            Faction me = Me;
            Planet planet = StateExporter.FindPlanet( a );
            PlanetFactionBooleanFlag flag = ParseFlag( a.Str( "flag" ) );
            if ( !a.Has( "on" ) ) throw new BridgeError( "missing_argument", "'on' (true/false) is required" );
            bool on = a.Bool( "on", true );
            PlanetFaction pf = planet.GetPlanetFactionForFaction( me );
            if ( pf == null ) throw new BridgeError( "not_now", "no planet faction for you at " + planet.Name );

            bool already = pf.GetPlanetFactionBooleanFlag( flag ) == on;
            if ( !already )
            {
                GameCommand cmd = Create( BaseGameCommand.Code.ChangePlanetFactionBooleanFlag );
                cmd.RelatedFactionIndex = me.FactionIndex;
                cmd.RelatedIntegers.Add( planet.Index );
                cmd.RelatedIntegers2.Add( (int)flag );
                cmd.RelatedBool = on;
                Queue( cmd );
            }
            BridgeBehaviour.Log( "cmd set_planet_flag " + FlagName( flag ) + "=" + on + " at " + planet.Name + " [" + planet.Index + "]" + ( already ? " (already)" : "" ) );
            if ( !already )
                GameChat.Say( ( flag == PlanetFactionBooleanFlag.TryToCapture
                    ? ( on ? "will capture " : "won't capture " )
                    : ( on ? "avoiding " : "no longer avoiding " ) ) + planet.Name, planet );
            return new Deferred
            {
                Done = () => pf.GetPlanetFactionBooleanFlag( flag ) == on,
                Write = ( w, timedOut ) =>
                {
                    w.BeginObject()
                        .Prop( "planet", planet.Index ).Prop( "planet_name", planet.Name )
                        .Prop( "flag", FlagName( flag ) )
                        .Prop( "on", pf.GetPlanetFactionBooleanFlag( flag ) )
                        .Prop( "changed", !already )
                        .Prop( "verified", !timedOut );
                    if ( timedOut ) w.Prop( "note", "queued, but the flag hadn't changed within 3 s" );
                    else if ( flag == PlanetFactionBooleanFlag.TryToCapture && on )
                        w.Prop( "note", "this only makes the command station and warp gate allowed targets: ships in normal mode still only shoot what comes in range. " +
                                        "Put the fleet in pursuit mode (set_fleet_mode) to have it go after them, or use attack" );
                    w.EndObject();
                },
            };
        }

        // ================================================================ attack

        /// <summary>
        /// Orders the fleet to attack one unit. One player Attack command issued "from" the target's planet:
        /// the host keeps the ships already there and sends the rest along a wormhole path with the attack
        /// queued after it (BaseGameCommand.HostResolvePlanetGate), as for a right-click on another planet.
        /// A direct order also overrides the targeting rules that need try_to_capture.
        /// </summary>
        public static Deferred Attack( JsonArgs a )
        {
            RequireLive();
            Faction me = Me;
            Fleet fleet = StateExporter.FindMyFleet( a );
            int targetId = a.Int( "target" );
            GameEntity_Squad target = World_AIW2.Instance.GetEntityByID_Squad( targetId );
            if ( target == null || target.HasBeenRemovedFromSim || target.ToBeRemovedAtEndOfThisFrame || target.Planet == null )
                throw new BridgeError( "no_target", "no unit " + targetId );
            Faction tf = target.GetFactionOrNull_Safe();
            if ( tf == null ) throw new BridgeError( "no_target", "no unit " + targetId );
            if ( tf == me ) throw new BridgeError( "bad_target", "unit " + targetId + " is yours" );
            if ( !target.GetShouldBeVisibleBasedOnPlanetIntel() || ( target.GetCurrentCloakingPoints() > 0 && !tf.GetIsFriendlyToLocalFaction() ) )
                throw new BridgeError( "no_target", "no unit " + targetId ); // don't confirm what the player can't see
            if ( !tf.GetIsHostileTowards( me ) )
                throw new BridgeError( "bad_target", Name( target.TypeData ) + " (" + targetId + ") isn't hostile to you" );
            Planet planet = target.Planet;
            if ( planet.IsBlockedToPlayerTravelViaWormholes )
                throw new BridgeError( "cannot_move", planet.Name + " is blocked to player travel" );
            GameEntity_Squad.TargetEligibilityResult rule = target.GetDamageForbiddenToThisTargetByTargetingRules( planet.GetPlanetFactionForFaction( me ), true );
            if ( rule != GameEntity_Squad.TargetEligibilityResult.Valid )
                throw new BridgeError( "bad_target", Name( target.TypeData ) + " can't be attacked (" + rule + ")" );

            var ids = new SCG.List<int>();
            int here = 0;
            foreach ( GameEntity_Squad s in MovableShips( fleet, me ) )
            {
                ids.Add( s.PrimaryKeyID );
                if ( s.Planet == planet ) here++;
            }
            if ( ids.Count == 0 ) throw new BridgeError( "cannot_move", "fleet " + fleet.FleetID + " has no ships that can move" );

            IssueAttack( fleet, target, me );

            string tname = Name( target.TypeData );
            ClaudeAttacks[fleet.FleetID] = new AttackOrder { Target = target.PrimaryKeyID, Fleet = StateExporter.Clean( fleet.GetName() ), TargetName = tname, Planet = planet.Name,
                                                             IssuedAt = World_AIW2.Instance.GameSecond };
            CameraDirector.Request( planet, ShotKind.Order, StateExporter.Clean( fleet.GetName() ) + " attacking " + tname );
            BridgeBehaviour.Log( "cmd attack " + fleet.FleetID + " (" + StateExporter.Clean( fleet.GetName() ) + ") -> " + targetId + " " + tname +
                                 " at " + planet.Name + " [" + planet.Index + "], " + ids.Count + " ships, " + here + " already there" );
            GameChat.Say( StateExporter.Clean( fleet.GetName() ) + " attacking " + tname + " at " + planet.Name, planet );

            GameEntityTypeData ttype = target.TypeData;
            Func<int> ordered = () =>
            {
                int n = 0;
                foreach ( int id in ids )
                {
                    GameEntity_Squad s = World_AIW2.Instance.GetEntityByID_Squad( id );
                    if ( s == null ) continue;
                    if ( s.PreferredEntityTypeDataForTargeting == ttype || Destination( s ) == planet ) n++;
                }
                return n;
            };
            int fleetId = fleet.FleetID;
            return new Deferred
            {
                Done = () => ordered() >= ids.Count,
                Write = ( w, timedOut ) =>
                {
                    int n = ordered();
                    w.BeginObject()
                        .Prop( "fleet", fleetId )
                        .Prop( "target_id", targetId ).Prop( "target", tname )
                        .Prop( "planet", planet.Index ).Prop( "planet_name", planet.Name )
                        .Prop( "ships", ids.Count ).Prop( "already_there", here )
                        .Prop( "ships_with_order", n )
                        .Prop( "verified", n > 0 );
                    if ( n == 0 ) w.Prop( "note", "queued, but no ship had the order within 3 s" );
                    else if ( n < ids.Count ) w.Prop( "note", ( ids.Count - n ) + " ships didn't take the order (no route?)" );
                    w.EndObject();
                },
            };
        }

        /// <summary>
        /// Queues the attack for every movable ship of the fleet; returns how many. Ships still in a group-move
        /// speed group (from move_fleet together) are taken out of it first: the game's Attack command would put
        /// them in a new one, and attacks given in one were the ones it dropped or left unexecuted.
        /// </summary>
        private static int IssueAttack( Fleet fleet, GameEntity_Squad target, Faction me )
        {
            var ships = MovableShips( fleet, me );
            if ( ships.Count == 0 ) return 0;
            GameCommand ungroup = null;
            foreach ( GameEntity_Squad s in ships )
            {
                if ( s.GroupMoveSpeed_HostOnly == null || s.GroupMoveSpeed_HostOnly.IsDummy ) continue;
                if ( ungroup == null ) { ungroup = Create( BaseGameCommand.Code.CreateSpeedGroup_Player ); ungroup.RelatedString = "DestroySpeedGroups"; }
                ungroup.RelatedEntityIDs.Add( s.PrimaryKeyID );
            }
            if ( ungroup != null ) Queue( ungroup );

            GameCommand cmd = Create( BaseGameCommand.Code.Attack );
            cmd.RelatedIntegers4.Add( target.PrimaryKeyID );
            cmd.PlanetOrderWasIssuedFrom = target.Planet.Index;
            cmd.ToBeQueued = false;
            foreach ( GameEntity_Squad s in ships ) cmd.RelatedEntityIDs.Add( s.PrimaryKeyID );
            Queue( cmd );
            return ships.Count;
        }

        // ================================================================ building

        /// <summary>One line on the planet's build menu that this bridge can build.</summary>
        private sealed class Buildable
        {
            public FleetMembership Mem;           // fleet line, built with AutoPlaceBuildable
            public GameEntity_Squad Builder;
            public GameEntityTypeData Type;
            public bool IsCommandStation;          // built with PlaceSelfBuildingUnit
            public byte Mark;
            public int Metal;
            public int Built, Cap;
            public ArcenRejectionReason Reason = ArcenRejectionReason.Unknown;
            public string Blocked;                  // our own reason text, if any
        }

        /// <summary>Your command station on the planet while it is still placing or building itself, else null.</summary>
        private static GameEntity_Squad MyStationBuilding( Planet planet, Faction me )
        {
            foreach ( Fleet f in World_AIW2.Instance.Fleets( me, FleetStatus.CenterpieceMustLive ) )
            {
                if ( f.Category != FleetCategory.PlayerPlanetaryCommand ) continue;
                GameEntity_Squad c = f.Centerpiece.GetSquad();
                if ( c != null && c.Planet == planet && c.SecondsSpentAsRemains < 0 ) return c;
            }
            return null;
        }

        private static SCG.List<Buildable> ListBuildables( Planet planet, Faction me )
        {
            var result = new SCG.List<Buildable>();
            if ( !StateExporter.Explored( planet ) ) return result;

            // Fleet lines: the same walk as Window_InGameSidebarDirectBuild, own builders only.
            foreach ( GameEntity_Squad builder in planet.Squads( EntityRollupType.BuildMenuPopulator ) )
            {
                if ( builder.PlanetFaction.Faction != me ) continue;
                if ( builder.SecondsSpentAsRemains > 0 || builder.SelfBuildingMetalRemaining > FInt.Zero ||
                     builder.GetIsCrippled() || builder.GetIsNonFunctional() ) continue;
                Fleet fleet = builder.FleetMembership?.Fleet;
                if ( fleet == null ) continue;
                foreach ( FleetMembership mem in fleet.MemberGroupsSorted_NonSim_ForUIOnly_SeriouslyDoNotCallFromBGCode() )
                {
                    if ( mem.ForMark == null || mem.EffectiveSquadCap <= 0 || !mem.TypeData.SelfConstructs ) continue;
                    if ( mem.TypeData.BuildSidebarCategoriesIAmPartOf.Count <= 0 ) continue;
                    if ( !mem.ForMark.GetMetalFlow( MetalFlowPurpose.SelfConstruction ).HasRealData ) continue;
                    bool shown = false;
                    foreach ( BuildSidebarCategory cat in mem.TypeData.BuildSidebarCategoriesIAmPartOf )
                    {
                        if ( cat.GrantedByAnyMobileFleet || cat.GrantedByAnyCommandStation ) continue;
                        if ( !cat.GetShouldShow( planet, me ) ) continue;
                        shown = true;
                        break;
                    }
                    if ( !shown ) continue;
                    result.Add( new Buildable
                    {
                        Mem = mem,
                        Builder = fleet.Centerpiece.GetSquad() ?? builder,
                        Type = mem.TypeData,
                        Mark = mem.EffectiveMark,
                        Metal = mem.GetMetalCostForPlanet( planet ),
                        // Recalculate: the precalculated stack counts only refresh while the game's sidebar shows this fleet
                        Built = mem.GetCountPresent( true, ExtraFromStacks.Recalculate ),
                        Cap = mem.EffectiveSquadCap,
                        Reason = mem.GetCanBuildAnother( false, -1, ExtraFromStacks.Recalculate ),
                    } );
                }
            }

            // Command stations: granted by any healthy mobile flagship on a planet without a station.
            if ( planet.GetCommandStationOrNull() == null && MyStationBuilding( planet, me ) == null )
            {
                PlanetFaction pf = planet.Factions[me.FactionIndex];
                GameEntity_Squad builder = DirectBuildHelpers.GetMobileBuilderForPlanet( pf );
                BuildSidebarCategory csCat = CommandStationCategory();
                if ( builder != null && csCat != null && csCat.GetShouldShow( planet, me ) )
                {
                    bool pinned = planet.GetIsPlayerCommandStationPinned();
                    foreach ( GameEntityTypeData t in csCat.Items )
                    {
                        if ( !t.ShouldShownInCampaign() ) continue;
                        byte mark = pf.FleetUsedAtPlanet.CalculateMarkLevelForShipLine( t, null, out byte _ );
                        var b = new Buildable
                        {
                            Builder = builder, Type = t, IsCommandStation = true, Mark = mark,
                            Metal = t.MarkStatsFor( mark ).MetalCost, Built = 0, Cap = 1,
                        };
                        if ( pinned && planet.MostRecentPlayerNonHomCommandStationType != t )
                            b.Blocked = "planet is pinned (incoming wave or enemies present): only a " +
                                        StateExporter.Clean( planet.MostRecentPlayerNonHomCommandStationType?.DisplayName ) + " can be built now";
                        result.Add( b );
                    }
                }
            }
            return result;
        }

        private static BuildSidebarCategory CommandStationCategory()
        {
            foreach ( BuildSidebarCategory cat in BuildSidebarCategoryTable.Instance.SortedCategories )
                if ( cat.CustomSidebarCategoryInfo != null && cat.CustomSidebarCategoryInfo.GetType().Name == "DirectBuild_CommandStation" )
                    return cat;
            return null;
        }

        private static string ReasonText( Buildable b )
        {
            if ( b.Blocked != null ) return b.Blocked;
            if ( b.Reason == ArcenRejectionReason.Unknown ) return null;
            switch ( b.Reason )
            {
                case ArcenRejectionReason.FactionDoesNotHaveEnoughCap:
                    return "at its cap here (" + b.Built + "/" + b.Cap + "); techs or more fleets raise caps";
                case ArcenRejectionReason.FactionDoesNotHaveCapForThisFleet: return "this fleet is at its cap for the line";
                case ArcenRejectionReason.FactionDoesNotHaveEnoughEnergy: return "not enough energy";
                case ArcenRejectionReason.FactionDoesNotControlThisPlanet: return "you don't control this planet";
                case ArcenRejectionReason.EntityIsSelfBuilding: return "the builder is still building itself";
                case ArcenRejectionReason.EntityHasNotYetBeenFullyClaimed: return "the builder isn't fully claimed yet";
                case ArcenRejectionReason.EntityIsParalyzed: return "the builder is paralyzed";
                case ArcenRejectionReason.EntityIsUnrebuiltRemains: return "the builder is remains (rebuilding)";
                case ArcenRejectionReason.FleetCenterpieceIsMissing:
                case ArcenRejectionReason.FleetCenterpieceIsNonFunctional: return "the fleet's flagship is missing or crippled";
                default:
                    // FactionDoesNotHaveEnoughScience -> "faction does not have enough science"
                    return System.Text.RegularExpressions.Regex.Replace( b.Reason.ToString(), "(?<=[a-z])(?=[A-Z])", " " ).ToLowerInvariant();
            }
        }

        private static readonly ResourceType[] Resources = { ResourceType.Metal, ResourceType.Energy, ResourceType.Science, ResourceType.Hacking };

        /// <summary>
        /// Per unit: resources it produces (negative = consumes) per second, energy it uses, and the first
        /// sentence of the game's description, so a build isn't a guess (e.g. a Matter Converter eats metal).
        /// </summary>
        private static void WriteUnitEconomy( JsonWriter w, GameEntityTypeData t, byte mark )
        {
            GameEntityTypeData.MarkLevelStats stats = t.MarkStatsFor( mark );
            bool open = false;
            if ( stats != null )
                foreach ( ResourceType r in Resources )
                {
                    int v = stats.GetResourceProductionBeforeAnyBonuses( r ).IntValue;
                    if ( v == 0 ) continue;
                    if ( !open ) { w.Key( "per_s" ).BeginObject(); open = true; }
                    w.Prop( r.ToString().ToLowerInvariant(), v );
                }
            if ( open ) w.EndObject();
            if ( open && t.IsCommandStation && stats != null &&
                 ( stats.GetResourceProductionBeforeAnyBonuses( ResourceType.Science ).IntValue != 0 || stats.GetResourceProductionBeforeAnyBonuses( ResourceType.Hacking ).IntValue != 0 ) )
                w.Prop( "per_s_note", "science and hacking are extracted from the planet's own pool (science_left / hacking_left in get_planet_detail) and stop when it is empty" );
            if ( t.EnergyUsage > 0 ) w.Prop( "energy_use", t.EnergyUsage );
            string d = FirstSentence( StateExporter.Clean( t.Description ) );
            if ( !string.IsNullOrEmpty( d ) ) w.Prop( "desc", d );
        }

        private static string FirstSentence( string s )
        {
            if ( string.IsNullOrEmpty( s ) ) return null;
            s = s.Replace( '\n', ' ' ).Trim();
            int end = s.IndexOf( ". " );
            if ( end > 0 ) s = s.Substring( 0, end + 1 );
            return s.Length > 160 ? s.Substring( 0, 157 ) + "..." : s;
        }

        /// <summary>
        /// No planet given: only what can still be built, on every planet with a builder of yours, grouped by
        /// type ("at": [planet, built, cap, fleet] per planet; command stations just [planet]).
        /// </summary>
        private static void WriteBuildablesEverywhere( JsonWriter w, Faction me )
        {
            var order = new SCG.List<string>();
            var byType = new SCG.Dictionary<string, SCG.List<Buildable>>();
            var where = new SCG.Dictionary<Buildable, Planet>();
            var planetNames = new SCG.SortedDictionary<int, string>();
            var fleetNames = new SCG.SortedDictionary<int, string>();
            foreach ( Planet p in World_AIW2.Instance.Planets( false ) )
            {
                // every explored planet: the strength totals this used to filter on lag behind new planets
                if ( !StateExporter.Explored( p ) ) continue;
                foreach ( Buildable b in ListBuildables( p, me ) )
                {
                    if ( ReasonText( b ) != null ) continue;
                    string key = b.Type.InternalName + "|" + b.Mark + "|" + b.Metal + "|" + b.IsCommandStation;
                    if ( !byType.TryGetValue( key, out var list ) ) { byType[key] = list = new SCG.List<Buildable>(); order.Add( key ); }
                    list.Add( b );
                    where[b] = p;
                    planetNames[p.Index] = p.Name;
                    if ( b.Mem != null ) fleetNames[b.Mem.Fleet.FleetID] = StateExporter.Clean( b.Mem.Fleet.GetName() );
                }
            }
            w.BeginObject().Prop( "metal", me.StoredMetal.IntValue );
            w.Key( "fleets" ).BeginObject(); foreach ( var kv in fleetNames ) w.Prop( kv.Key.ToString(), kv.Value ); w.EndObject();
            w.Key( "planet_names" ).BeginObject(); foreach ( var kv in planetNames ) w.Prop( kv.Key.ToString(), kv.Value ); w.EndObject();
            w.Key( "lines" ).BeginArray();
            foreach ( string key in order )
            {
                var list = byType[key];
                Buildable first = list[0];
                w.BeginObject();
                StateExporter.TypeProps( w, first.Type );
                w.Prop( "mark", first.Mark ).Prop( "metal_each", first.Metal );
                if ( first.IsCommandStation ) w.Prop( "kind", "command_station" );
                w.Key( "at" ).BeginArray();
                foreach ( Buildable b in list )
                {
                    w.BeginArray().Value( where[b].Index );
                    if ( !b.IsCommandStation ) w.Value( b.Built ).Value( b.Cap ).Value( b.Mem.Fleet.FleetID );
                    w.EndArray();
                }
                w.EndArray().EndObject();
            }
            w.EndArray().EndObject();
        }

        public static void WriteBuildables( JsonWriter w, JsonArgs a )
        {
            Faction me = Me;
            if ( !a.Has( "planet" ) ) { WriteBuildablesEverywhere( w, me ); return; }
            Planet planet = StateExporter.FindPlanet( a );
            var list = ListBuildables( planet, me );
            w.BeginObject()
                .Prop( "planet", planet.Index ).Prop( "planet_name", planet.Name )
                .Prop( "metal", Me.StoredMetal.IntValue );
            if ( list.Count == 0 )
                w.Prop( "note", StateExporter.Explored( planet )
                    ? "nothing to build here: build menus come from your command station, battlestations or a fleet flagship at the planet"
                    : "unexplored planet" );
            // fleet names once, items refer to them by id
            var fleets = new SCG.List<Fleet>();
            foreach ( Buildable b in list )
                if ( !b.IsCommandStation && !fleets.Contains( b.Mem.Fleet ) ) fleets.Add( b.Mem.Fleet );
            if ( fleets.Count > 0 )
            {
                w.Key( "fleets" ).BeginObject();
                foreach ( Fleet f in fleets ) w.Prop( f.FleetID.ToString(), StateExporter.Clean( f.GetName() ) );
                w.EndObject();
            }
            w.Key( "items" ).BeginArray();
            foreach ( Buildable b in list )
            {
                w.BeginObject();
                StateExporter.TypeProps( w, b.Type );
                w.Prop( "mark", (int)b.Mark )
                    .Prop( "metal_each", b.Metal );
                WriteUnitEconomy( w, b.Type, b.Mark );
                if ( b.IsCommandStation ) w.Prop( "kind", "command_station" );
                else
                {
                    w.Prop( "fleet", b.Mem.Fleet.FleetID )
                     .Prop( "built", b.Built ).Prop( "cap", b.Cap );
                    if ( b.Mem.TypeData.IsTurret ) w.Prop( "turret", true );
                }
                string why = ReasonText( b );
                w.Prop( "can_build", why == null );
                if ( why != null ) w.Prop( "reason", why );
                w.EndObject();
            }
            w.EndArray().EndObject();
        }

        /// <summary>
        /// Fills a fleet line up to its cap at the planet (the game picks positions, like
        /// double-clicking the build button), or places a command station.
        /// </summary>
        public static Deferred Build( JsonArgs a )
        {
            RequireLive();
            Faction me = Me;
            Planet planet = StateExporter.FindPlanet( a );
            string want = a.Str( "type" );
            if ( string.IsNullOrEmpty( want ) ) throw new BridgeError( "missing_argument", "'type' is required (type_id or name from get_buildables)" );
            int fleetFilter = a.Has( "fleet" ) ? a.Int( "fleet" ) : -1;

            var list = ListBuildables( planet, me );
            var byType = list.FindAll( b => Matches( want, b.Type.InternalName, b.Type.DisplayName ) );
            // command stations aren't a fleet's line (any mobile flagship at the planet places them): 'fleet' doesn't apply
            var matches = byType.FindAll( b => fleetFilter < 0 || b.IsCommandStation || ( b.Mem != null && b.Mem.Fleet.FleetID == fleetFilter ) );
            if ( matches.Count == 0 && byType.Count > 0 )
            {
                var offers = new SCG.List<string>();
                foreach ( Buildable b in byType )
                    if ( b.Mem != null ) { string n = b.Mem.Fleet.FleetID + " " + StateExporter.Clean( b.Mem.Fleet.GetName() ); if ( !offers.Contains( n ) ) offers.Add( n ); }
                throw new BridgeError( "not_buildable", "fleet " + fleetFilter + " doesn't offer '" + want + "' at " + planet.Name +
                    ( offers.Count > 0 ? "; these fleets do: " + string.Join( ", ", offers ) : "" ) + " (or leave out 'fleet')" );
            }
            if ( matches.Count == 0 )
            {
                BuildSidebarCategory csCat = CommandStationCategory();
                bool isStation = false;
                if ( csCat != null ) foreach ( GameEntityTypeData t in csCat.Items ) if ( Matches( want, t.InternalName, t.DisplayName ) ) isStation = true;
                if ( isStation )
                {
                    GameEntity_Squad remains = StateExporter.MyStationRemains( planet );
                    if ( remains != null )
                        throw new BridgeError( "not_buildable", "your command station's remains are at " + planet.Name + ": " + StateExporter.RemainsNote( remains ) + "; no new one can be placed meanwhile" );
                    if ( planet.GetCommandStationOrNull() != null )
                        throw new BridgeError( "not_buildable", planet.Name + " already has a command station" );
                    if ( MyStationBuilding( planet, me ) != null )
                        throw new BridgeError( "not_buildable", "your command station at " + planet.Name + " is already being built" );
                    if ( DirectBuildHelpers.GetMobileBuilderForPlanet( planet.Factions[me.FactionIndex] ) == null )
                        throw new BridgeError( "not_buildable", "command stations are placed by one of your mobile fleet flagships at the planet, and none is at " + planet.Name + " (move one there first)" );
                }
                throw new BridgeError( "not_buildable", "'" + want + "' is not on " + planet.Name + "'s build menu (see get_buildables)" );
            }
            // Several fleets can offer the same line: prefer one that can still build.
            Buildable pick = matches.Find( b => ReasonText( b ) == null ) ?? matches[0];
            if ( matches.Count > 1 && fleetFilter < 0 && matches.FindAll( b => ReasonText( b ) == null ).Count > 1 )
                throw new BridgeError( "ambiguous", "several fleets offer '" + want + "' here; pass 'fleet' (" +
                    string.Join( ", ", matches.ConvertAll( b => b.Mem != null ? b.Mem.Fleet.FleetID.ToString() : "?" ) ) + ")" );
            string why = ReasonText( pick );
            if ( why != null ) throw new BridgeError( "cannot_build", Name( pick.Type ) + ": " + why );

            if ( pick.IsCommandStation ) return BuildCommandStation( planet, me, pick );

            FleetMembership mem = pick.Mem;
            // Recheck the way the game's own button does, recalculating stacks.
            ArcenRejectionReason r = mem.GetCanBuildAnother( true, mem.EffectiveSquadCap, ExtraFromStacks.Recalculate );
            if ( r == ArcenRejectionReason.FactionDoesNotHaveEnoughCap )
                throw new BridgeError( "cannot_build", Name( pick.Type ) + ": this line is already at its cap here (" + pick.Built + "/" + pick.Cap + "); techs or more fleets raise caps" );
            if ( r != ArcenRejectionReason.Unknown ) throw new BridgeError( "cannot_build", Name( pick.Type ) + ": " + r );

            GameEntity_Squad station = planet.GetCommandStationOrNull();
            if ( station != null && station.GetFactionOrNull_Safe()?.Type == FactionType.AI ) station = null;

            GameCommand cmd = GameCommand.Create( GameCommandTypeTable.Instance.GetRowByName( "AutoPlaceBuildable" ), Source );
            cmd.RelatedFactionIndex = mem.Fleet.Faction.FactionIndex;
            cmd.RelatedIntegers.Add( planet.Index );
            cmd.RelatedIntegers.Add( pick.Builder.PrimaryKeyID );
            cmd.RelatedIntegers.Add( station?.PrimaryKeyID ?? -1 );
            cmd.RelatedIntegers.Add( mem.Fleet.FleetID );
            cmd.RelatedIntegers.Add( mem.UniqueTypeDataDifferentiatorForDuplicates );
            cmd.RelatedString = mem.TypeData.InternalName;
            Queue( mem.Fleet.Faction, cmd );

            int before = pick.Built, cap = pick.Cap;
            CameraDirector.Request( planet, ShotKind.Order, "building " + Name( mem.TypeData ) + " at " + planet.Name );
            BridgeBehaviour.Log( "cmd build " + mem.TypeData.InternalName + " at " + planet.Name + " [" + planet.Index + "] fleet " + mem.Fleet.FleetID + " (" + before + "/" + cap + ")" );
            GameChat.Say( "building " + Name( mem.TypeData ) + " at " + planet.Name + " (" + before + " of " + cap + " now)", planet );
            // The game places them over several frames: answer once the count stops rising (or hits the cap).
            int lastCount = before; float lastChange = UnityEngine.Time.unscaledTime;
            return new Deferred
            {
                TimeoutSeconds = 8f,
                Done = () =>
                {
                    int n = mem.GetCountPresent( true, ExtraFromStacks.Recalculate );
                    float t = UnityEngine.Time.unscaledTime;
                    if ( n != lastCount ) { lastCount = n; lastChange = t; }
                    return n >= cap || ( n > before && t - lastChange > 1f );
                },
                Write = ( w, timedOut ) =>
                {
                    int now = mem.GetCountPresent( true, ExtraFromStacks.Recalculate );
                    w.BeginObject()
                        .Prop( "type_id", mem.TypeData.InternalName ).Prop( "type", Name( mem.TypeData ) )
                        .Prop( "planet", planet.Index ).Prop( "fleet", mem.Fleet.FleetID )
                        .Prop( "before", before ).Prop( "now", now ).Prop( "cap", cap )
                        .Prop( "metal_each", pick.Metal )
                        .Prop( "verified", now > before );
                    w.Prop( "note", now <= before
                        ? "queued, but no new units appeared within 8 s (the game may have found no room to place them)"
                        : now < cap ? "placed " + ( now - before ) + "; the game stopped short of the cap (no room, energy or metal flow?). They finish as metal flows in"
                        : "placed up to the cap as self-building units; they finish as metal flows in" );
                    w.EndObject();
                },
            };
        }

        private static Deferred BuildCommandStation( Planet planet, Faction me, Buildable pick )
        {
            PlanetFaction pf = planet.Factions[me.FactionIndex];
            GameCommand cmd = GameCommand.Create( GameCommandTypeTable.CoreFunctions[CoreFunction.PlaceSelfBuildingUnit], Source );
            cmd.RelatedString2 = pick.Type.InternalName;
            cmd.RelatedIntegers.Add( pf.FleetUsedAtPlanet.FleetID );
            cmd.RelatedEntityIDs.Add( pick.Builder.PrimaryKeyID );
            cmd.RelatedIntegers2.Add( 1 );
            cmd.RelatedPoints.Add( pick.Builder.WorldLocation ); // the game finds a safe spot nearby
            cmd.RelatedMagnitude = 1;
            Queue( cmd );
            CameraDirector.Request( planet, ShotKind.Order, "placing a command station at " + planet.Name );
            BridgeBehaviour.Log( "cmd build command station " + pick.Type.InternalName + " at " + planet.Name + " [" + planet.Index + "]" );
            GameChat.Say( "placing a " + Name( pick.Type ) + " at " + planet.Name, planet );
            bool paused = World.Instance.IsPaused;
            return new Deferred
            {
                // placing takes game time, so while paused there's nothing to wait for
                TimeoutSeconds = paused ? 0f : 3f,
                Done = () => planet.GetCommandStationOrNull() != null,
                Write = ( w, timedOut ) =>
                {
                    GameEntity_Squad cs = planet.GetCommandStationOrNull();
                    w.BeginObject()
                        .Prop( "type_id", pick.Type.InternalName ).Prop( "type", Name( pick.Type ) )
                        .Prop( "planet", planet.Index ).Prop( "metal", pick.Metal )
                        .Prop( "verified", !timedOut );
                    if ( cs != null ) w.Prop( "id", cs.PrimaryKeyID );
                    if ( timedOut ) w.Prop( "note", "queued; the game places it when it finds a spot, which has taken 20-60 game seconds" + ( paused ? " (the game is paused, so not yet)" : "" ) + ", then it builds as metal flows in. Check get_planet_detail later instead of ordering it again" );
                    w.EndObject();
                },
            };
        }

        // ================================================================ chat

        /// <summary>Claude's own words in the game chat: its strategy, what it's about to try, what it thinks happened.</summary>
        public static void Say( JsonWriter w, JsonArgs a )
        {
            string text = ( a.Str( "text" ) ?? "" ).Trim();
            if ( text.Length == 0 ) throw new BridgeError( "bad_args", "say needs text" );
            // the chat renders rich text; keep Claude's words plain and one paragraph
            text = System.Text.RegularExpressions.Regex.Replace( text.Replace( "<", "‹" ).Replace( ">", "›" ), @"\s+", " " );
            bool cut = text.Length > 400;
            if ( cut ) text = text.Substring( 0, 397 ).TrimEnd() + "...";
            Planet p = a.Str( "planet" ) != null ? StateExporter.FindPlanet( a, "planet" ) : null;
            GameChat.Think( text, p );
            BridgeBehaviour.Log( "say: " + text );
            w.BeginObject().Prop( "posted", BridgeSettings.ShowOrdersInChat ).Prop( "chars", text.Length );
            if ( cut ) w.Prop( "note", "cut to 400 characters" );
            if ( !BridgeSettings.ShowOrdersInChat ) w.Prop( "note", "chat messages are turned off in the mod settings; it's still in the activity log" );
            if ( p != null ) w.Prop( "planet", p.Index ).Prop( "planet_name", p.Name );
            w.EndObject();
        }

        /// <summary>
        /// Claude's periodic plan report: opens the galaxy map for ~30 s and posts a titled block of short lines
        /// in the chat (one message per line, so each stays readable).
        /// </summary>
        public static void Report( JsonWriter w, JsonArgs a )
        {
            string raw = a.Str( "text" ) ?? "";
            var lines = new SCG.List<string>();
            foreach ( string part in raw.Replace( "\r", "" ).Split( '\n' ) )
            {
                string t = System.Text.RegularExpressions.Regex.Replace( part.Replace( "<", "‹" ).Replace( ">", "›" ), @"\s+", " " ).Trim().TrimStart( '-', '*', '•' ).Trim();
                if ( t.Length == 0 ) continue;
                if ( t.Length > 300 ) t = t.Substring( 0, 297 ).TrimEnd() + "...";
                lines.Add( t );
            }
            if ( lines.Count == 0 ) throw new BridgeError( "bad_args", "report needs text: a few short lines" );
            bool cut = lines.Count > 8;
            if ( cut ) lines.RemoveRange( 8, lines.Count - 8 );
            int gs = World_AIW2.Instance.GameSecond;
            string title = a.Str( "title" );
            title = string.IsNullOrWhiteSpace( title ) ? "plan at " + ( gs / 60 ) + ":" + ( gs % 60 ).ToString( "00" ) : StateExporter.Clean( title.Replace( "<", "‹" ).Replace( ">", "›" ) );
            CameraDirector.ShowReport( "Claude's plan report" );
            GameChat.Report( title, lines );
            BridgeBehaviour.Log( "report: " + title + " | " + string.Join( " | ", lines ) );
            w.BeginObject().Prop( "posted", BridgeSettings.ShowOrdersInChat ).Prop( "lines", lines.Count ).Prop( "galaxy_map", BridgeSettings.CameraFollowClaude );
            if ( cut ) w.Prop( "note", "only the first 8 lines were posted" );
            if ( !BridgeSettings.ShowOrdersInChat ) w.Prop( "note", "chat messages are turned off in the mod settings; it's still in the activity log" );
            w.EndObject();
        }

        // ================================================================ hacking

        private sealed class HackOption
        {
            public HackingType Type;
            public GameEntity_Squad Target; // null = against the planet; for a target-menu hack, the chosen target
        }

        /// <summary>Sabotage and the like: the sidebar entry opens a list of targets, each an ordinary hack of that target.</summary>
        private static bool IsTargetMenu( HackingType t ) => t.Implementation is HackingImplementation_WithTargetMenu;

        /// <summary>Picks one ship line from the target's ShipGrantsList; passed as the command's RelatedString.</summary>
        private static bool IsShipLineChoice( HackingType t ) => t.ChooseASpecificShipLineToGrant;

        private static bool Unsupported( HackingType t ) =>
            !IsShipLineChoice( t ) && !IsTargetMenu( t ) && !HackMenus.IsMenu( t ) &&
            ( t.ChooseASpecificShipLineToIncreaseCount || t.ChooseASpecificPlanetToTarget || t.ChooseASpecificNecropolisToTarget ||
              t.ChooseASpecificApkalluStructureToTarget || t.Implementation.GetDoesHackRequireASinglularChoiceFromASubmenu() );

        private static bool Hidden( Hackable h ) =>
            h == Hackable.AlreadyHasBeenHacked_Hide || h == Hackable.NeverCanBeHacked_Hide || h == Hackable.NotSureIfHasBeenHackedHacked_Hide;

        private static bool VisibleTo( GameEntity_Squad s, Faction me ) =>
            s != null && ( s.PlanetFaction?.Faction == me || s.GetShouldBeVisibleBasedOnPlanetIntel() );

        /// <summary>The same list as the hacking sidebar (Window_InGameSidebarHacking.OnUpdateHacking), with target menus expanded.</summary>
        private static SCG.List<HackOption> ListHacks( Planet planet, Faction me )
        {
            var result = new SCG.List<HackOption>();
            if ( !StateExporter.Explored( planet ) ) return result;
            var singles = new SCG.HashSet<HackingType>();
            var menuDone = new SCG.HashSet<HackingType>();
            foreach ( GameEntity_Squad entity in planet.Squads( EntityRollupType.Hackable ) )
            {
                if ( !VisibleTo( entity, me ) ) continue;
                foreach ( HackingType type in entity.TypeData.GetListOfHacks() )
                {
                    if ( HackingUtils.GetShouldSkipHackOnSidebar( type, me, planet ) ) continue;
                    if ( !type.GetIsHackValidAgainst( entity, false ) ) continue;
                    if ( type.OnlyShowOncePerPlanetWithMultipleEntitiesGrantingThis && !singles.Add( type ) ) continue;
                    GameEntity_Squad hacker = type.UseClosestHackerForCheck ? HackingUtils.GetPreferredHacker( entity, type, planet, false ) : null;
                    if ( Hidden( type.Implementation.GetCanBeHacked( entity, hacker, entity.Planet, me, type, string.Empty, -1, out string _ ) ) ) continue;
                    if ( IsTargetMenu( type ) ) { if ( menuDone.Add( type ) ) AddMenuTargets( result, type, planet, me ); }
                    else result.Add( new HackOption { Type = type, Target = entity } );
                }
            }
            foreach ( HackingType type in HackingTypeTable.Instance.Rows )
            {
                if ( !type.HackIsAgainstPlanet ) continue;
                if ( HackingUtils.GetShouldSkipHackOnSidebar( type, me, planet ) ) continue;
                if ( type.OnlyShowOncePerPlanetWithMultipleEntitiesGrantingThis && !singles.Add( type ) ) continue;
                GameEntity_Squad hacker = type.UseClosestHackerForCheck ? HackingUtils.GetPreferredHacker( null, type, planet, false ) : null;
                if ( Hidden( type.Implementation.GetCanBeHacked( null, hacker, planet, me, type, string.Empty, -1, out string _ ) ) ) continue;
                if ( IsTargetMenu( type ) ) { if ( menuDone.Add( type ) ) AddMenuTargets( result, type, planet, me ); }
                else result.Add( new HackOption { Type = type, Target = null } );
            }
            return result;
        }

        /// <summary>The submenu's items (HackingImplementation_WithTargetMenu.PopulateItemsToShow), one option each.</summary>
        private static void AddMenuTargets( SCG.List<HackOption> result, HackingType type, Planet planet, Faction me )
        {
            var tmp = GameEntity_Squad.GetTemporarySquadList( "LLMBridge-hackMenuTargets", 10f );
            if ( tmp == null ) return;
            try
            {
                HackingUtils.GetListOfTargetsForHackForPlanet( tmp, planet, me, type );
                for ( int i = 0; i < tmp.Count; i++ )
                {
                    GameEntity_Squad t = tmp[i].GetSquad();
                    if ( !VisibleTo( t, me ) ) continue;
                    result.Add( new HackOption { Type = type, Target = t } );
                }
            }
            finally { GameEntity_Squad.ReleaseTemporarySquadList( tmp ); }
        }

        private static Planet At( HackOption h, Planet planet ) => h.Target?.Planet ?? planet;

        /// <summary>The hack's name with {Target} filled in, as the sidebar shows it.</summary>
        private static string HackName( HackOption h ) => StateExporter.Clean( h.Type.GetDisplayName( h.Target?.TypeData, false ) );

        /// <summary>AIP as the game applies it (GlobalAIWorldBaseInfo.ScaleAIPChange: the galaxy's AIP multiplier).</summary>
        private static double ScaledAip( double aip ) => aip * AIWar2GalaxySettingQuickAccess.AIPMultiplier / 100.0;

        /// <summary>Text from the game's tooltips on one line, cut at a sentence end near max.</summary>
        private static string Short( string s, int max )
        {
            s = StateExporter.Clean( s );
            if ( string.IsNullOrEmpty( s ) ) return null;
            s = System.Text.RegularExpressions.Regex.Replace( s, "\\s+", " " ).Trim();
            if ( s.Length <= max ) return s;
            int cut = s.LastIndexOf( ". ", max );
            return cut > max / 2 ? s.Substring( 0, cut + 1 ) : s.Substring( 0, max - 3 ) + "...";
        }

        /// <summary>What the hack does: the sidebar tooltip's description and its dynamic part (e.g. who an Outguard beacon contacts, at what AIP).</summary>
        private static void WriteHackDesc( JsonWriter w, HackOption h, Planet planet, Faction me )
        {
            string desc = Short( h.Type.GetDescription( h.Target?.TypeData ), 240 );
            if ( desc != null ) w.Prop( "desc", desc );
            string dyn = null;
            try { dyn = Short( h.Type.Implementation.GetDynamicDescription( h.Target, null, At( h, planet ), me, h.Type ), 300 ); }
            catch ( Exception ) { } // some implementations assume a target the sidebar always has
            if ( dyn != null && dyn != desc ) w.Prop( "detail", dyn );
        }

        private static string CanDo( HackOption h, Planet planet )
        {
            if ( Unsupported( h.Type ) ) return "needs a choice from a submenu the bridge doesn't support yet";
            Planet at = At( h, planet );
            string reason = string.Empty;
            if ( !HackingUtils.CalculateCanDoThisHack( ref reason, h.Target, at, h.Type ) )
            {
                if ( string.IsNullOrEmpty( reason ) ) return "not possible right now";
                reason = StateExporter.Clean( reason );
                if ( reason.StartsWith( "No valid hackers", StringComparison.OrdinalIgnoreCase ) ) reason += " " + HackerHint( h.Type, At( h, planet ) );
                else if ( reason.IndexOf( "ongoing hack", StringComparison.OrdinalIgnoreCase ) >= 0 ) reason = OwnHackNote( at ) ?? reason;
                return reason;
            }
            if ( IsTargetMenu( h.Type ) )
            {
                var impl = (HackingImplementation_WithTargetMenu)h.Type.Implementation;
                if ( impl.GetCanHackForThisItem( h.Target, out string r, null, at, h.Type ) != Hackable.CanBeHacked )
                    return string.IsNullOrEmpty( r ) ? "not possible for this target" : StateExporter.Clean( r );
            }
            return null;
        }

        /// <summary>The game says "An ally has an ongoing hack" for your own hacks too: name yours if one runs there.</summary>
        private static string OwnHackNote( Planet at )
        {
            World_AIW2 world = World_AIW2.Instance;
            foreach ( Fleet fleet in world.Fleets( Me, FleetStatus.CenterpieceMustLive ) )
            {
                GameEntity_Squad c = fleet.Centerpiece.GetSquad();
                if ( c == null || c.ActiveHack == null || c.ActiveHack_Planet != at.Index ) continue;
                GameEntity_Squad ht = world.GetEntityByID_Squad( c.ActiveHack_Target );
                string name = StateExporter.Clean( c.ActiveHack.GetDisplayName( ht?.TypeData, false ) );
                int left = -1;
                try { left = c.ActiveHack.GetEffectiveHackDuration( ht, at ) - c.ActiveHack_DurationThusFar; } catch { }
                return "your " + name + " hack (" + StateExporter.Clean( fleet.GetName() ) + ") is still running here" +
                       ( left > 0 ? ", ~" + left + " s left" : "" ) + "; one hack per planet at a time";
            }
            return null;
        }

        /// <summary>Which of your units can do this hack (the tiers HackingUtils.GetPreferredHacker tries).</summary>
        private static string HackerHint( HackingType t, Planet planet = null )
        {
            string why;
            if ( t.HackerMustBeBattlestation ) why = "(needs one of your battlestations or citadels at this planet";
            else
            {
                string who = "a combat fleet flagship";
                if ( t.HackerCanBeBattlestation ) who += ", battlestation";
                if ( t.HackerCanBeSupportFleet ) who += " or support fleet flagship";
                why = "(needs " + who + " of yours at this planet" + ( t.HackerCanBeSupportFleet ? "" : "; support fleets (factory flagships) can't do it" ) +
                      ( t.LocalHackerRequired ? "" : "; without one, your home command station can do it from anywhere" );
            }
            // name the flagships that are there but don't qualify
            if ( planet != null )
            {
                var no = new SCG.List<string>();
                foreach ( Fleet f in World_AIW2.Instance.Fleets( Me, FleetStatus.CenterpieceMustLive ) )
                {
                    GameEntity_Squad c = f.Centerpiece.GetSquad();
                    if ( c == null || c.Planet != planet || !StateExporter.IsListedFleet( f ) ) continue;
                    if ( c.TypeData.SpecialType == SpecialEntityType.MobileSupportFleetFlagship && !t.HackerCanBeSupportFleet )
                        no.Add( StateExporter.Clean( f.GetName() ) + " (" + Name( c.TypeData ) + ") is a support fleet" );
                    else if ( IsBattlestation( c ) && !t.HackerCanBeBattlestation && !t.HackerMustBeBattlestation )
                        no.Add( StateExporter.Clean( f.GetName() ) + " is a battlestation" );
                    else if ( c.GetIsCrippled() ) no.Add( StateExporter.Clean( f.GetName() ) + "'s flagship is crippled" );
                }
                if ( no.Count > 0 ) why += ". Here: " + string.Join( "; ", no );
            }
            return why + ")";
        }

        /// <summary>Why this hacker can't do this hack with this choice, or null (Window_HackChoicesSidebarPopout.GetCanHackForThisLine).</summary>
        private static string CanDoWith( HackOption h, Planet planet, GameEntity_Squad hacker, string choice )
        {
            if ( hacker == null ) return "no hacker available";
            Hackable res = h.Type.Implementation.GetCanBeHacked( h.Target, hacker, At( h, planet ), hacker.GetFactionOrNull_Safe() ?? Me, h.Type,
                choice ?? string.Empty, -1, out string r );
            if ( res == Hackable.CanBeHacked ) return null;
            return string.IsNullOrEmpty( r ) ? "not possible" : StateExporter.Clean( r );
        }

        private static GameEntity_Squad DefaultHacker( HackOption h, Planet planet ) =>
            HackingUtils.CalculateHackerForHack( h.Target, At( h, planet ), h.Type, false );

        private static void WriteHackCost( JsonWriter w, HackOption h, Planet planet )
        {
            Planet at = At( h, planet );
            if ( h.Type.GetIsPerSecondStyleCost() )
                w.Prop( "hacking_per_s", Math.Round( h.Type.GetPerSecondCostToHack( h.Target, at ).ToFloatNonSim(), 2 ), 2 ); // e.g. 0.2 for the Super Terminal
            else
                w.Prop( "hacking_cost", h.Type.GetLumpSumCostToHack( h.Target, at ).IntValue );
            w.Prop( "duration_s", h.Type.GetEffectiveHackDuration( h.Target, at ) );
            if ( h.Type.AIPOnCompletion > 0 ) w.Prop( "aip_on_completion", ScaledAip( h.Type.AIPOnCompletion ), 1 );
            if ( h.Type.InternalName == "SubvertSuperTerminal" && h.Type.EffectPerSecond > FInt.Zero )
                w.Prop( "aip_reduction_per_s", Math.Round( h.Type.EffectPerSecond.ToFloatNonSim(), 2 ), 2 )
                 .Prop( "how_it_works", "AIP drops this much every second the hack runs, and the AI's response grows with it" );
        }

        /// <summary>The ship lines a grant hack offers, as the choice popout shows them (count and strength at your mark).</summary>
        private static void WriteShipLineChoices( JsonWriter w, HackOption h, Planet planet, GameEntity_Squad hacker, Faction me, bool hackPossible )
        {
            if ( !string.IsNullOrEmpty( h.Type.ChoiceText ) ) w.Prop( "choice_text", StateExporter.Clean( h.Type.ChoiceText ) );
            w.Key( "choices" ).BeginArray();
            if ( h.Target != null )
                for ( int j = 0; j < h.Target.ShipGrantsList.Count; j++ )
                {
                    ShipLineEntry entry = h.Target.ShipGrantsList[j];
                    GameEntityTypeData td = entry?.TypeData;
                    if ( td == null ) continue;
                    w.BeginObject();
                    StateExporter.TypeProps( w, td, "name", "choice" );
                    GameEntityTypeData.MarkLevelStats stats = td.MarkStatsFor( me.GetGlobalMarkLevelForShipLine( td ) );
                    if ( stats != null && hacker != null )
                    {
                        int num = entry.GetNumShipsForHackAndHacker( hacker, h.Type );
                        int cap = td.MarkScaleStyle.GetResultingCapFromSquadCapMultiplierList_WhenYouKnowBaseCap( td, num, num, stats.MarkLevel );
                        w.Prop( "mark", (int)stats.MarkLevel.Ordinal ).Prop( "ships", cap )
                         .Prop( "strength", StateExporter.Str( cap * stats.StrengthPerSquad_CalculatedWithNullFleetMembership ) );
                    }
                    double aip = ScaledAip( td.AIPWhenGrantedByHack.ToFloatNonSim() );
                    if ( aip > 0 ) w.Prop( "aip_on_completion", aip, 1 );
                    if ( hackPossible ) // otherwise every choice fails for the hack's own reason
                    {
                        string why = CanDoWith( h, planet, hacker, td.InternalName );
                        w.Prop( "can", why == null );
                        if ( why != null ) w.Prop( "reason", why );
                    }
                    w.EndObject();
                }
            w.EndArray();
        }

        public static void WriteHacks( JsonWriter w, JsonArgs a )
        {
            Faction me = Me;
            Planet planet = StateExporter.FindPlanet( a );
            var list = ListHacks( planet, me );
            w.BeginObject()
                .Prop( "planet", planet.Index ).Prop( "planet_name", planet.Name )
                .Prop( "hacking_points", me.StoredHacking.IntValue );
            int committed = HackingUtils.CalculateActiveHackingCosts( me ).IntValue;
            if ( committed > 0 ) w.Prop( "hacking_committed", committed ); // running hacks pay when they finish

            // Hackers can work remotely (the home command station hacks a neighbour), so look at
            // every flagship / station of mine and keep the hacks aimed at this planet.
            w.Key( "active" ).BeginArray();
            foreach ( Fleet fleet in World_AIW2.Instance.Fleets( FleetStatus.AnyStatus ) )
            {
                if ( fleet.Faction != me ) continue;
                GameEntity_Squad hacker = fleet.Centerpiece.GetSquad();
                if ( hacker == null || hacker.ActiveHack == null || hacker.ActiveHack_Planet != planet.Index ) continue;
                GameEntity_Squad t = World_AIW2.Instance.GetEntityByID_Squad( hacker.ActiveHack_Target );
                w.BeginObject()
                    .Prop( "hack_id", hacker.ActiveHack.InternalName )
                    .Prop( "hack", StateExporter.Clean( hacker.ActiveHack.GetDisplayName( t?.TypeData, false ) ) )
                    .Prop( "hacker_id", hacker.PrimaryKeyID )
                    .Prop( "hacker", Name( hacker.TypeData ) )
                    .Prop( "done_s", hacker.ActiveHack_DurationThusFar )
                    .Prop( "total_s", hacker.ActiveHack.GetEffectiveHackDuration( t, planet ) );
                if ( t != null ) w.Prop( "target_id", t.PrimaryKeyID ).Prop( "target", Name( t.TypeData ) );
                w.EndObject();
            }
            w.EndArray();

            w.Key( "options" ).BeginArray();
            foreach ( HackOption h in list )
            {
                w.BeginObject().Prop( "hack_id", h.Type.InternalName );
                string hname = HackName( h );
                if ( !StateExporter.IdIsName( h.Type.InternalName, hname ) ) w.Prop( "hack", hname );
                WriteHackDesc( w, h, planet, me );
                if ( h.Target != null )
                {
                    w.Prop( "target_id", h.Target.PrimaryKeyID ).Prop( "target", Name( h.Target.TypeData ) );
                    Faction tf = h.Target.GetFactionOrNull_Safe();
                    if ( tf != null && tf != me ) w.Prop( "target_faction", tf.FactionIndex );
                }
                else w.Prop( "target", "planet" );
                WriteHackCost( w, h, planet );
                string why = CanDo( h, planet );
                GameEntity_Squad hacker = DefaultHacker( h, planet );
                if ( hacker != null ) w.Prop( "default_hacker_id", hacker.PrimaryKeyID ).Prop( "default_hacker", Name( hacker.TypeData ) );
                if ( IsShipLineChoice( h.Type ) )
                {
                    w.Prop( "needs_choice", true );
                    WriteShipLineChoices( w, h, planet, hacker, me, why == null );
                }
                else if ( HackMenus.IsMenu( h.Type ) )
                {
                    w.Prop( "needs_choice", true );
                    if ( !string.IsNullOrEmpty( h.Type.ChoiceText ) ) w.Prop( "choice_text", StateExporter.Clean( h.Type.ChoiceText ) );
                    w.Key( "choices" ).BeginArray();
                    foreach ( MenuChoice c in HackMenus.Choices( h.Type, h.Target, At( h, planet ) ) )
                    {
                        w.BeginObject().Prop( "choice", c.Name );
                        if ( !string.IsNullOrEmpty( c.Info ) ) w.Prop( "info", c.Info );
                        if ( !string.IsNullOrEmpty( c.Desc ) ) w.Prop( "desc", c.Desc );
                        if ( !c.Can ) w.Prop( "can", false ).Prop( "reason", string.IsNullOrEmpty( c.Reason ) ? "not possible" : c.Reason );
                        w.EndObject();
                    }
                    w.EndArray();
                }
                w.Prop( "can_hack", why == null );
                if ( why != null ) w.Prop( "reason", why );
                w.EndObject();
            }
            w.EndArray().EndObject();
        }

        /// <summary>Why a hack the game knows isn't offered here: done already (e.g. the planet is already watched) or impossible.</summary>
        private static string HiddenHackNote( string want, Planet planet, Faction me )
        {
            try
            {
                foreach ( HackingType type in HackingTypeTable.Instance.Rows )
                {
                    if ( !Matches( want, type.InternalName, type.GetDisplayName() ) && !Matches( want, type.InternalName, StateExporter.Clean( type.GetDisplayName( null, false ) ) ) ) continue;
                    Hackable res = Hackable.NeverCanBeHacked_Hide;
                    if ( type.HackIsAgainstPlanet ) res = type.Implementation.GetCanBeHacked( null, null, planet, me, type, string.Empty, -1, out string _ );
                    else
                        foreach ( GameEntity_Squad e in planet.Squads( EntityRollupType.Hackable ) )
                        {
                            if ( !VisibleTo( e, me ) || !type.GetIsHackValidAgainst( e, false ) ) continue;
                            res = type.Implementation.GetCanBeHacked( e, null, planet, me, type, string.Empty, -1, out string _ );
                            if ( res == Hackable.AlreadyHasBeenHacked_Hide ) break;
                        }
                    if ( res == Hackable.AlreadyHasBeenHacked_Hide || res == Hackable.NotSureIfHasBeenHackedHacked_Hide )
                        return ": it has already been done here (e.g. the planet is already watched)";
                    return ": it isn't possible here";
                }
            }
            catch { }
            return "";
        }

        private static bool IsBattlestation( GameEntity_Squad s ) =>
            s.TypeData.SpecialType == SpecialEntityType.BattlestationBasic || s.TypeData.SpecialType == SpecialEntityType.BattlestationCitadel;

        /// <summary>A hacker named by fleet, checked against the same rules GetPreferredHacker applies.</summary>
        private static GameEntity_Squad ChosenHacker( JsonArgs a, HackOption opt, Planet planet, Faction me )
        {
            Fleet fleet = StateExporter.FindMyFleet( a, "hacker" );
            GameEntity_Squad hacker = fleet.Centerpiece.GetSquad();
            string fname = StateExporter.Clean( fleet.GetName() );
            if ( hacker == null ) throw new BridgeError( "cannot_hack", fname + " has no flagship or station" );
            HackingType t = opt.Type;
            if ( t.HackerMustBeBattlestation && !IsBattlestation( hacker ) )
                throw new BridgeError( "cannot_hack", "this hack needs a battlestation or citadel as the hacker" );
            if ( !t.HackerMustBeBattlestation && IsBattlestation( hacker ) && !t.HackerCanBeBattlestation )
                throw new BridgeError( "cannot_hack", "a battlestation can't do this hack" );
            if ( hacker.TypeData.SpecialType == SpecialEntityType.MobileSupportFleetFlagship && !t.HackerCanBeSupportFleet )
                throw new BridgeError( "cannot_hack", "a support fleet can't do this hack" );
            Planet at = At( opt, planet );
            if ( hacker.Planet != at )
            {
                bool remoteOk = !t.LocalHackerRequired && hacker == me.GetFirstMatching( EntityRollupType.KingUnitsOnly, false, false );
                if ( !remoteOk ) throw new BridgeError( "cannot_hack", fname + " must be at " + at.Name + " to hack there" );
            }
            return hacker;
        }

        public static Deferred Hack( JsonArgs a )
        {
            RequireLive();
            Faction me = Me;
            Planet planet = StateExporter.FindPlanet( a );
            string want = a.Str( "hack" );
            if ( string.IsNullOrEmpty( want ) ) throw new BridgeError( "missing_argument", "'hack' is required (hack_id or name from get_hacks)" );
            int targetId = a.Has( "target" ) ? a.Int( "target" ) : -1;

            var list = ListHacks( planet, me ).FindAll( h => ( Matches( want, h.Type.InternalName, h.Type.GetDisplayName() ) || Matches( want, h.Type.InternalName, HackName( h ) ) ) &&
                                                         ( targetId < 0 || ( h.Target != null && h.Target.PrimaryKeyID == targetId ) ) );
            if ( list.Count == 0 )
                throw new BridgeError( "not_hackable", "no hack '" + want + "'" + ( targetId >= 0 ? " against " + targetId : "" ) + " at " + planet.Name +
                    HiddenHackNote( want, planet, me ) + " (see get_hacks)" );
            if ( list.Count > 1 )
                throw new BridgeError( "ambiguous", "several targets for '" + want + "'; pass 'target' (" +
                    string.Join( ", ", list.ConvertAll( h => h.Target != null ? h.Target.PrimaryKeyID + " " + Name( h.Target.TypeData ) : "planet" ) ) + ")" );
            HackOption opt = list[0];
            Planet at = At( opt, planet );
            string why = CanDo( opt, planet );
            if ( why != null ) throw new BridgeError( "cannot_hack", why );

            // the ship line to take, for grant hacks
            string choice = null, choiceName = null;
            if ( IsShipLineChoice( opt.Type ) )
            {
                string wantChoice = a.Str( "choice" );
                var names = new SCG.List<string>();
                if ( opt.Target != null )
                    foreach ( ShipLineEntry e in opt.Target.ShipGrantsList )
                    {
                        if ( e?.TypeData == null ) continue;
                        names.Add( e.TypeData.InternalName );
                        if ( choice == null && Matches( wantChoice, e.TypeData.InternalName, e.TypeData.DisplayName ) )
                        { choice = e.TypeData.InternalName; choiceName = Name( e.TypeData ); }
                    }
                if ( string.IsNullOrEmpty( wantChoice ) )
                    throw new BridgeError( "missing_argument", "this hack needs 'choice', one of: " + string.Join( ", ", names ) );
                if ( choice == null )
                    throw new BridgeError( "bad_argument", "no choice '" + wantChoice + "'; one of: " + string.Join( ", ", names ) );
            }
            else if ( HackMenus.IsMenu( opt.Type ) )
                return MenuHack( a, opt, planet );
            else if ( a.Has( "choice" ) )
                throw new BridgeError( "bad_argument", "this hack takes no 'choice'" );

            GameEntity_Squad hacker = a.Has( "hacker" ) ? ChosenHacker( a, opt, planet, me ) : DefaultHacker( opt, planet );
            if ( hacker == null ) throw new BridgeError( "cannot_hack", "no hacker available at " + at.Name );
            string whyNot = CanDoWith( opt, planet, hacker, choice );
            if ( whyNot != null ) throw new BridgeError( "cannot_hack", whyNot );

            // the payload HackingUtils.TryDoHack builds
            GameCommand cmd = Create( BaseGameCommand.Code.SetActiveHack );
            cmd.RelatedString2 = opt.Type.InternalName;
            cmd.RelatedEntityIDs.Add( hacker.PrimaryKeyID );
            cmd.RelatedIntegers4.Add( opt.Type.HackIsAgainstPlanet ? -1 : opt.Target.PrimaryKeyID );
            cmd.RelatedIntegers4.Add( at.Index );
            if ( choice != null ) cmd.RelatedString = choice;
            Queue( cmd );

            int hackerId = hacker.PrimaryKeyID;
            ClaudeHackers.Add( hackerId );
            string hackerName = Name( hacker.TypeData );
            CameraDirector.Request( at, ShotKind.Order, "hacking at " + at.Name );
            BridgeBehaviour.Log( "cmd hack " + opt.Type.InternalName + " at " + at.Name + " [" + at.Index + "] target " +
                                 ( opt.Target != null ? opt.Target.PrimaryKeyID + " " + Name( opt.Target.TypeData ) : "planet" ) +
                                 ( choice != null ? " choice " + choice : "" ) + " by " + hackerId + " " + hackerName );
            GameChat.Say( "hacking " + HackName( opt ) +
                ( opt.Target != null ? " on " + Name( opt.Target.TypeData ) : "" ) + " at " + at.Name +
                ( choiceName != null ? " for " + choiceName : "" ), at );
            return new Deferred
            {
                Done = () => World_AIW2.Instance.GetEntityByID_Squad( hackerId )?.ActiveHack == opt.Type,
                Write = ( w, timedOut ) =>
                {
                    w.BeginObject()
                        .Prop( "hack_id", opt.Type.InternalName )
                        .Prop( "hack", HackName( opt ) )
                        .Prop( "planet", at.Index )
                        .Prop( "hacker_id", hackerId ).Prop( "hacker", hackerName );
                    if ( opt.Target != null ) w.Prop( "target_id", opt.Target.PrimaryKeyID ).Prop( "target", Name( opt.Target.TypeData ) );
                    if ( choice != null ) w.Prop( "choice", choice ).Prop( "choice_name", choiceName );
                    WriteHackCost( w, opt, planet );
                    w.Prop( "verified", !timedOut );
                    if ( timedOut ) w.Prop( "note", "queued, but the hack hadn't started within 3 s" );
                    w.EndObject();
                },
            };
        }

        /// <summary>A submenu hack: the menu's own DoHack starts it, with the hacker the game picks.</summary>
        private static Deferred MenuHack( JsonArgs a, HackOption opt, Planet planet )
        {
            Planet at = At( opt, planet );
            var choices = HackMenus.Choices( opt.Type, opt.Target, at );
            string names = string.Join( ", ", choices.ConvertAll( c => c.Name ) );
            string want = a.Str( "choice" );
            if ( string.IsNullOrEmpty( want ) ) throw new BridgeError( "missing_argument", "this hack needs 'choice', one of: " + names );
            MenuChoice pick = HackMenus.Find( choices, want );
            if ( pick == null ) throw new BridgeError( "bad_argument", "no choice '" + want + "'; one of: " + names );
            if ( !pick.Can ) throw new BridgeError( "cannot_hack", pick.Name + ": " + ( pick.Reason ?? "not possible" ) );
            if ( a.Has( "hacker" ) ) throw new BridgeError( "bad_argument", "this hack uses the hacker the game picks; leave out 'hacker'" );
            GameEntity_Squad hacker = DefaultHacker( opt, planet );
            if ( hacker == null ) throw new BridgeError( "cannot_hack", "no hacker available at " + at.Name + " " + HackerHint( opt.Type ) );

            HackMenus.Do( opt.Type, opt.Target, at, pick.Index );

            int hackerId = hacker.PrimaryKeyID;
            ClaudeHackers.Add( hackerId );
            string hackName = HackName( opt );
            CameraDirector.Request( at, ShotKind.Order, "hacking at " + at.Name );
            BridgeBehaviour.Log( "cmd hack " + opt.Type.InternalName + " at " + at.Name + " [" + at.Index + "] choice " + pick.Name + " (menu)" );
            GameChat.Say( "hacking " + hackName + " at " + at.Name + ": " + pick.Name, at );
            return new Deferred
            {
                Done = () => World_AIW2.Instance.GetEntityByID_Squad( hackerId )?.ActiveHack == opt.Type,
                Write = ( w, timedOut ) =>
                {
                    w.BeginObject().Prop( "hack_id", opt.Type.InternalName ).Prop( "hack", hackName )
                        .Prop( "planet", at.Index ).Prop( "choice", pick.Name ).Prop( "hacker_id", hackerId ).Prop( "hacker", Name( hacker.TypeData ) );
                    if ( opt.Target != null ) w.Prop( "target_id", opt.Target.PrimaryKeyID ).Prop( "target", Name( opt.Target.TypeData ) );
                    WriteHackCost( w, opt, planet );
                    w.Prop( "verified", !timedOut );
                    if ( timedOut ) w.Prop( "note", "the game didn't start the hack within 3 s (a popup open in the game blocks it)" );
                    w.EndObject();
                },
            };
        }

        // ================================================================ science

        private static int TechLevel( Faction me, TechUpgrade t ) =>
            me.TechUnlocks[t.RowIndexNonSim] + me.FreeTechUnlocks[t.RowIndexNonSim];

        private static TechUpgrade FindTech( string want )
        {
            foreach ( TechUpgrade t in TechUpgradeTable.Instance.SortedTechUpgrades )
                if ( Matches( want, t.InternalName, t.GetDisplayName() ) ) return t;
            return null;
        }

        public static void WriteTechs( JsonWriter w, JsonArgs a )
        {
            Faction me = Me;
            bool all = a.Bool( "all", false );
            bool rejectUseless = me.RejectTechUpgradesThatBenefitNothing_Safe();
            w.BeginObject().Prop( "science", me.StoredScience.IntValue );

            // the ship lines in your fleets, merged across fleets: what each tech would improve
            var lines = new SCG.Dictionary<GameEntityTypeData, int[]>(); // type -> [ships, highest mark]
            foreach ( Fleet fleet in World_AIW2.Instance.Fleets( me, FleetStatus.CenterpieceMustLive ) )
                foreach ( FleetMembership mem in fleet.MemberGroupsSorted_NonSim_ForUIOnly_SeriouslyDoNotCallFromBGCode() )
                {
                    if ( mem.TypeData == null ) continue;
                    int n = mem.GetCountPresent( true, ExtraFromStacks.Recalculate );
                    if ( n <= 0 && mem.EffectiveSquadCap <= 0 ) continue;
                    if ( !lines.TryGetValue( mem.TypeData, out int[] v ) ) lines[mem.TypeData] = v = new int[2];
                    v[0] += n;
                    v[1] = Math.Max( v[1], mem.EffectiveMark );
                }

            w.Key( "techs" ).BeginArray();
            foreach ( TechUpgrade t in TechUpgradeTable.Instance.SortedTechUpgrades )
            {
                if ( !t.IsVisibleOnMenus || t.IsConsideredBlank ) continue;
                ArcenRejectionReason r = me.GetCanUnlockTech( t, rejectUseless, out int cost );
                int level = TechLevel( me, t );
                bool maxed = r == ArcenRejectionReason.TechIsAlreadyFullyUnlocked;
                if ( !all && ( maxed || ( r == ArcenRejectionReason.NoFleetsOfMineWouldUseThis && level <= 0 ) ) ) continue;
                w.BeginObject()
                    .Prop( "tech_id", t.InternalName )
                    .Prop( "tech", StateExporter.Clean( t.GetDisplayName() ) )
                    .Prop( "level", level );
                if ( maxed ) w.Prop( "maxed", true );
                else
                {
                    w.Prop( "cost", cost ).Prop( "can_unlock", r == ArcenRejectionReason.Unknown );
                    if ( r != ArcenRejectionReason.Unknown ) w.Prop( "reason", r.ToString() );
                }
                // lines it improves, biggest first: "name xN (mkM)"
                var helps = new SCG.List<SCG.KeyValuePair<GameEntityTypeData, int[]>>();
                foreach ( var kv in lines ) if ( kv.Key.TechUpgradesThatBenefitMe.Contains( t ) ) helps.Add( kv );
                if ( helps.Count > 0 )
                {
                    helps.Sort( ( x, y ) => y.Value[0].CompareTo( x.Value[0] ) );
                    w.Key( "helps" ).BeginArray();
                    for ( int i = 0; i < helps.Count && i < 8; i++ )
                        w.Value( Name( helps[i].Key ) + " x" + helps[i].Value[0] + " (mk" + helps[i].Value[1] + ")" );
                    if ( helps.Count > 8 ) w.Value( "+" + ( helps.Count - 8 ) + " more lines" );
                    w.EndArray();
                }
                w.EndObject();
            }
            w.EndArray();
            if ( !all ) w.Prop( "note", "maxed techs and techs nothing of yours uses are left out (all: true lists them)" );
            w.EndObject();
        }

        public static Deferred UnlockTech( JsonArgs a )
        {
            RequireLive();
            Faction me = Me;
            string want = a.Str( "tech" );
            if ( string.IsNullOrEmpty( want ) ) throw new BridgeError( "missing_argument", "'tech' is required (tech_id or name from get_techs)" );
            TechUpgrade t = FindTech( want );
            if ( t == null ) throw new BridgeError( "unknown_tech", "no tech '" + want + "' (see get_techs)" );
            ArcenRejectionReason r = me.GetCanUnlockTech( t, me.RejectTechUpgradesThatBenefitNothing_Safe(), out int cost );
            if ( r != ArcenRejectionReason.Unknown ) throw new BridgeError( "cannot_unlock", StateExporter.Clean( t.GetDisplayName() ) + ": " + r + " (cost " + cost + ", science " + me.StoredScience.IntValue + ")" );

            int before = TechLevel( me, t );
            GameCommand cmd = Create( BaseGameCommand.Code.UnlockTech );
            cmd.RelatedFactionIndex = me.FactionIndex;
            cmd.RelatedString = t.InternalName;
            Queue( cmd );
            BridgeBehaviour.Log( "cmd unlock_tech " + t.InternalName + " (level " + before + " -> " + ( before + 1 ) + ", cost " + cost + ")" );
            return new Deferred
            {
                Done = () => TechLevel( me, t ) > before,
                Write = ( w, timedOut ) =>
                {
                    w.BeginObject()
                        .Prop( "tech_id", t.InternalName )
                        .Prop( "tech", StateExporter.Clean( t.GetDisplayName() ) )
                        .Prop( "level", TechLevel( me, t ) )
                        .Prop( "cost", cost )
                        .Prop( "science_left", me.StoredScience.IntValue )
                        .Prop( "verified", !timedOut );
                    if ( timedOut ) w.Prop( "note", "queued, but the level hadn't changed within 3 s" );
                    w.EndObject();
                },
            };
        }
    }
}
