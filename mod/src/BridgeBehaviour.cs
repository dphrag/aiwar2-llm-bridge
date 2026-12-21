using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Arcen.AIW2.Core;
using Arcen.Universal;
using UnityEngine;
using SCG = System.Collections.Generic;

namespace LLMBridge
{
    /// <summary>
    /// Lives on its own GameObject for the whole session. Update() runs on Unity's main thread
    /// every frame, paused or not, at the same point where the game's UI windows read state.
    /// That makes it the one place where the bridge touches the game.
    /// </summary>
    public sealed class BridgeBehaviour : MonoBehaviour
    {
        public const string ModVersion = "0.11.0";
        private const int MaxRequestsPerFrame = 8;

        public static BridgeBehaviour Instance;

        private BridgeServer server;
        private int serverPort;
        private float nextSettingsCheck;
        private float nextSnapshot;
        private volatile bool snapshotWriteInFlight;
        private float nextObserver;
        private volatile bool observerWriteInFlight;
        private bool observerFailed, observerPageWritten;
        private bool focusFilterFailed;
        private bool cameraFailed, intelFailed;

        private static readonly SCG.HashSet<string> offThreadSources = new SCG.HashSet<string>();

        /// <summary>
        /// Called from every hook we get (see BridgeInit.cs). Unity only allows creating objects
        /// on its main thread, and the hooks don't say which thread they run on, so this just
        /// tries: off the main thread Unity throws and we wait for the next hook.
        /// </summary>
        public static void EnsureCreated( string source )
        {
            if ( Instance != null ) return;
            lock ( offThreadSources )
            {
                if ( Instance != null ) return;
                GameObject go = null;
                try
                {
                    go = new GameObject( "LLMBridge" );
                    DontDestroyOnLoad( go );
                    Instance = go.AddComponent<BridgeBehaviour>();
                    Log( "created from " + source + " (v" + ModVersion + ")" );
                }
                catch ( Exception e )
                {
                    Instance = null;
                    if ( go != null ) { try { Destroy( go ); } catch { } }
                    if ( offThreadSources.Add( source ) )
                        Log( "could not create from " + source + " (" + e.GetType().Name + ": " + e.Message + "), will retry from another hook" );
                }
            }
        }

        private static readonly object logLock = new object();

        /// <summary>To the game's ArcenDebugLog.txt and to PlayerData/LLMBridge/bridge.log.</summary>
        public static void Log( string msg )
        {
            try { ArcenDebugging.ArcenDebugLogSingleLine( "LLMBridge: " + msg, Verbosity.DoNotShow ); } catch { }
            try
            {
                lock ( logLock )
                {
                    Directory.CreateDirectory( LogDir );
                    File.AppendAllText( Path.Combine( LogDir, "bridge.log" ),
                        DateTime.Now.ToString( "yyyy-MM-dd HH:mm:ss" ) + " [T" + Thread.CurrentThread.ManagedThreadId + "] " + msg + Environment.NewLine );
                }
            }
            catch { }
        }

        // Application.dataPath is main-thread only, so the log path comes from the DLL's location:
        // <game>/XMLMods/LLMBridge/ModdableLogicDLLs/LLMBridge.dll -> <game>/PlayerData/LLMBridge
        private static string logDir;
        private static string LogDir
        {
            get
            {
                if ( logDir != null ) return logDir;
                string dll = typeof( BridgeBehaviour ).Assembly.Location;
                string game = string.IsNullOrEmpty( dll ) ? null
                    : Directory.GetParent( dll )?.Parent?.Parent?.Parent?.FullName;
                if ( game == null || !Directory.Exists( Path.Combine( game, "PlayerData" ) ) )
                    game = Environment.CurrentDirectory; // mods may be loaded from bytes (no Location)
                logDir = Directory.Exists( Path.Combine( game, "PlayerData" ) )
                    ? Path.Combine( game, "PlayerData", "LLMBridge" )
                    : Path.Combine( Path.GetTempPath(), "LLMBridge" );
                return logDir;
            }
        }

        private void Update()
        {
            float now = Time.unscaledTime;
            if ( now >= nextSettingsCheck )
            {
                nextSettingsCheck = now + 2f;
                ApplySettings();
                try { MessageTextWithoutFocusNotice.Install(); }
                catch ( Exception e ) { if ( !focusFilterFailed ) { focusFilterFailed = true; Log( "focus notice filter failed: " + e ); } }
            }

            // cheap (only planets that just left sight do any work), and must run before requests read intel
            try { StateExporter.IntelTick(); }
            catch ( Exception e ) { if ( !intelFailed ) { intelFailed = true; Log( "intel freeze failed: " + e ); } }

            if ( server != null )
            {
                for ( int i = 0; i < MaxRequestsPerFrame && server.Incoming.TryDequeue( out var req ); i++ )
                    HandleRequest( req );
            }
            CheckPending();
            try { CameraDirector.Update(); }
            catch ( Exception e ) { if ( !cameraFailed ) { cameraFailed = true; Log( "camera director failed: " + e ); } }

            int interval = BridgeSettings.SnapshotSeconds;
            if ( interval > 0 && now >= nextSnapshot )
            {
                nextSnapshot = now + interval;
                if ( StateExporter.WhyNotInGame() == null )
                    WriteSnapshotFile();
            }

            int observerEvery = BridgeSettings.ObserverSeconds;
            if ( observerEvery > 0 && now >= nextObserver )
            {
                nextObserver = now + observerEvery;
                if ( StateExporter.WhyNotInGame() == null )
                    WriteObserverFiles();
            }
        }

        private void OnDestroy() { StopServer(); }
        private void OnApplicationQuit() { StopServer(); }

        // ---------------------------------------------------------------- settings / server

        private void ApplySettings()
        {
            BridgeSettings.Reload();
            bool want = BridgeSettings.Enabled;
            int port = BridgeSettings.Port;
            if ( server != null && ( !want || port != serverPort ) ) StopServer();
            if ( want && server == null ) StartServer( port );
        }

        private float nextStartAttempt;
        private void StartServer( int port )
        {
            if ( Time.unscaledTime < nextStartAttempt ) return;
            try
            {
                server = new BridgeServer( port );
                server.Start();
                serverPort = port;
                Log( "listening on 127.0.0.1:" + port );
            }
            catch ( Exception e )
            {
                server = null;
                nextStartAttempt = Time.unscaledTime + 30f; // e.g. port in use; don't spam
                Log( "could not listen on 127.0.0.1:" + port + ": " + e.Message +
                     " (if nothing else uses the port: WSL mirrored networking reserves its Linux port range on Windows, see `cat /proc/sys/net/ipv4/ip_local_port_range` in WSL; pick a port outside it and below 49152)" );
            }
        }

        private void StopServer()
        {
            if ( server == null ) return;
            try { server.Stop(); } catch { }
            server = null;
            Log( "stopped listening" );
        }

        // ---------------------------------------------------------------- requests

        private sealed class Pending
        {
            public BridgeClient Client;
            public object Id;
            public string Op;
            public Deferred Deferred;
            public Stopwatch Watch;
        }

        private readonly SCG.List<Pending> pending = new SCG.List<Pending>();
        private const int MaxPending = 32;

        private void HandleRequest( PendingRequest req )
        {
            object id = null;
            string op = null;
            var sw = Stopwatch.StartNew();
            try
            {
                SCG.Dictionary<string, object> obj;
                try { obj = JsonReader.Parse( req.Line ) as SCG.Dictionary<string, object>; }
                catch ( FormatException e ) { throw new BridgeError( "bad_json", e.Message ); }
                if ( obj == null ) throw new BridgeError( "bad_request", "request must be a JSON object" );
                obj.TryGetValue( "id", out id );
                var args = new JsonArgs( obj );
                op = args.Str( "op" );
                if ( string.IsNullOrEmpty( op ) ) throw new BridgeError( "bad_request", "'op' is required" );

                var w = new JsonWriter( 16384 );
                Deferred d = Dispatch( op, args, w );
                if ( d == null )
                {
                    req.Client.Send( Success( id, op, w.ToString(), sw ) );
                    return;
                }
                if ( pending.Count >= MaxPending )
                {
                    d.OnAbandon?.Invoke();
                    throw new BridgeError( "busy", "too many commands waiting for the game" );
                }
                pending.Add( new Pending { Client = req.Client, Id = id, Op = op, Deferred = d, Watch = sw } );
            }
            catch ( Exception e )
            {
                req.Client.Send( Failure( id, op, e ) );
            }
        }

        /// <summary>Answers commands whose effect is now visible in the game (or that timed out).</summary>
        private void CheckPending()
        {
            for ( int i = pending.Count - 1; i >= 0; i-- )
            {
                Pending p = pending[i];
                string reply = null;
                try
                {
                    if ( !p.Client.IsOpen )
                    {
                        pending.RemoveAt( i );
                        p.Deferred.OnAbandon?.Invoke();
                        continue;
                    }
                    bool inGame = StateExporter.WhyNotInGame() == null;
                    bool done = inGame && p.Deferred.Done();
                    bool timedOut = !done && p.Watch.Elapsed.TotalSeconds >= p.Deferred.TimeoutSeconds;
                    if ( !inGame ) throw new BridgeError( "not_in_game", "the game ended before the command finished" );
                    if ( !done && !timedOut ) continue;
                    var w = new JsonWriter( 2048 );
                    p.Deferred.Write( w, timedOut );
                    reply = Success( p.Id, p.Op, w.ToString(), p.Watch );
                }
                catch ( Exception e )
                {
                    try { p.Deferred.OnAbandon?.Invoke(); } catch { }
                    reply = Failure( p.Id, p.Op, e );
                }
                pending.RemoveAt( i );
                p.Client.Send( reply );
            }
        }

        private static string Success( object id, string op, string resultJson, Stopwatch sw )
        {
            var w = new JsonWriter( resultJson.Length + 128 );
            w.BeginObject();
            WriteId( w, id );
            w.Prop( "ok", true ).Prop( "op", op );
            w.Key( "result" ).Raw( resultJson );
            if ( World.Instance != null && World.Instance.IsLoaded && World_AIW2.Instance != null )
                w.Prop( "game_second", World_AIW2.Instance.GameSecond );
            w.Prop( "ms", sw.Elapsed.TotalMilliseconds, 1 );
            w.EndObject();
            return w.ToString();
        }

        private static string Failure( object id, string op, Exception e )
        {
            string code = e is BridgeError be ? be.Code : "internal_error";
            if ( !( e is BridgeError ) ) Log( "error handling '" + op + "': " + e );
            else if ( op != null && IsCommand( op ) )
            {
                Log( "rejected " + op + ": " + code + ": " + e.Message );
                try { GameChat.Say( "<color=#c74639>" + op.Replace( '_', ' ' ) + " refused</color>: " + e.Message ); } catch { }
            }
            var w = new JsonWriter( 512 );
            w.BeginObject();
            WriteId( w, id );
            w.Prop( "ok", false );
            if ( op != null ) w.Prop( "op", op );
            w.Key( "error" ).BeginObject().Prop( "code", code ).Prop( "message", e.Message ).EndObject();
            w.EndObject();
            return w.ToString();
        }

        private static bool IsCommand( string op )
        {
            switch ( op )
            {
                case "pause": case "unpause": case "advance": case "set_speed": case "move_fleet": case "stop_fleet":
                case "build": case "hack": case "unlock_tech": case "set_planet_flag": case "attack": case "scrap": case "set_fleet_mode": return true;
                default: return false;
            }
        }

        private static void WriteId( JsonWriter w, object id )
        {
            w.Key( "id" );
            if ( id is double d ) w.Value( d, 6 );
            else if ( id is string s ) w.Value( s );
            else w.Null();
        }

        private Deferred Dispatch( string op, JsonArgs args, JsonWriter w )
        {
            switch ( op )
            {
                case "ping":
                    w.BeginObject().Prop( "pong", true ).Prop( "version", ModVersion ).EndObject();
                    return null;

                case "status":
                {
                    string why = StateExporter.WhyNotInGame();
                    w.BeginObject()
                        .Prop( "version", ModVersion )
                        .Prop( "in_game", why == null );
                    if ( why != null ) w.Prop( "reason", why );
                    else
                    {
                        w.Prop( "paused", World.Instance.IsPaused ).Prop( "game_second", World_AIW2.Instance.GameSecond );
                        string outcome = StateExporter.Outcome();
                        if ( outcome != null ) w.Prop( "game_over", outcome );
                    }
                    w.Prop( "clients", server?.ClientCount ?? 0 )
                     .Prop( "snapshot_file", SnapshotPath )
                     .Prop( "snapshot_seconds", BridgeSettings.SnapshotSeconds )
                     .EndObject();
                    return null;
                }

                case "get_state":
                    RequireGame();
                    StateExporter.WriteState( w );
                    return null;

                case "get_planet":
                    RequireGame();
                    StateExporter.WritePlanet( w, StateExporter.FindPlanet( args ), args.Bool( "full", false ) );
                    Look( args );
                    return null;

                case "get_fleet":
                    RequireGame();
                    StateExporter.WriteFleet( w, StateExporter.FindMyFleet( args ) );
                    return null;

                case "snapshot_now":
                    RequireGame();
                    WriteSnapshotFile();
                    w.BeginObject().Prop( "file", SnapshotPath ).EndObject();
                    return null;

                case "debug_ui":
                {
                    w.BeginObject();
                                        w.Key( "rows" ).BeginArray();
                    foreach ( ArcenUI_Window win in ArcenUIWindowTable.Instance.Rows )
                    {
                        if ( win.InternalName != args.Str( "name", "Window_OngoingMessageDisplay" ) ) continue;
                        w.BeginObject().Prop( "dll", win.DllName ).Prop( "type", win.TypeName )
                         .Prop( "controller", win.Controller?.GetType().FullName );
                        w.Key( "elements" ).BeginArray();
                        foreach ( ArcenUI_Element e in win.Elements )
                            w.BeginObject().Prop( "name", e.ControllerTypeName ).Prop( "controller", e.Controller?.GetType().FullName ).EndObject();
                        w.EndArray().EndObject();
                    }
                    w.EndArray().EndObject();
                    return null;
                }

                case "get_buildables": RequireGame(); Commands.WriteBuildables( w, args ); Look( args ); return null;
                case "get_hacks":      RequireGame(); Commands.WriteHacks( w, args ); Look( args ); return null;
                case "view":           RequireGame(); CameraDirector.WriteView( w, args ); return null;
                case "camera":         RequireGame(); CameraDirector.WriteStatus( w ); return null;
                case "get_map":        RequireGame(); StateExporter.WriteMap( w ); return null;
                case "get_techs":      RequireGame(); Commands.WriteTechs( w, args ); return null;
                case "say":            RequireGame(); Commands.Say( w, args ); return null;
                case "report":         RequireGame(); Commands.Report( w, args ); return null;

                case "pause":       RequireGame(); return Commands.Pause( true );
                case "unpause":     RequireGame(); return Commands.Pause( false );
                case "advance":     RequireGame(); return Commands.Advance( args );
                case "set_speed":   RequireGame(); return Commands.SetSpeed( args );
                case "move_fleet":  RequireGame(); return Commands.MoveFleet( args );
                case "stop_fleet":  RequireGame(); return Commands.StopFleet( args );
                case "set_fleet_mode": RequireGame(); return Commands.SetFleetMode( args );
                case "attack":      RequireGame(); return Commands.Attack( args );
                case "scrap":       RequireGame(); return Commands.Scrap( args );
                case "set_planet_flag": RequireGame(); return Commands.SetPlanetFlag( args );
                case "build":       RequireGame(); return Commands.Build( args );
                case "hack":        RequireGame(); return Commands.Hack( args );
                case "unlock_tech": RequireGame(); return Commands.UnlockTech( args );

                default:
                    throw new BridgeError( "unknown_op", "unknown op '" + op + "'. Known: " + KnownOps );
            }
        }

        private const string KnownOps = "ping, status, get_state, get_map, get_planet, get_fleet, snapshot_now, get_buildables, get_hacks, get_techs, " +
                                        "pause, unpause, advance, set_speed, move_fleet, stop_fleet, set_fleet_mode, attack, set_planet_flag, build, scrap, hack, unlock_tech, view, camera, say, report";

        /// <summary>Claude looked closely at a planet: the camera may follow (never fails the request).</summary>
        private static void Look( JsonArgs args )
        {
            try
            {
                Planet p = StateExporter.FindPlanet( args );
                if ( StateExporter.Explored( p ) ) CameraDirector.Request( p, ShotKind.Look, "Claude is looking at " + p.Name );
            }
            catch { }
        }

        private static void RequireGame()
        {
            string why = StateExporter.WhyNotInGame();
            if ( why != null ) throw new BridgeError( "not_in_game", why );
        }

        // ---------------------------------------------------------------- snapshot file

        public static string SnapshotDir => LogDir;
        public static string SnapshotPath => Path.Combine( SnapshotDir, "state.json" );

        /// <summary>Builds the JSON here (main thread), writes it from a worker thread, atomically.</summary>
        private void WriteSnapshotFile()
        {
            if ( snapshotWriteInFlight ) return;
            string json;
            try
            {
                var w = new JsonWriter( 32768 );
                StateExporter.WriteState( w );
                json = w.ToString();
            }
            catch ( Exception e ) { Log( "snapshot failed: " + e ); return; }

            snapshotWriteInFlight = true;
            string dir = SnapshotDir, path = SnapshotPath;
            ThreadPool.QueueUserWorkItem( _ =>
            {
                try
                {
                    Directory.CreateDirectory( dir );
                    string tmp = path + ".tmp";
                    File.WriteAllText( tmp, json );
                    if ( File.Exists( path ) ) File.Replace( tmp, path, null );
                    else File.Move( tmp, path );
                }
                catch ( Exception e ) { Log( "snapshot write failed: " + e.Message ); }
                finally { snapshotWriteInFlight = false; }
            } );
        }

        // ---------------------------------------------------------------- viewers' overlay

        /// <summary>
        /// balance.html (once per session) and observer.js for the stream overlay. These hold true totals,
        /// so they are files for OBS only: the TCP API never serves them.
        /// </summary>
        private void WriteObserverFiles()
        {
            if ( observerWriteInFlight ) return;
            string js, page = null;
            try
            {
                js = Observer.Build();
                if ( !observerPageWritten ) page = Observer.PageHtml();
            }
            catch ( Exception e ) { if ( !observerFailed ) { observerFailed = true; Log( "observer failed: " + e ); } return; }

            observerWriteInFlight = true;
            observerPageWritten = true;
            string dir = SnapshotDir;
            ThreadPool.QueueUserWorkItem( _ =>
            {
                try
                {
                    Directory.CreateDirectory( dir );
                    if ( page != null )
                    {
                        string pagePath = Path.Combine( dir, Observer.PageName );
                        if ( !File.Exists( pagePath ) || File.ReadAllText( pagePath ) != page ) File.WriteAllText( pagePath, page );
                    }
                    string path = Path.Combine( dir, Observer.DataName ), tmp = path + ".tmp";
                    File.WriteAllText( tmp, js );
                    if ( File.Exists( path ) ) File.Replace( tmp, path, null );
                    else File.Move( tmp, path );
                }
                catch ( Exception e ) { Log( "observer write failed: " + e.Message ); }
                finally { observerWriteInFlight = false; }
            } );
        }
    }

    /// <summary>Reads the mod's settings (Setting/LLMBridge.xml) with safe fallbacks.</summary>
    public static class BridgeSettings
    {
        public const int DefaultPort = 39871;
        public static bool Enabled = true;
        public static int Port = DefaultPort;
        public static int SnapshotSeconds = 10;
        public static bool HideFocusNotice = true;
        public static bool CameraFollowClaude = true;
        public static bool CameraAutoDirector = true;
        public static int CameraIdleSeconds = 10;
        public static int CameraManualPauseSeconds = 30;
        public static int CameraZoom = 3400;
        public static int CameraOverviewSeconds = 90;
        public static bool CameraGalaxyFollow = true;
        public static bool ShowOrdersInChat = true;
        public static int ObserverSeconds = 2;

        public static void Reload()
        {
            try
            {
                var s = GameSettings.Current;
                if ( s == null ) return;
                Enabled = s.GetBoolBySetting( "LLMBridge_Enabled" );
                int port = s.GetIntBySetting( "LLMBridge_TcpPort" );
                Port = port >= 1024 && port <= 65535 ? port : DefaultPort;
                SnapshotSeconds = Math.Max( 0, s.GetIntBySetting( "LLMBridge_SnapshotSeconds" ) );
                HideFocusNotice = s.GetBoolBySetting( "LLMBridge_HideFocusNotice" );
                CameraFollowClaude = s.GetBoolBySetting( "LLMBridge_CameraFollowClaude" );
                CameraAutoDirector = s.GetBoolBySetting( "LLMBridge_CameraAutoDirector" );
                CameraIdleSeconds = Math.Max( 0, s.GetIntBySetting( "LLMBridge_CameraIdleSeconds" ) );
                CameraManualPauseSeconds = Math.Max( 0, s.GetIntBySetting( "LLMBridge_CameraManualPauseSeconds" ) );
                CameraZoom = Math.Max( 0, Math.Min( 3400, s.GetIntBySetting( "LLMBridge_CameraZoom" ) ) );
                CameraOverviewSeconds = Math.Max( 0, s.GetIntBySetting( "LLMBridge_CameraOverviewSeconds" ) );
                CameraGalaxyFollow = s.GetBoolBySetting( "LLMBridge_CameraGalaxyFollow" );
                ShowOrdersInChat = s.GetBoolBySetting( "LLMBridge_ShowOrdersInChat" );
                ObserverSeconds = Math.Max( 0, s.GetIntBySetting( "LLMBridge_ObserverSeconds" ) );
            }
            catch { /* settings table not ready yet: keep defaults */ }
        }
    }
}
