// DiscordRoute - a minimal ByeDPI-based launcher for Discord only.
// C# 5 compatible (builds with the csc.exe that ships with Windows).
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

static class Program
{
    [STAThread]
    static void Main()
    {
        Application.EnableVisualStyles();
        Application.Run(new MainForm());
    }
}

// Local front proxy. Accepts SOCKS5 and HTTP CONNECT, resolves the target host
// over DNS-over-HTTPS (the ISP's DNS returns block-page addresses for Discord
// hosts), then forwards to ByeDPI's SOCKS5 port using the real IP address.
class FrontProxy
{
    TcpListener listener;
    int upstreamPort;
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
        upstreamPort = upstream;
        listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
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
                if (m.Success)
                {
                    ip = IPAddress.Parse(m.Groups[1].Value);
                    lock (Cache) { Cache[host] = ip; }
                    return ip;
                }
            }
        }
        catch { }
        foreach (IPAddress a in Dns.GetHostAddresses(host))
            if (a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) return a;
        throw new Exception("cannot resolve " + host);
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
                if (!m.Success)
                {
                    byte[] bad = System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 405 Method Not Allowed\r\nContent-Length: 0\r\n\r\n");
                    cs.Write(bad, 0, bad.Length);
                    return;
                }
                host = m.Groups[1].Value; port = int.Parse(m.Groups[2].Value);
            }

            IPAddress ip = Resolve(host);
            up = new TcpClient("127.0.0.1", upstreamPort);
            NetworkStream us = up.GetStream();
            us.ReadTimeout = 15000;
            us.Write(new byte[] { 5, 1, 0 }, 0, 3);
            ReadFully(us, b, 2);
            byte[] ab = ip.GetAddressBytes();
            us.Write(new byte[] { 5, 1, 0, 1, ab[0], ab[1], ab[2], ab[3], (byte)(port >> 8), (byte)(port & 255) }, 0, 10);
            ReadFully(us, b, 10);
            bool ok = b[1] == 0;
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

class MainForm : Form
{
    const int ProxyPort = 1080;     // front proxy (what Discord / Windows use)
    const int CiaPort = 1081;       // ByeDPI behind it
    const int TestFrontPort = 10808;
    const int TestPort = 10809;
    const string FallbackUrl = "https://github.com/hufrea/byedpi/releases/download/v0.17.3/byedpi-17.3-x86_64-w64.zip";

    static readonly string DataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DiscordRoute");
    static readonly string BinDir = Path.Combine(DataDir, "bin");
    static readonly string CiadpiPath = Path.Combine(BinDir, "ciadpi.exe");
    static readonly string StrategyFile = Path.Combine(DataDir, "strategy.txt");

    // ByeDPI argument sets to try, in order.
    static readonly string[] Strategies = new string[] {
        "-s1+s -r1+s",
        "-d1+s -r1+s",
        "-Ku -a1 -An -d1 -r1+s",
        "-r1+s",
        "-o1 -d1 -r1+s",
        "-s1 -d3+s",
        "-o1 -r1+s",
        "-f-1 -t8 -s1+s",
        "-s1 -q1 -o1+s -r1+s",
        "-Ku -a1 -An -d1 -r1+s",
        "-s1 -q1 -Y -Ar -s5 -o1+s -At -f-1 -r1+s -As -s1 -o1+s -s-1 -An -b+500",
        "-d1 -s1 -q1 -Qr -f-1 -t8 -r1+s"
    };

    // A strategy passes only if all of these are reachable through the proxy.
    static readonly string[] TestUrls = new string[] {
        "https://discord.com",
        "https://gateway.discord.gg",
        "https://cdn.discordapp.com",
        "https://updates.discord.com",
        "https://stable.dl2.discordapp.net/distro/app/stable/win/x64/1.0.9273/discord_utils/1/full.distro"
    };

    TextBox txtArgs;
    TextBox txtLog;
    Button btnStart, btnStop, btnFind;
    Label lblStatus;
    Process cia;
    FrontProxy front;
    volatile bool busy;

    public MainForm()
    {
        Text = "DiscordRoute";
        Width = 640;
        Height = 480;
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 9f);

        lblStatus = new Label { Left = 12, Top = 12, Width = 600, Height = 22, Text = "Status: stopped", Font = new Font("Segoe UI", 10f, FontStyle.Bold) };
        Controls.Add(lblStatus);

        Controls.Add(new Label { Left = 12, Top = 44, Width = 200, Text = "ByeDPI arguments:" });
        txtArgs = new TextBox { Left = 12, Top = 64, Width = 600, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
        Controls.Add(txtArgs);

        btnStart = new Button { Left = 12, Top = 98, Width = 170, Height = 32, Text = "Start + open Discord" };
        btnStop = new Button { Left = 190, Top = 98, Width = 100, Height = 32, Text = "Stop", Enabled = false };
        btnFind = new Button { Left = 298, Top = 98, Width = 170, Height = 32, Text = "Find settings automatically" };
        btnStart.Click += delegate { Run(DoStart); };
        btnStop.Click += delegate { StopProxy(); SetStatus("Status: stopped"); Log("Stopped."); };
        btnFind.Click += delegate { Run(DoFind); };
        Controls.Add(btnStart); Controls.Add(btnStop); Controls.Add(btnFind);

        txtLog = new TextBox
        {
            Left = 12, Top = 142, Width = 600, Height = 290,
            Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
            Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
        };
        Controls.Add(txtLog);

        Directory.CreateDirectory(BinDir);
        txtArgs.Text = File.Exists(StrategyFile) ? File.ReadAllText(StrategyFile).Trim() : Strategies[0];
        FormClosing += delegate { StopProxy(); };
        Log("Ready. Click 'Find settings automatically' first, then 'Start + open Discord'.");
        Log("Note: while running, the Windows system proxy points at ByeDPI. Stop or closing this app restores it.");
        try { RestoreSystemProxy(); } catch { } // recover from a previous crash
    }

    // ---------- helpers ----------
    void Log(string s)
    {
        if (InvokeRequired) { BeginInvoke((Action)delegate { Log(s); }); return; }
        txtLog.AppendText(DateTime.Now.ToString("HH:mm:ss") + "  " + s + "\r\n");
    }

    void SetStatus(string s)
    {
        if (InvokeRequired) { BeginInvoke((Action)delegate { SetStatus(s); }); return; }
        lblStatus.Text = s;
        btnStop.Enabled = cia != null && !cia.HasExited;
    }

    // Runs work on a background thread and keeps the buttons disabled meanwhile.
    void Run(ThreadStart work)
    {
        if (busy) return;
        busy = true;
        btnStart.Enabled = false; btnFind.Enabled = false;
        Thread t = new Thread(delegate ()
        {
            try { work(); }
            catch (Exception ex) { Log("ERROR: " + ex.Message); }
            finally
            {
                busy = false;
                BeginInvoke((Action)delegate { btnStart.Enabled = true; btnFind.Enabled = true; btnStop.Enabled = cia != null && !cia.HasExited; });
            }
        });
        t.IsBackground = true;
        t.Start();
    }

    string GetArgs()
    {
        string v = "";
        Invoke((Action)delegate { v = txtArgs.Text.Trim(); });
        return v;
    }

    void SetArgs(string a)
    {
        Invoke((Action)delegate { txtArgs.Text = a; });
        File.WriteAllText(StrategyFile, a);
    }

    // ---------- ByeDPI ----------
    void EnsureCiadpi()
    {
        if (File.Exists(CiadpiPath)) return;
        Log("Downloading ByeDPI...");
        ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; // TLS 1.2
        string zipUrl = FallbackUrl;
        using (WebClient wc = new WebClient())
        {
            wc.Headers["User-Agent"] = "DiscordRoute";
            try
            {
                string json = wc.DownloadString("https://api.github.com/repos/hufrea/byedpi/releases/latest");
                Match m = Regex.Match(json, "\"browser_download_url\"\\s*:\\s*\"([^\"]+x86_64-w64\\.zip)\"");
                if (m.Success) zipUrl = m.Groups[1].Value;
            }
            catch { }
            string zip = Path.Combine(DataDir, "byedpi.zip");
            wc.DownloadFile(zipUrl, zip);
            using (ZipArchive za = ZipFile.OpenRead(zip))
            {
                foreach (ZipArchiveEntry e in za.Entries)
                {
                    if (e.Name.Equals("ciadpi.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        e.ExtractToFile(CiadpiPath, true);
                        break;
                    }
                }
            }
            File.Delete(zip);
        }
        if (!File.Exists(CiadpiPath)) throw new Exception("ciadpi.exe not found inside the downloaded zip.");
        Log("ByeDPI is ready.");
    }

    Process StartCia(int port, string args)
    {
        ProcessStartInfo psi = new ProcessStartInfo(CiadpiPath, "-i 127.0.0.1 -p " + port + " " + args);
        psi.CreateNoWindow = true;
        psi.UseShellExecute = false;
        psi.WorkingDirectory = BinDir;
        return Process.Start(psi);
    }

    static void Kill(Process p)
    {
        try { if (p != null && !p.HasExited) { p.Kill(); p.WaitForExit(2000); } } catch { }
    }

    void StopProxy()
    {
        Kill(cia);
        cia = null;
        if (front != null) { front.Stop(); front = null; }
        RestoreSystemProxy();
    }

    // ---------- Windows system proxy ----------
    // Discord 1.0.9273+ runs its update check in-process and reads the proxy only
    // from the Windows Internet Settings, ignoring --proxy-server. So while the
    // app runs we point the system proxy at ByeDPI (it also speaks HTTP CONNECT),
    // and restore the previous values on stop/exit.
    const string InetKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    static readonly string ProxyBackupFile = Path.Combine(DataDir, "proxy-backup.txt");

    [System.Runtime.InteropServices.DllImport("wininet.dll")]
    static extern bool InternetSetOption(IntPtr h, int option, IntPtr buf, int len);

    static void NotifyProxyChanged()
    {
        InternetSetOption(IntPtr.Zero, 39, IntPtr.Zero, 0); // SETTINGS_CHANGED
        InternetSetOption(IntPtr.Zero, 37, IntPtr.Zero, 0); // REFRESH
    }

    static void SetSystemProxy(string hostPort)
    {
        using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(InetKey, true))
        {
            if (!File.Exists(ProxyBackupFile))
            {
                // Backup is written once, so a crash never loses the user's original values.
                object en = k.GetValue("ProxyEnable");
                object sv = k.GetValue("ProxyServer");
                File.WriteAllText(ProxyBackupFile,
                    (en == null ? "" : en.ToString()) + "\n" + (sv == null ? "" : sv.ToString()));
            }
            k.SetValue("ProxyServer", hostPort, Microsoft.Win32.RegistryValueKind.String);
            k.SetValue("ProxyEnable", 1, Microsoft.Win32.RegistryValueKind.DWord);
        }
        NotifyProxyChanged();
    }

    static void RestoreSystemProxy()
    {
        if (!File.Exists(ProxyBackupFile)) return;
        string[] p = File.ReadAllText(ProxyBackupFile).Split('\n');
        using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(InetKey, true))
        {
            int en;
            if (p.Length > 0 && int.TryParse(p[0].Trim(), out en))
                k.SetValue("ProxyEnable", en, Microsoft.Win32.RegistryValueKind.DWord);
            else
                k.SetValue("ProxyEnable", 0, Microsoft.Win32.RegistryValueKind.DWord);
            if (p.Length > 1 && p[1].Trim().Length > 0)
                k.SetValue("ProxyServer", p[1].Trim(), Microsoft.Win32.RegistryValueKind.String);
            else
                k.DeleteValue("ProxyServer", false);
        }
        File.Delete(ProxyBackupFile);
        NotifyProxyChanged();
    }

    // ---------- testing ----------
    // Uses curl.exe (ships with Windows 10/11) through the local SOCKS5 proxy.
    // Any HTTP status other than 000 means the TLS handshake got through.
    static bool TestProxy(int port)
    {
        string curl = Path.Combine(Environment.SystemDirectory, "curl.exe");
        foreach (string url in TestUrls)
        {
            ProcessStartInfo psi = new ProcessStartInfo(curl,
                "-s -o NUL -m 7 -x socks5h://127.0.0.1:" + port + " -w %{http_code} " + url);
            psi.CreateNoWindow = true;
            psi.UseShellExecute = false;
            psi.RedirectStandardOutput = true;
            using (Process p = Process.Start(psi))
            {
                string code = p.StandardOutput.ReadToEnd().Trim();
                p.WaitForExit();
                if (code == "000" || code.Length == 0) return false;
            }
        }
        return true;
    }

    // ---------- actions ----------
    void DoFind()
    {
        EnsureCiadpi();
        StopProxy();
        Log("Trying settings (" + Strategies.Length + " candidates)...");
        foreach (string s in Strategies)
        {
            Log("Trying: " + s);
            Process p = StartCia(TestPort, s);
            Thread.Sleep(800);
            if (p.HasExited) { Log("  ByeDPI rejected these arguments, skipped."); continue; }
            FrontProxy fp = new FrontProxy();
            fp.Start(TestFrontPort, TestPort);
            bool ok = TestProxy(TestFrontPort);
            fp.Stop();
            Kill(p);
            if (ok)
            {
                SetArgs(s);
                Log("FOUND: " + s);
                Log("Now click 'Start + open Discord'.");
                return;
            }
            Log("  Did not work.");
        }
        Log("No setting worked. Check that you can reach https://1.1.1.1 (used for DNS-over-HTTPS) and try again.");
    }

    static string FindDiscordExe()
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Discord");
        if (!Directory.Exists(root)) return null;
        string best = null; Version bestV = new Version(0, 0);
        foreach (string d in Directory.GetDirectories(root, "app-*"))
        {
            Version v;
            if (Version.TryParse(Path.GetFileName(d).Substring(4), out v) && v > bestV && File.Exists(Path.Combine(d, "Discord.exe")))
            { bestV = v; best = Path.Combine(d, "Discord.exe"); }
        }
        return best;
    }

    void DoStart()
    {
        string args = GetArgs();
        if (args.Length == 0) args = Strategies[0];
        EnsureCiadpi();
        string discord = FindDiscordExe();
        if (discord == null) { Log("Discord not found (%LocalAppData%\\Discord). Install Discord first."); return; }

        Process[] running = Process.GetProcessesByName("Discord");
        if (running.Length > 0)
        {
            DialogResult r = DialogResult.No;
            Invoke((Action)delegate
            {
                r = MessageBox.Show(this, "Discord is currently running. It must be closed to restart it through the proxy. Close it now?",
                    "DiscordRoute", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            });
            if (r != DialogResult.Yes) { Log("Cancelled."); return; }
            foreach (Process p in running) { try { p.Kill(); } catch { } }
            Thread.Sleep(1000);
        }

        StopProxy();
        cia = StartCia(CiaPort, args);
        Thread.Sleep(800);
        if (cia.HasExited) { Log("ByeDPI failed to start. Check the arguments."); cia = null; return; }
        front = new FrontProxy();
        front.Start(ProxyPort, CiaPort);

        SetSystemProxy("https=127.0.0.1:" + ProxyPort);
        Process.Start(new ProcessStartInfo(discord, "--proxy-server=socks5://127.0.0.1:" + ProxyPort) { UseShellExecute = false });
        File.WriteAllText(StrategyFile, args);
        SetStatus("Status: RUNNING (proxy 127.0.0.1:" + ProxyPort + ")");
        Log("Discord started through the proxy.");
    }
}
