using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace Dozer
{
    /// <summary>
    /// Listens on 127.0.0.1:port while a group sleeps. Docker can still bind the port on all addresses when
    /// the group starts, so holding it never blocks a manual start.
    /// </summary>
    public class WakeListener
    {
        public readonly int Port;
        public readonly string Group;
        readonly Action<WakeListener, TcpClient> onConnection;
        TcpListener listener;
        volatile bool stopped;

        public WakeListener(string group, int port, Action<WakeListener, TcpClient> onConnection)
        {
            Group = group;
            Port = port;
            this.onConnection = onConnection;
        }

        public bool Start()
        {
            try
            {
                listener = new TcpListener(IPAddress.Loopback, Port);
                listener.ExclusiveAddressUse = false;
                listener.Start(64);
            }
            catch (Exception ex)
            {
                Log.Warn("cannot listen on 127.0.0.1:" + Port + " for " + Group + ": " + ex.Message);
                return false;
            }
            var t = new Thread(AcceptLoop);
            t.IsBackground = true;
            t.Name = "wake:" + Port;
            t.Start();
            return true;
        }

        void AcceptLoop()
        {
            while (!stopped)
            {
                TcpClient c;
                try { c = listener.AcceptTcpClient(); }
                catch { break; }
                if (stopped) { try { c.Close(); } catch { } break; }
                var client = c;
                ThreadPool.QueueUserWorkItem(_ => onConnection(this, client));
            }
        }

        public void Stop()
        {
            stopped = true;
            try { listener.Stop(); } catch { }
        }
    }

    /// <summary>Connects a held client connection to the woken container port.</summary>
    public static class Bridge
    {
        public static void Run(TcpClient client, int port, int timeoutSeconds)
        {
            try
            {
                client.NoDelay = true;
                var cs = client.GetStream();
                byte[] first = null;
                // Most protocols (HTTP, Postgres, Redis) send first; read what the client already sent.
                if (client.Client.Poll(1500000, SelectMode.SelectRead))
                {
                    var buf = new byte[65536];
                    int n = cs.Read(buf, 0, buf.Length);
                    if (n == 0) { client.Close(); return; }
                    first = new byte[n];
                    Array.Copy(buf, first, n);
                }

                DateTime deadline = DateTime.Now.AddSeconds(timeoutSeconds);
                while (DateTime.Now < deadline)
                {
                    var b = new TcpClient();
                    try { b.Connect(IPAddress.Loopback, port); }
                    catch { b.Close(); Thread.Sleep(1000); continue; }
                    b.NoDelay = true;
                    var bs = b.GetStream();
                    if (first != null)
                    {
                        try { bs.Write(first, 0, first.Length); }
                        catch { b.Close(); Thread.Sleep(1000); continue; }
                        if (b.Client.Poll(10000000, SelectMode.SelectRead))
                        {
                            var buf = new byte[65536];
                            int n;
                            try { n = bs.Read(buf, 0, buf.Length); } catch { n = 0; }
                            if (n == 0) { b.Close(); Thread.Sleep(1000); continue; } // app not ready yet: retry
                            cs.Write(buf, 0, n);
                        }
                    }
                    else
                    {
                        // Server-first protocol: make sure the port does not just close on us.
                        if (b.Client.Poll(500000, SelectMode.SelectRead) && b.Available == 0)
                        {
                            b.Close(); Thread.Sleep(1000); continue;
                        }
                    }
                    Pipe(client, b);
                    return;
                }
                Log.Warn("port " + port + " did not answer within " + timeoutSeconds + " s");
                client.Close();
            }
            catch (Exception ex)
            {
                Log.Debug("bridge on port " + port + ": " + ex.Message);
                try { client.Close(); } catch { }
            }
        }

        static void Pipe(TcpClient a, TcpClient b)
        {
            int open = 2;
            ThreadStart done = () =>
            {
                if (Interlocked.Decrement(ref open) == 0)
                {
                    try { a.Close(); } catch { }
                    try { b.Close(); } catch { }
                }
            };
            var t1 = new Thread(() => { Copy(a, b); done(); });
            var t2 = new Thread(() => { Copy(b, a); done(); });
            t1.IsBackground = true; t2.IsBackground = true;
            t1.Start(); t2.Start();
        }

        static void Copy(TcpClient from, TcpClient to)
        {
            var buf = new byte[65536];
            try
            {
                var fs = from.GetStream();
                var ts = to.GetStream();
                int n;
                while ((n = fs.Read(buf, 0, buf.Length)) > 0) ts.Write(buf, 0, n);
            }
            catch { }
            finally
            {
                try { to.Client.Shutdown(SocketShutdown.Send); } catch { }
            }
        }
    }
}
