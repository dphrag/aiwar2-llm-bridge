using System;
using Arcen.AIW2.Core;
using Arcen.Universal;

namespace LLMBridge
{
    /// <summary>
    /// Posts Claude's orders to the game's own message log (bottom left, and the log window), the
    /// way the game posts "Unlocked X" or "Science exhausted". A message about a planet jumps the
    /// view there when clicked. Setting: LLMBridge_ShowOrdersInChat. Main thread only.
    /// </summary>
    public static class GameChat
    {
        private const string Prefix = "<color=#d97757>Claude</color>: ";

        /// <summary>Claude speaking for itself (its plan, its reasoning), set apart from the order lines.</summary>
        public const string ThoughtPrefix = "<color=#d97757>Claude</color> <color=#a8a29e>(thinking)</color>: ";

        public static void Say( string text, Planet planetOrNull = null ) => Post( Prefix + text, planetOrNull );

        /// <summary>A plan report: a title line, then one line per point.</summary>
        public static void Report( string title, System.Collections.Generic.List<string> lines )
        {
            Post( "<color=#d97757><b>Claude's " + title + "</b></color>", null );
            foreach ( string l in lines ) Post( "<color=#d97757>›</color> " + l, null );
        }

        public static void Think( string text, Planet planetOrNull = null ) => Post( ThoughtPrefix + "<i>" + text + "</i>", planetOrNull );

        private static void Post( string line, Planet planetOrNull )
        {
            if ( !BridgeSettings.ShowOrdersInChat || string.IsNullOrEmpty( line ) ) return;
            try
            {
                IChatClickHandler click = null;
                if ( planetOrNull != null )
                {
                    PlanetViewChatHandlerBase h = ChatClickHandler.CreateNewAs<PlanetViewChatHandlerBase>( "PlanetGeneralFocus" );
                    if ( h != null ) { h.PlanetToView = planetOrNull; click = h; }
                }
                World_AIW2.Instance.QueueChatMessageOrCommand( line, ChatType.LogToCentralChat, click );
            }
            catch ( Exception e ) { BridgeBehaviour.Log( "chat message failed: " + e.Message ); }
        }

        public static string Plural( int n, string one ) => n + " " + one + ( n == 1 ? "" : "s" );
    }
}
