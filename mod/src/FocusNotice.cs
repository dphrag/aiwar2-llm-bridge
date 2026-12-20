using System.Reflection;
using Arcen.AIW2.External;
using Arcen.Universal;

namespace LLMBridge
{
    /// <summary>
    /// The top-right message window (Window_OngoingMessageDisplay) adds a red "Game Not In Focus"
    /// notice whenever the game window isn't focused, which is all the time while you watch
    /// Claude play from another window. xml/UIWindow/LLMBridge.xml points that window at this
    /// subclass (a partial record: only the class changes). After the game builds the text, the
    /// notice is cut out of it; everything else it shows stays. The game still ignores keyboard
    /// and mouse while unfocused; only the text goes. Setting: LLMBridge_HideFocusNotice.
    /// </summary>
    public class OngoingMessageDisplayWithoutFocusNotice : Window_OngoingMessageDisplay
    {
        // Exactly what Window_OngoingMessageDisplay.tText.OnUpdate appends (v6.017).
        private const string Notice = "<color=#ff5c1c><b>Game Not In Focus</b>\n<size=60%>Keyboard and mouse are ignored.</size></color>";

        public OngoingMessageDisplayWithoutFocusNotice() { BridgeBehaviour.Log( "focus notice filter: window created" ); }

        /// <summary>
        /// A partial record re-reads the window's elements but keeps the ones created from the
        /// base record, so the window holds the game's original text element as well as ours,
        /// and the original still shows the notice. Called from BridgeBehaviour.Update (outside
        /// the UI's own element loops): drops the original once ours exists.
        /// </summary>
        public static void RetireOriginalElement()
        {
            ArcenUI_Window win = null;
            foreach ( ArcenUI_Window w in ArcenUIWindowTable.Instance.Rows )
                if ( w.InternalName == "Window_OngoingMessageDisplay" ) { win = w; break; }
            if ( win == null || !( win.Controller is OngoingMessageDisplayWithoutFocusNotice ) ) return;

            bool haveOurs = false;
            for ( int i = 0; i < win.Elements.Count; i++ )
                if ( win.Elements[i]?.Controller is tText ) { haveOurs = true; break; }
            if ( !haveOurs ) return;

            for ( int i = win.Elements.Count - 1; i >= 0; i-- )
            {
                ArcenUI_Element e = win.Elements[i];
                if ( e == null || e.Controller == null || e.Controller.GetType() != typeof( Window_OngoingMessageDisplay.tText ) ) continue;
                win.Elements.RemoveAt( i );
                e.DestroyMeExpensive();
                BridgeBehaviour.Log( "focus notice filter: replaced the game's message text element" );
            }
        }

        public new class tText : Window_OngoingMessageDisplay.tText
        {
            // The built text lives in a private field of the base element; there's no API for it.
            private static readonly FieldInfo resultField = typeof( Window_OngoingMessageDisplay.tText )
                .GetField( "updateBufferResult", BindingFlags.Instance | BindingFlags.NonPublic );

            private static bool loggedMissing;

            public tText()
            {
                BridgeBehaviour.Log( "focus notice filter: text element created" + ( resultField == null ? " (field not found, filter off)" : "" ) );
            }

            public override void OnUpdate()
            {
                base.OnUpdate();
                if ( !BridgeSettings.HideFocusNotice ) return;
                if ( resultField == null )
                {
                    if ( !loggedMissing ) { loggedMissing = true; BridgeBehaviour.Log( "focus notice filter: game changed, filter off" ); }
                    return;
                }
                if ( !( resultField.GetValue( this ) is string s ) || s.IndexOf( Notice, System.StringComparison.Ordinal ) < 0 ) return;
                resultField.SetValue( this, s.Replace( "\n" + Notice, string.Empty ).Replace( Notice, string.Empty ) );
            }
        }
    }
}
