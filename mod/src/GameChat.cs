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

        public static void Say( string text, Planet planetOrNull = null )
        {
            if ( !BridgeSettings.ShowOrdersInChat || string.IsNullOrEmpty( text ) ) return;
            try
            {
                IChatClickHandler click = null;
                if ( planetOrNull != null )
                {
                    PlanetViewChatHandlerBase h = ChatClickHandler.CreateNewAs<PlanetViewChatHandlerBase>( "PlanetGeneralFocus" );
                    if ( h != null ) { h.PlanetToView = planetOrNull; click = h; }
                }
                World_AIW2.Instance.QueueChatMessageOrCommand( Prefix + text, ChatType.LogToCentralChat, click );
            }
            catch ( Exception e ) { BridgeBehaviour.Log( "chat message failed: " + e.Message ); }
        }

        public static string Plural( int n, string one ) => n + " " + one + ( n == 1 ? "" : "s" );
    }
}
