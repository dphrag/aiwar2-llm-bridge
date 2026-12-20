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

        /// <summary>Unpause, let the game run for N game seconds, pause again.</summary>
        public static Deferred Advance( JsonArgs a )
        {
            RequireLive();
            int seconds = a.Int( "seconds" );
            if ( seconds < 1 || seconds > 600 )
                throw new BridgeError( "bad_argument", "'seconds' must be 1-600" );
            if ( advanceRunning )
                throw new BridgeError( "busy", "an advance is already running" );

            var world = World_AIW2.Instance;
            int from = world.GameSecond;
            int target = from + seconds;
            bool wasPaused = World.Instance.IsPaused;
            if ( wasPaused ) Queue( Create( BaseGameCommand.Code.UnpauseOnly ) );
            advanceRunning = true;
            BridgeBehaviour.Log( "cmd advance " + seconds + "s from game second " + from );

            bool sawRunning = !wasPaused, pauseQueued = false, interrupted = false;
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
                    if ( world.GameSecond >= target )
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
                    w.BeginObject()
                        .Prop( "from", from )
                        .Prop( "to", world.GameSecond )
                        .Prop( "paused", World.Instance.IsPaused );
                    if ( interrupted ) w.Prop( "note", "paused by someone else before the time was up" );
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
            if ( stopIds.Count > 0 ) QueueStop( stopIds );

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

            CameraDirector.Follow( fleet, ShotKind.Order, StateExporter.Clean( fleet.GetName() ) + " heading to " + target.Name );
            BridgeBehaviour.Log( "cmd move_fleet " + fleet.FleetID + " (" + StateExporter.Clean( fleet.GetName() ) + ") -> " + target.Name + " [" + target.Index + "], " + movers + " ships, " + pathLength + " hops" +
                                 ( stopIds.Count > 0 ? ", " + stopIds.Count + " stopped" : "" ) );

            int fleetId = fleet.FleetID;
            Func<GameEntity_Squad> flagship = () => World_AIW2.Instance.GetFleetByID( fleetId )?.Centerpiece.GetSquad();
            return new Deferred
            {
                Done = () => { var f = flagship(); return f == null || Destination( f ) == target; },
                Write = ( w, timedOut ) =>
                {
                    w.BeginObject()
                        .Prop( "fleet", fleetId )
                        .Prop( "to", target.Index ).Prop( "to_name", target.Name )
                        .Prop( "ships", movers )
                        .Prop( "stopped", stopIds.Count )
                        .Prop( "hops", pathLength )
                        .Prop( "verified", !timedOut );
                    if ( noPath.Count > 0 ) { w.Key( "no_path_from" ).BeginArray(); foreach ( string n in noPath ) w.Value( n ); w.EndArray(); }
                    if ( timedOut ) w.Prop( "note", "queued, but the flagship's destination didn't change within 3 s" );
                    w.EndObject();
                },
            };
        }

        /// <summary>Where the ship is heading; its own planet when it has no move order.</summary>
        private static Planet Destination( GameEntity_Squad s ) => s.GetDestinationPlanet() ?? s.Planet;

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
            var ids = new SCG.List<int>();
            foreach ( GameEntity_Squad s in MovableShips( fleet, me ) ) ids.Add( s.PrimaryKeyID );
            if ( ids.Count == 0 ) throw new BridgeError( "cannot_move", "fleet " + fleet.FleetID + " has no ships that can move" );
            QueueStop( ids );
            GameEntity_Squad stoppedAt = fleet.Centerpiece.GetSquad();
            if ( stoppedAt != null ) CameraDirector.Request( stoppedAt.Planet, ShotKind.Order, StateExporter.Clean( fleet.GetName() ) + " stopping" );
            BridgeBehaviour.Log( "cmd stop_fleet " + fleet.FleetID + " (" + StateExporter.Clean( fleet.GetName() ) + "), " + ids.Count + " ships" );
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
                        Built = mem.GetCountPresent( true, ExtraFromStacks.IncludePrecalc ),
                        Cap = mem.EffectiveSquadCap,
                        Reason = mem.GetCanBuildAnother( false, -1, ExtraFromStacks.IncludePrecalc ),
                    } );
                }
            }

            // Command stations: granted by any healthy mobile flagship on a planet without a station.
            if ( planet.GetCommandStationOrNull() == null )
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
            return b.Reason.ToString();
        }

        public static void WriteBuildables( JsonWriter w, JsonArgs a )
        {
            Faction me = Me;
            Planet planet = StateExporter.FindPlanet( a );
            var list = ListBuildables( planet, me );
            w.BeginObject()
                .Prop( "planet", planet.Index ).Prop( "planet_name", planet.Name )
                .Prop( "metal", Me.StoredMetal.IntValue );
            if ( list.Count == 0 )
                w.Prop( "note", StateExporter.Explored( planet )
                    ? "nothing to build here: build menus come from your command station, battlestations or a fleet flagship at the planet"
                    : "unexplored planet" );
            w.Key( "items" ).BeginArray();
            foreach ( Buildable b in list )
            {
                w.BeginObject()
                    .Prop( "type_id", b.Type.InternalName )
                    .Prop( "type", Name( b.Type ) )
                    .Prop( "mark", (int)b.Mark )
                    .Prop( "metal_each", b.Metal );
                if ( b.IsCommandStation ) w.Prop( "kind", "command_station" );
                else
                {
                    w.Prop( "fleet", b.Mem.Fleet.FleetID ).Prop( "fleet_name", StateExporter.Clean( b.Mem.Fleet.GetName() ) )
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
            var matches = list.FindAll( b => Matches( want, b.Type.InternalName, b.Type.DisplayName ) &&
                                             ( fleetFilter < 0 || ( b.Mem != null && b.Mem.Fleet.FleetID == fleetFilter ) ) );
            if ( matches.Count == 0 )
                throw new BridgeError( "not_buildable", "'" + want + "' is not on " + planet.Name + "'s build menu (see get_buildables)" );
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
            return new Deferred
            {
                Done = () => mem.GetCountPresent( true, ExtraFromStacks.Recalculate ) > before,
                Write = ( w, timedOut ) =>
                {
                    int now = mem.GetCountPresent( true, ExtraFromStacks.Recalculate );
                    w.BeginObject()
                        .Prop( "type_id", mem.TypeData.InternalName ).Prop( "type", Name( mem.TypeData ) )
                        .Prop( "planet", planet.Index ).Prop( "fleet", mem.Fleet.FleetID )
                        .Prop( "before", before ).Prop( "now", now ).Prop( "cap", cap )
                        .Prop( "metal_each", pick.Metal )
                        .Prop( "verified", !timedOut );
                    w.Prop( "note", timedOut
                        ? "queued, but no new units appeared within 3 s (the game may have found no room to place them)"
                        : "placed as self-building units; they finish as metal flows in" );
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
            return new Deferred
            {
                Done = () => planet.GetCommandStationOrNull() != null,
                Write = ( w, timedOut ) =>
                {
                    GameEntity_Squad cs = planet.GetCommandStationOrNull();
                    w.BeginObject()
                        .Prop( "type_id", pick.Type.InternalName ).Prop( "type", Name( pick.Type ) )
                        .Prop( "planet", planet.Index ).Prop( "metal", pick.Metal )
                        .Prop( "verified", !timedOut );
                    if ( cs != null ) w.Prop( "id", cs.PrimaryKeyID );
                    if ( timedOut ) w.Prop( "note", "queued, but no command station appeared within 3 s" );
                    w.EndObject();
                },
            };
        }

        // ================================================================ hacking

        private sealed class HackOption
        {
            public HackingType Type;
            public GameEntity_Squad Target; // null = against the planet
            public bool NeedsChoice;
        }

        private static bool NeedsChoice( HackingType t ) =>
            t.ChooseASpecificShipLineToGrant || t.ChooseASpecificShipLineToIncreaseCount ||
            t.ChooseASpecificPlanetToTarget || t.ChooseASpecificNecropolisToTarget ||
            t.ChooseASpecificApkalluStructureToTarget || t.Implementation.GetDoesHackRequireASinglularChoiceFromASubmenu();

        private static bool Hidden( Hackable h ) =>
            h == Hackable.AlreadyHasBeenHacked_Hide || h == Hackable.NeverCanBeHacked_Hide || h == Hackable.NotSureIfHasBeenHackedHacked_Hide;

        /// <summary>The same list as the hacking sidebar (Window_InGameSidebarHacking.OnUpdateHacking).</summary>
        private static SCG.List<HackOption> ListHacks( Planet planet, Faction me )
        {
            var result = new SCG.List<HackOption>();
            if ( !StateExporter.Explored( planet ) ) return result;
            var singles = new SCG.HashSet<HackingType>();
            foreach ( GameEntity_Squad entity in planet.Squads( EntityRollupType.Hackable ) )
            {
                if ( entity.PlanetFaction.Faction != me && !entity.GetShouldBeVisibleBasedOnPlanetIntel() ) continue;
                foreach ( HackingType type in entity.TypeData.GetListOfHacks() )
                {
                    if ( HackingUtils.GetShouldSkipHackOnSidebar( type, me, planet ) ) continue;
                    if ( !type.GetIsHackValidAgainst( entity, false ) ) continue;
                    if ( type.OnlyShowOncePerPlanetWithMultipleEntitiesGrantingThis && !singles.Add( type ) ) continue;
                    GameEntity_Squad hacker = type.UseClosestHackerForCheck ? HackingUtils.GetPreferredHacker( entity, type, planet, false ) : null;
                    if ( Hidden( type.Implementation.GetCanBeHacked( entity, hacker, entity.Planet, me, type, string.Empty, -1, out string _ ) ) ) continue;
                    result.Add( new HackOption { Type = type, Target = entity, NeedsChoice = NeedsChoice( type ) } );
                }
            }
            foreach ( HackingType type in HackingTypeTable.Instance.Rows )
            {
                if ( !type.HackIsAgainstPlanet ) continue;
                if ( HackingUtils.GetShouldSkipHackOnSidebar( type, me, planet ) ) continue;
                if ( type.OnlyShowOncePerPlanetWithMultipleEntitiesGrantingThis && !singles.Add( type ) ) continue;
                GameEntity_Squad hacker = type.UseClosestHackerForCheck ? HackingUtils.GetPreferredHacker( null, type, planet, false ) : null;
                if ( Hidden( type.Implementation.GetCanBeHacked( null, hacker, planet, me, type, string.Empty, -1, out string _ ) ) ) continue;
                result.Add( new HackOption { Type = type, Target = null, NeedsChoice = NeedsChoice( type ) } );
            }
            return result;
        }

        private static string CanDo( HackOption h, Planet planet )
        {
            if ( h.NeedsChoice ) return "needs a choice from a submenu; not supported by the bridge yet";
            string reason = string.Empty;
            if ( !HackingUtils.CalculateCanDoThisHack( ref reason, h.Target, planet, h.Type ) )
                return string.IsNullOrEmpty( reason ) ? "not possible right now" : StateExporter.Clean( reason );
            return null;
        }

        private static void WriteHackCost( JsonWriter w, HackOption h, Planet planet )
        {
            if ( h.Type.GetIsPerSecondStyleCost() )
                w.Prop( "hacking_per_s", h.Type.GetPerSecondCostToHack( h.Target, planet ).IntValue );
            else
                w.Prop( "hacking_cost", h.Type.GetLumpSumCostToHack( h.Target, planet ).IntValue );
            w.Prop( "duration_s", h.Type.GetEffectiveHackDuration( h.Target, planet ) );
            if ( h.Type.AIPOnCompletion > 0 ) w.Prop( "aip_on_completion", h.Type.AIPOnCompletion );
        }

        public static void WriteHacks( JsonWriter w, JsonArgs a )
        {
            Faction me = Me;
            Planet planet = StateExporter.FindPlanet( a );
            var list = ListHacks( planet, me );
            w.BeginObject()
                .Prop( "planet", planet.Index ).Prop( "planet_name", planet.Name )
                .Prop( "hacking_points", me.StoredHacking.IntValue );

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
                    .Prop( "hack", StateExporter.Clean( hacker.ActiveHack.GetDisplayName() ) )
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
                w.BeginObject()
                    .Prop( "hack_id", h.Type.InternalName )
                    .Prop( "hack", StateExporter.Clean( h.Type.GetDisplayName() ) );
                if ( h.Target != null ) w.Prop( "target_id", h.Target.PrimaryKeyID ).Prop( "target", Name( h.Target.TypeData ) );
                else w.Prop( "target", "planet" );
                WriteHackCost( w, h, planet );
                string why = CanDo( h, planet );
                w.Prop( "can_hack", why == null );
                if ( why != null ) w.Prop( "reason", why );
                w.EndObject();
            }
            w.EndArray().EndObject();
        }

        public static Deferred Hack( JsonArgs a )
        {
            RequireLive();
            Faction me = Me;
            Planet planet = StateExporter.FindPlanet( a );
            string want = a.Str( "hack" );
            if ( string.IsNullOrEmpty( want ) ) throw new BridgeError( "missing_argument", "'hack' is required (hack_id or name from get_hacks)" );
            int targetId = a.Has( "target" ) ? a.Int( "target" ) : -1;

            var list = ListHacks( planet, me ).FindAll( h => Matches( want, h.Type.InternalName, h.Type.GetDisplayName() ) &&
                                                         ( targetId < 0 || ( h.Target != null && h.Target.PrimaryKeyID == targetId ) ) );
            if ( list.Count == 0 )
                throw new BridgeError( "not_hackable", "no hack '" + want + "'" + ( targetId >= 0 ? " against " + targetId : "" ) + " at " + planet.Name + " (see get_hacks)" );
            if ( list.Count > 1 && targetId < 0 )
                throw new BridgeError( "ambiguous", "several targets for '" + want + "'; pass 'target' (" +
                    string.Join( ", ", list.ConvertAll( h => h.Target?.PrimaryKeyID.ToString() ?? "planet" ) ) + ")" );
            HackOption opt = list[0];
            string why = CanDo( opt, planet );
            if ( why != null ) throw new BridgeError( "cannot_hack", why );

            GameEntity_Squad hacker = HackingUtils.CalculateHackerForHack( opt.Target, planet, opt.Type, false );
            if ( hacker == null ) throw new BridgeError( "cannot_hack", "no hacker available at " + planet.Name );

            GameCommand cmd = Create( BaseGameCommand.Code.SetActiveHack );
            cmd.RelatedString2 = opt.Type.InternalName;
            cmd.RelatedEntityIDs.Add( hacker.PrimaryKeyID );
            cmd.RelatedIntegers4.Add( opt.Type.HackIsAgainstPlanet ? -1 : opt.Target.PrimaryKeyID );
            cmd.RelatedIntegers4.Add( planet.Index );
            Queue( cmd );

            int hackerId = hacker.PrimaryKeyID;
            CameraDirector.Request( planet, ShotKind.Order, "hacking at " + planet.Name );
            BridgeBehaviour.Log( "cmd hack " + opt.Type.InternalName + " at " + planet.Name + " [" + planet.Index + "] target " +
                                 ( opt.Target != null ? opt.Target.PrimaryKeyID + " " + Name( opt.Target.TypeData ) : "planet" ) + " by " + hackerId );
            return new Deferred
            {
                Done = () => World_AIW2.Instance.GetEntityByID_Squad( hackerId )?.ActiveHack == opt.Type,
                Write = ( w, timedOut ) =>
                {
                    w.BeginObject()
                        .Prop( "hack_id", opt.Type.InternalName )
                        .Prop( "hack", StateExporter.Clean( opt.Type.GetDisplayName() ) )
                        .Prop( "planet", planet.Index )
                        .Prop( "hacker_id", hackerId );
                    if ( opt.Target != null ) w.Prop( "target_id", opt.Target.PrimaryKeyID );
                    WriteHackCost( w, opt, planet );
                    w.Prop( "verified", !timedOut );
                    if ( timedOut ) w.Prop( "note", "queued, but the hack hadn't started within 3 s" );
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
            w.Key( "techs" ).BeginArray();
            foreach ( TechUpgrade t in TechUpgradeTable.Instance.SortedTechUpgrades )
            {
                if ( !t.IsVisibleOnMenus || t.IsConsideredBlank ) continue;
                ArcenRejectionReason r = me.GetCanUnlockTech( t, rejectUseless, out int cost );
                int level = TechLevel( me, t );
                if ( !all && r == ArcenRejectionReason.NoFleetsOfMineWouldUseThis && level <= 0 ) continue;
                w.BeginObject()
                    .Prop( "tech_id", t.InternalName )
                    .Prop( "tech", StateExporter.Clean( t.GetDisplayName() ) )
                    .Prop( "level", level )
                    .Prop( "cost", cost )
                    .Prop( "can_unlock", r == ArcenRejectionReason.Unknown );
                if ( r != ArcenRejectionReason.Unknown ) w.Prop( "reason", r.ToString() );
                w.EndObject();
            }
            w.EndArray().EndObject();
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
