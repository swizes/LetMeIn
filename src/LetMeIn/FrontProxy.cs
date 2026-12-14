using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace LetMeIn
{
    // Local front proxy. Accepts SOCKS5 and HTTP CONNECT, resolves the target host
    // over DNS-over-HTTPS (the ISP's DNS returns block-page addresses for Discord
    // hosts), then forwards to ByeDPI's SOCKS5 port using the real IP address.
    class FrontProxy
    {
        TcpListener listener;
        int upstreamPort;
        int listenPort;

        // When true, every host is treated like a Discord host (DoH + ByeDPI), and the
        // PAC script sends all HTTPS browsing here. Toggled from the UI.
        public static volatile bool BypassAll;
        volatile bool running;
        static readonly Dictionary<string, IPAddress> Cache = new Dictionary<string, IPAddress>();

        static FrontProxy()
        {
            // An exe built without a targetFramework attribute defaults to SSL3/TLS1.0,
            // which makes the DoH lookup fail. Force TLS 1.2 (3072).
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;
        }

        public void Start(int port, int upstream)
        {
            listenPort = port;
            upstreamPort = upstream;
            listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            Native.NoInherit(listener.Server); // child processes must not keep the port alive
            running = true;
            Thread t = new Thread(AcceptLoop);
            t.IsBackground = true;
            t.Start();
        }

        public void Stop()
        {
            running = false;
            try { listener.Stop(); } catch { }
        }

        void AcceptLoop()
        {
            while (running)
            {
                try
                {
                    TcpClient c = listener.AcceptTcpClient();
                    Native.NoInherit(c.Client);
                    ThreadPool.QueueUserWorkItem(Handle, c);
                }
                catch { if (!running) return; }
            }
        }

        static IPAddress Resolve(string host)
        {
            IPAddress ip;
            if (IPAddress.TryParse(host, out ip)) return ip;
            lock (Cache) { if (Cache.TryGetValue(host, out ip)) return ip; }
            string err;
            ip = DohLookup(host, out err);
            if (ip != null)
            {
                lock (Cache) { Cache[host] = ip; }
                return ip;
            }
            // DoH unavailable: fall back to the system resolver (may be poisoned by the ISP).
            foreach (IPAddress a in Dns.GetHostAddresses(host))
                if (a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) return a;
            throw new Exception("cannot resolve " + host);
        }

        // Only these domains (and their subdomains) are sent through ByeDPI.
        static readonly string[] DiscordDomains = new string[] {
            "discord.com", "discord.gg", "discordapp.com", "discordapp.net",
            "discord.media", "discordstatic.com", "discordcdn.com", "discord.gift",
            "discord.new", "discordstatus.com"
        };

        // PAC script: Discord's domains go to this proxy, everything else is DIRECT.
        string BuildPac()
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            sb.Append("function FindProxyForURL(url, host) {\n  host = host.toLowerCase();\n  var d = [");
            for (int i = 0; i < DiscordDomains.Length; i++)
                sb.Append(i > 0 ? ", " : "").Append('"').Append(DiscordDomains[i]).Append('"');
            sb.Append("];\n  for (var i = 0; i < d.length; i++) {\n");
            sb.Append("    if (host == d[i] || host.substring(host.length - d[i].length - 1) == \".\" + d[i]) return \"PROXY 127.0.0.1:");
            sb.Append(listenPort).Append("\";\n  }\n");
            if (BypassAll)
            {
                // Everything secure goes through the proxy, except the local network.
                // Plain http stays direct: this proxy only tunnels (CONNECT).
                sb.Append("  var secure = url.substring(0, 6) == \"https:\" || url.substring(0, 4) == \"wss:\";\n");
                sb.Append("  var local = host.indexOf(\".\") < 0 || /\\.local$/.test(host) || ");
                sb.Append("/^(127|10|192\\.168|169\\.254|172\\.(1[6-9]|2[0-9]|3[01]))\\.[0-9.]+$/.test(host);\n");
                sb.Append("  if (secure && !local) return \"PROXY 127.0.0.1:").Append(listenPort).Append("\";\n");
            }
            sb.Append("  return \"DIRECT\";\n}\n");
            return sb.ToString();
        }

        static bool IsDiscordHost(string host)
        {
            host = host.ToLowerInvariant();
            foreach (string d in DiscordDomains)
                if (host == d || host.EndsWith("." + d)) return true;
            return false;
        }

        // Looks the host up over DNS-over-HTTPS. Returns null and sets error when that fails.
        internal static IPAddress DohLookup(string host, out string error)
        {
            error = null;
            try
            {
                HttpWebRequest rq = (HttpWebRequest)WebRequest.Create("https://1.1.1.1/dns-query?name=" + host + "&type=A");
                rq.Accept = "application/dns-json";
                rq.Timeout = 5000;
                rq.Proxy = null;
                using (WebResponse rs = rq.GetResponse())
                using (StreamReader sr = new StreamReader(rs.GetResponseStream()))
                {
                    string json = sr.ReadToEnd();
                    Match m = Regex.Match(json, "\"type\"\\s*:\\s*1\\s*,[^}]*\"data\"\\s*:\\s*\"(\\d+\\.\\d+\\.\\d+\\.\\d+)\"");
                    if (m.Success) return IPAddress.Parse(m.Groups[1].Value);
                    error = "no A record in the answer";
                }
            }
            catch (Exception ex) { error = ex.Message; }
            return null;
        }

        static void ReadFully(Stream s, byte[] buf, int n)
        {
            int off = 0;
            while (off < n)
            {
                int r = s.Read(buf, off, n - off);
                if (r <= 0) throw new IOException("closed");
                off += r;
            }
        }

        void Handle(object o)
        {
            TcpClient c = (TcpClient)o;
            TcpClient up = null;
            try
            {
                NetworkStream cs = c.GetStream();
                cs.ReadTimeout = 15000;
                int first = cs.ReadByte();
                string host; int port; bool socks = first == 5;
                byte[] b = new byte[256];
                if (socks)
                {
                    int n = cs.ReadByte();
                    ReadFully(cs, b, n);
                    cs.Write(new byte[] { 5, 0 }, 0, 2);
                    ReadFully(cs, b, 4);
                    if (b[1] != 1) throw new Exception("only CONNECT supported");
                    if (b[3] == 1) { ReadFully(cs, b, 4); host = new IPAddress(new byte[] { b[0], b[1], b[2], b[3] }).ToString(); }
                    else if (b[3] == 3) { int l = cs.ReadByte(); ReadFully(cs, b, l); host = System.Text.Encoding.ASCII.GetString(b, 0, l); }
                    else throw new Exception("unsupported address type");
                    ReadFully(cs, b, 2);
                    port = (b[0] << 8) | b[1];
                }
                else
                {
                    System.Text.StringBuilder sb = new System.Text.StringBuilder();
                    sb.Append((char)first);
                    while (!sb.ToString().EndsWith("\r\n\r\n"))
                    {
                        int x = cs.ReadByte();
                        if (x < 0) throw new IOException("closed");
                        sb.Append((char)x);
                        if (sb.Length > 8192) throw new Exception("header too large");
                    }
                    Match m = Regex.Match(sb.ToString(), "^CONNECT\\s+([^\\s:]+):(\\d+)\\s", RegexOptions.IgnoreCase);
                    if (!m.Success && Regex.IsMatch(sb.ToString(), "^GET\\s+/proxy\\.pac(\\?\\S*)?\\s", RegexOptions.IgnoreCase))
                    {
                        // The PAC script the Windows proxy settings point at.
                        byte[] body = System.Text.Encoding.UTF8.GetBytes(BuildPac());
                        byte[] head = System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/x-ns-proxy-autoconfig\r\nContent-Length: " +
                            body.Length + "\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n");
                        cs.Write(head, 0, head.Length);
                        cs.Write(body, 0, body.Length);
                        return;
                    }
                    if (!m.Success)
                    {
                        byte[] bad = System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 405 Method Not Allowed\r\nContent-Length: 0\r\n\r\n");
                        cs.Write(bad, 0, bad.Length);
                        return;
                    }
                    host = m.Groups[1].Value; port = int.Parse(m.Groups[2].Value);
                }

                NetworkStream us;
                bool ok;
                if (BypassAll || IsDiscordHost(host))
                {
                    // Discord host: real IP via DoH, then through ByeDPI.
                    IPAddress ip = Resolve(host);
                    up = new TcpClient("127.0.0.1", upstreamPort);
                    Native.NoInherit(up.Client);
                    us = up.GetStream();
                    us.ReadTimeout = 15000;
                    us.Write(new byte[] { 5, 1, 0 }, 0, 3);
                    ReadFully(us, b, 2);
                    byte[] ab = ip.GetAddressBytes();
                    us.Write(new byte[] { 5, 1, 0, 1, ab[0], ab[1], ab[2], ab[3], (byte)(port >> 8), (byte)(port & 255) }, 0, 10);
                    ReadFully(us, b, 10);
                    ok = b[1] == 0;
                }
                else
                {
                    // Anything else passes straight through, untouched by ByeDPI.
                    try { up = new TcpClient(); up.Connect(host, port); Native.NoInherit(up.Client); us = up.GetStream(); ok = true; }
                    catch { us = null; ok = false; }
                }
                if (socks)
                {
                    byte[] rep = new byte[] { 5, (byte)(ok ? 0 : 5), 0, 1, 0, 0, 0, 0, 0, 0 };
                    cs.Write(rep, 0, 10);
                }
                else
                {
                    byte[] rep = System.Text.Encoding.ASCII.GetBytes(ok ? "HTTP/1.1 200 Connection established\r\n\r\n" : "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\n\r\n");
                    cs.Write(rep, 0, rep.Length);
                }
                if (!ok) return;

                cs.ReadTimeout = Timeout.Infinite;
                us.ReadTimeout = Timeout.Infinite;
                Thread t = new Thread(delegate () { Pump(us, cs); });
                t.IsBackground = true;
                t.Start();
                Pump(cs, us);
            }
            catch { }
            finally
            {
                try { c.Close(); } catch { }
                try { if (up != null) up.Close(); } catch { }
            }
        }

        static void Pump(Stream from, Stream to)
        {
            byte[] buf = new byte[16384];
            try
            {
                int n;
                while ((n = from.Read(buf, 0, buf.Length)) > 0) to.Write(buf, 0, n);
            }
            catch { }
            try { to.Close(); } catch { }
        }
    }
}
