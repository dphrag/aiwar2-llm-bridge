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

            WriteResources( w, me );
            WriteAIP( w );
            WriteThreatTotals( w, me );
            WriteWaves( w );
            WriteFactions( w, me );
            WriteFleets( w, me );
            WritePlanetList( w, me );

            w.EndObject();
        }

        private static void WriteResources( JsonWriter w, Faction me )
        {
            float secPerFrame = World_AIW2.Instance.SimulationProfile.SecondsPerFrameNonSim;
            double income = secPerFrame > 0 ? me.LastFrame_MetalProduced.ToFloatNonSim() / secPerFrame : 0;
            double spend = secPerFrame > 0 ? me.LastFrame_MetalSpent.ToFloatNonSim() / secPerFrame : 0;

            w.Key( "resources" ).BeginObject()
                .Prop( "metal", me.StoredMetal.IntValue )
                .Prop( "metal_storage", Num( me.MetalStorage ) )
                .Prop( "metal_income_per_s", income, 0 )
                .Prop( "metal_spend_per_s", spend, 0 )
                .Prop( "energy_net", Num( me.NetEnergy ) )
                .Prop( "energy_produced", Num( me.EnergyProduction ) )
                .Prop( "energy_used", Num( me.EnergyConsumption ) )
                .Prop( "science", me.StoredScience.IntValue )
                .Prop( "hacking", me.StoredHacking.IntValue )
                .EndObject();
        }

        private static long Num( FInt v ) => v.IntValue;
        private static long Num( int v ) => v;
        private static long Num( long v ) => v;

        private static void WriteAIP( JsonWriter w )
        {
            GlobalAIWorldBaseInfo ai = GlobalAIWorldBaseInfo.Instance;
            w.Key( "aip" ).BeginObject();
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
            w.Key( "threat" ).BeginObject()
                .Prop( "against_humans", vsHumans / 1000.0 )
                .Prop( "against_others", vsOthers / 1000.0 )
                .EndObject();
        }

        private static void WriteWaves( JsonWriter w )
        {
            int now = World_AIW2.Instance.GameSecond;
            w.Key( "waves" ).BeginArray();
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
            w.Key( "factions" ).BeginArray();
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
                if ( flagship.GetIsCrippled() ) w.Prop( "crippled", true );
            }
            w.Prop( "strength", Str( fleet.GetCurrentStrengthOfFleet_ForUIOnly( true ) ) );
        }

        private static void WritePlanetList( JsonWriter w, Faction me )
        {
            bool minimalFog = AIWar2GalaxySettingQuickAccess.GalaxyMinimalFogOfWar;
            w.Key( "planets" ).BeginArray();
            foreach ( Planet p in World_AIW2.Instance.Planets( false ) )
            {
                w.BeginObject();
                WritePlanetCore( w, p, me, minimalFog );
                w.EndObject();
            }
            w.EndArray();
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

            Faction owner = p.GetControllingFaction();
            if ( owner != null && owner.Type != FactionType.NaturalObject )
            {
                w.Prop( "owner", owner.FactionIndex );
                if ( owner.Type == FactionType.AI ) w.Prop( "mark", (int)p.MarkLevelForAIOnly.Ordinal );
            }
            else if ( owner != null && p.PrimaryInfluencingFaction != -1 )
                w.Prop( "influenced_by", (int)p.PrimaryInfluencingFaction );

            if ( !Watched( p ) )
                w.Prop( "seen_s_ago", World_AIW2.Instance.GameSecond - p.GetGameSecondLastHadVision() );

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
                if ( mine.GetPlanetFactionBooleanFlag( PlanetFactionBooleanFlag.TryToCapture ) ) w.Prop( "try_to_capture", true );
                if ( mine.GetPlanetFactionBooleanFlag( PlanetFactionBooleanFlag.DoNotPathThrough ) ) w.Prop( "avoid", true );
            }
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
        }

        private sealed class FactionGroups
        {
            public Faction Faction;
            public readonly SCG.Dictionary<GroupKey, Group> Groups = new SCG.Dictionary<GroupKey, Group>();
            public int CloakedCount; public double CloakedStrength;
        }

        public static void WritePlanet( JsonWriter w, Planet p )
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

            PlanetFaction myFlags = p.GetPlanetFactionForFaction( me );
            if ( myFlags != null )
                w.Key( "my_flags" ).BeginObject()
                    .Prop( "try_to_capture", myFlags.GetPlanetFactionBooleanFlag( PlanetFactionBooleanFlag.TryToCapture ) )
                    .Prop( "do_not_path_through", myFlags.GetPlanetFactionBooleanFlag( PlanetFactionBooleanFlag.DoNotPathThrough ) )
                    .EndObject();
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
                g.Count += count; g.Strength += strength;
                if ( s.GetIsCrippled() ) g.Crippled += count;
                g.Ids.Add( s.PrimaryKeyID );
                if ( g.First == null ) g.First = s;
                // capturable: owned by Natural Objects with a metal cost to claim (as the unit tooltip shows)
                if ( f.Type == FactionType.NaturalObject && s.DataForMark.MetalCostToClaim > 0 )
                {
                    long rem = Num( s.GetMetalToClaimRemaining() );
                    if ( rem > 0 ) { g.Claimable = true; g.ClaimMetal += rem; }
                }
            }

            w.Key( "factions" ).BeginArray();
            foreach ( var fg in byFaction.Values )
            {
                bool isMine = fg.Faction == me;
                w.BeginObject()
                    .Prop( "faction", fg.Faction.FactionIndex )
                    .Prop( "name", Clean( fg.Faction.GetDisplayName() ) )
                    .Prop( "stance", Stance( fg.Faction, me ) );
                double total = fg.CloakedStrength;
                foreach ( var g in fg.Groups.Values ) total += g.Strength;
                w.Prop( "strength", total );

                var groups = new SCG.List<SCG.KeyValuePair<GroupKey, Group>>( fg.Groups );
                groups.Sort( ( a, b ) => b.Value.Strength.CompareTo( a.Value.Strength ) );
                w.Key( "units" ).BeginArray();
                foreach ( var kv in groups )
                {
                    GameEntityTypeData t = kv.Key.Type;
                    Group g = kv.Value;
                    w.BeginObject()
                        .Prop( "type", Clean( t.DisplayName ) )
                        .Prop( "type_id", t.InternalName )
                        .Prop( "mark", (int)kv.Key.Mark )
                        .Prop( "n", g.Count )
                        .Prop( "strength", g.Strength );
                    if ( g.Crippled > 0 ) w.Prop( "crippled", g.Crippled );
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
                        // claiming is automatic (a metal flow) once nothing blocks it
                        w.Prop( "status", claimBlocker ?? ( wait > 0 ? "waiting" : "automatic" ) );
                        w.EndObject();
                    }
                    string hint = null;
                    if ( !isMine && fg.Faction.GetIsHostileTowards( me ) ) hint = TargetHint( t, myFlags );
                    if ( hint != null ) w.Prop( "target", hint );
                    bool wantIds = isMine
                        ? ( t.IsFleetLeader || t.IsCommandStation )
                        : ( g.Claimable || ( ( !t.IsMobile || t.IsFleetLeader ) && g.Ids.Count <= 5 ) ||
                            ( hint != null && hint != "never" && g.Ids.Count <= 20 ) );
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

            w.EndObject();
        }

        // ---------------------------------------------------------------- get_fleet

        public static void WriteFleet( JsonWriter w, Fleet fleet )
        {
            WriteFleetHeader( w, fleet );
            w.Key( "lines" ).BeginArray();
            foreach ( FleetMembership mem in fleet.MemberGroupsSorted_NonSim_ForUIOnly_SeriouslyDoNotCallFromBGCode() )
            {
                GameEntityTypeData t = mem.TypeData;
                if ( t == null ) continue;
                int present = mem.GetCountPresent( true, ExtraFromStacks.IncludePrecalc );
                if ( mem.EffectiveSquadCap <= 0 && present <= 0 ) continue; // same as the sidebar
                w.BeginObject()
                    .Prop( "type", Clean( t.DisplayName ) )
                    .Prop( "type_id", t.InternalName );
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
