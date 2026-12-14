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
    class MainForm : Form
    {
        // Preferred ports. If one is busy (another program, or a socket leaked by a
        // crashed run) the next free port is used instead; see FindFreePort.
        const int PreferredProxyPort = 1080;   // front proxy (what Discord / Windows use)
        const int PreferredCiaPort = 1081;     // ByeDPI behind it
        int proxyPort = PreferredProxyPort;
        int ciaPort = PreferredCiaPort;
        const string FallbackUrl = "https://github.com/hufrea/byedpi/releases/download/v0.17.3/byedpi-17.3-x86_64-w64.zip";

        static readonly string DataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LetMeIn");
        static readonly string BinDir = Path.Combine(DataDir, "bin");
        static readonly string CiadpiPath = Path.Combine(BinDir, "ciadpi.exe");
        static readonly string StrategyFile = Path.Combine(DataDir, "strategy.txt");
        static readonly string LogFile = Path.Combine(DataDir, "log.txt");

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

        // Hosts checked through the proxy. The first CoreHosts entries are needed
        // to use Discord at all; the rest are for its updater. Only the TLS handshake
        // matters (any HTTP status counts), so these are bare hosts with no
        // version-specific paths.
        const int CoreHosts = 3;
        static readonly string[] TestUrls = new string[] {
            "https://discord.com",
            "https://gateway.discord.gg",
            "https://cdn.discordapp.com",
            "https://updates.discord.com",
            "https://stable.dl2.discordapp.net"
        };

        TextBox txtArgs;
        TextBox txtLog;
        Button btnStart, btnStop, btnFind;
        Label lblStatus;
        Process cia;
        FrontProxy front;
        volatile bool busy;
        Button btnProxy, btnOpen;
        CheckBox chkAuto;
        NotifyIcon tray;
        bool backgroundMode;   // started with --background (e.g. at Windows login): no window
        bool allowVisible;
        bool exiting;
        bool autoStartProxy;   // started with --start (e.g. after an update): window visible, proxy on
        LinkLabel lnkUpdate;
        CheckBox chkUpdates;
        UpdateInfo pendingUpdate;
        static readonly string NoUpdateCheckFile = Path.Combine(DataDir, "no-update-check");
        CheckBox chkRestart;
        static readonly string NoDiscordRestartFile = Path.Combine(DataDir, "no-discord-restart");
        bool loginStart;    // first proxy start of a Windows-startup launch
        bool afterUpdate;   // relaunched by the updater (--wait-for): Discord already used the proxy

        enum DiscordAction { Nothing, Restart, Ask }

        // What to do about a Discord that was open before the proxy became ready.
        // Restarting can end a voice call, so it is only automatic right after login.
        static DiscordAction DecideDiscordAction(bool enabled, bool discordOpen, bool atLogin, bool updated)
        {
            if (!enabled || !discordOpen || updated) return DiscordAction.Nothing;
            return atLogin ? DiscordAction.Restart : DiscordAction.Ask;
        }

        static bool DiscordAutoStartsMinimized()
        {
            using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey))
                return k != null && Convert.ToString(k.GetValue("Discord")).Contains("--start-minimized");
        }

        void RestartDiscordIfOpen(bool atLogin, bool updated)
        {
            Process[] running = Process.GetProcessesByName("Discord");
            DiscordAction action = DecideDiscordAction(!File.Exists(NoDiscordRestartFile), running.Length > 0, atLogin, updated);
            if (action == DiscordAction.Nothing) return;

            string discord = FindDiscordExe();
            if (discord == null) return;

            if (action == DiscordAction.Ask)
            {
                DialogResult r = DialogResult.No;
                Invoke((Action)delegate
                {
                    r = MessageBox.Show(this, "Discord was already open. Restart it so it uses the proxy? This ends any voice call.",
                        "LetMeIn", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
                });
                if (r != DialogResult.Yes) { Log("Discord left running. Restart it if it cannot connect."); return; }
                running = Process.GetProcessesByName("Discord");
            }

            // Bring it back the way it was: hidden in the tray stays hidden.
            bool hasWindow = false;
            foreach (Process p in running) { try { if (p.MainWindowHandle != IntPtr.Zero) hasWindow = true; } catch { } }
            bool minimized = !hasWindow || (atLogin && DiscordAutoStartsMinimized());

            foreach (Process p in running) { try { p.Kill(); p.WaitForExit(3000); } catch { } }
            Thread.Sleep(1000);
            string args = "--proxy-server=socks5://127.0.0.1:" + proxyPort + (minimized ? " --start-minimized" : "");
            Process.Start(new ProcessStartInfo(discord, args) { UseShellExecute = false });
            Log("Restarted Discord so it uses the proxy.");
        }

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        static bool IsAutoStart()
        {
            using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey))
                return k != null && k.GetValue("LetMeIn") != null;
        }

        static void SetAutoStart(bool on)
        {
            using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, true))
            {
                if (on) k.SetValue("LetMeIn", "\"" + Application.ExecutablePath + "\" --background");
                else k.DeleteValue("LetMeIn", false);
            }
        }

        // Version comes from the VERSION file via build.ps1.
        static string AppVersion()
        {
            object[] a = typeof(MainForm).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false);
            return a.Length > 0 ? ((System.Reflection.AssemblyInformationalVersionAttribute)a[0]).InformationalVersion : "dev";
        }

        // The app icon is embedded in the exe (assets/icon.ico).
        static Icon LoadIcon(int size)
        {
            try
            {
                using (Stream s = typeof(MainForm).Assembly.GetManifestResourceStream("LetMeIn.icon.ico"))
                    return new Icon(s, size, size);
            }
            catch { return SystemIcons.Application; }
        }

        // In background mode the window stays hidden until the user opens it from the tray.
        protected override void SetVisibleCore(bool value)
        {
            base.SetVisibleCore(allowVisible ? value : false);
        }

        void ShowWindow()
        {
            allowVisible = true;
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
        }

        public MainForm(string[] args)
        {
            backgroundMode = Array.IndexOf(args, "--background") >= 0;
            autoStartProxy = Array.IndexOf(args, "--start") >= 0;
            allowVisible = !backgroundMode;
            foreach (string a in args)
                if (a.StartsWith("--wait-for=")) afterUpdate = true;
            loginStart = backgroundMode && !afterUpdate;
            Text = "LetMeIn v" + AppVersion();
            Icon = LoadIcon(32);
            Width = 720;
            Height = 480;
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Segoe UI", 9f);

            lblStatus = new Label { Left = 12, Top = 12, Width = 680, Height = 22, Text = "Status: stopped", Font = new Font("Segoe UI", 10f, FontStyle.Bold) };
            Controls.Add(lblStatus);

            Controls.Add(new Label { Left = 12, Top = 44, Width = 200, Text = "ByeDPI arguments:" });
            txtArgs = new TextBox { Left = 12, Top = 64, Width = 680, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
            Controls.Add(txtArgs);

            // Start = proxy only; Open Discord = just launch it; Start + open Discord = both.
            btnProxy = new Button { Left = 12, Top = 98, Width = 80, Height = 32, Text = "Start" };
            btnOpen = new Button { Left = 100, Top = 98, Width = 110, Height = 32, Text = "Open Discord" };
            btnStart = new Button { Left = 218, Top = 98, Width = 160, Height = 32, Text = "Start + open Discord" };
            btnStop = new Button { Left = 386, Top = 98, Width = 70, Height = 32, Text = "Stop", Enabled = false };
            btnFind = new Button { Left = 464, Top = 98, Width = 210, Height = 32, Text = "Find settings automatically" };
            btnStart.Click += delegate { Run(DoStart); };
            btnProxy.Click += delegate { Run(DoProxyOnly); };
            btnOpen.Click += delegate { DoOpenDiscord(); };
            btnStop.Click += delegate { StopProxy(); SetStatus("Status: stopped"); Log("Stopped."); };
            btnFind.Click += delegate
            {
                if (cia != null && !cia.HasExited)
                {
                    DialogResult r = MessageBox.Show(this,
                        "The proxy is running. Searching for settings stops it and disconnects Discord until you click Start again. Continue?",
                        "LetMeIn", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                    if (r != DialogResult.Yes) return;
                }
                Run(DoFind);
            };
            Controls.Add(btnProxy); Controls.Add(btnOpen); Controls.Add(btnStart); Controls.Add(btnStop); Controls.Add(btnFind);

            chkAuto = new CheckBox { Left = 12, Top = 136, Width = 440, Height = 22, Text = "Run in the background when Windows starts (tray icon)" };
            try { chkAuto.Checked = IsAutoStart(); } catch { }
            chkAuto.CheckedChanged += delegate
            {
                try { SetAutoStart(chkAuto.Checked); Log(chkAuto.Checked ? "Will start with Windows, in the background." : "Will no longer start with Windows."); }
                catch (Exception ex) { Log("Could not change the startup setting: " + ex.Message); }
            };
            Controls.Add(chkAuto);

            chkUpdates = new CheckBox { Left = 12, Top = 160, Width = 440, Height = 22, Text = "Check GitHub for updates when LetMeIn starts" };
            chkUpdates.Checked = !File.Exists(NoUpdateCheckFile);
            chkUpdates.CheckedChanged += delegate
            {
                try
                {
                    if (chkUpdates.Checked) File.Delete(NoUpdateCheckFile);
                    else File.WriteAllText(NoUpdateCheckFile, "");
                }
                catch { }
            };
            Controls.Add(chkUpdates);

            chkRestart = new CheckBox { Left = 12, Top = 184, Width = 560, Height = 22, Text = "Restart Discord if it was open before the proxy was ready" };
            chkRestart.Checked = !File.Exists(NoDiscordRestartFile);
            chkRestart.CheckedChanged += delegate
            {
                try
                {
                    if (chkRestart.Checked) File.Delete(NoDiscordRestartFile);
                    else File.WriteAllText(NoDiscordRestartFile, "");
                }
                catch { }
            };
            Controls.Add(chkRestart);

            chkBypass = new CheckBox { Left = 12, Top = 208, Width = 680, Height = 22, Text = "Also bypass blocks in browsers (Chrome, Edge): send all HTTPS sites through ByeDPI" };
            chkBypass.Checked = File.Exists(BypassAllFile);
            FrontProxy.BypassAll = chkBypass.Checked;
            chkBypass.CheckedChanged += delegate { ApplyBypass(chkBypass.Checked); };
            Controls.Add(chkBypass);

            // Shows "Check for updates", or "Update to vX" once a newer release is found.
            lnkUpdate = new LinkLabel { Left = 470, Top = 138, Width = 220, Height = 22, Text = "Check for updates", TextAlign = ContentAlignment.MiddleRight };
            lnkUpdate.LinkClicked += delegate
            {
                UpdateInfo u = pendingUpdate;
                if (u != null) Run(delegate { ConfirmAndApply(u); });
                else Run(delegate { DoCheckUpdate(true); });
            };
            Controls.Add(lnkUpdate);

            tray = new NotifyIcon { Icon = LoadIcon(SystemInformation.SmallIconSize.Width), Text = "LetMeIn v" + AppVersion(), Visible = true };
            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Items.Add("Open", null, delegate { ShowWindow(); });
            menu.Items.Add("Start", null, delegate { if (!busy) Run(DoProxyOnly); });
            menu.Items.Add("Open Discord", null, delegate { DoOpenDiscord(); });
            menu.Items.Add("Stop", null, delegate { StopProxy(); SetStatus("Status: stopped"); Log("Stopped."); });
            ToolStripMenuItem bypassItem = new ToolStripMenuItem("Bypass in browsers");
            bypassItem.Click += delegate { chkBypass.Checked = !chkBypass.Checked; };
            menu.Opening += delegate { bypassItem.Checked = chkBypass.Checked; };
            menu.Items.Add(bypassItem);
            menu.Items.Add("Check for updates", null, delegate { if (!busy) Run(delegate { DoCheckUpdate(true); }); });
            menu.Items.Add("Exit", null, delegate { exiting = true; Close(); });
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += delegate { ShowWindow(); };

            txtLog = new TextBox
            {
                Left = 12, Top = 238, Width = 680, Height = 194,
                Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
            };
            Controls.Add(txtLog);

            Directory.CreateDirectory(BinDir);
            txtArgs.Text = File.Exists(StrategyFile) ? File.ReadAllText(StrategyFile).Trim() : Strategies[0];
            FormClosing += delegate (object sender, FormClosingEventArgs e)
            {
                // The X button hides the window while the proxy runs; Exit in the tray quits.
                if (!exiting && e.CloseReason == CloseReason.UserClosing && cia != null && !cia.HasExited)
                {
                    e.Cancel = true;
                    Hide();
                    tray.ShowBalloonTip(2000, "LetMeIn", "Still running in the tray. Right-click the icon to exit.", ToolTipIcon.Info);
                    return;
                }
                tray.Visible = false;
                StopProxy();
            };
            Log("LetMeIn v" + AppVersion() + ". Click 'Find settings automatically' first, then 'Start + open Discord'.");
            Log("Note: while running, the Windows system proxy points at ByeDPI. Stop or exiting restores it.");
            try { RestoreSystemProxy(); } catch { } // recover from a previous crash

            IntPtr handle = Handle; // create the handle so worker threads can post to the UI
            if (backgroundMode || autoStartProxy) Run(DoProxyOnly);

            if (!File.Exists(NoUpdateCheckFile))
            {
                // Quiet check a few seconds after start: it only tells you, it never installs by itself.
                Thread t = new Thread(delegate () { Thread.Sleep(5000); DoCheckUpdate(false); });
                t.IsBackground = true;
                t.Start();
            }
        }

        // ---------- updates ----------
        static Version CurrentVersion()
        {
            Version v;
            return Version.TryParse(AppVersion(), out v) ? v : new Version(0, 0, 0);
        }

        // interactive = the user asked; otherwise it runs quietly at startup.
        void DoCheckUpdate(bool interactive)
        {
            UpdateInfo u;
            try { u = Updater.CheckLatest(); }
            catch (Exception ex)
            {
                if (interactive) Log("Could not check for updates: " + ex.Message);
                return;
            }
            Version current = CurrentVersion();
            if (u == null || u.Version <= current)
            {
                if (interactive) Log("You are up to date (v" + current + ").");
                return;
            }

            pendingUpdate = u;
            BeginInvoke((Action)delegate { lnkUpdate.Text = "Update to v" + u.Version; });
            Log("Update available: v" + u.Version + " (you have v" + current + ").");
            if (interactive) ConfirmAndApply(u);
            else BeginInvoke((Action)delegate
            {
                tray.ShowBalloonTip(5000, "LetMeIn", "Version " + u.Version + " is available. Open LetMeIn to update.", ToolTipIcon.Info);
            });
        }

        void ConfirmAndApply(UpdateInfo u)
        {
            DialogResult r = DialogResult.No;
            Invoke((Action)delegate
            {
                r = MessageBox.Show(this, "Install LetMeIn v" + u.Version + " now? LetMeIn will restart.",
                    "LetMeIn", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            });
            if (r == DialogResult.Yes) DoApplyUpdate(u);
        }

        void DoApplyUpdate(UpdateInfo u)
        {
            Log("Downloading v" + u.Version + "...");
            string exe = Application.ExecutablePath;
            string path = Updater.DownloadVerified(u, exe);
            Log("Checksum OK. Restarting...");
            bool running = cia != null && !cia.HasExited;
            string args = "--wait-for=" + Process.GetCurrentProcess().Id + (backgroundMode ? " --background" : running ? " --start" : "");
            Updater.SwapAndStart(exe, path, args);
            exiting = true; // the new copy takes over; this one stops the proxy and quits
            BeginInvoke((Action)delegate { Close(); });
        }

        // ---------- helpers ----------
        void Log(string s)
        {
            if (InvokeRequired) { BeginInvoke((Action)delegate { Log(s); }); return; }
            string line = DateTime.Now.ToString("HH:mm:ss") + "  " + s;
            txtLog.AppendText(line + "\r\n");
            try { File.AppendAllText(LogFile, line + "\r\n"); } catch { }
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
            btnStart.Enabled = false; btnFind.Enabled = false; btnProxy.Enabled = false;
            Thread t = new Thread(delegate ()
            {
                try { work(); }
                catch (Exception ex) { Log("ERROR: " + ex.Message); }
                finally
                {
                    busy = false;
                    BeginInvoke((Action)delegate { btnStart.Enabled = true; btnFind.Enabled = true; btnProxy.Enabled = true; btnStop.Enabled = cia != null && !cia.HasExited; });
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
                wc.Headers["User-Agent"] = "LetMeIn";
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
            Process p = Process.Start(psi);
            Native.KillWithMe(p); // never leave ByeDPI running if LetMeIn dies
            return p;
        }

        // First port >= start that nothing is listening on.
        static int FindFreePort(int start)
        {
            for (int port = start; port < start + 200; port++)
            {
                try
                {
                    TcpListener probe = new TcpListener(IPAddress.Loopback, port);
                    probe.ExclusiveAddressUse = true;
                    probe.Start();
                    probe.Stop();
                    return port;
                }
                catch (SocketException) { }
            }
            throw new Exception("No free local port found near " + start + ".");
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

        // Sets both:
        //  - ProxyServer (https=host:port) for programs that read only that value, such as
        //    Discord's updater;
        //  - AutoConfigURL, a PAC script served by LetMeIn that sends only Discord's domains
        //    to the proxy and everything else DIRECT, so browsers are otherwise unaffected.
        static void SetSystemProxy(string hostPort, string pacUrl)
        {
            using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(InetKey, true))
            {
                if (!File.Exists(ProxyBackupFile))
                {
                    // Backup is written once, so a crash never loses the user's original values.
                    // Line 1: ProxyEnable, line 2: ProxyServer, line 3: AutoConfigURL (empty = not set).
                    object en = k.GetValue("ProxyEnable");
                    object sv = k.GetValue("ProxyServer");
                    object pac = k.GetValue("AutoConfigURL");
                    string oldEnable = en == null ? "" : en.ToString();
                    string oldServer = sv == null ? "" : sv.ToString();
                    string oldPac = pac == null ? "" : pac.ToString();
                    // Never remember a leftover of our own as the user's setting.
                    WithoutOwnValues(ref oldEnable, ref oldServer, ref oldPac);
                    File.WriteAllText(ProxyBackupFile, oldEnable + "\n" + oldServer + "\n" + oldPac);
                }
                k.SetValue("ProxyServer", hostPort, Microsoft.Win32.RegistryValueKind.String);
                k.SetValue("ProxyEnable", 1, Microsoft.Win32.RegistryValueKind.DWord);
                k.SetValue("AutoConfigURL", pacUrl, Microsoft.Win32.RegistryValueKind.String);
            }
            NotifyProxyChanged();
        }

        // A note for the log when the user already has a proxy or PAC script that
        // LetMeIn is about to replace (until it stops), otherwise null.
        static string ExistingProxyNote()
        {
            if (File.Exists(ProxyBackupFile)) return null; // already ours
            using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(InetKey))
            {
                object pac = k.GetValue("AutoConfigURL");
                object sv = k.GetValue("ProxyServer");
                object en = k.GetValue("ProxyEnable");
                bool hasPac = pac != null && pac.ToString().Length > 0;
                bool hasManual = en != null && en.ToString() == "1" && sv != null && sv.ToString().Length > 0;
                if (hasPac || hasManual)
                    return "Note: you already use a Windows proxy or PAC script. LetMeIn replaces it while it runs and restores it when it stops.";
            }
            return null;
        }

        // The exact shapes SetSystemProxy writes (ports come from FindFreePort(1080)).
        static bool IsOwnProxy(string server)
        {
            Match m = Regex.Match(server, @"^https=127\.0\.0\.1:(\d{4})$");
            if (!m.Success) return false;
            int port = int.Parse(m.Groups[1].Value);
            return port >= PreferredProxyPort && port < PreferredProxyPort + 200;
        }

        static bool IsOwnPac(string url)
        {
            return Regex.IsMatch(url, @"^http://127\.0\.0\.1:\d+/proxy\.pac(\?v=\d+)?$");
        }

        // A new address every time, so browsers fetch the script again instead of using a cached one.
        string PacUrl()
        {
            return "http://127.0.0.1:" + proxyPort + "/proxy.pac?v=" + DateTime.UtcNow.Ticks;
        }

        CheckBox chkBypass;
        static readonly string BypassAllFile = Path.Combine(DataDir, "bypass-browsers");

        void ApplyBypass(bool on)
        {
            FrontProxy.BypassAll = on;
            try
            {
                if (on) File.WriteAllText(BypassAllFile, "");
                else File.Delete(BypassAllFile);
            }
            catch { }
            bool running = front != null && cia != null && !cia.HasExited;
            if (running) SetSystemProxy("https=127.0.0.1:" + proxyPort, PacUrl());
            Log((on ? "Browser bypass ON: all HTTPS sites go through ByeDPI." : "Browser bypass OFF: only Discord goes through ByeDPI.") +
                (running ? "" : " Takes effect when the proxy starts."));
        }

        // Replaces saved values that are really LetMeIn's own with "not set", so that
        // restoring can never point Windows at a proxy that is no longer running.
        static void WithoutOwnValues(ref string enable, ref string server, ref string pac)
        {
            if (IsOwnProxy(server)) { enable = "0"; server = ""; }
            if (pac != null && IsOwnPac(pac)) pac = "";
        }

        static void RestoreSystemProxy()
        {
            using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(InetKey, true))
            {
                string nowServer = Convert.ToString(k.GetValue("ProxyServer"));
                string nowPac = Convert.ToString(k.GetValue("AutoConfigURL"));

                if (!File.Exists(ProxyBackupFile))
                {
                    // No backup: only clear away leftovers of our own.
                    if (!IsOwnProxy(nowServer) && !IsOwnPac(nowPac)) return;
                    if (IsOwnProxy(nowServer))
                    {
                        k.SetValue("ProxyEnable", 0, Microsoft.Win32.RegistryValueKind.DWord);
                        k.DeleteValue("ProxyServer", false);
                    }
                    if (IsOwnPac(nowPac)) k.DeleteValue("AutoConfigURL", false);
                }
                else
                {
                    string[] p = File.ReadAllText(ProxyBackupFile).Split('\n');
                    string enable = p.Length > 0 ? p[0].Trim() : "";
                    string server = p.Length > 1 ? p[1].Trim() : "";
                    // Backups from versions before 0.4.0 have no third line (null).
                    string pac = p.Length > 2 ? p[2].Trim() : null;
                    WithoutOwnValues(ref enable, ref server, ref pac);

                    int en;
                    k.SetValue("ProxyEnable", int.TryParse(enable, out en) ? en : 0, Microsoft.Win32.RegistryValueKind.DWord);
                    if (server.Length > 0)
                        k.SetValue("ProxyServer", server, Microsoft.Win32.RegistryValueKind.String);
                    else
                        k.DeleteValue("ProxyServer", false);
                    if (pac != null && pac.Length > 0)
                        k.SetValue("AutoConfigURL", pac, Microsoft.Win32.RegistryValueKind.String);
                    else if (pac != null || IsOwnPac(nowPac))
                        k.DeleteValue("AutoConfigURL", false);
                    File.Delete(ProxyBackupFile);
                }
            }
            NotifyProxyChanged();
        }

        // ---------- testing ----------
        // Uses curl.exe (ships with Windows 10/11) through the local SOCKS5 proxy.
        // Any HTTP status other than 000 means the TLS handshake got through.
        // Returns how many of TestUrls were reached. Each failure is added to
        // `failures` as "host (curl's error)"; coreReached counts the first CoreHosts.
        static int TestProxy(int port, List<string> failures, out int coreReached)
        {
            string curl = Path.Combine(Environment.SystemDirectory, "curl.exe");
            int reached = 0;
            coreReached = 0;
            for (int i = 0; i < TestUrls.Length; i++)
            {
                string url = TestUrls[i];
                ProcessStartInfo psi = new ProcessStartInfo(curl,
                    "-s -o NUL -m 7 -x socks5h://127.0.0.1:" + port + " -w %{http_code}|%{errormsg} " + url);
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                string result;
                using (Process p = Process.Start(psi))
                {
                    result = p.StandardOutput.ReadToEnd().Trim();
                    p.WaitForExit();
                }
                string code = result.Split('|')[0];
                if (code.Length == 0 || code == "000")
                {
                    string msg = result.Contains("|") ? result.Substring(result.IndexOf('|') + 1).Trim() : "no response";
                    failures.Add(new Uri(url).Host + " (" + (msg.Length > 0 ? msg : "no response") + ")");
                }
                else
                {
                    reached++;
                    if (i < CoreHosts) coreReached++;
                }
            }
            return reached;
        }

        // ---------- actions ----------
        void DoFind()
        {
            EnsureCiadpi();
            StopProxy();

            string dohError;
            bool doh = FrontProxy.DohLookup("discord.com", out dohError) != null;
            if (doh) Log("DNS-over-HTTPS (https://1.1.1.1) is reachable.");
            else Log("WARNING: DNS-over-HTTPS (https://1.1.1.1) is not reachable (" + dohError +
                "). Falling back to the system DNS, which your ISP may poison.");

            Log("Trying settings (" + Strategies.Length + " candidates)...");
            string bestArgs = null;
            int bestReached = -1;
            foreach (string s in Strategies)
            {
                Log("Trying: " + s);
                int testFront = FindFreePort(10808);
                int testCia = FindFreePort(testFront + 1);
                Process p = StartCia(testCia, s);
                Thread.Sleep(800);
                if (p.HasExited) { Log("  ByeDPI rejected these arguments, skipped."); continue; }
                FrontProxy fp = new FrontProxy();
                fp.Start(testFront, testCia);
                List<string> failures = new List<string>();
                int core;
                int reached = TestProxy(testFront, failures, out core);
                fp.Stop();
                Kill(p);

                if (reached == TestUrls.Length)
                {
                    SetArgs(s);
                    Log("FOUND: " + s + " (reached all " + TestUrls.Length + " hosts)");
                    Log("Now click 'Start + open Discord'.");
                    return;
                }
                Log("  reached " + reached + "/" + TestUrls.Length + ". Failed: " + string.Join("; ", failures.ToArray()));
                if (core == CoreHosts && reached > bestReached) { bestReached = reached; bestArgs = s; }
            }

            if (bestArgs != null)
            {
                SetArgs(bestArgs);
                Log("No setting reached every host. Using the best one: " + bestArgs +
                    " (" + bestReached + "/" + TestUrls.Length + "). Discord itself should work; its updater may not.");
                Log("Now click 'Start + open Discord'.");
            }
            else
            {
                Log("No setting could reach Discord." + (doh ? "" : " Fix DNS-over-HTTPS access first (see the warning above)."));
                Log("Details are in " + LogFile);
            }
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
                        "LetMeIn", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                });
                if (r != DialogResult.Yes) { Log("Cancelled."); return; }
                foreach (Process p in running) { try { p.Kill(); } catch { } }
                Thread.Sleep(1000);
            }

            if (!StartProxyCore(args)) return;
            Process.Start(new ProcessStartInfo(discord, "--proxy-server=socks5://127.0.0.1:" + proxyPort) { UseShellExecute = false });
            Log("Discord started through the proxy.");
        }

        // Starts ByeDPI + the front proxy and points the Windows proxy at it.
        bool StartProxyCore(string args)
        {
            EnsureCiadpi();
            StopProxy();
            proxyPort = FindFreePort(PreferredProxyPort);
            ciaPort = FindFreePort(Math.Max(PreferredCiaPort, proxyPort + 1));
            if (proxyPort != PreferredProxyPort || ciaPort != PreferredCiaPort)
                Log("Ports " + PreferredProxyPort + "/" + PreferredCiaPort + " are busy; using " + proxyPort + "/" + ciaPort + " instead.");
            cia = StartCia(ciaPort, args);
            Thread.Sleep(800);
            if (cia.HasExited) { Log("ByeDPI failed to start. Check the arguments."); cia = null; return false; }
            try
            {
                front = new FrontProxy();
                front.Start(proxyPort, ciaPort);
            }
            catch (Exception ex)
            {
                Log("Could not open the local proxy port " + proxyPort + ": " + ex.Message);
                front = null;
                Kill(cia);
                cia = null;
                return false;
            }
            string note = ExistingProxyNote();
            if (note != null) Log(note);
            SetSystemProxy("https=127.0.0.1:" + proxyPort, PacUrl());
            File.WriteAllText(StrategyFile, args);
            SetStatus("Status: RUNNING (proxy 127.0.0.1:" + proxyPort + ")");
            return true;
        }

        // Just launches Discord. With the proxy running it also gets the proxy flag.
        void DoOpenDiscord()
        {
            string discord = FindDiscordExe();
            if (discord == null) { Log("Discord not found (%LocalAppData%\\Discord). Install Discord first."); return; }
            bool proxyUp = cia != null && !cia.HasExited;
            if (!proxyUp) Log("Note: the proxy is not running, so Discord may not be able to connect. Click Start first.");
            Process.Start(new ProcessStartInfo(discord, proxyUp ? "--proxy-server=socks5://127.0.0.1:" + proxyPort : "") { UseShellExecute = false });
            Log("Discord opened.");
        }

        // Proxy only: open Discord yourself, normally. Used for the tray and Windows startup.
        void DoProxyOnly()
        {
            bool atLogin = loginStart, updated = afterUpdate;
            loginStart = false;
            afterUpdate = false;
            string args = GetArgs();
            if (args.Length == 0) args = Strategies[0];
            if (!StartProxyCore(args)) return;
            Log("Proxy running. Open Discord normally.");
            RestartDiscordIfOpen(atLogin, updated);
        }
    }
}
