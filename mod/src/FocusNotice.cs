using System.Reflection;
using Arcen.AIW2.External;
using Arcen.Universal;

namespace LLMBridge
{
    /// <summary>
    /// The top-right message window (Window_OngoingMessageDisplay) adds a red "Game Not In Focus"
    /// notice whenever the game window isn't focused, which is all the time while you watch
    /// Claude play from another window. Its text element's controller is swapped for this
    /// subclass, which cuts the notice out of the text after the game builds it; everything else
    /// it shows stays. The game still ignores keyboard and mouse while unfocused; only the text
    /// goes. Setting: LLMBridge_HideFocusNotice.
    /// </summary>
    public class MessageTextWithoutFocusNotice : Window_OngoingMessageDisplay.tText
    {
        // Exactly what Window_OngoingMessageDisplay.tText.OnUpdate appends (v6.017).
        private const string Notice = "<color=#ff5c1c><b>Game Not In Focus</b>\n<size=60%>Keyboard and mouse are ignored.</size></color>";

        // The built text lives in a private field of the base element; there's no API for it.
        private static readonly FieldInfo resultField = typeof( Window_OngoingMessageDisplay.tText )
            .GetField( "updateBufferResult", BindingFlags.Instance | BindingFlags.NonPublic );

        private static bool gaveUp;

        public override void OnUpdate()
        {
            base.OnUpdate();
            if ( !BridgeSettings.HideFocusNotice || resultField == null ) return;
            if ( !( resultField.GetValue( this ) is string s ) || s.IndexOf( Notice, System.StringComparison.Ordinal ) < 0 ) return;
            resultField.SetValue( this, s.Replace( "\n" + Notice, string.Empty ).Replace( Notice, string.Empty ) );
        }

        /// <summary>
        /// Called from BridgeBehaviour.Update, outside the UI's own loops. Gives the window's text
        /// element our controller instead of the game's (once; cheap to call again).
        /// </summary>
        public static void Install()
        {
            if ( gaveUp ) return;
            if ( resultField == null )
            {
                gaveUp = true;
                BridgeBehaviour.Log( "focus notice filter: the game's message text changed, filter off" );
                return;
            }
            foreach ( ArcenUI_Window win in ArcenUIWindowTable.Instance.Rows )
            {
                if ( win.InternalName != "Window_OngoingMessageDisplay" ) continue;
                for ( int i = 0; i < win.Elements.Count; i++ )
                {
                    ArcenUI_Element e = win.Elements[i];
                    if ( e == null || e.Controller == null || e.Controller.GetType() != typeof( Window_OngoingMessageDisplay.tText ) ) continue;
                    var mine = new MessageTextWithoutFocusNotice();
                    mine.SetElement( e );
                    e.Controller = mine;
                    BridgeBehaviour.Log( "focus notice filter: installed on the message window" );
                }
                return;
            }
        }
    }
}
