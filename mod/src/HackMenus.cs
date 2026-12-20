using System;
using Arcen.AIW2.Core;
using Arcen.AIW2.External;
using Arcen.Universal;
using SCG = System.Collections.Generic;

namespace LLMBridge
{
    /// <summary>One entry of a hack's submenu (e.g. which Outguard group or beacon faction to contact).</summary>
    public sealed class MenuChoice
    {
        public int Index;
        public string Name;
        public string Info;     // the extra label the menu shows (cost etc.), may be empty
        public string Desc;     // the item's tooltip, shortened
        public bool Can;
        public string Reason;
    }

    /// <summary>
    /// Hacks whose sidebar entry opens a menu of items (HackingImplementation_WithMenu&lt;T, W&gt;), other than
    /// target menus, which Commands expands itself. Uses the menu's own public methods: PopulateItemsToShow,
    /// GetCanHackForThisItem, GetDisplayNameForItem, and DoHack, which starts the hack the way clicking the
    /// item does. T and W differ per hack, so the typed helper is bound once per type.
    /// </summary>
    public static class HackMenus
    {
        private interface IOps
        {
            SCG.List<MenuChoice> Choices( HackingType type, GameEntity_Squad target, Planet planet );
            void Do( HackingType type, GameEntity_Squad target, Planet planet, int index );
        }

        private sealed class Ops<T, W> : IOps
        {
            private static readonly Arcen.Universal.List<W> items = Arcen.Universal.List<W>.Create_WillNeverBeGCed( 64, "LLMBridge-hackMenu" );

            private static string Text( Action<ArcenCharacterBuffer> write )
            {
                ArcenCharacterBuffer b = ArcenCharacterBuffer.GetFromPoolOrCreate( "LLMBridge-hackMenu-text" );
                write( b );
                return StateExporter.Clean( b.ToStringAndReturnToPool() );
            }

            public SCG.List<MenuChoice> Choices( HackingType type, GameEntity_Squad target, Planet planet )
            {
                var impl = (HackingImplementation_WithMenu<T, W>)type.Implementation;
                var result = new SCG.List<MenuChoice>();
                items.Clear();
                impl.PopulateItemsToShow( items, target, planet, type );
                for ( int i = 0; i < items.Count; i++ )
                {
                    T item = impl.GetItemFromWrapper( items[i], out bool found );
                    if ( !found ) continue;
                    Hackable h = impl.GetCanHackForThisItem( item, out string reason, target, planet, type );
                    if ( h == Hackable.AlreadyHasBeenHacked_Hide || h == Hackable.NeverCanBeHacked_Hide || h == Hackable.NotSureIfHasBeenHackedHacked_Hide ) continue;
                    result.Add( new MenuChoice
                    {
                        Index = i,
                        Name = Text( b => impl.GetDisplayNameForItem( b, item ) ),
                        Info = Text( b => impl.GetExtraLabelInfoForItem( b, item, target, planet, type ) ),
                        Desc = Tooltip( impl, item, target, planet, type ),
                        Can = h == Hackable.CanBeHacked,
                        Reason = h == Hackable.CanBeHacked ? null : StateExporter.Clean( reason ),
                    } );
                }
                return result;
            }

            private static string Tooltip( HackingImplementation_WithMenu<T, W> impl, T item, GameEntity_Squad target, Planet planet, HackingType type )
            {
                string t;
                try { t = Text( b => impl.GetTooltipForItem( b, item, target, planet, type ) ); }
                catch ( Exception ) { return null; }
                if ( string.IsNullOrEmpty( t ) ) return null;
                t = System.Text.RegularExpressions.Regex.Replace( t, "\\s+", " " ).Trim();
                return t.Length > 400 ? t.Substring( 0, 397 ) + "..." : t;
            }

            public void Do( HackingType type, GameEntity_Squad target, Planet planet, int index )
            {
                var impl = (HackingImplementation_WithMenu<T, W>)type.Implementation;
                items.Clear();
                impl.PopulateItemsToShow( items, target, planet, type );
                if ( index < 0 || index >= items.Count ) throw new BridgeError( "bad_argument", "that choice is no longer offered" );
                T item = impl.GetItemFromWrapper( items[index], out bool found );
                if ( !found ) throw new BridgeError( "bad_argument", "that choice is no longer offered" );
                impl.DoHack( item, target, planet, type );
            }
        }

        private static readonly SCG.Dictionary<Type, IOps> cache = new SCG.Dictionary<Type, IOps>();

        private static IOps OpsFor( HackingType t )
        {
            object impl = t.Implementation;
            if ( impl == null || impl is HackingImplementation_WithTargetMenu ) return null;
            Type it = impl.GetType();
            if ( cache.TryGetValue( it, out IOps ops ) ) return ops;
            for ( Type b = it; b != null; b = b.BaseType )
                if ( b.IsGenericType && b.GetGenericTypeDefinition() == typeof( HackingImplementation_WithMenu<,> ) )
                {
                    ops = (IOps)Activator.CreateInstance( typeof( Ops<,> ).MakeGenericType( b.GetGenericArguments() ) );
                    break;
                }
            cache[it] = ops;
            return ops;
        }

        public static bool IsMenu( HackingType t ) => OpsFor( t ) != null;

        public static SCG.List<MenuChoice> Choices( HackingType t, GameEntity_Squad target, Planet planet ) =>
            OpsFor( t )?.Choices( t, target, planet ) ?? new SCG.List<MenuChoice>();

        public static void Do( HackingType t, GameEntity_Squad target, Planet planet, int index ) =>
            OpsFor( t ).Do( t, target, planet, index );

        /// <summary>A choice by name (case and markup ignored) or by "#index".</summary>
        public static MenuChoice Find( SCG.List<MenuChoice> choices, string want )
        {
            if ( string.IsNullOrEmpty( want ) ) return null;
            if ( want.StartsWith( "#" ) && int.TryParse( want.Substring( 1 ), out int idx ) ) return choices.Find( c => c.Index == idx );
            return choices.Find( c => string.Equals( c.Name, want.Trim(), StringComparison.OrdinalIgnoreCase ) );
        }
    }
}
