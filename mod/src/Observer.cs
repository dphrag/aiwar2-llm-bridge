using System;
using System.IO;
using System.Reflection;
using Arcen.AIW2.Core;
using Arcen.AIW2.External;
using Arcen.Universal;
using SCG = System.Collections.Generic;

namespace LLMBridge
{
    /// <summary>
    /// The viewers' balance-of-power overlay (PlayerData/LLMBridge/balance.html, fed by observer.js).
    ///
    /// Unlike everything else in the mod this reads TRUE totals, ignoring fog of war, next to the
    /// numbers the player is shown ("what Claude knows"). It is for the stream only: nothing here is
    /// reachable through the TCP API, and the MCP server never reads these files.
    /// </summary>
    public static class Observer
    {
        public const string PageName = "balance.html";
        public const string DataName = "observer.js";

        private struct Sample { public int Second; public int Us, Them, Known; }

        private const int MaxSamples = 720;
        private static readonly SCG.List<Sample> history = new SCG.List<Sample>();
        private static int sampleEvery = 10; // game seconds; doubles each time the history is thinned
        private static World historyFor;
        private static Sample live;

        private sealed class Side { public long Total, Mobile; public int Planets; }

        /// <summary>Main thread. Returns the contents of observer.js.</summary>
        public static string Build()
        {
            World_AIW2 world = World_AIW2.Instance;
            Faction me = StateExporter.Me;
            int second = world.GameSecond;
            if ( historyFor != World.Instance || ( history.Count > 0 && second < history[history.Count - 1].Second ) )
            {
                history.Clear(); sampleEvery = 10; historyFor = World.Instance;
            }

            // true strength per faction: the game's own count of each faction's units on each planet
            int n = world.Factions.Count;
            var total = new long[n]; var mobile = new long[n]; var planets = new int[n];
            int planetCount = 0, explored = 0, enemyPlanetsSeen = 0;
            long mine = 0, allied = 0, known = 0;
            foreach ( Planet p in world.Planets( false ) )
            {
                planetCount++;
                for ( int i = 0; i < n; i++ )
                {
                    Faction f = world.Factions[i];
                    if ( f == null || f.Type == FactionType.NaturalObject ) continue;
                    PlanetFaction pf = p.GetPlanetFactionForFaction( f );
                    if ( pf == null ) continue;
                    var d = pf.DataByStance[FactionStance.Self];
                    if ( d == null ) continue;
                    total[i] += d.TotalStrength;
                    mobile[i] += d.MobileStrength;
                }
                Faction owner = p.GetControllingFaction();
                if ( owner != null && owner.Type != FactionType.NaturalObject && owner.FactionIndex >= 0 && owner.FactionIndex < n )
                    planets[owner.FactionIndex]++;

                // what the player is shown
                if ( !StateExporter.Explored( p ) ) continue;
                explored++;
                int k = StateExporter.KnownHostile( p, out int m, out int a );
                known += k; mine += m; allied += a;
                if ( owner != null && owner.GetIsHostileToLocalFaction() ) enemyPlanetsSeen++;
            }

            Side us = new Side(), them = new Side();
            var w = new JsonWriter( 8192 );
            w.BeginObject()
                .Prop( "v", 1 )
                .Prop( "written", DateTime.UtcNow.ToString( "o" ) )
                .Prop( "game_second", second )
                .Prop( "paused", World.Instance.IsPaused )
                .Prop( "player", StateExporter.Clean( me.GetDisplayName() ) );
            string outcome = StateExporter.Outcome();
            if ( outcome != null ) w.Prop( "outcome", outcome );
            try { w.Prop( "aip", FactionUtilityMethods.Instance.GetCurrentAIP().IntValue ); } catch { }

            // sub-factions (an AI's hunters, wardens, praetorians, border aggression) count under their parent
            var root = new int[n];
            for ( int i = 0; i < n; i++ )
            {
                Faction f = world.Factions[i], r = f;
                for ( int guard = 0; r != null && guard < 8; guard++ )
                {
                    Faction up = r.GetParentFactionOrNull();
                    if ( up == null || up == r ) break;
                    r = up;
                }
                root[i] = r != null && r.FactionIndex >= 0 && r.FactionIndex < n ? r.FactionIndex : i;
            }
            var rTotal = new long[n]; var rMobile = new long[n]; var rPlanets = new int[n];
            for ( int i = 0; i < n; i++ )
            {
                Faction f = world.Factions[i];
                if ( f == null || f.Type == FactionType.NaturalObject ) continue;
                string side = f == me || f.GetIsFriendlyToLocalFaction() ? "us" : f.GetIsHostileToLocalFaction() ? "them" : "neutral";
                Side s = side == "us" ? us : side == "them" ? them : null;
                if ( s != null ) { s.Total += total[i]; s.Mobile += mobile[i]; s.Planets += planets[i]; }
                rTotal[root[i]] += total[i]; rMobile[root[i]] += mobile[i]; rPlanets[root[i]] += planets[i];
            }

            // two AIs have the same name: number them
            var names = new string[n]; var seen = new SCG.Dictionary<string, int>();
            for ( int i = 0; i < n; i++ )
            {
                Faction f = world.Factions[i];
                if ( f == null || root[i] != i ) continue;
                names[i] = StateExporter.Clean( f.GetDisplayName() ) ?? ( "Faction " + i );
                seen[names[i]] = seen.TryGetValue( names[i], out int c ) ? c + 1 : 1;
            }
            var numbered = new SCG.Dictionary<string, int>();
            w.Key( "factions" ).BeginArray();
            for ( int i = 0; i < n; i++ )
            {
                Faction f = world.Factions[i];
                if ( f == null || f.Type == FactionType.NaturalObject || root[i] != i ) continue;
                if ( rTotal[i] < 1000 && rPlanets[i] == 0 && f != me ) continue; // inactive factions only add noise
                string name = names[i];
                if ( seen[name] > 1 ) { numbered[name] = numbered.TryGetValue( name, out int k ) ? k + 1 : 1; name += " " + numbered[name]; }
                string side = f == me || f.GetIsFriendlyToLocalFaction() ? "us" : f.GetIsHostileToLocalFaction() ? "them" : "neutral";
                w.BeginObject()
                    .Prop( "name", name )
                    .Prop( "type", f.Type.ToString() )
                    .Prop( "side", side )
                    .Prop( "strength", rTotal[i] / 1000.0 )
                    .Prop( "mobile", rMobile[i] / 1000.0 )
                    .Prop( "planets", rPlanets[i] );
                if ( f == me ) w.Prop( "player", true );
                if ( f.FactionIsDefeated ) w.Prop( "defeated", true );
                w.EndObject();
            }
            w.EndArray();

            WriteSide( w, "us", us );
            WriteSide( w, "them", them );
            w.Key( "known" ).BeginObject()
                .Prop( "mine", mine / 1000.0 )
                .Prop( "allied", allied / 1000.0 )
                .Prop( "enemy", known / 1000.0 )
                .Prop( "explored", explored )
                .Prop( "planets", planetCount )
                .Prop( "enemy_planets_seen", enemyPlanetsSeen )
                .EndObject();

            AddSample( second, us.Total, them.Total, known );
            w.Key( "history" ).BeginArray();
            foreach ( Sample s in history ) WriteSample( w, s );
            if ( history.Count > 0 && live.Second > history[history.Count - 1].Second ) WriteSample( w, live ); // the newest point, not kept
            w.EndArray();
            w.EndObject();

            return "window.OBSERVER_DATA = " + w + ";\n";
        }

        private static void WriteSample( JsonWriter w, Sample s ) =>
            w.BeginArray().Value( s.Second ).Value( s.Us ).Value( s.Them ).Value( s.Known ).EndArray();

        private static void WriteSide( JsonWriter w, string key, Side s ) =>
            w.Key( key ).BeginObject()
                .Prop( "strength", s.Total / 1000.0 )
                .Prop( "mobile", s.Mobile / 1000.0 )
                .Prop( "planets", s.Planets )
                .EndObject();

        /// <summary>One point every sampleEvery game seconds (strengths in tenths of displayed units); thinned when full.</summary>
        private static void AddSample( int second, long us, long them, long known )
        {
            live = new Sample { Second = second, Us = (int)( us / 100 ), Them = (int)( them / 100 ), Known = (int)( known / 100 ) }; // tenths
            if ( history.Count > 0 && second - history[history.Count - 1].Second < sampleEvery ) return;
            history.Add( live );
            if ( history.Count <= MaxSamples ) return;
            var kept = new SCG.List<Sample>( MaxSamples / 2 + 1 );
            for ( int i = 0; i < history.Count; i += 2 ) kept.Add( history[i] );
            history.Clear(); history.AddRange( kept );
            sampleEvery *= 2;
        }

        /// <summary>The overlay page, embedded in the DLL so the mod folder stays as the game expects.</summary>
        public static string PageHtml()
        {
            using ( Stream st = Assembly.GetExecutingAssembly().GetManifestResourceStream( "LLMBridge.balance.html" ) )
            {
                if ( st == null ) return null;
                using ( var r = new StreamReader( st ) ) return r.ReadToEnd();
            }
        }
    }
}
