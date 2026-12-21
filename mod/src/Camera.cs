using System;
using Arcen.AIW2.Core;
using Arcen.AIW2.External;
using Arcen.Universal;
using UnityEngine;

namespace LLMBridge
{
    /// <summary>Why the camera is somewhere. Higher kinds win over lower ones for a while.</summary>
    public enum ShotKind { Auto = 0, Look = 1, Order = 2, Directed = 3 }

    /// <summary>
    /// Moves the game's camera so a viewer (or a stream) sees what matters:
    /// - follows Claude: orders and close looks at a planet jump the view there; a fleet that was
    ///   just sent somewhere is followed hop by hop;
    /// - Claude can point it on purpose (the "view" op);
    /// - when Claude has been quiet for a while, an auto-director shows the biggest visible fight
    ///   involving the player, or a planet an announced wave is about to hit.
    /// Uses the same calls as clicking a notification (World_AIW2.SwitchViewToPlanet, or centring
    /// the galaxy map). If the player moves the view themselves, the bridge leaves the camera alone
    /// for a while. Only planets the player can currently see are considered for auto shots.
    /// Main thread only.
    /// </summary>
    public static class CameraDirector
    {
        // How long a shot of each kind holds before a lower kind may replace it (real seconds).
        private static float HoldFor( ShotKind k ) =>
            k == ShotKind.Directed ? 20f : k == ShotKind.Order ? 4f : k == ShotKind.Look ? 3f : 10f;

        private const float CombatWindowGameSeconds = 4;
        private const int WaveWarningSeconds = 20;
        private const float FollowFleetMaxSeconds = 180f;

        private static Planet shotPlanet;
        private static ShotKind shotKind;
        private static float shotAt = -999f;
        private static string shotWhy = "";
        private static double shotScore;

        private static float lastClaudeShotAt = -999f;
        private static float userTookOverAt = -999f;
        private static Planet expectedView, lastSeenView;

        private static int followFleetId = -1;
        private static string followFleetName;
        private static float followUntil;

        private static float nextTick, nextAuto;

        // galaxy map shots
        private const float OverviewHoldSeconds = 10f;
        private static bool galaxyShot;          // the bridge (or Claude's view op) opened the galaxy map
        private static bool galaxyFollow;        // the fleet follow is on the galaxy map
        private static float lastOverviewAt = -999f;
        private static float followStartedAt;
        private static GameViewMode expectedMode, lastSeenMode;
        private static bool modeKnown;

        /// <summary>A plan report holds the galaxy map this long (real seconds) against orders and the auto-director.</summary>
        private const float ReportHoldSeconds = 30f;
        private static float reportUntil = -999f;

        /// <summary>Claude's plan report: the whole galaxy on screen while viewers read it.</summary>
        public static void ShowReport( string why )
        {
            if ( !BridgeSettings.CameraFollowClaude || UserHasCamera ) return;
            lastClaudeShotAt = Now;
            followFleetId = -1; galaxyFollow = false;
            ShowGalaxy( OverviewCentre(), ShotKind.Directed, why );
            reportUntil = Now + ReportHoldSeconds;
        }

        private static bool ReportShowing => Now < reportUntil;

        private static bool InGalaxy => Engine_AIW2.Instance.CurrentGameViewMode == GameViewMode.GalaxyMapView;

        private static float Now => Time.unscaledTime;

        private static bool InPlayableView =>
            Engine_AIW2.Instance.CurrentGameViewMode == GameViewMode.MainGameView ||
            Engine_AIW2.Instance.CurrentGameViewMode == GameViewMode.GalaxyMapView;

        // ------------------------------------------------------------ requests from commands

        /// <summary>Claude acted on or looked closely at a planet.</summary>
        public static void Request( Planet p, ShotKind kind, string why )
        {
            if ( p == null || !BridgeSettings.CameraFollowClaude ) return;
            float now = Now;
            lastClaudeShotAt = now;
            if ( ReportShowing && kind != ShotKind.Directed ) return; // let viewers read the plan
            if ( kind != ShotKind.Directed && UserHasCamera ) return;
            if ( kind != ShotKind.Directed && followFleetId >= 0 && kind <= ShotKind.Look ) return; // don't break off a fleet follow for a look
            if ( p == shotPlanet && !InGalaxy )
            {
                if ( kind >= shotKind ) { shotKind = kind; shotAt = now; shotWhy = why; }
                if ( zoomOverride > 0 ) { frameOnArrival = p; frameUntil = now + 3f; } // view{planet, zoom} on the planet already shown
                return;
            }
            if ( kind < shotKind && now - shotAt < HoldFor( shotKind ) ) return;
            if ( kind == ShotKind.Look && shotKind == ShotKind.Look && now - shotAt < HoldFor( ShotKind.Look ) ) return;
            if ( kind == ShotKind.Directed || kind == ShotKind.Order ) followFleetId = -1;
            Show( p, kind, why, 0 );
        }

        /// <summary>Follow a fleet as it travels (after a move order, or on request).</summary>
        /// <summary>hops: wormhole jumps to the destination if the caller knows them (-1 = work it out).</summary>
        public static void Follow( Fleet fleet, ShotKind kind, string why, int hops = -1 )
        {
            if ( fleet == null || !BridgeSettings.CameraFollowClaude ) return;
            GameEntity_Squad flagship = fleet.Centerpiece.GetSquad();
            if ( flagship == null ) return;
            lastClaudeShotAt = Now;
            if ( kind != ShotKind.Directed && UserHasCamera ) return;
            if ( ReportShowing && kind != ShotKind.Directed ) return;
            if ( kind < shotKind && Now - shotAt < HoldFor( shotKind ) ) return;
            followFleetId = fleet.FleetID;
            followFleetName = StateExporter.Clean( fleet.GetName() );
            followUntil = Now + FollowFleetMaxSeconds;
            followStartedAt = Now;
            if ( hops < 0 ) hops = Hops( flagship );
            galaxyFollow = BridgeSettings.CameraGalaxyFollow && hops >= 2;
            if ( galaxyFollow ) ShowGalaxy( flagship.Planet, kind, why + " (" + hops + " hops)" );
            else Show( flagship.Planet, kind, why, 0 );
        }

        /// <summary>Wormhole jumps from the flagship to where it's heading; 0 if it isn't moving.</summary>
        private static int Hops( GameEntity_Squad flagship )
        {
            Planet dest = flagship.GetDestinationPlanet();
            if ( dest == null || dest == flagship.Planet ) return 0;
            PerFactionPathCache cache = PerFactionPathCache.GetCacheForTemporaryUse_MustReturnToPoolAfterUseOrLeaksMemory();
            try
            {
                PathBetweenPlanetsForFaction path = PathingHelper.FindPathFreshOrFromCache( StateExporter.Me, "LLMBridgeCamera", flagship.Planet, dest,
                    PathingHelper.GetPathingModeForLocalPlayer(), Engine_AIW2.Instance.MainThreadContext_ClientOrHost, cache );
                return path == null ? 0 : path.PathToReadOnly.Count;
            }
            finally { cache.ReturnToPool(); }
        }

        /// <summary>The "view" op: Claude points the camera. Returns where it went.</summary>
        public static void WriteView( JsonWriter w, JsonArgs a )
        {
            if ( !BridgeSettings.CameraFollowClaude )
                throw new BridgeError( "camera_off", "camera control is turned off in the game's settings (LLM Bridge)" );
            if ( !InPlayableView )
                throw new BridgeError( "not_now", "the game is showing a menu" );

            if ( a.Has( "zoom" ) )
            {
                int z = a.Int( "zoom", 0 );
                if ( z < 5 || z > 3400 ) throw new BridgeError( "bad_argument", "'zoom' must be 5-3400 (bigger = further out; the default shot uses " + BridgeSettings.CameraZoom + ")" );
                zoomOverride = z;
                lastClaudeShotAt = Now;
                // re-frame the current planet if no other target is given
                if ( !a.Has( "planet" ) && !a.Has( "fleet" ) )
                {
                    Planet here = Engine_AIW2.Instance.NonSim_GetPlanetBeingCurrentlyViewed();
                    if ( here != null ) { frameOnArrival = here; frameUntil = Now + 3f; shotKind = ShotKind.Directed; shotAt = Now; shotWhy = a.Str( "why", "Claude adjusted the zoom" ); }
                }
            }
            if ( a.Has( "galaxy_map" ) )
            {
                bool want = a.Bool( "galaxy_map", false );
                if ( want && !a.Has( "planet" ) && !a.Has( "fleet" ) )
                    ShowGalaxy( Engine_AIW2.Instance.NonSim_GetPlanetBeingCurrentlyViewed() ?? OverviewCentre(), ShotKind.Directed, a.Str( "why", "Claude opened the galaxy map" ) );
                else if ( want ) { SetGalaxy( true ); galaxyShot = true; }
                else SetGalaxy( false );
                lastClaudeShotAt = Now;
            }
            if ( a.Has( "fleet" ) )
            {
                Fleet fleet = StateExporter.FindMyFleet( a );
                Follow( fleet, ShotKind.Directed, "following " + StateExporter.Clean( fleet.GetName() ) );
            }
            else if ( a.Has( "planet" ) )
            {
                Planet p = StateExporter.FindPlanet( a );
                Request( p, ShotKind.Directed, a.Str( "why", "Claude is watching " + p.Name ) );
            }
            else if ( !a.Has( "galaxy_map" ) && !a.Has( "zoom" ) )
            {
                // no target: hand the camera back to the auto-director
                lastClaudeShotAt = -999f;
                followFleetId = -1;
                shotKind = ShotKind.Auto;
                shotAt = -999f;
            }
            WriteStatus( w );
        }

        public static void WriteStatus( JsonWriter w )
        {
            Planet viewed = Engine_AIW2.Instance.NonSim_GetPlanetBeingCurrentlyViewed();
            w.BeginObject();
            if ( viewed != null ) w.Prop( "planet", viewed.Index ).Prop( "planet_name", viewed.Name );
            w.Prop( "galaxy_map", Engine_AIW2.Instance.CurrentGameViewMode == GameViewMode.GalaxyMapView );
            // a zoom asked for is applied on the next frame or two, once the view is on the planet
            if ( zoomOverride > 0 && frameOnArrival != null ) w.Prop( "zoom", (int)zoomOverride ).Prop( "zoom_pending", true );
            else w.Prop( "zoom", (int)CurrentZoom );
            w.Prop( "default_zoom", BridgeSettings.CameraZoom );
            CameraLogicWrapper gcam = ArcenVisualOrganizer.Instance?.GalaxyMapCameraWrapper;
            if ( gcam != null ) w.Prop( "galaxy_zoom", gcam.GetCameraZoom(), 2 );
            w.Prop( "shot", shotKind.ToString().ToLowerInvariant() ).Prop( "why", shotWhy );
            if ( followFleetId >= 0 ) w.Prop( "following_fleet", followFleetId );
            if ( UserHasCamera ) w.Prop( "player_has_camera", true );
            w.Prop( "follow_claude", BridgeSettings.CameraFollowClaude ).Prop( "auto_director", BridgeSettings.CameraAutoDirector );
            w.EndObject();
        }

        private static bool UserHasCamera => Now - userTookOverAt < BridgeSettings.CameraManualPauseSeconds;

        // ------------------------------------------------------------ moving the view

        private static void Show( Planet p, ShotKind kind, string why, double score )
        {
            if ( !InPlayableView ) return;
            if ( InGalaxy ) SetGalaxy( false ); // a planet shot closes the map, ours or Claude's
            galaxyShot = false;
            if ( Engine_AIW2.Instance.NonSim_GetPlanetBeingCurrentlyViewed() != p )
                World_AIW2.Instance.SwitchViewToPlanet( p );
            expectedView = p;
            bool moved = shotPlanet != p;
            if ( moved || zoomOverride > 0 ) { frameOnArrival = p; frameUntil = Now + 3f; }
            shotPlanet = p; shotKind = kind; shotAt = Now; shotWhy = why; shotScore = score;
            if ( moved ) BridgeBehaviour.Log( "camera: " + p.Name + " (" + kind.ToString().ToLowerInvariant() + ": " + why + ")" );
        }

        /// <summary>Opens the galaxy map centred on a planet.</summary>
        private static void ShowGalaxy( Planet centre, ShotKind kind, string why )
        {
            if ( !InPlayableView || centre == null ) return;
            SetGalaxy( true );
            Engine_AIW2.Instance.PresentationLayer.CenterGalaxyViewOnPlanet( centre, false );
            galaxyShot = true;
            shotPlanet = centre; shotKind = kind; shotAt = Now; shotWhy = why; shotScore = 0;
            BridgeBehaviour.Log( "camera: galaxy map at " + centre.Name + " (" + kind.ToString().ToLowerInvariant() + ": " + why + ")" );
        }

        private static void SetGalaxy( bool on )
        {
            expectedMode = on ? GameViewMode.GalaxyMapView : GameViewMode.MainGameView;
            if ( InGalaxy != on ) EndpointFunctions.ToggleGalaxyMap();
        }

        /// <summary>The planet of yours nearest the middle of your territory (falls back to the viewed planet).</summary>
        private static Planet OverviewCentre()
        {
            long sx = 0, sy = 0; int n = 0;
            var mine = new System.Collections.Generic.List<Planet>();
            foreach ( Planet p in World_AIW2.Instance.Planets( false ) )
            {
                if ( p.GetControllingFactionType() != FactionType.Player ) continue;
                mine.Add( p ); sx += p.GalaxyLocation.X; sy += p.GalaxyLocation.Y; n++;
            }
            if ( n == 0 ) return Engine_AIW2.Instance.NonSim_GetPlanetBeingCurrentlyViewed();
            double cx = (double)sx / n, cy = (double)sy / n;
            Planet best = null; double bestD = double.MaxValue;
            foreach ( Planet p in mine )
            {
                double dx = p.GalaxyLocation.X - cx, dy = p.GalaxyLocation.Y - cy, d = dx * dx + dy * dy;
                if ( d < bestD ) { bestD = d; best = p; }
            }
            return best;
        }

        // ------------------------------------------------------------ per frame

        public static void Update()
        {
            if ( StateExporter.WhyNotInGame() != null || !InPlayableView ) return;
            float now = Now;
            if ( frameOnArrival != null ) FrameTick( now );
            if ( now < nextTick ) return;
            nextTick = now + 0.25f;

            // The player moved the view themselves: back off.
            Planet viewed = Engine_AIW2.Instance.NonSim_GetPlanetBeingCurrentlyViewed();
            if ( viewed != lastSeenView )
            {
                if ( lastSeenView != null && viewed != expectedView )
                {
                    userTookOverAt = now;
                    followFleetId = -1;
                    BridgeBehaviour.Log( "camera: player moved the view to " + viewed?.Name + "; leaving it alone for " + BridgeSettings.CameraManualPauseSeconds + " s" );
                }
                lastSeenView = viewed;
            }
            GameViewMode mode = Engine_AIW2.Instance.CurrentGameViewMode;
            if ( !modeKnown ) { modeKnown = true; lastSeenMode = expectedMode = mode; }
            if ( mode != lastSeenMode )
            {
                if ( mode != expectedMode )
                {
                    userTookOverAt = now;
                    followFleetId = -1; galaxyShot = false; galaxyFollow = false;
                    BridgeBehaviour.Log( "camera: player " + ( mode == GameViewMode.GalaxyMapView ? "opened" : "closed" ) + " the galaxy map; leaving it alone for " + BridgeSettings.CameraManualPauseSeconds + " s" );
                }
                lastSeenMode = mode;
            }
            if ( UserHasCamera ) { expectedMode = mode; return; }

            if ( ReportShowing ) return;
            if ( followFleetId >= 0 && BridgeSettings.CameraFollowClaude ) FollowTick( now );

            if ( BridgeSettings.CameraAutoDirector && now >= nextAuto &&
                 now - lastClaudeShotAt >= BridgeSettings.CameraIdleSeconds && followFleetId < 0 )
            {
                nextAuto = now + 2f;
                AutoTick( now );
            }
        }

        // ------------------------------------------------------------ framing

        private static Planet frameOnArrival;
        private static float frameUntil;
        private static float zoomOverride; // from view{zoom}, for the next shot only

        /// <summary>
        /// After switching planets, centre on the middle of the gravity well and zoom out so the
        /// whole system is in view (setting LLMBridge_CameraZoom; 0 leaves the zoom alone).
        /// Waits until the view has actually arrived, since the switch can take a frame.
        /// </summary>
        private static void FrameTick( float now )
        {
            if ( now > frameUntil || Engine_AIW2.Instance.CurrentGameViewMode != GameViewMode.MainGameView ) { frameOnArrival = null; zoomOverride = 0; return; }
            if ( Engine_AIW2.Instance.NonSim_GetPlanetBeingCurrentlyViewed() != frameOnArrival ) return;
            float zoom = zoomOverride > 0 ? zoomOverride : BridgeSettings.CameraZoom;
            frameOnArrival = null;
            zoomOverride = 0;
            if ( zoom <= 0 ) return;
            CameraLogicWrapper cam = ArcenVisualOrganizer.Instance?.MainViewCameraWrapper;
            if ( cam == null ) return;
            Engine_AIW2.Instance.PresentationLayer.CenterPlanetViewOnPoint( Engine_AIW2.Instance.NonSim_GetPlanetBeingCurrentlyViewed(), Engine_AIW2.Instance.CombatCenter, false );
            cam.SetCameraZoom( zoom );
        }

        public static float CurrentZoom => ArcenVisualOrganizer.Instance?.MainViewCameraWrapper?.GetCameraZoom() ?? 0f;

        private static void FollowTick( float now )
        {
            Fleet fleet = World_AIW2.Instance.GetFleetByID( followFleetId );
            GameEntity_Squad flagship = fleet?.Centerpiece.GetSquad();
            if ( flagship == null || now > followUntil ) { followFleetId = -1; galaxyFollow = false; return; }
            ShotKind k = shotKind >= ShotKind.Order ? shotKind : ShotKind.Order;
            Planet dest = flagship.GetDestinationPlanet();
            // the move order may take a moment to land, so don't call it arrived straight away
            bool arrived = ( dest == null || dest == flagship.Planet ) && now - followStartedAt > 2f;
            if ( galaxyFollow )
            {
                if ( arrived ) { galaxyFollow = false; Show( flagship.Planet, k, followFleetName + " arrived at " + flagship.Planet.Name, 0 ); }
                else if ( flagship.Planet != shotPlanet ) ShowGalaxy( flagship.Planet, k, "following " + followFleetName );
            }
            else if ( flagship.Planet != shotPlanet )
                Show( flagship.Planet, k, "following " + followFleetName, 0 );
            if ( arrived )
            {
                // arrived: stay a moment for the fight, then let other shots in
                followFleetId = -1;
                shotAt = now;
            }
        }

        private static void AutoTick( float now )
        {
            Faction me = StateExporter.Me;
            if ( me == null ) return;
            int gs = World_AIW2.Instance.GameSecond;
            bool minimalFog = AIWar2GalaxySettingQuickAccess.GalaxyMinimalFogOfWar;

            Planet best = null;
            double bestScore = 0;
            string bestWhy = null;

            // Fights the player can see that involve them or their allies.
            foreach ( Planet p in World_AIW2.Instance.Planets( false ) )
            {
                if ( !StateExporter.Watched( p ) ) continue;
                bool fighting = false;
                for ( int i = 0; i < p.Factions.Count; i++ )
                {
                    PlanetFaction pf = p.Factions[i];
                    if ( pf != null && pf.TimeFactionLastInCombatOnPlanet > 0 && gs - pf.TimeFactionLastInCombatOnPlanet <= CombatWindowGameSeconds )
                    { fighting = true; break; }
                }
                if ( !fighting ) continue;
                Window_InGameHoverPlanetInfo.GetPlanetFactionalData( p,
                    out int threat, out int guard, out int myTotal, out int _, out int alliedTotal, out int _,
                    out Faction _, out Faction _, out Faction _, minimalFog );
                if ( alliedTotal <= 0 || threat + guard <= 0 ) continue;
                double score = 100 + Math.Min( alliedTotal, threat + guard ) / 1000.0;
                if ( score > bestScore )
                {
                    bestScore = score; best = p;
                    bestWhy = "battle at " + p.Name + " (yours/allied " + StateExporter.Str( alliedTotal ) + " vs enemy " + StateExporter.Str( threat + guard ) + ")";
                }
            }

            // An announced wave about to arrive.
            if ( best == null )
            {
                foreach ( PlannedWave wave in WaveUtils.KnownWavesAgainstHumanWorlds )
                {
                    int inS = wave.gameTimeInSecondsForLaunchWave - gs;
                    if ( inS > WaveWarningSeconds ) continue;
                    Planet target = World_AIW2.Instance.GetPlanetByIndex( wave.targetPlanetIdx );
                    if ( target == null ) continue;
                    double score = 50 + Math.Max( 0, WaveWarningSeconds - inS );
                    if ( score > bestScore )
                    {
                        bestScore = score; best = target;
                        bestWhy = inS > 0 ? "wave hits " + target.Name + " in " + inS + " s" : "wave arriving at " + target.Name;
                    }
                }
            }

            if ( best == null )
            {
                if ( shotKind > ShotKind.Auto && now - shotAt < HoldFor( shotKind ) ) return;
                if ( galaxyShot && InGalaxy )
                {
                    // an overview has run its course: back to the planet view
                    if ( now - shotAt >= OverviewHoldSeconds ) { SetGalaxy( false ); galaxyShot = false; shotKind = ShotKind.Auto; shotAt = now; }
                    return;
                }
                if ( BridgeSettings.CameraOverviewSeconds > 0 && now - lastOverviewAt >= BridgeSettings.CameraOverviewSeconds && now - shotAt >= HoldFor( ShotKind.Auto ) )
                {
                    lastOverviewAt = now;
                    ShowGalaxy( OverviewCentre(), ShotKind.Auto, "galaxy overview" );
                }
                return;
            }
            if ( best == shotPlanet && !InGalaxy ) { shotScore = bestScore; shotWhy = bestWhy; return; }
            bool currentStale = now - shotAt >= HoldFor( ShotKind.Auto );
            bool muchBetter = shotKind == ShotKind.Auto && bestScore > shotScore * 1.5;
            if ( shotKind > ShotKind.Auto && now - shotAt < HoldFor( shotKind ) ) return;
            if ( currentStale || muchBetter || shotKind > ShotKind.Auto )
                Show( best, ShotKind.Auto, bestWhy, bestScore );
        }
    }
}
