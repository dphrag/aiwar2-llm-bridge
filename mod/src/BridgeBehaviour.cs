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

        public static void EnsureCreated()
        {
            if ( Instance != null ) return;
            var go = new GameObject( "LLMBridge" );
            DontDestroyOnLoad( go );
            Instance = go.AddComponent<BridgeBehaviour>();
            Log( "created (v" + ModVersion + ")" );
        }

        public static void Log( string msg )
        {
            try { ArcenDebugging.ArcenDebugLogSingleLine( "LLMBridge: " + msg, Verbosity.DoNotShow ); } catch { }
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
                Log( "could not listen on 127.0.0.1:" + port + ": " + e.Message );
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

        public static string SnapshotDir => Path.Combine( Path.GetDirectoryName( Application.dataPath ), "PlayerData", "LLMBridge" );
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
        public const int DefaultPort = 47823;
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
                int port = s.GetIntBySetting( "LLMBridge_Port" );
                Port = port >= 1024 && port <= 65535 ? port : DefaultPort;
                SnapshotSeconds = Math.Max( 0, s.GetIntBySetting( "LLMBridge_SnapshotSeconds" ) );
            }
            catch { /* settings table not ready yet: keep defaults */ }
        }
    }

    /// <summary>ExternalCodeHookHandler for MainGameVisualsInitialized (see ExternalCodeHookHandler/LLMBridge.xml).</summary>
    public sealed class BridgeHook_Init : IArcenExternalCodeHookHandler
    {
        public void HandleExternalHook( object MainObject, object SecondaryObject, object[] AdditionalObjects, ArcenExternalCodeHook Hook, ArcenSimContextBase Context )
        {
            try { BridgeBehaviour.EnsureCreated(); }
            catch ( Exception e ) { BridgeBehaviour.Log( "init failed: " + e ); }
        }
    }
}
