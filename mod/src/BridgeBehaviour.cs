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
        public const string ModVersion = "0.2.0";
        private const int MaxRequestsPerFrame = 8;

        public static BridgeBehaviour Instance;

        private BridgeServer server;
        private int serverPort;
        private float nextSettingsCheck;
        private float nextSnapshot;
        private volatile bool snapshotWriteInFlight;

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
            }

            if ( server != null )
            {
                for ( int i = 0; i < MaxRequestsPerFrame && server.Incoming.TryDequeue( out var req ); i++ )
                    req.Client.Send( Handle( req.Line ) );
            }

            int interval = BridgeSettings.SnapshotSeconds;
            if ( interval > 0 && now >= nextSnapshot )
            {
                nextSnapshot = now + interval;
                if ( StateExporter.WhyNotInGame() == null )
                    WriteSnapshotFile();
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

        private string Handle( string line )
        {
            object id = null;
            string op = null;
            var sw = Stopwatch.StartNew();
            try
            {
                SCG.Dictionary<string, object> obj;
                try { obj = JsonReader.Parse( line ) as SCG.Dictionary<string, object>; }
                catch ( FormatException e ) { throw new BridgeError( "bad_json", e.Message ); }
                if ( obj == null ) throw new BridgeError( "bad_request", "request must be a JSON object" );
                obj.TryGetValue( "id", out id );
                var args = new JsonArgs( obj );
                op = args.Str( "op" );
                if ( string.IsNullOrEmpty( op ) ) throw new BridgeError( "bad_request", "'op' is required" );

                var w = new JsonWriter( 16384 );
                w.BeginObject();
                WriteId( w, id );
                w.Prop( "ok", true ).Prop( "op", op );
                w.Key( "result" );
                Dispatch( op, args, w );
                if ( World.Instance != null && World.Instance.IsLoaded && World_AIW2.Instance != null )
                    w.Prop( "game_second", World_AIW2.Instance.GameSecond );
                w.Prop( "ms", sw.Elapsed.TotalMilliseconds, 1 );
                w.EndObject();
                return w.ToString();
            }
            catch ( Exception e )
            {
                string code = e is BridgeError be ? be.Code : "internal_error";
                if ( !( e is BridgeError ) ) Log( "error handling '" + op + "': " + e );
                var w = new JsonWriter( 512 );
                w.BeginObject();
                WriteId( w, id );
                w.Prop( "ok", false );
                if ( op != null ) w.Prop( "op", op );
                w.Key( "error" ).BeginObject().Prop( "code", code ).Prop( "message", e.Message ).EndObject();
                w.EndObject();
                return w.ToString();
            }
        }

        private static void WriteId( JsonWriter w, object id )
        {
            w.Key( "id" );
            if ( id is double d ) w.Value( d, 6 );
            else if ( id is string s ) w.Value( s );
            else w.Null();
        }

        private void Dispatch( string op, JsonArgs args, JsonWriter w )
        {
            switch ( op )
            {
                case "ping":
                    w.BeginObject().Prop( "pong", true ).Prop( "version", ModVersion ).EndObject();
                    return;

                case "status":
                {
                    string why = StateExporter.WhyNotInGame();
                    w.BeginObject()
                        .Prop( "version", ModVersion )
                        .Prop( "in_game", why == null );
                    if ( why != null ) w.Prop( "reason", why );
                    else w.Prop( "paused", World.Instance.IsPaused ).Prop( "game_second", World_AIW2.Instance.GameSecond );
                    w.Prop( "clients", server?.ClientCount ?? 0 )
                     .Prop( "snapshot_file", SnapshotPath )
                     .Prop( "snapshot_seconds", BridgeSettings.SnapshotSeconds )
                     .EndObject();
                    return;
                }

                case "get_state":
                    RequireGame();
                    StateExporter.WriteState( w );
                    return;

                case "get_planet":
                    RequireGame();
                    StateExporter.WritePlanet( w, StateExporter.FindPlanet( args ) );
                    return;

                case "get_fleet":
                    RequireGame();
                    StateExporter.WriteFleet( w, StateExporter.FindMyFleet( args ) );
                    return;

                case "snapshot_now":
                    RequireGame();
                    WriteSnapshotFile();
                    w.BeginObject().Prop( "file", SnapshotPath ).EndObject();
                    return;

                default:
                    throw new BridgeError( "unknown_op", "unknown op '" + op + "'. Known: ping, status, get_state, get_planet, get_fleet, snapshot_now" );
            }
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
    }

    /// <summary>Reads the mod's settings (Setting/LLMBridge.xml) with safe fallbacks.</summary>
    public static class BridgeSettings
    {
        public const int DefaultPort = 39871;
        public static bool Enabled = true;
        public static int Port = DefaultPort;
        public static int SnapshotSeconds = 10;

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
            }
            catch { /* settings table not ready yet: keep defaults */ }
        }
    }
}
