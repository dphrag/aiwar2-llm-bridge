using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace LLMBridge
{
    /// <summary>One request line from a client, waiting for the main thread.</summary>
    public sealed class PendingRequest
    {
        public BridgeClient Client;
        public string Line;
    }

    /// <summary>
    /// Localhost-only TCP server speaking newline-delimited JSON. Its threads never touch game
    /// state: they only move text lines into <see cref="Incoming"/> and out of each client's
    /// outbox. All game access happens on Unity's main thread (BridgeBehaviour.Update).
    /// </summary>
    public sealed class BridgeServer
    {
        public const int MaxClients = 4;
        public const int MaxLineBytes = 256 * 1024;

        public readonly ConcurrentQueue<PendingRequest> Incoming = new ConcurrentQueue<PendingRequest>();
        public readonly int Port;
        public volatile string LastError;

        private TcpListener listener;
        private Thread acceptThread;
        private volatile bool stopping;
        private readonly ConcurrentDictionary<BridgeClient, byte> clients = new ConcurrentDictionary<BridgeClient, byte>();

        public BridgeServer( int port ) { Port = port; }

        public int ClientCount => clients.Count;

        public void Start()
        {
            listener = new TcpListener( IPAddress.Loopback, Port ); // 127.0.0.1 only, never 0.0.0.0
            listener.Server.SetSocketOption( SocketOptionLevel.Socket, SocketOptionName.ExclusiveAddressUse, true );
            listener.Start();
            acceptThread = new Thread( AcceptLoop ) { IsBackground = true, Name = "LLMBridge-accept" };
            acceptThread.Start();
        }

        public void Stop()
        {
            stopping = true;
            try { listener?.Stop(); } catch { }
            foreach ( var c in clients.Keys ) c.Close();
            clients.Clear();
        }

        private void AcceptLoop()
        {
            while ( !stopping )
            {
                TcpClient tcp;
                try { tcp = listener.AcceptTcpClient(); }
                catch ( Exception e ) { if ( !stopping ) LastError = "accept: " + e.Message; return; }

                if ( clients.Count >= MaxClients )
                {
                    try
                    {
                        var bytes = Encoding.UTF8.GetBytes( "{\"id\":null,\"ok\":false,\"error\":{\"code\":\"too_many_clients\",\"message\":\"bridge allows " + MaxClients + " connections\"}}\n" );
                        tcp.GetStream().Write( bytes, 0, bytes.Length );
                    }
                    catch { }
                    tcp.Close();
                    continue;
                }
                var client = new BridgeClient( this, tcp );
                clients[client] = 0;
                client.Start();
            }
        }

        internal void Remove( BridgeClient c ) { clients.TryRemove( c, out _ ); }
        internal bool Stopping => stopping;
    }

    public sealed class BridgeClient
    {
        private readonly BridgeServer server;
        private readonly TcpClient tcp;
        private readonly BlockingCollection<string> outbox = new BlockingCollection<string>( 256 );
        private volatile bool closed;
        public bool IsOpen => !closed;
        public readonly string Remote;

        internal BridgeClient( BridgeServer server, TcpClient tcp )
        {
            this.server = server;
            this.tcp = tcp;
            tcp.NoDelay = true;
            Remote = tcp.Client.RemoteEndPoint?.ToString() ?? "?";
        }

        internal void Start()
        {
            new Thread( ReadLoop ) { IsBackground = true, Name = "LLMBridge-read" }.Start();
            new Thread( WriteLoop ) { IsBackground = true, Name = "LLMBridge-write" }.Start();
        }

        /// <summary>Queue one JSON line for sending. Safe from any thread; drops if the client is gone.</summary>
        public void Send( string jsonLine )
        {
            if ( closed ) return;
            try { if ( !outbox.TryAdd( jsonLine, 1000 ) ) Close(); } catch { }
        }

        public void Close()
        {
            if ( closed ) return;
            closed = true;
            try { outbox.CompleteAdding(); } catch { }
            try { tcp.Close(); } catch { }
            server.Remove( this );
        }

        private void ReadLoop()
        {
            try
            {
                var stream = tcp.GetStream();
                var buf = new byte[8192];
                var line = new MemoryStream();
                while ( !closed && !server.Stopping )
                {
                    int n = stream.Read( buf, 0, buf.Length );
                    if ( n <= 0 ) break;
                    for ( int i = 0; i < n; i++ )
                    {
                        byte b = buf[i];
                        if ( b == (byte)'\n' )
                        {
                            string text = Encoding.UTF8.GetString( line.GetBuffer(), 0, (int)line.Length ).Trim();
                            line.SetLength( 0 );
                            if ( text.Length > 0 )
                                server.Incoming.Enqueue( new PendingRequest { Client = this, Line = text } );
                        }
                        else
                        {
                            line.WriteByte( b );
                            if ( line.Length > BridgeServer.MaxLineBytes )
                            {
                                Send( "{\"id\":null,\"ok\":false,\"error\":{\"code\":\"line_too_long\",\"message\":\"request lines are limited to 256 KB\"}}" );
                                Thread.Sleep( 100 );
                                Close();
                                return;
                            }
                        }
                    }
                }
            }
            catch { }
            Close();
        }

        private void WriteLoop()
        {
            try
            {
                var stream = tcp.GetStream();
                foreach ( string msg in outbox.GetConsumingEnumerable() )
                {
                    var bytes = Encoding.UTF8.GetBytes( msg + "\n" );
                    stream.Write( bytes, 0, bytes.Length );
                }
            }
            catch { }
            Close();
        }
    }
}
