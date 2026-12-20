using System;
using System.Globalization;
using System.Text;
using SCG = System.Collections.Generic;

namespace LLMBridge
{
    /// <summary>Compact JSON writer (no whitespace). Tracks commas itself.</summary>
    public sealed class JsonWriter
    {
        private readonly StringBuilder sb;
        private readonly SCG.Stack<bool> needComma = new SCG.Stack<bool>();
        private bool afterKey;

        public JsonWriter( int capacity = 4096 ) { sb = new StringBuilder( capacity ); }

        public override string ToString() => sb.ToString();

        private void BeforeValue()
        {
            if ( afterKey ) { afterKey = false; return; }
            if ( needComma.Count > 0 )
            {
                if ( needComma.Peek() ) sb.Append( ',' );
                needComma.Pop(); needComma.Push( true );
            }
        }

        public JsonWriter BeginObject() { BeforeValue(); sb.Append( '{' ); needComma.Push( false ); return this; }
        public JsonWriter EndObject() { needComma.Pop(); sb.Append( '}' ); return this; }
        public JsonWriter BeginArray() { BeforeValue(); sb.Append( '[' ); needComma.Push( false ); return this; }
        public JsonWriter EndArray() { needComma.Pop(); sb.Append( ']' ); return this; }

        public JsonWriter Key( string name )
        {
            if ( needComma.Peek() ) sb.Append( ',' );
            needComma.Pop(); needComma.Push( true );
            WriteString( name );
            sb.Append( ':' );
            afterKey = true;
            return this;
        }

        /// <summary>Inserts already-written "k":v pairs (no braces) into the open object.</summary>
        public JsonWriter RawProps( string props )
        {
            if ( string.IsNullOrEmpty( props ) ) return this;
            if ( needComma.Peek() ) sb.Append( ',' );
            needComma.Pop(); needComma.Push( true );
            sb.Append( props );
            return this;
        }

        public JsonWriter Null() { BeforeValue(); sb.Append( "null" ); return this; }
        public JsonWriter Value( string s ) { BeforeValue(); if ( s == null ) sb.Append( "null" ); else WriteString( s ); return this; }
        public JsonWriter Value( bool b ) { BeforeValue(); sb.Append( b ? "true" : "false" ); return this; }
        public JsonWriter Value( int i ) { BeforeValue(); sb.Append( i.ToString( CultureInfo.InvariantCulture ) ); return this; }
        public JsonWriter Value( long i ) { BeforeValue(); sb.Append( i.ToString( CultureInfo.InvariantCulture ) ); return this; }
        public JsonWriter Value( double d, int decimals = 1 )
        {
            BeforeValue();
            if ( double.IsNaN( d ) || double.IsInfinity( d ) ) { sb.Append( "null" ); return this; }
            double r = Math.Round( d, decimals );
            if ( r == Math.Floor( r ) && Math.Abs( r ) < 1e15 ) sb.Append( ( (long)r ).ToString( CultureInfo.InvariantCulture ) );
            else sb.Append( r.ToString( "0.#########", CultureInfo.InvariantCulture ) );
            return this;
        }
        /// <summary>Pre-serialized JSON, inserted verbatim.</summary>
        public JsonWriter Raw( string json ) { BeforeValue(); sb.Append( json ); return this; }

        public JsonWriter Prop( string k, string v ) => Key( k ).Value( v );
        public JsonWriter Prop( string k, bool v ) => Key( k ).Value( v );
        public JsonWriter Prop( string k, int v ) => Key( k ).Value( v );
        public JsonWriter Prop( string k, long v ) => Key( k ).Value( v );
        public JsonWriter Prop( string k, double v, int decimals = 1 ) => Key( k ).Value( v, decimals );

        private void WriteString( string s )
        {
            sb.Append( '"' );
            foreach ( char c in s )
            {
                switch ( c )
                {
                    case '"': sb.Append( "\\\"" ); break;
                    case '\\': sb.Append( "\\\\" ); break;
                    case '\n': sb.Append( "\\n" ); break;
                    case '\r': sb.Append( "\\r" ); break;
                    case '\t': sb.Append( "\\t" ); break;
                    default:
                        if ( c < 0x20 ) sb.Append( "\\u" ).Append( ( (int)c ).ToString( "x4" ) );
                        else sb.Append( c );
                        break;
                }
            }
            sb.Append( '"' );
        }
    }

    /// <summary>
    /// Minimal JSON parser for incoming requests. Objects become
    /// Dictionary&lt;string, object&gt;, arrays List&lt;object&gt;, numbers double.
    /// </summary>
    public static class JsonReader
    {
        public static object Parse( string text )
        {
            int i = 0;
            object v = ParseValue( text, ref i, 0 );
            SkipWs( text, ref i );
            if ( i != text.Length ) throw new FormatException( "trailing characters at " + i );
            return v;
        }

        private static void SkipWs( string s, ref int i ) { while ( i < s.Length && char.IsWhiteSpace( s[i] ) ) i++; }

        private static object ParseValue( string s, ref int i, int depth )
        {
            if ( depth > 32 ) throw new FormatException( "nesting too deep" );
            SkipWs( s, ref i );
            if ( i >= s.Length ) throw new FormatException( "unexpected end" );
            char c = s[i];
            if ( c == '{' )
            {
                var d = new SCG.Dictionary<string, object>();
                i++; SkipWs( s, ref i );
                if ( i < s.Length && s[i] == '}' ) { i++; return d; }
                while ( true )
                {
                    SkipWs( s, ref i );
                    string k = ParseString( s, ref i );
                    SkipWs( s, ref i );
                    if ( i >= s.Length || s[i] != ':' ) throw new FormatException( "expected ':' at " + i );
                    i++;
                    d[k] = ParseValue( s, ref i, depth + 1 );
                    SkipWs( s, ref i );
                    if ( i < s.Length && s[i] == ',' ) { i++; continue; }
                    if ( i < s.Length && s[i] == '}' ) { i++; return d; }
                    throw new FormatException( "expected ',' or '}' at " + i );
                }
            }
            if ( c == '[' )
            {
                var l = new SCG.List<object>();
                i++; SkipWs( s, ref i );
                if ( i < s.Length && s[i] == ']' ) { i++; return l; }
                while ( true )
                {
                    l.Add( ParseValue( s, ref i, depth + 1 ) );
                    SkipWs( s, ref i );
                    if ( i < s.Length && s[i] == ',' ) { i++; continue; }
                    if ( i < s.Length && s[i] == ']' ) { i++; return l; }
                    throw new FormatException( "expected ',' or ']' at " + i );
                }
            }
            if ( c == '"' ) return ParseString( s, ref i );
            if ( Match( s, ref i, "true" ) ) return true;
            if ( Match( s, ref i, "false" ) ) return false;
            if ( Match( s, ref i, "null" ) ) return null;
            int start = i;
            while ( i < s.Length && ( char.IsDigit( s[i] ) || "+-.eE".IndexOf( s[i] ) >= 0 ) ) i++;
            if ( start == i ) throw new FormatException( "unexpected character '" + c + "' at " + i );
            return double.Parse( s.Substring( start, i - start ), NumberStyles.Float, CultureInfo.InvariantCulture );
        }

        private static bool Match( string s, ref int i, string word )
        {
            if ( string.CompareOrdinal( s, i, word, 0, word.Length ) != 0 ) return false;
            i += word.Length; return true;
        }

        private static string ParseString( string s, ref int i )
        {
            if ( i >= s.Length || s[i] != '"' ) throw new FormatException( "expected string at " + i );
            i++;
            var sb = new StringBuilder();
            while ( i < s.Length )
            {
                char c = s[i++];
                if ( c == '"' ) return sb.ToString();
                if ( c != '\\' ) { sb.Append( c ); continue; }
                if ( i >= s.Length ) break;
                char e = s[i++];
                switch ( e )
                {
                    case 'n': sb.Append( '\n' ); break;
                    case 'r': sb.Append( '\r' ); break;
                    case 't': sb.Append( '\t' ); break;
                    case 'b': sb.Append( '\b' ); break;
                    case 'f': sb.Append( '\f' ); break;
                    case 'u':
                        if ( i + 4 > s.Length ) throw new FormatException( "bad \\u escape" );
                        sb.Append( (char)Convert.ToInt32( s.Substring( i, 4 ), 16 ) ); i += 4; break;
                    default: sb.Append( e ); break;
                }
            }
            throw new FormatException( "unterminated string" );
        }
    }

    /// <summary>Typed access to a parsed request object.</summary>
    public sealed class JsonArgs
    {
        private readonly SCG.Dictionary<string, object> d;
        public JsonArgs( SCG.Dictionary<string, object> d ) { this.d = d ?? new SCG.Dictionary<string, object>(); }

        public bool Has( string k ) => d.ContainsKey( k ) && d[k] != null;
        public object Raw( string k ) => d.TryGetValue( k, out var v ) ? v : null;

        public string Str( string k, string def = null ) => d.TryGetValue( k, out var v ) && v != null ? Convert.ToString( v, CultureInfo.InvariantCulture ) : def;

        /// <summary>Required integer: missing_argument when absent.</summary>
        public int Int( string k )
        {
            if ( !Has( k ) ) throw new BridgeError( "missing_argument", "'" + k + "' is required" );
            return Int( k, 0 );
        }

        public int Int( string k, int def )
        {
            if ( !d.TryGetValue( k, out var v ) || v == null ) return def;
            if ( v is double dd ) return (int)dd;
            if ( v is string s && int.TryParse( s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int r ) ) return r;
            throw new BridgeError( "bad_argument", "'" + k + "' must be an integer" );
        }

        public bool Bool( string k, bool def )
        {
            if ( !d.TryGetValue( k, out var v ) || v == null ) return def;
            if ( v is bool b ) return b;
            throw new BridgeError( "bad_argument", "'" + k + "' must be true or false" );
        }
    }

    /// <summary>An error that goes back to the client as {ok:false, error:{code, message}}.</summary>
    public sealed class BridgeError : Exception
    {
        public readonly string Code;
        public BridgeError( string code, string message ) : base( message ) { Code = code; }
    }
}
