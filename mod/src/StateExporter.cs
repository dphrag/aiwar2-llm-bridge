using System;
using System.Text.RegularExpressions;
using Arcen.AIW2.Core;
using Arcen.AIW2.External;
using Arcen.Universal;
using SCG = System.Collections.Generic;

namespace LLMBridge
{
    /// <summary>
    /// Builds JSON views of the game from the local player's point of view. Main thread only.
    ///
    /// Fog of war: only what the shipped UI would show the player. All planets, names and
    /// links are on the galaxy map. Owner, mark and strengths only once a planet is explored
    /// (Planet.IntelLevel). Entities only if GetShouldBeVisibleBasedOnPlanetIntel(). Hostile cloaked
    /// ships only as a count and strength, like the sidebar does. Waves only once the player is
    /// being alerted (playerBeingAlerted).
    ///
    /// Strengths are divided by 1000, which is how the game displays them.
    /// </summary>
    public static class StateExporter
    {
        // ---------------------------------------------------------------- context

        /// <summary>Null when a single-player game is running, otherwise why not.</summary>
        public static string WhyNotInGame()
        {
            if ( World.Instance == null || !World.Instance.IsLoaded ) return "no game is loaded";
            if ( World_AIW2.Instance == null ) return "no game is loaded";
            if ( ArcenNetworkAuthority.DesiredStatus != DesiredMultiplayerStatus.SinglePlayerOnly ) return "the bridge only runs in single-player games";
            if ( World_AIW2.Instance.GetLocalPlayerFactionOrNull() == null ) return "no local player faction (spectating or still loading)";
            return null;
        }

        public static Faction Me => World_AIW2.Instance.GetLocalPlayerFactionOrNull();

        // ---------------------------------------------------------------- helpers

        private static readonly Regex RichText = new Regex( "<[^>]*>", RegexOptions.Compiled );
        public static string Clean( string s ) => s == null ? null : RichText.Replace( s, "" ).Trim();

        public static double Str( FInt strength ) => strength.IntValue / 1000.0;
        public static double Str( int strength ) => strength / 1000.0;

        public static string IntelName( PlanetIntelLevel l )
        {
            switch ( l )
            {
                case PlanetIntelLevel.Unexplored: return "unexplored";
                case PlanetIntelLevel.ExploredByNaturalMeans: return "explored";
                case PlanetIntelLevel.ExploredByDistantHacking: return "explored_by_hacking";
                case PlanetIntelLevel.CurrentlyWatched: return "watched";
                case PlanetIntelLevel.WatchedUntilReconquered: return "watched_until_reconquered";
                case PlanetIntelLevel.PermanentlyWatched: return "permanently_watched";
                default: return l.ToString();
            }
        }

        public static bool Explored( Planet p ) => p.IntelLevel > PlanetIntelLevel.Unexplored;
        public static bool Watched( Planet p ) => p.IntelLevel >= PlanetIntelLevel.CurrentlyWatched;

        public static Planet FindPlanet( JsonArgs a, string key = "planet" )
        {
            object raw = a.Raw( key );
            if ( raw == null ) throw new BridgeError( "missing_argument", "'" + key + "' is required (planet index or name)" );
            if ( raw is double d )
            {
                Planet byIndex = World_AIW2.Instance.GetPlanetByIndex( (short)d );
                if ( byIndex == null ) throw new BridgeError( "unknown_planet", "no planet with index " + (int)d );
                return byIndex;
            }
            string name = Convert.ToString( raw ).Trim();
            if ( short.TryParse( name, out short idx ) )
            {
                Planet byIndex = World_AIW2.Instance.GetPlanetByIndex( idx );
                if ( byIndex != null ) return byIndex;
            }
            foreach ( Planet p in World_AIW2.Instance.Planets( false ) )
                if ( string.Equals( p.Name, name, StringComparison.OrdinalIgnoreCase ) )
                    return p;
            throw new BridgeError( "unknown_planet", "no planet named '" + name + "'" );
        }

        public static Fleet FindMyFleet( JsonArgs a, string key = "fleet" )
        {
            Faction me = Me;
            object raw = a.Raw( key );
            if ( raw == null ) throw new BridgeError( "missing_argument", "'" + key + "' is required (fleet id or name)" );
            string asText = Convert.ToString( raw, System.Globalization.CultureInfo.InvariantCulture ).Trim();
            bool isId = int.TryParse( asText, out int id );
            foreach ( Fleet f in World_AIW2.Instance.Fleets( me, FleetStatus.CenterpieceMustLive ) )
            {
                if ( !IsListedFleet( f ) ) continue;
                if ( isId && f.FleetID == id ) return f;
                if ( !isId && string.Equals( Clean( f.GetName() ), asText, StringComparison.OrdinalIgnoreCase ) ) return f;
            }
            throw new BridgeError( "unknown_fleet", "you have no fleet '" + asText + "'" );
        }

        /// <summary>Same filter as the Fleets sidebar.</summary>
        public static bool IsListedFleet( Fleet fleet )
        {
            switch ( fleet.Category )
            {
                case FleetCategory.PlayerMobile:
                case FleetCategory.PlayerCustomCityFedMobile:
                case FleetCategory.PlayerCustomUnattachedMobile:
                case FleetCategory.PlayerBattlestation:
                case FleetCategory.PlayerPlanetaryCommand:
                case FleetCategory.PlayerCustomCity:
                    return true;
                default:
                    return false;
            }
        }

        private static string FleetKind( Fleet fleet )
        {
            switch ( fleet.Category )
            {
                case FleetCategory.PlayerMobile:
                case FleetCategory.PlayerCustomCityFedMobile:
                case FleetCategory.PlayerCustomUnattachedMobile:
                    return "mobile";
                case FleetCategory.PlayerBattlestation: return "battlestation";
                case FleetCategory.PlayerPlanetaryCommand: return "planetary";
                case FleetCategory.PlayerCustomCity: return "city";
                default: return fleet.Category.ToString();
            }
        }

        // ---------------------------------------------------------------- get_state

        public static void WriteState( JsonWriter w )
        {
            Faction me = Me;
            World_AIW2 world = World_AIW2.Instance;

            w.BeginObject();

            w.Key( "time" ).BeginObject()
                .Prop( "game_second", world.GameSecond )
                .Prop( "paused", World.Instance.IsPaused )
                .Prop( "speed_offset", (int)world.GameSpeedDifferentialFromDefault )
                .EndObject();

            w.Key( "me" ).BeginObject()
                .Prop( "faction", me.FactionIndex )
                .Prop( "name", Clean( me.GetDisplayName() ) )
                .EndObject();

            w.Key( "resources" ); WriteResources( w, me );
            w.Key( "aip" ); WriteAIP( w );
            w.Key( "threat" ); WriteThreatTotals( w, me );
            w.Key( "waves" ); WriteWaves( w );
            string outcome = Outcome();
            if ( outcome != null ) w.Prop( "game_over", outcome );
            w.Key( "ai_kings" ); WriteAIKings( w, me );
            WriteFleets( w, me );
            WritePlanetList( w, me );

            w.EndObject();
        }

        private static void WriteResources( JsonWriter w, Faction me )
        {
            float secPerFrame = World_AIW2.Instance.SimulationProfile.SecondsPerFrameNonSim;
            double income = secPerFrame > 0 ? me.LastFrame_MetalProduced.ToFloatNonSim() / secPerFrame : 0;
            double spend = secPerFrame > 0 ? me.LastFrame_MetalSpent.ToFloatNonSim() / secPerFrame : 0;
            double science = secPerFrame > 0 ? me.LastFrame_ScienceProduced.ToFloatNonSim() / secPerFrame : 0;
            double hacking = secPerFrame > 0 ? me.LastFrame_HackingProduced.ToFloatNonSim() / secPerFrame : 0;
            long scienceLeft = 0;
            var counted = new SCG.HashSet<short>();
            try
            {
                for ( int i = 0; i < me.PlanetsHavingScienceExtracted.Count; i++ )
                {
                    Planet ep = me.PlanetsHavingScienceExtracted[i];
                    if ( ep != null && counted.Add( ep.Index ) ) scienceLeft += ep.GetScienceLeftForHumans().IntValue;
                }
            }
            catch { } // rebuilt by the sim from time to time
            foreach ( Planet mp in World_AIW2.Instance.Planets( false ) )
                if ( mp.GetControllingFaction() == me && counted.Add( mp.Index ) ) scienceLeft += mp.GetScienceLeftForHumans().IntValue;

            w.BeginObject()
                .Prop( "metal", me.StoredMetal.IntValue )
                .Prop( "metal_storage", Num( me.MetalStorage ) )
                .Prop( "metal_income_per_s", income, 0 )
                .Prop( "metal_spend_per_s", spend, 0 )
                .Prop( "energy_net", Num( me.NetEnergy ) )
                .Prop( "energy_produced", Num( me.EnergyProduction ) )
                .Prop( "energy_used", Num( me.EnergyConsumption ) )
                .Prop( "science", me.StoredScience.IntValue )
                .Prop( "science_income_per_s", science, 1 )
                // science comes out of each planet's pool and stops when it's empty (the resource bar's tooltip)
                .Prop( "science_left_to_extract", scienceLeft )
                .Prop( "hacking", me.StoredHacking.IntValue )
                .Prop( "hacking_income_per_s", hacking, 1 );
            int committed = HackingUtils.CalculateActiveHackingCosts( me ).IntValue;
            if ( committed > 0 ) w.Prop( "hacking_committed", committed ); // running hacks pay when they finish
            w.EndObject();
        }

        private static long Num( FInt v ) => v.IntValue;
        private static long Num( int v ) => v;
        private static long Num( long v ) => v;

        private static void WriteAIP( JsonWriter w )
        {
            GlobalAIWorldBaseInfo ai = GlobalAIWorldBaseInfo.Instance;
            w.BeginObject();
            if ( ai != null )
            {
                w.Prop( "current", FactionUtilityMethods.Instance.GetCurrentAIP().IntValue )
                 .Prop( "total", ai.AIProgress_Total.IntValue )
                 .Prop( "floor", ai.AIProgress_Floor.IntValue )
                 .Prop( "reduction", ai.AIProgress_Reduction.IntValue );
            }
            w.EndObject();
        }

        /// <summary>The top bar's Threat counter: hostile threat strength summed over all planets.</summary>
        private static void WriteThreatTotals( JsonWriter w, Faction me )
        {
            long vsHumans = 0, vsOthers = 0;
            foreach ( Planet planet in World_AIW2.Instance.Planets( false ) )
            {
                var data = planet.GetPlanetFactionForFaction( me ).DataByStance[FactionStance.Hostile];
                if ( data.RelativeToHumanTeam_ThreatStrength > 0 ) vsHumans += data.RelativeToHumanTeam_ThreatStrength;
                if ( data.RelativeToOtherFaction_ThreatStrength > 0 ) vsOthers += data.RelativeToOtherFaction_ThreatStrength;
            }
            w.BeginObject()
                .Prop( "against_humans", vsHumans / 1000.0 )
                .Prop( "against_others", vsOthers / 1000.0 );
            // the part you can locate: explored planets' threat as get_state shows it; the rest is out of sight
            bool minimalFog = AIWar2GalaxySettingQuickAccess.GalaxyMinimalFogOfWar;
            long located = 0;
            var where = new SCG.List<SCG.KeyValuePair<int, int>>();
            foreach ( Planet planet in World_AIW2.Instance.Planets( false ) )
            {
                if ( !Watched( planet ) ) continue;
                Window_InGameHoverPlanetInfo.GetPlanetFactionalData( planet, out int threat, out int _, out int _, out int _, out int _, out int _,
                    out Faction _, out Faction _, out Faction _, minimalFog );
                if ( threat >= 100 ) { where.Add( new SCG.KeyValuePair<int, int>( planet.Index, threat ) ); located += threat; }
            }
            if ( where.Count > 0 )
            {
                where.Sort( ( a, b ) => b.Value.CompareTo( a.Value ) );
                w.Key( "in_sight" ).BeginArray();
                foreach ( var kv in where ) w.BeginArray().Value( kv.Key ).Value( Str( kv.Value ) ).EndArray();
                w.EndArray();
            }
            if ( vsHumans > located ) w.Prop( "out_of_sight", ( vsHumans - located ) / 1000.0 );
            w.EndObject();
        }

        private static void WriteWaves( JsonWriter w )
        {
            int now = World_AIW2.Instance.GameSecond;
            w.BeginArray();
            foreach ( PlannedWave wave in WaveUtils.KnownWavesAgainstHumanWorlds ) // only playerBeingAlerted
            {
                Faction from = World_AIW2.Instance.GetFactionByIndex( wave.SendingFactionIndex );
                w.BeginObject();
                w.Prop( "target", (int)wave.targetPlanetIdx );
                Planet target = World_AIW2.Instance.GetPlanetByIndex( wave.targetPlanetIdx );
                if ( target != null ) w.Prop( "target_name", target.Name );
                if ( !wave.isActuallyACrossPlanetAttack && wave.planetWithWarpGateIdx >= 0 )
                    w.Prop( "from_planet", (int)wave.planetWithWarpGateIdx );
                if ( from != null ) w.Prop( "from_faction", from.FactionIndex );
                w.Prop( "launch_in_s", Math.Max( 0, wave.gameTimeInSecondsForLaunchWave - now ) );
                if ( wave.isActuallyACrossPlanetAttack ) w.Prop( "kind", "cross_planet_attack" ).Key( "strength" ).Null();
                else
                {
                    w.Prop( "kind", wave.isReconquestWave ? "reconquest" : wave.isExogalacticWormholeWave ? "exogalactic" : wave.IsAstroTrainWave ? "astro_train" : "wave" );
                    if ( from != null ) w.Prop( "strength", Str( wave.CalculateStrengthOfWave( from ) ) );
                }
                w.EndObject();
            }
            w.EndArray();
        }

        private static void WriteFactions( JsonWriter w, Faction me )
        {
            w.BeginArray();
            for ( int i = 0; i < World_AIW2.Instance.Factions.Count; i++ )
            {
                Faction f = World_AIW2.Instance.Factions[i];
                if ( f == null || f.Type == FactionType.NaturalObject ) continue;
                w.BeginObject()
                    .Prop( "i", f.FactionIndex )
                    .Prop( "name", Clean( f.GetDisplayName() ) )
                    .Prop( "type", f.Type.ToString() )
                    .Prop( "stance", Stance( f, me ) );
                if ( f.FactionIsDefeated ) w.Prop( "defeated", true );
                w.EndObject();
            }
            w.EndArray();
        }

        public static string Stance( Faction f, Faction me )
        {
            if ( f == me ) return "me";
            if ( f.GetIsHostileToLocalFaction() ) return "hostile";
            if ( f.GetIsFriendlyToLocalFaction() ) return "friendly";
            return "neutral";
        }

        private static void WriteFleets( JsonWriter w, Faction me )
        {
            w.Key( "fleets" ).BeginArray();
            foreach ( Fleet fleet in World_AIW2.Instance.Fleets( me, FleetStatus.CenterpieceMustLive ) )
            {
                if ( !IsListedFleet( fleet ) ) continue;
                WriteFleetHeader( w, fleet );
                w.EndObject();
            }
            w.EndArray();
        }

        /// <summary>Opens an object with the fleet's summary fields; caller closes it.</summary>
        private static void WriteFleetHeader( JsonWriter w, Fleet fleet )
        {
            GameEntity_Squad flagship = fleet.Centerpiece.GetSquad();
            w.BeginObject()
                .Prop( "id", fleet.FleetID )
                .Prop( "name", Clean( fleet.GetName() ) )
                .Prop( "kind", FleetKind( fleet ) );
            if ( flagship != null )
            {
                if ( flagship.Planet != null ) w.Prop( "planet", (int)flagship.Planet.Index );
                Planet dest = flagship.GetDestinationPlanet();
                if ( dest != null && dest != flagship.Planet ) w.Prop( "destination", (int)dest.Index );
                w.Prop( "flagship_id", flagship.PrimaryKeyID )
                 .Prop( "flagship", Clean( flagship.TypeData.DisplayName ) );
                if ( flagship.SecondsSpentAsRemains >= 0 )
                    w.Prop( "flagship_state", "remains" ).Prop( "rebuild", RemainsNote( flagship ) );
                else if ( flagship.GetIsCrippled() ) w.Prop( "crippled", true );
                else
                {
                    int max = flagship.GetMaxHullPoints();
                    int hp = max > 0 ? (int)Math.Ceiling( 100.0 * flagship.GetCurrentHullPoints() / max ) : 100;
                    if ( hp < 100 ) w.Prop( "flagship_hp", hp );
                }
                if ( fleet.Behavior == FleetBehavior.WardenMode ) w.Prop( "fleet_behavior", "warden (the game moves it to defend your planets)" );
                else if ( fleet.Behavior == FleetBehavior.HunterMode ) w.Prop( "fleet_behavior", "hunter (the game sends it after enemies)" );
                if ( FleetKind( fleet ) == "mobile" && flagship.Planet != null )
                {
                    // ships travel at their own speeds: say when they aren't all with the flagship
                    int away = 0, pursuit = 0, attackMove = 0, n = 0;
                    foreach ( GameEntity_Squad s in fleet.Entities )
                    {
                        if ( s == null || s == flagship || !s.TypeData.IsMobile || s.DataForMark.Speed <= 0 ) continue;
                        if ( s.TypeData.FleetMembershipStyle == FleetMembershipStyle.Planetary ) continue;
                        int c = 1 + s.ExtraStackedSquadsInThis;
                        n += c;
                        // away: on another planet, or heading somewhere the flagship isn't (a group move that is
                        // still forming up at the start counts as together)
                        Planet d = s.GetDestinationPlanet();
                        Planet fd = dest ?? flagship.Planet;
                        if ( s.Planet != flagship.Planet || ( d != null && d != s.Planet && d != fd ) ) away += c;
                        EntityBehaviorType b = s.Orders.Behavior;
                        if ( b == EntityBehaviorType.Attacker_Full ) pursuit += c;
                        else if ( b == EntityBehaviorType.Attacker_PursueOnlyInRange ) attackMove += c;
                    }
                    if ( away > 0 ) w.Prop( "ships_not_with_flagship", away );
                    if ( n > 0 && pursuit * 2 > n ) w.Prop( "mode", "pursuit" );
                    else if ( n > 0 && attackMove * 2 > n ) w.Prop( "mode", "attack_move" );
                    else if ( pursuit + attackMove > 0 )
                        w.Prop( "mode", "mixed: " + pursuit + " pursuit, " + attackMove + " attack_move, " + ( n - pursuit - attackMove ) + " normal" );
                }
            }
            w.Prop( "strength", Str( fleet.GetCurrentStrengthOfFleet_ForUIOnly( true ) ) );
        }

        /// <summary>When destroyed remains of yours rebuild (GameEntity_Squad.GetCannotRebuildRemainsReason, as the unit tooltip says it).</summary>
        public static string RemainsNote( GameEntity_Squad s )
        {
            int secs = s.SecondsSpentAsRemains;
            int withEnemies = ExternalConstants.Instance.Balance_SecondsAfterDeathBeforeRebuilding;
            int noEnemies = ExternalConstants.Instance.Balance_SecondsAfterDeathBeforeRebuildingNoEnemies;
            ArcenRejectionReason r = s.GetCannotRebuildRemainsReason();
            switch ( r )
            {
                case ArcenRejectionReason.Unknown: return "rebuilding now";
                case ArcenRejectionReason.CannotRebuild_NoEnemiesHereAndNotBeenLongEnough: return "rebuilds by itself in ~" + Math.Max( 0, noEnemies - secs ) + " s";
                case ArcenRejectionReason.CannotRebuild_YesEnemiesHereAndNotBeenLongEnough:
                    return "enemies here: rebuilds by itself in ~" + Math.Max( 0, withEnemies - secs ) + " s, or once they leave (" + noEnemies + " s after death)";
                case ArcenRejectionReason.CannotRebuild_CommandStationOnAIPlanet:
                case ArcenRejectionReason.FactionDoesNotControlThisPlanet: return "can't rebuild while the AI holds the planet";
                case ArcenRejectionReason.CannotRebuild_WouldPutUsIntoBrownout: return "can't rebuild: it would put you into negative energy";
                default: return "can't rebuild yet (" + r + ")";
            }
        }

        /// <summary>Your command station remains by planet, worked out once per frame.</summary>
        private static SCG.Dictionary<int, GameEntity_Squad> stationRemains = new SCG.Dictionary<int, GameEntity_Squad>();
        private static int stationRemainsFrame = -1;
        public static GameEntity_Squad MyStationRemains( Planet p )
        {
            int frame = UnityEngine.Time.frameCount;
            if ( frame != stationRemainsFrame )
            {
                stationRemainsFrame = frame;
                stationRemains.Clear();
                foreach ( Fleet f in World_AIW2.Instance.Fleets( Me, FleetStatus.CenterpieceMustLive ) )
                {
                    if ( f.Category != FleetCategory.PlayerPlanetaryCommand ) continue;
                    GameEntity_Squad c = f.Centerpiece.GetSquad();
                    if ( c != null && c.Planet != null && c.SecondsSpentAsRemains >= 0 ) stationRemains[c.Planet.Index] = c;
                }
            }
            return stationRemains.TryGetValue( p.Index, out GameEntity_Squad s ) ? s : null;
        }

        private static void WritePlanetList( JsonWriter w, Faction me )
        {
            bool minimalFog = AIWar2GalaxySettingQuickAccess.GalaxyMinimalFogOfWar;
            w.Key( "planets" ).BeginArray();
            foreach ( Planet p in World_AIW2.Instance.Planets( false ) )
            {
                if ( !Explored( p ) ) continue;
                w.BeginObject();
                WritePlanetCore( w, p, me, minimalFog );
                w.EndObject();
            }
            w.EndArray();
            // the map's static facts (all links, factions) are in get_map
            w.Key( "unexplored" ).BeginArray();
            foreach ( Planet p in World_AIW2.Instance.Planets( false ) )
                if ( !Explored( p ) ) w.BeginArray().Value( (int)p.Index ).Value( p.Name ).EndArray();
            w.EndArray();
        }

        // ---------------------------------------------------------------- get_map

        /// <summary>What doesn't change during a game (or rarely): every planet's links, and the factions.</summary>
        public static void WriteMap( JsonWriter w )
        {
            Faction me = Me;
            w.BeginObject();
            w.Key( "planets" ).BeginArray();
            foreach ( Planet p in World_AIW2.Instance.Planets( false ) )
            {
                w.BeginArray().Value( (int)p.Index ).Value( p.Name ).BeginArray();
                foreach ( Planet n in p.LinkedNeighbors( false ) ) w.Value( (int)n.Index );
                w.EndArray().EndArray();
            }
            w.EndArray();
            w.Key( "factions" ); WriteFactions( w, me );
            w.EndObject();
        }

        // ---------------------------------------------------------------- change digest

        /// <summary>"won" / "lost" once the game has concluded, else null.</summary>
        public static string Outcome()
        {
            switch ( World.Instance.ConclusionType )
            {
                case CampaignConclusionType.Won: return "won";
                case CampaignConclusionType.Lost: return "lost";
                default: return null;
            }
        }

        /// <summary>Where a hostile king (an AI Overlord) was last seen; only what vision showed.</summary>
        private struct KingSighting { public int Planet; public int Second; public string Type; }
        private static readonly SCG.Dictionary<int, KingSighting> KingsSeen = new SCG.Dictionary<int, KingSighting>();
        private static World kingsFor;

        /// <summary>
        /// The units you must kill to win (AI Overlords, the "king" units of hostile factions): where they are and
        /// where they're heading while you can see them, else where they were last seen.
        /// </summary>
        private static void WriteAIKings( JsonWriter w, Faction me )
        {
            if ( kingsFor != World.Instance ) { kingsFor = World.Instance; KingsSeen.Clear(); }
            var alive = new SCG.HashSet<int>();
            w.BeginArray();
            foreach ( GameEntity_Squad k in World_AIW2.Instance.Squads( EntityRollupType.KingUnitsOnly ) )
            {
                if ( k == null || k.TypeData == null || k.HasBeenRemovedFromSim || k.GetHasBeenDestroyed() ) continue;
                Faction f = k.GetFactionOrNull_Safe();
                if ( f == null || f == me || !f.GetIsHostileTowards( me ) ) continue;
                alive.Add( k.PrimaryKeyID );
                bool visible = k.Planet != null && k.GetShouldBeVisibleBasedOnPlanetIntel();
                if ( visible )
                    KingsSeen[k.PrimaryKeyID] = new KingSighting { Planet = k.Planet.Index, Second = World_AIW2.Instance.GameSecond, Type = Clean( k.TypeData.DisplayName ) };
                if ( !KingsSeen.TryGetValue( k.PrimaryKeyID, out KingSighting seen ) ) continue; // never seen: nothing to say
                w.BeginObject().Prop( "id", k.PrimaryKeyID ).Prop( "type", seen.Type ).Prop( "faction", f.FactionIndex );
                if ( visible )
                {
                    w.Prop( "planet", (int)k.Planet.Index ).Prop( "planet_name", k.Planet.Name );
                    // the next planet it is flying to (what the player sees), not its final destination
                    short hop = k.CalculateNextHopPlanetIndex_Safe();
                    Planet dest = hop >= 0 ? World_AIW2.Instance.GetPlanetByIndex( hop ) : null;
                    if ( dest != null && dest != k.Planet ) w.Prop( "heading", (int)dest.Index ).Prop( "heading_name", dest.Name );
                    WriteUnitCondition( w, k, me );
                }
                else
                {
                    Planet lp = World_AIW2.Instance.GetPlanetByIndex( (short)seen.Planet );
                    w.Prop( "last_seen_planet", seen.Planet );
                    if ( lp != null ) w.Prop( "last_seen_planet_name", lp.Name );
                    w.Prop( "last_seen", seen.Second );
                }
                w.EndObject();
            }
            w.EndArray();
            // forget the dead
            var gone = new SCG.List<int>();
            foreach ( int id in KingsSeen.Keys ) if ( !alive.Contains( id ) ) gone.Add( id );
            foreach ( int id in gone ) KingsSeen.Remove( id );
        }

        /// <summary>
        /// What decides whether a unit can be hurt right now, as the unit's tooltip shows it: hp / shield percent,
        /// external invulnerability (and what grants it), a state of matter that can't be targeted, the AI warp point.
        /// </summary>
        public static void WriteUnitCondition( JsonWriter w, GameEntity_Squad s, Faction me )
        {
            try
            {
                int maxHull = s.GetMaxHullPoints(), maxShield = s.GetMaxShieldPoints();
                if ( maxHull > 0 ) w.Prop( "hp", (int)Math.Ceiling( 100.0 * s.GetCurrentHullPoints() / maxHull ) );
                if ( maxShield > 0 ) w.Prop( "shield", (int)Math.Ceiling( 100.0 * s.GetCurrentShieldPoints() / maxShield ) );
                string inv = Invulnerability( s );
                if ( inv != null ) w.Prop( "invulnerable", inv );
                string state = StateNote( s );
                if ( state != null ) w.Prop( "state", state );
                string rule = PhaseRule( s.TypeData );
                if ( rule != null ) w.Prop( "phase_rule", rule );
                if ( s.TypeData.ProvidesAIWarpEntryPoint ) w.Prop( "warp_point", "the AI can warp reinforcements in wherever this unit is, so fights near it grow" );
            }
            catch { }
        }

        /// <summary>"while 1+ dire guard posts function in the galaxy (4 now)", or null when it can be hurt.</summary>
        public static string Invulnerability( GameEntity_Squad s )
        {
            GameEntityTypeData t = s.TypeData;
            int need = t.ExternalInvulnerabilityUnitRequiredCount;
            if ( need <= 0 ) return null;
            int have = s.CountOfEntitiesProvidingExternalInvulnerability;
            if ( have <= 0 || have < need ) return null;
            string what = t.ExternalInvulnerabilityUnitType != SpecialEntityType.None
                ? Spaced( t.ExternalInvulnerabilityUnitType.ToString() ).ToLowerInvariant() + "s"
                : ( t.ExternalInvulnerabilityUnitTag ?? "protectors" );
            string where = t.InvulnerabilityRegion == ExternalInvulnerabilityRegion.ThisPlanet ? "on this planet" : "anywhere in the galaxy";
            return "can't be damaged while " + need + "+ " + what + " of its faction stand " + where + " (" + have + " now); kill those first";
        }

        /// <summary>A state of matter other than normal: whether it can be targeted at all.</summary>
        public static string StateNote( GameEntity_Squad s )
        {
            StateOfMatterTypeData st = s.CurrentStateOfMatter;
            if ( st == null || st == StateOfMatterTypeDataTable.Instance.DefaultRow ) return null;
            return Clean( st.InternalName ) + ": " + Clean( st.DescriptionShort ) + ( st.CanTargetOtherUnitsInThisState ? "" : " It can't be targeted in this state." );
        }

        /// <summary>The homeworld phasing rule some kings have (an AI Overlord's second phase).</summary>
        public static string PhaseRule( GameEntityTypeData t )
        {
            string king = null;
            try { GameEntity_Squad k = Me?.GetFactionKing(); if ( k != null ) king = Clean( k.TypeData.DisplayName ) + ( k.Planet != null ? " at " + k.Planet.Name : "" ); } catch { }
            StateOfMatterTypeData forced = t.ForcedToBeThisStateOfMatterWhenOnFormerOrCurrentAIHomeworldOrBastionWorldsUnlessEnemyKingPresent;
            if ( forced == null || forced == StateOfMatterTypeDataTable.Instance.DefaultRow ) return null;
            return "on a current or former AI homeworld or bastion world it is " + Clean( forced.InternalName ) +
                   ( forced.CanTargetOtherUnitsInThisState ? "" : " (can't be targeted)" ) +
                   " unless an enemy king is on the same planet (yours: " + ( king ?? "your king unit" ) + "); fight it elsewhere, or bring your king";
        }

        private static string Spaced( string camel ) =>
            System.Text.RegularExpressions.Regex.Replace( camel ?? "", "(?<=[a-z])(?=[A-Z])", " " );

        private static string Frag( Action<JsonWriter> write ) { var w = new JsonWriter( 256 ); write( w ); return w.ToString(); }

        /// <summary>The overview cut into keyed pieces, so advance can report only what changed.</summary>
        public static SCG.Dictionary<string, string> Pieces()
        {
            Faction me = Me;
            bool minimalFog = AIWar2GalaxySettingQuickAccess.GalaxyMinimalFogOfWar;
            var d = new SCG.Dictionary<string, string>();
            d["resources"] = Frag( w => WriteResources( w, me ) );
            d["aip"] = Frag( w => WriteAIP( w ) );
            d["threat"] = Frag( w => WriteThreatTotals( w, me ) );
            d["waves"] = Frag( w => WriteWaves( w ) );
            d["factions"] = Frag( w => WriteFactions( w, me ) );
            d["ai_kings"] = Frag( w => WriteAIKings( w, me ) );
            foreach ( Fleet fleet in World_AIW2.Instance.Fleets( me, FleetStatus.CenterpieceMustLive ) )
                if ( IsListedFleet( fleet ) )
                    d["fleet:" + fleet.FleetID] = Frag( w => { WriteFleetHeader( w, fleet ); w.EndObject(); } );
            foreach ( Planet p in World_AIW2.Instance.Planets( false ) )
                if ( Explored( p ) )
                    d["planet:" + p.Index] = Frag( w => { w.BeginObject(); WritePlanetCore( w, p, me, minimalFog ); w.EndObject(); } );
            return d;
        }

        /// <summary>Writes the pieces that changed between two Pieces() calls (same shapes as get_state).</summary>
        public static void WriteChanges( JsonWriter w, SCG.Dictionary<string, string> before, SCG.Dictionary<string, string> after )
        {
            w.BeginObject();
            foreach ( string k in new[] { "resources", "aip", "threat", "waves", "factions", "ai_kings" } )
                if ( !before.TryGetValue( k, out string b ) || b != after[k] ) w.Key( k ).Raw( after[k] );
            WriteChangedGroup( w, "fleet:", "fleets", "fleets_gone", before, after );
            WriteChangedGroup( w, "planet:", "planets", null, before, after );
            w.EndObject();
        }

        private static void WriteChangedGroup( JsonWriter w, string prefix, string key, string goneKey,
                                               SCG.Dictionary<string, string> before, SCG.Dictionary<string, string> after )
        {
            bool open = false;
            foreach ( var kv in after )
            {
                if ( !kv.Key.StartsWith( prefix, StringComparison.Ordinal ) ) continue;
                if ( before.TryGetValue( kv.Key, out string b ) && b == kv.Value ) continue;
                if ( !open ) { w.Key( key ).BeginArray(); open = true; }
                w.Raw( kv.Value );
            }
            if ( open ) w.EndArray();
            if ( goneKey == null ) return;
            open = false;
            foreach ( var kv in before )
            {
                if ( !kv.Key.StartsWith( prefix, StringComparison.Ordinal ) || after.ContainsKey( kv.Key ) ) continue;
                if ( !open ) { w.Key( goneKey ).BeginArray(); open = true; }
                w.Value( int.Parse( kv.Key.Substring( prefix.Length ) ) );
            }
            if ( open ) w.EndArray();
        }

        /// <summary>Planet fields shared by the summary list and the detail view.</summary>
        private static void WritePlanetCore( JsonWriter w, Planet p, Faction me, bool minimalFog )
        {
            w.Prop( "i", (int)p.Index ).Prop( "name", p.Name );
            w.Key( "links" ).BeginArray();
            foreach ( Planet n in p.LinkedNeighbors( false ) ) w.Value( (int)n.Index );
            w.EndArray();
            w.Prop( "intel", IntelName( p.IntelLevel ) );
            if ( !Explored( p ) ) return;

            if ( !Watched( p ) )
                w.Prop( "last_seen", p.GetGameSecondLastHadVision() );
            if ( FreezeIntel && !Watched( p ) ) w.RawProps( FrozenFor( p ).Intel );
            else WriteIntelProps( w, p, me, minimalFog );

            GameEntity_Squad remains = MyStationRemains( p );
            if ( remains != null ) w.Prop( "my_station", "remains" ).Prop( "rebuild", RemainsNote( remains ) );
            if ( p.PopulationType == PlanetPopulationType.AIHomeworld ) w.Prop( "ai_home", true );
            else if ( p.PopulationType == PlanetPopulationType.AIBastionWorld ) w.Prop( "ai_bastion", true );

            PlanetFaction mine = p.GetPlanetFactionForFaction( me );
            if ( mine != null )
            {
                // your planets always try to keep themselves; the flag only means something elsewhere
                if ( p.GetControllingFactionType() != FactionType.Player && mine.GetPlanetFactionBooleanFlag( PlanetFactionBooleanFlag.TryToCapture ) )
                    w.Prop( "try_to_capture", true );
                if ( mine.GetPlanetFactionBooleanFlag( PlanetFactionBooleanFlag.DoNotPathThrough ) ) w.Prop( "avoid", true );
            }
        }

        /// <summary>What vision tells you about a planet: owner, strengths, capture cost.</summary>
        private static void WriteIntelProps( JsonWriter w, Planet p, Faction me, bool minimalFog )
        {
            Faction owner = p.GetControllingFaction();
            if ( owner != null && owner.Type != FactionType.NaturalObject )
            {
                w.Prop( "owner", owner.FactionIndex );
                if ( owner.Type == FactionType.AI ) w.Prop( "mark", (int)p.MarkLevelForAIOnly.Ordinal );
            }
            else if ( owner != null && p.PrimaryInfluencingFaction != -1 )
                w.Prop( "influenced_by", (int)p.PrimaryInfluencingFaction );

            Window_InGameHoverPlanetInfo.GetPlanetFactionalData( p,
                out int threat, out int guard, out int myTotal, out int myMobile, out int myAlliedTotal, out int myAlliedMobile,
                out Faction _, out Faction _, out Faction _, minimalFog );
            if ( myTotal > 0 ) w.Key( "mine" ).BeginObject().Prop( "mobile", Str( myMobile ) ).Prop( "immobile", Str( myTotal - myMobile ) ).EndObject();
            int alliedTotal = myAlliedTotal - myTotal;
            if ( alliedTotal > 0 ) w.Prop( "allied", Str( alliedTotal ) );
            if ( guard > 0 || threat > 0 )
            {
                w.Key( "enemy" ).BeginObject().Prop( "guard", Str( guard ) ).Prop( "threat", Str( threat ) );
                if ( !minimalFog && !Watched( p ) ) w.Prop( "stale", true );
                w.EndObject();
            }

            PlanetFaction mine = p.GetPlanetFactionForFaction( me );
            if ( mine != null )
            {
                int captureAip = mine.AIPLeftFromCommandStation + mine.AIPLeftFromWarpGate;
                if ( captureAip > 0 ) w.Prop( "capture_aip", captureAip );
            }
        }

        // ---------------------------------------------------------------- frozen intel

        /// <summary>
        /// The game's planet tooltip keeps counting remembered enemy units at their current strength after
        /// vision is lost. A planet out of sight is reported as it was when last seen instead (unless the
        /// galaxy uses minimal fog of war): owner, strengths, capture cost and the unit list.
        /// </summary>
        private sealed class Frozen { public string Intel; public string Factions; public string FactionsFull; public int Guard, Threat; }
        private static readonly SCG.Dictionary<int, Frozen> frozen = new SCG.Dictionary<int, Frozen>();
        private static readonly SCG.HashSet<int> watchedLastTick = new SCG.HashSet<int>();
        private static World frozenFor;

        private static bool FreezeIntel => !AIWar2GalaxySettingQuickAccess.GalaxyMinimalFogOfWar;

        /// <summary>Every couple of seconds: note which planets are in sight, freeze the ones that just left it.</summary>
        public static void IntelTick()
        {
            if ( frozenFor != World.Instance ) { frozen.Clear(); watchedLastTick.Clear(); frozenFor = World.Instance; }
            if ( !FreezeIntel || WhyNotInGame() != null ) return;
            foreach ( Planet p in World_AIW2.Instance.Planets( false ) )
            {
                if ( !Explored( p ) ) continue;
                if ( Watched( p ) ) { watchedLastTick.Add( p.Index ); frozen.Remove( p.Index ); }
                else if ( watchedLastTick.Remove( p.Index ) ) Capture( p );
            }
        }

        /// <summary>
        /// The hostile guard + threat the player is shown for an explored planet (frozen when out of sight),
        /// without touching the frozen cache. For the viewers' overlay only.
        /// </summary>
        public static int KnownHostile( Planet p, out int mine, out int allied )
        {
            bool minimalFog = AIWar2GalaxySettingQuickAccess.GalaxyMinimalFogOfWar;
            Window_InGameHoverPlanetInfo.GetPlanetFactionalData( p, out int threat, out int guard, out int myTotal, out int _,
                out int alliedTotal, out int _, out Faction _, out Faction _, out Faction _, minimalFog );
            mine = myTotal;
            allied = Math.Max( 0, alliedTotal - myTotal );
            if ( FreezeIntel && !Watched( p ) && frozenFor == World.Instance && frozen.TryGetValue( p.Index, out Frozen f ) )
                return f.Guard + f.Threat;
            return guard + threat;
        }

        private static Frozen FrozenFor( Planet p ) =>
            frozen.TryGetValue( p.Index, out Frozen f ) ? f : Capture( p ); // never seen in sight since load: freeze what the game shows now

        private static Frozen Capture( Planet p )
        {
            Faction me = Me;
            bool minimalFog = AIWar2GalaxySettingQuickAccess.GalaxyMinimalFogOfWar;
            string intel = Frag( w => { w.BeginObject(); WriteIntelProps( w, p, me, minimalFog ); w.EndObject(); } );
            var f = new Frozen
            {
                Intel = intel.Length > 2 ? intel.Substring( 1, intel.Length - 2 ) : "",
                Factions = Frag( w => WriteFactionGroups( w, p, me, false, out bool _ ) ),
                FactionsFull = Frag( w => WriteFactionGroups( w, p, me, true, out bool _ ) ),
            };
            Window_InGameHoverPlanetInfo.GetPlanetFactionalData( p, out f.Threat, out f.Guard, out int _, out int _, out int _, out int _,
                out Faction _, out Faction _, out Faction _, minimalFog );
            frozen[p.Index] = f;
            return f;
        }

        /// <summary>Why neutral units here aren't being claimed (MetalFlowPlanning.GetIsClaimingBlockedOn), or null.</summary>
        public static string ClaimBlocker( Planet p )
        {
            if ( p.GetControllingFactionType() != FactionType.Player ) return "planet_not_yours";
            if ( p.GetNumberIn( FactionType.AI, EntityRollupType.BlocksEnemyClaimFlows, false, false ) > 0 ) return "ai_units_block_claiming";
            return null;
        }

        /// <summary>
        /// How my ships treat a hostile unit when not ordered at it (GameEntity_Squad.GetDamageForbiddenToThisTargetByTargetingRules):
        /// null = they shoot it anyway.
        /// </summary>
        public static string TargetHint( GameEntityTypeData t, PlanetFaction mine )
        {
            switch ( t.TargetTypeForPlayer )
            {
                case PlayerTargetType.AutotargetIfTakingPlanet:
                    return mine != null && mine.GetPlanetFactionBooleanFlag( PlanetFactionBooleanFlag.TryToCapture ) ? null : "needs_try_to_capture";
                case PlayerTargetType.NeverAutotargetButAllowManualTarget: return "attack_order_only";
                case PlayerTargetType.NeverTarget: return "never";
                case PlayerTargetType.MinorFactionNeverTarget: return "never";
                default: return null;
            }
        }

        // ---------------------------------------------------------------- get_planet

        private struct GroupKey : IEquatable<GroupKey>
        {
            public GameEntityTypeData Type; public byte Mark;
            public bool Equals( GroupKey o ) => Type == o.Type && Mark == o.Mark;
            public override bool Equals( object o ) => o is GroupKey k && Equals( k );
            public override int GetHashCode() => ( Type?.GetHashCode() ?? 0 ) * 31 + Mark;
        }

        private sealed class Group
        {
            public int Count; public double Strength; public int Crippled;
            public readonly SCG.List<int> Ids = new SCG.List<int>();
            public GameEntity_Squad First;
            public long ClaimMetal; public bool Claimable;
            public long Hull, MaxHull;
            public int Building;
            public double Contents; // ships stored inside (guard post reinforcements, transported or drone ships), as the planet totals count them
        }

        private sealed class FactionGroups
        {
            public Faction Faction;
            public readonly SCG.Dictionary<GroupKey, Group> Groups = new SCG.Dictionary<GroupKey, Group>();
            public int CloakedCount; public double CloakedStrength;
        }

        public static void WritePlanet( JsonWriter w, Planet p, bool full = false )
        {
            Faction me = Me;
            bool minimalFog = AIWar2GalaxySettingQuickAccess.GalaxyMinimalFogOfWar;

            w.BeginObject();
            WritePlanetCore( w, p, me, minimalFog );
            w.Key( "pos" ).BeginArray().Value( p.GalaxyLocation.X ).Value( p.GalaxyLocation.Y ).EndArray();
            w.Prop( "population", p.PopulationType.ToString() );
            if ( !Explored( p ) )
            {
                w.Prop( "note", "Unexplored: no vision. Capture a neighbouring planet or hack this one to see it." );
                w.EndObject();
                return;
            }

            int hackingLeft = p.GetHackingLeftForHumans().IntValue;
            if ( hackingLeft > 0 ) w.Prop( "hacking_left", hackingLeft );
            int scienceLeft = p.GetScienceLeftForHumans().IntValue;
            if ( scienceLeft > 0 ) w.Prop( "science_left", scienceLeft );

            // my flags: try_to_capture / avoid are in the core fields above, present only when on
            w.Key( "factions" );
            bool anyClaimable = false;
            if ( FreezeIntel && !Watched( p ) ) w.Raw( full ? FrozenFor( p ).FactionsFull : FrozenFor( p ).Factions );
            else WriteFactionGroups( w, p, me, full, out anyClaimable );
            // claiming is automatic (a metal flow) once nothing blocks it
            if ( anyClaimable ) w.Prop( "claiming", ClaimBlocker( p ) ?? "automatic" );

            w.EndObject();
        }

        /// <summary>The visible units at a planet, by faction, then type and mark (get_planet's "factions").</summary>
        private static void WriteFactionGroups( JsonWriter w, Planet p, Faction me, bool full, out bool anyClaimable )
        {
            anyClaimable = false;
            PlanetFaction myFlags = p.GetPlanetFactionForFaction( me );
            string claimBlocker = ClaimBlocker( p );
            // group visible entities by faction, then by type and mark
            var byFaction = new SCG.Dictionary<int, FactionGroups>();
            foreach ( GameEntity_Squad s in p.Squads() )
            {
                if ( s == null || s.TypeData == null || s.DataForMark == null ) continue;
                if ( s.HasBeenRemovedFromSim || s.ToBeRemovedAtEndOfThisFrame ) continue;
                if ( s.SecondsSpentAsRemains >= 0 ) continue; // wreckage
                Faction f = s.GetFactionOrNull_Safe();
                if ( f == null ) continue;
                bool isMine = f == me;
                if ( !isMine && !s.GetShouldBeVisibleBasedOnPlanetIntel() ) continue;

                if ( !byFaction.TryGetValue( f.FactionIndex, out var fg ) )
                    byFaction[f.FactionIndex] = fg = new FactionGroups { Faction = f };

                int count = 1 + s.ExtraStackedSquadsInThis;
                double strength = Str( s.GetStrengthOfStack() );

                if ( !isMine && !f.GetIsFriendlyToLocalFaction() && s.GetCurrentCloakingPoints() > 0 )
                {
                    fg.CloakedCount += count; fg.CloakedStrength += strength;
                    continue;
                }

                var key = new GroupKey { Type = s.TypeData, Mark = s.CurrentMarkLevel };
                if ( !fg.Groups.TryGetValue( key, out var g ) ) fg.Groups[key] = g = new Group();
                g.Count += count;
                // still self-building: no strength yet (the planet summary doesn't count them either)
                if ( s.SelfBuildingMetalRemaining > FInt.Zero ) g.Building += count;
                else
                {
                    g.Strength += strength;
                    int inside = 0;
                    try { inside = s.GetStrengthOfContentsIfAny(); } catch { }
                    if ( inside > 0 ) g.Contents += Str( inside );
                }
                if ( s.GetIsCrippled() ) g.Crippled += count;
                g.Ids.Add( s.PrimaryKeyID );
                if ( g.First == null ) g.First = s;
                g.Hull += s.GetCurrentHullPoints(); g.MaxHull += s.GetMaxHullPoints();
                // capturable: owned by Natural Objects with a metal cost to claim (as the unit tooltip shows)
                if ( f.Type == FactionType.NaturalObject && s.DataForMark.MetalCostToClaim > 0 )
                {
                    long rem = Num( s.GetMetalToClaimRemaining() );
                    if ( rem > 0 ) { g.Claimable = true; g.ClaimMetal += rem; }
                }
            }

            w.BeginArray();
            foreach ( var fg in byFaction.Values )
            {
                bool isMine = fg.Faction == me;
                w.BeginObject()
                    .Prop( "faction", fg.Faction.FactionIndex )
                    .Prop( "name", Clean( fg.Faction.GetDisplayName() ) )
                    .Prop( "stance", Stance( fg.Faction, me ) );
                double total = fg.CloakedStrength;
                foreach ( var g in fg.Groups.Values ) total += g.Strength + g.Contents;
                w.Prop( "strength", total );
                if ( !full && !isMine && !fg.Faction.GetIsHostileTowards( me ) && fg.Faction.Type != FactionType.NaturalObject )
                {
                    WriteFactionSummary( w, fg );
                    w.EndObject();
                    continue;
                }

                var groups = new SCG.List<SCG.KeyValuePair<GroupKey, Group>>( fg.Groups );
                groups.Sort( ( a, b ) => b.Value.Strength.CompareTo( a.Value.Strength ) );
                w.Key( "units" ).BeginArray();
                foreach ( var kv in groups )
                {
                    GameEntityTypeData t = kv.Key.Type;
                    Group g = kv.Value;
                    w.BeginObject();
                    TypeProps( w, t );
                    w.Prop( "mark", (int)kv.Key.Mark )
                        .Prop( "n", g.Count )
                        .Prop( "strength", g.Strength );
                    if ( g.Contents >= 0.05 ) w.Prop( "contents", Math.Round( g.Contents, 1 ) ); // in the faction total too
                    if ( g.Crippled > 0 ) w.Prop( "crippled", g.Crippled );
                    if ( g.Building > 0 ) w.Prop( "building", g.Building );
                    if ( !t.IsMobile ) w.Prop( "structure", true );
                    // ids where a command could want them: my flagships and command stations,
                    // and small groups of structures (command stations, warp gates, capturables, guard posts)
                    if ( g.Claimable )
                    {
                        w.Key( "claimable" ).BeginObject()
                            .Prop( "metal", g.ClaimMetal )
                            .Prop( "aip", Num( t.AIPToClaim ) );
                        PlanetFaction myPF = p.GetPlanetFactionForFaction( me );
                        int wait = myPF == null ? 0 : g.First.GetRemainingSecondsBeforeCanClaim( myPF );
                        if ( wait > 0 ) w.Prop( "wait_s", wait );
                        if ( t.EnergyUsage > 0 ) w.Prop( "energy", t.EnergyUsage );
                        anyClaimable = true;
                        w.EndObject();
                    }
                    string hint = null;
                    if ( !isMine && fg.Faction.GetIsHostileTowards( me ) ) hint = TargetHint( t, myFlags );
                    if ( hint != null ) w.Prop( "target", hint );
                    bool hostile = !isMine && fg.Faction.GetIsHostileTowards( me );
                    // ids where a command could want them: my flagships and command stations, small groups of
                    // structures (command stations, warp gates, capturables, guard posts), and a few lone enemy ships (bosses)
                    bool wantIds = isMine
                        ? ( t.IsFleetLeader || t.IsCommandStation )
                        : ( g.Claimable || ( ( !t.IsMobile || t.IsFleetLeader ) && g.Ids.Count <= 5 ) ||
                            ( hint != null && hint != "never" && g.Ids.Count <= 20 ) ||
                            ( hostile && ( g.Ids.Count <= 3 || t.IsKingUnit ) ) );
                    if ( g.MaxHull > 0 && g.Hull < g.MaxHull )
                        w.Prop( "hp", (int)Math.Ceiling( 100.0 * g.Hull / g.MaxHull ) ); // percent of the group's hull, only when damaged
                    // your own units can cost AIP when they die too (a claimed Major Data Center: +90)
                    if ( isMine && t.AIPOnDeath != 0 && !t.AIPOnDeathOnlyWhenOwnedByAI )
                        w.Prop( "aip_if_lost", t.AIPOnDeath * AIWar2GalaxySettingQuickAccess.AIPMultiplier / 100 );
                    if ( hostile && g.First != null )
                    {
                        if ( t.IsKingUnit ) w.Prop( "king", "kill it to win" );
                        if ( g.Count == 1 )
                        {
                            int maxShield = g.First.GetMaxShieldPoints();
                            int shield = g.First.GetCurrentShieldPoints();
                            if ( maxShield > 0 && shield < maxShield ) w.Prop( "shield", (int)Math.Ceiling( 100.0 * shield / maxShield ) );
                        }
                        string inv = Invulnerability( g.First );
                        if ( inv != null ) w.Prop( "invulnerable", inv );
                        string state = StateNote( g.First );
                        if ( state != null ) w.Prop( "state", state );
                        if ( t.IsKingUnit ) { string rule = PhaseRule( t ); if ( rule != null ) w.Prop( "phase_rule", rule ); }
                        if ( t.ProvidesAIWarpEntryPoint ) w.Prop( "warp_point", "the AI can warp reinforcements in wherever this unit is" );
                        if ( t.AIPOnDeath != 0 ) // negative for Data Centers: killing one lowers AIP
                            w.Prop( "aip_on_death", t.AIPOnDeath * AIWar2GalaxySettingQuickAccess.AIPMultiplier / 100 );
                    }
                    if ( wantIds )
                    {
                        w.Key( "ids" ).BeginArray();
                        foreach ( int id in g.Ids ) w.Value( id );
                        w.EndArray();
                    }
                    w.EndObject();
                }
                w.EndArray();
                if ( fg.CloakedCount > 0 )
                    w.Key( "cloaked" ).BeginObject().Prop( "n", fg.CloakedCount ).Prop( "strength", fg.CloakedStrength ).EndObject();
                w.EndObject();
            }
            w.EndArray();
        }

        /// <summary>A faction that is neither yours, hostile nor claimable: unit count and the biggest types, marks merged.</summary>
        private static void WriteFactionSummary( JsonWriter w, FactionGroups fg )
        {
            var byType = new SCG.Dictionary<GameEntityTypeData, double[]>();
            int units = 0;
            foreach ( var kv in fg.Groups )
            {
                if ( !byType.TryGetValue( kv.Key.Type, out double[] v ) ) byType[kv.Key.Type] = v = new double[2];
                v[0] += kv.Value.Count; v[1] += kv.Value.Strength + kv.Value.Contents;
                units += kv.Value.Count;
            }
            var list = new SCG.List<SCG.KeyValuePair<GameEntityTypeData, double[]>>( byType );
            list.Sort( ( a, b ) => b.Value[1].CompareTo( a.Value[1] ) );
            w.Prop( "unit_count", units ).Prop( "types", list.Count );
            w.Key( "top" ).BeginArray();
            for ( int i = 0; i < list.Count && i < 4; i++ )
                w.Value( Clean( list[i].Key.DisplayName ) + " x" + (int)list[i].Value[0] + ": " + list[i].Value[1].ToString( "0.#", System.Globalization.CultureInfo.InvariantCulture ) );
            w.EndArray();
            if ( list.Count > 4 ) w.Prop( "more", "get_planet_detail with full: true lists every type" );
        }

        /// <summary>
        /// "type" (display name), plus "type_id" only when it isn't the name without spaces:
        /// orders accept either, so the id is only sent when it adds something.
        /// </summary>
        public static void TypeProps( JsonWriter w, GameEntityTypeData t, string nameKey = "type", string idKey = "type_id" )
        {
            string name = Clean( t.DisplayName );
            w.Prop( nameKey, name );
            if ( !IdIsName( t.InternalName, name ) ) w.Prop( idKey, t.InternalName );
        }

        public static bool IdIsName( string id, string name ) =>
            name != null && string.Equals( id, name.Replace( " ", "" ), StringComparison.OrdinalIgnoreCase );

        // ---------------------------------------------------------------- get_fleet

        public static void WriteFleet( JsonWriter w, Fleet fleet )
        {
            WriteFleetHeader( w, fleet );
            w.Key( "lines" ).BeginArray();
            foreach ( FleetMembership mem in fleet.MemberGroupsSorted_NonSim_ForUIOnly_SeriouslyDoNotCallFromBGCode() )
            {
                GameEntityTypeData t = mem.TypeData;
                if ( t == null ) continue;
                int present = mem.GetCountPresent( true, ExtraFromStacks.Recalculate );
                if ( mem.EffectiveSquadCap <= 0 && present <= 0 ) continue; // same as the sidebar
                w.BeginObject();
                TypeProps( w, t );
                if ( mem.ForMark != null ) w.Prop( "mark", (int)mem.ForMark.MarkLevel.Ordinal );
                w.Prop( "n", present );
                if ( mem.EffectiveSquadCap >= 0 ) w.Prop( "cap", mem.EffectiveSquadCap );
                if ( t.IsFleetLeader ) w.Prop( "flagship", true );
                if ( !t.IsMobile ) w.Prop( "structure", true );
                w.EndObject();
            }
            w.EndArray();
            w.EndObject();
        }
    }
}
