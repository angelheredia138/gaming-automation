// GamingAutomation.exe - tray app that:
//   * starts OBS (replay buffer, tray) and makes sure ExitLag is running
//   * watches for games; sets the Pulsar mouse to 4000 Hz (or 2000, tray menu) while gaming and 1000 Hz after (optional)
//   * global hotkey toggles 1000 Hz <-> the game rate
//   * warns when ExitLag has no saved login
// Settings: GamingAutomation.ini next to the exe. Log: GamingAutomation.log.
// CLI:    GamingAutomation.exe polling get|1000|2000|4000|toggle
// Build:  build.cmd   (C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe, no other dependencies)
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;

static class Program
{
    public static readonly string Dir = AppDomain.CurrentDomain.BaseDirectory;

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length >= 1 && args[0].ToLowerInvariant() == "polling")
        {
            string m = args.Length > 1 ? args[1].ToLowerInvariant() : "get";
            if (m == "get") { int cur = Pulsar.Get(2); Log.Write("polling (cli): " + Pulsar.Describe(cur)); return cur < 0 ? 4 : 0; }
            if (m == "battery") { var b = Pulsar.Battery(); Log.Write("battery (cli): " + (b == null ? "no answer" : b[0] + "% charging=" + b[1] + " " + b[2] + "mV")); return b == null ? 4 : 0; }
            int code = Pulsar.CodeFor(m, -1);
            int after = code > 0 ? Pulsar.Set(code) : Pulsar.Toggle(Config.Load().GameRate);
            Log.Write("polling (cli " + m + "): " + (after == Pulsar.ASLEEP ? "mouse asleep, nothing sent" : Pulsar.Describe(after)));
            return after >= 0 ? 0 : 7;
        }

        if (args.Length >= 1 && args[0].ToLowerInvariant() == "popuptest") { PopupTest(); return 0; }
        if (args.Length >= 1 && args[0].ToLowerInvariant() == "gametest") { GameTest(); return 0; }
        if (args.Length >= 1 && args[0].ToLowerInvariant() == "micdebug") { MicDebug(); return 0; }
        if (args.Length >= 1 && args[0].ToLowerInvariant() == "micreset")
        {
            // Runs the watchdog's fix (device -> Default -> back) once, then measures for 10 s.
            var c = new ObsClient(); string err;
            if (!c.Connect(out err)) { Log.Write("micreset: can't connect: " + err); return 1; }
            var s = (Dictionary<string, object>)c.Request("GetInputSettings", new Dictionary<string, object> { { "inputName", "Mic/Aux" } })["inputSettings"];
            string dev = (string)s["device_id"];
            c.Request("SetInputSettings", new Dictionary<string, object> { { "inputName", "Mic/Aux" }, { "inputSettings", new Dictionary<string, object> { { "device_id", "default" } } } });
            Thread.Sleep(1500);
            c.Request("SetInputSettings", new Dictionary<string, object> { { "inputName", "Mic/Aux" }, { "inputSettings", new Dictionary<string, object> { { "device_id", dev } } } });
            var after = (Dictionary<string, object>)c.Request("GetInputSettings", new Dictionary<string, object> { { "inputName", "Mic/Aux" } })["inputSettings"];
            Log.Write("micreset: device restored to original = " + ((string)after["device_id"] == dev));
            c.Dispose();
            Thread.Sleep(1000);
            MicDebug();
            return 0;
        }

        bool created;
        var mutex = new Mutex(true, @"Local\GamingAutomationTray", out created);
        if (!created) return 0;   // already running
        // Never show error dialogs over a game: log them instead.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (s, e) => Log.Write("UI error: " + e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.Write("fatal error: " + e.ExceptionObject);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new TrayApp());
        GC.KeepAlive(mutex);
        return 0;
    }

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);

    static string Fg()
    {
        IntPtr h = GetForegroundWindow(); uint pid; GetWindowThreadProcessId(h, out pid);
        try { using (var p = Process.GetProcessById((int)pid)) return p.ProcessName; } catch { return "pid " + pid; }
    }

    static void Pump(double seconds) { var t = DateTime.Now; while ((DateTime.Now - t).TotalSeconds < seconds) { Application.DoEvents(); Thread.Sleep(15); } }

    // In-game test: waits (up to 10 min) for VALORANT to be the foreground window, then forces 3 popups
    // over it (bypassing the in-game block) and checks after each one that VALORANT kept focus.
    static void GameTest()
    {
        Application.EnableVisualStyles();
        Log.Write("gametest: waiting for VALORANT to be in front...");
        var start = DateTime.Now;
        while (Fg().IndexOf("VALORANT", StringComparison.OrdinalIgnoreCase) < 0)
        {
            if ((DateTime.Now - start).TotalMinutes > 10) { Log.Write("gametest: gave up waiting"); return; }
            Thread.Sleep(1000);
        }
        Log.Write("gametest: VALORANT in front (" + Fg() + "), letting it settle 15s");
        Thread.Sleep(15000);
        int okCount = 0;
        for (int i = 1; i <= 3; i++)
        {
            string before = Fg(); int st; SHQueryUserNotificationState(out st);
            Log.Write("gametest " + i + ": foreground=" + before + " fullscreenCheck=" + Fullscreen.Active() + " windowsState=" + st);
            var p = new Popup("Popup test " + i + " of 3", "Forced over your game. You should stay in the game.", Color.FromArgb(59, 130, 246));
            p.Run(delegate { });
            Pump(2.0);
            string during = Fg();
            Pump(4.5);
            string after = Fg();
            bool kept = during == before && after == before;
            if (kept) okCount++;
            Log.Write("gametest " + i + ": during=" + during + " after=" + after + " -> focus kept=" + kept);
            Pump(4);
        }
        Log.Write("gametest done: focus kept in " + okCount + "/3 popups");
    }

    // 10 s of side-by-side mic levels: what Windows hears vs what OBS's Mic/Aux receives (talk during it).
    static void MicDebug()
    {
        var c = new ObsClient(); string err;
        if (!c.Connect(out err, 1 << 16)) { Log.Write("micdebug: can't connect to OBS: " + err); return; }
        var s = (Dictionary<string, object>)c.Request("GetInputSettings", new Dictionary<string, object> { { "inputName", "Mic/Aux" } })["inputSettings"];
        string dev = s.ContainsKey("device_id") ? (string)s["device_id"] : "default";
        bool muted = (bool)c.Request("GetInputMute", new Dictionary<string, object> { { "inputName", "Mic/Aux" } })["inputMuted"];
        Log.Write("micdebug: device " + dev + ", muted in OBS: " + muted);
        using (var win = new MicLevel(dev))
        {
            var end = DateTime.Now.AddSeconds(10); var sec = DateTime.Now.AddSeconds(1); float wMax = 0, oMax = 0; int n = 0;
            while (DateTime.Now < end)
            {
                var msg = c.NextMessage(3000); if (msg == null) { Log.Write("micdebug: lost OBS"); return; }
                if (Convert.ToInt32(msg["op"]) != 5) continue;
                var ev = (Dictionary<string, object>)msg["d"];
                if ((string)ev["eventType"] != "InputVolumeMeters") continue;
                n++; wMax = Math.Max(wMax, win.Peak());
                foreach (Dictionary<string, object> inp in (System.Collections.ArrayList)((Dictionary<string, object>)ev["eventData"])["inputs"])
                    if ((string)inp["inputName"] == "Mic/Aux")
                        foreach (System.Collections.ArrayList ch in (System.Collections.ArrayList)inp["inputLevelsMul"]) oMax = Math.Max(oMax, Convert.ToSingle(ch[2]));
                if (DateTime.Now >= sec)
                {
                    Log.Write(string.Format("micdebug: windows {0,6:F1} dB   obs {1,6:F1} dB   ({2} meter events)", 20 * Math.Log10(Math.Max(wMax, 1e-6)), 20 * Math.Log10(Math.Max(oMax, 1e-6)), n));
                    wMax = 0; oMax = 0; n = 0; sec = DateTime.Now.AddSeconds(1);
                }
            }
        }
        c.Dispose();
    }

    // Self-test: popup must not take focus; a fullscreen window must be detected.
    static void PopupTest()
    {
        Application.EnableVisualStyles();
        IntPtr before = GetForegroundWindow();
        Log.Write("popuptest: fullscreen now = " + Fullscreen.Active());
        var p = new Popup("Test popup", "This should not take focus. It fades out by itself.", Color.FromArgb(59, 130, 246));
        p.Run(delegate { });
        var t0 = DateTime.Now;
        while ((DateTime.Now - t0).TotalSeconds < 1.5) { Application.DoEvents(); Thread.Sleep(15); }
        Log.Write("popuptest: focus kept = " + (GetForegroundWindow() == before));
        using (var bmp = new Bitmap(p.Width, p.Height)) using (var g = Graphics.FromImage(bmp))
        { g.CopyFromScreen(p.Location, Point.Empty, p.Size); bmp.Save(Path.Combine(Path.GetTempPath(), "ga_popup.png")); }
        while (!p.IsDisposed && (DateTime.Now - t0).TotalSeconds < 8) { Application.DoEvents(); Thread.Sleep(15); }

        var fs = new Form { FormBorderStyle = FormBorderStyle.None, BackColor = Color.Black, StartPosition = FormStartPosition.Manual,
                            Bounds = Screen.PrimaryScreen.Bounds, TopMost = true };
        fs.Show(); fs.Activate();
        t0 = DateTime.Now;
        while ((DateTime.Now - t0).TotalSeconds < 1.5) { Application.DoEvents(); Thread.Sleep(15); }
        Log.Write("popuptest: fullscreen window detected = " + Fullscreen.Active());
        fs.Close();
    }
}

// ---------------------------------------------------------------- settings
class Config
{
    public string Hotkey = "ctrl+alt+p";
    public bool AutoPolling = true;
    public int GameRate = Pulsar.R4000, IdleRate = Pulsar.R1000;
    public int StartupDelay = 15, PollSeconds = 5, BatteryWarn = 20, GameSettleSeconds = 20, GameReadySeconds = 10, GameReadyMaxSeconds = 120;
    public double ChimeVolume = 0.25, ClipVolume = 0.35;
    public bool ClipSound = true, SceneSwitching = true, SceneSound = true, MicCheck = true;
    public string MicInput = "Mic/Aux";
    public string GameScene = "Scene", DesktopScene = "Desktop", DesktopAudio = "Desktop Audio";
    public string GameCapture = "Game Capture";   // OBS game capture source pointed at the game window in front ("" = leave it alone)
    public string ClipFolder = "", ClipPrefix = "Replay";
    public string ObsTask = "GamingAutomation - OBS", ObsProcess = "obs64";
    public string ExitLagTask = "", ExitLagProcess = "ExitLag";
    public string ExitLagRestartKey = "";   // empty = read it from ExitLag's own settings
    public string ExitLagDb = Environment.ExpandEnvironmentVariables(@"%LOCALAPPDATA%\ExitLag\storage.db");
    public List<string> GameFolders = new List<string>(), IgnoreFolders = new List<string>(), GameProcesses = new List<string>();
    public string IgnorePattern = "crash|report|eac|easyanticheat|beservice|battleye|setup|redist|prereq|bootstrap|launcher|helper|updater|unins";

    public static string PathOf() { return Path.Combine(Program.Dir, "GamingAutomation.ini"); }

    public static void Save(string key, bool value) { Save(key, value ? "true" : "false"); }

    // Writes key=value into the settings file: replaces the existing (uncommented) line, or appends one.
    // Comments, order and line endings are kept.
    public static void Save(string key, string value)
    {
        try
        {
            string text = File.Exists(PathOf()) ? File.ReadAllText(PathOf()) : "";
            string nl = text.Contains("\r\n") ? "\r\n" : "\n";
            var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
            int i = lines.FindIndex(l =>
            {
                string t = l.Trim(); int eq = t.IndexOf('=');
                return eq > 0 && !t.StartsWith(";") && !t.StartsWith("#") && string.Equals(t.Substring(0, eq).Trim(), key, StringComparison.OrdinalIgnoreCase);
            });
            if (i >= 0) lines[i] = key + "=" + value;
            else
            {
                if (lines.Count > 0 && lines[lines.Count - 1] == "") lines.Insert(lines.Count - 1, key + "=" + value);
                else lines.Add(key + "=" + value);
            }
            File.WriteAllText(PathOf(), string.Join(nl, lines));
            Log.Write("settings: saved " + key + "=" + value);
        }
        catch (Exception ex) { Log.Write("settings: couldn't save " + key + " (" + ex.Message + ")"); }
    }

    public static Config Load()
    {
        var c = new Config();
        if (!File.Exists(PathOf())) return c;
        foreach (var raw in File.ReadAllLines(PathOf()))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith(";") || line.StartsWith("#")) continue;
            int eq = line.IndexOf('='); if (eq < 0) continue;
            string k = line.Substring(0, eq).Trim().ToLowerInvariant(), v = Environment.ExpandEnvironmentVariables(line.Substring(eq + 1).Trim());
            switch (k)
            {
                case "hotkey": c.Hotkey = v; break;
                case "autopolling": c.AutoPolling = v.ToLowerInvariant() == "true"; break;
                case "gamerate": c.GameRate = Pulsar.CodeFor(v, c.GameRate); break;
                case "idlerate": c.IdleRate = Pulsar.CodeFor(v, c.IdleRate); break;
                case "startupdelayseconds": int.TryParse(v, out c.StartupDelay); break;
                case "gamesettleseconds": int.TryParse(v, out c.GameSettleSeconds); break;
                case "gamereadyseconds": int.TryParse(v, out c.GameReadySeconds); break;
                case "gamereadymaxseconds": int.TryParse(v, out c.GameReadyMaxSeconds); break;
                case "pollseconds": int.TryParse(v, out c.PollSeconds); if (c.PollSeconds < 1) c.PollSeconds = 1; break;
                case "batterywarnpercent": int.TryParse(v, out c.BatteryWarn); break;
                case "chimevolume": double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out c.ChimeVolume); break;
                case "clipsound": c.ClipSound = v.ToLowerInvariant() == "true"; break;
                case "sceneswitching": c.SceneSwitching = v.ToLowerInvariant() == "true"; break;
                case "scenesound": c.SceneSound = v.ToLowerInvariant() == "true"; break;
                case "miccheck": c.MicCheck = v.ToLowerInvariant() == "true"; break;
                case "micinput": c.MicInput = v; break;
                case "gamescene": c.GameScene = v; break;
                case "desktopscene": c.DesktopScene = v; break;
                case "desktopaudio": c.DesktopAudio = v; break;
                case "gamecapture": c.GameCapture = v; break;
                case "clipvolume": double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out c.ClipVolume); break;
                case "clipfolder": c.ClipFolder = v; break;
                case "clipprefix": c.ClipPrefix = v; break;
                case "obstask": c.ObsTask = v; break;
                case "obsprocess": c.ObsProcess = v; break;
                case "exitlagtask": c.ExitLagTask = v; break;
                case "exitlagprocess": c.ExitLagProcess = v; break;
                case "exitlagrestartkey": c.ExitLagRestartKey = v; break;
                case "exitlagdb": c.ExitLagDb = v; break;
                case "gamefolder": c.GameFolders.Add(v.TrimEnd('\\') + "\\"); break;
                case "ignorefolder": c.IgnoreFolders.Add(v.TrimEnd('\\') + "\\"); break;
                case "gameprocess": c.GameProcesses.Add(v.Replace(".exe", "")); break;
                case "ignorepattern": c.IgnorePattern = v; break;
            }
        }
        return c;
    }
}

static class Log
{
    static readonly object gate = new object();
    public static void Write(string msg)
    {
        lock (gate)
        {
            try
            {
                string p = Path.Combine(Program.Dir, "GamingAutomation.log");
                // Write-through + flush: each line reaches the disk immediately, so it survives a system freeze.
                var bytes = Encoding.UTF8.GetBytes(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + msg + Environment.NewLine);
                using (var fs = new FileStream(p, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 4096, FileOptions.WriteThrough))
                { fs.Write(bytes, 0, bytes.Length); fs.Flush(true); }
                var fi = new FileInfo(p);
                if (fi.Length > 512 * 1024) { var keep = File.ReadAllLines(p).Reverse().Take(1000).Reverse().ToArray(); File.WriteAllLines(p, keep); }
            }
            catch { }
        }
    }
}

// ---------------------------------------------------------------- tray app
class TrayApp : ApplicationContext
{
    Config cfg;
    readonly NotifyIcon tray = new NotifyIcon();
    readonly SynchronizationContext ui;
    readonly HotkeyWindow hotkeyWin;
    readonly BlockingCollection<Action> deviceQueue = new BlockingCollection<Action>();
    ToolStripMenuItem miGame, miMouse, miBattery, miExitLag, miObs, miMic, miAuto, miGameRate, miHotkey, miExitLagRestart;
    ClipWatcher clips;

    // state (written by worker threads, read by UI)
    volatile int knownRate = -1;          // last rate read from the mouse
    volatile int wantedRate = -1;         // rate we are trying to reach (-1 = none pending)
    volatile bool deviceBusy;
    int manualBusy;                       // 1 while a hotkey/menu change is running
    volatile int battery = -1;            // percent, -1 unknown
    volatile bool charging;
    int warnedLevel = 101;                // lowest battery level we've already warned about
    volatile string gameName = null;      // null = no game
    long gameSinceTicks;                  // when the current game was detected
    volatile bool gamePollingPending;     // game-rate switch waiting for the game to settle
    volatile bool firstScanDone;          // the watcher has checked for running games at least once
    volatile bool gameReady;              // the current game has finished starting up (see UpdateGameReady)
    double GameSeconds() { return gameName == null ? 0 : (DateTime.Now - new DateTime(Interlocked.Read(ref gameSinceTicks))).TotalSeconds; }
    volatile int exitLagState = 0;        // 0 unknown, 1 signed in, 2 not signed in, 3 not running
    Icon currentIcon;

    public TrayApp()
    {
        ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        cfg = Config.Load();
        BuildMenu();
        tray.Visible = true;
        Sound.Volume = cfg.ChimeVolume;
        // Double-click just opens the menu (it used to toggle polling, which was too easy to hit by accident).
        tray.MouseDoubleClick += delegate
        {
            var mi = typeof(NotifyIcon).GetMethod("ShowContextMenu", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            if (mi != null) mi.Invoke(tray, null);
        };
        Redraw();

        hotkeyWin = new HotkeyWindow();
        if (!hotkeyWin.Register(cfg.Hotkey, delegate { Manual(-1); })) { Log.Write("could not register hotkey " + cfg.Hotkey); NotifyImportant("hotkey", "Hotkey unavailable", cfg.Hotkey + " is taken by another app. Change Hotkey= in the settings.", Warn, null); }

        if (string.IsNullOrEmpty(cfg.ExitLagTask))   // ExitLag names its autostart task after your Windows account
            ThreadPool.QueueUserWorkItem(_ => { cfg.ExitLagTask = Tasks.FindByPrefix("exitlag-") ?? ""; Log.Write("ExitLag task: " + (cfg.ExitLagTask.Length > 0 ? "found" : "not found")); });
        Sound.ClipVolume = cfg.ClipVolume;
        Microsoft.Win32.SystemEvents.SessionEnding += delegate { sessionEnding = true; };   // OBS closing at shutdown isn't a crash
        if (cfg.ClipSound) clips = new ClipWatcher(cfg.ClipFolder, cfg.ClipPrefix);

        new Thread(DeviceLoop) { IsBackground = true, Name = "device" }.Start();
        new Thread(WatchLoop) { IsBackground = true, Name = "watch" }.Start();
        new Thread(SceneLoop) { IsBackground = true, Name = "scenes" }.Start();
        new Thread(MicLoop) { IsBackground = true, Name = "mic" }.Start();
        new Thread(ExitLagKeyLoop) { IsBackground = true, Name = "exitlagkey" }.Start();
        Log.Write("started (hotkey " + cfg.Hotkey + ", auto polling " + cfg.AutoPolling + ")");
    }

    void BuildMenu()
    {
        var m = new ContextMenuStrip();
        miGame = new ToolStripMenuItem("Game: none") { Enabled = false };
        miMouse = new ToolStripMenuItem("Mouse: reading...") { Enabled = false };
        miExitLag = new ToolStripMenuItem("ExitLag: checking...") { Enabled = false };
        miBattery = new ToolStripMenuItem("Battery: reading...") { Enabled = false };
        miObs = new ToolStripMenuItem("OBS: connecting...") { Enabled = false };
        miMic = new ToolStripMenuItem("Mic: not checked yet") { Enabled = false };
        m.Items.Add(miGame); m.Items.Add(miMouse); m.Items.Add(miBattery); m.Items.Add(miExitLag); m.Items.Add(miObs); m.Items.Add(miMic);
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add("Set mouse to 4000 Hz", null, delegate { Manual(Pulsar.R4000); });
        m.Items.Add("Set mouse to 2000 Hz", null, delegate { Manual(Pulsar.R2000); });
        m.Items.Add("Set mouse to 1000 Hz", null, delegate { Manual(Pulsar.R1000); });
        miHotkey = new ToolStripMenuItem("Toggle hotkey: " + cfg.Hotkey) { Enabled = false };
        m.Items.Add(miHotkey);
        // Check marks are saved to the settings file, so they survive a restart.
        miAuto = new ToolStripMenuItem("Switch polling rate when a game starts") { Checked = cfg.AutoPolling, CheckOnClick = true };
        miAuto.CheckedChanged += delegate { cfg.AutoPolling = miAuto.Checked; Log.Write("auto polling " + cfg.AutoPolling); Config.Save("AutoPolling", cfg.AutoPolling); };
        m.Items.Add(miAuto);
        miGameRate = new ToolStripMenuItem(GameRateText());
        foreach (int code in new[] { Pulsar.R2000, Pulsar.R4000 })
        {
            var item = new ToolStripMenuItem(Pulsar.Describe(code)) { Checked = cfg.GameRate == code, Tag = code };
            item.Click += delegate { SetGameRate((int)item.Tag); };
            miGameRate.DropDownItems.Add(item);
        }
        m.Items.Add(miGameRate);
        var miScenes = new ToolStripMenuItem("Auto switch OBS scenes (game / desktop)") { Checked = cfg.SceneSwitching, CheckOnClick = true };
        miScenes.CheckedChanged += delegate { cfg.SceneSwitching = miScenes.Checked; Log.Write("scene switching " + cfg.SceneSwitching); Config.Save("SceneSwitching", cfg.SceneSwitching); };
        m.Items.Add(miScenes);
        var miMicCheck = new ToolStripMenuItem("Watch for OBS not hearing my mic") { Checked = cfg.MicCheck, CheckOnClick = true };
        miMicCheck.CheckedChanged += delegate { cfg.MicCheck = miMicCheck.Checked; micBroken = false; Log.Write("mic check " + cfg.MicCheck); Config.Save("MicCheck", cfg.MicCheck); };
        m.Items.Add(miMicCheck);
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add("Start OBS", null, delegate { ThreadPool.QueueUserWorkItem(_ => StartObs()); });
        m.Items.Add("Restart OBS", null, delegate { RestartObs("from the tray menu"); });
        m.Items.Add("Check ExitLag login now", null, delegate { ThreadPool.QueueUserWorkItem(_ => CheckExitLag(true)); });
        miExitLagRestart = new ToolStripMenuItem("Restart ExitLag routes", null, delegate { RestartExitLagRoutes(); });
        m.Items.Add(miExitLagRestart);
        m.Items.Add("Open settings file", null, delegate { OpenFile(Config.PathOf()); });
        m.Items.Add("Open log", null, delegate { OpenFile(Path.Combine(Program.Dir, "GamingAutomation.log")); });
        m.Items.Add("Restart (reload settings)", null, delegate { Process.Start(Application.ExecutablePath); ExitApp(); });
        m.Items.Add("Exit", null, delegate { ExitApp(); });
        m.Opening += delegate { Enqueue(delegate { Refresh(); }); };
        tray.ContextMenuStrip = m;
    }

    static void OpenFile(string p) { try { Process.Start("notepad.exe", "\"" + p + "\""); } catch { } }

    void ExitApp()
    {
        tray.Visible = false;
        hotkeyWin.Dispose();
        Application.Exit();
    }

    // ---- popups. Never shown while something fullscreen is in front (a game): small messages are
    // skipped, important ones wait until you're back on the desktop and are dropped if no longer true.
    static readonly Color Info = Color.FromArgb(59, 130, 246), Warn = Color.FromArgb(245, 158, 11), Bad = Color.FromArgb(239, 68, 68);
    class Msg { public string Key, Title, Text; public Color Accent; public Func<bool> StillTrue; }
    readonly Dictionary<string, Msg> pending = new Dictionary<string, Msg>();   // important, waiting for desktop
    readonly Queue<Msg> showQueue = new Queue<Msg>();                            // UI thread only
    bool popupShowing;

    void Notify(string title, string text, Color accent)
    {
        ui.Post(_ =>
        {
            if (Fullscreen.Active()) { Log.Write("popup skipped (fullscreen): " + title); return; }
            Enqueue(new Msg { Title = title, Text = text, Accent = accent });
        }, null);
    }

    void NotifyImportant(string key, string title, string text, Color accent, Func<bool> stillTrue)
    {
        lock (pending) pending[key] = new Msg { Key = key, Title = title, Text = text, Accent = accent, StillTrue = stillTrue };
        ui.Post(_ => FlushPending(), null);
    }

    bool HasPending() { lock (pending) return pending.Count > 0; }

    void FlushPending()   // UI thread
    {
        if (Fullscreen.Active()) return;
        List<Msg> items;
        lock (pending) { items = pending.Values.ToList(); pending.Clear(); }
        foreach (var m in items) Enqueue(m);
    }

    void Enqueue(Msg m) { showQueue.Enqueue(m); if (!popupShowing) NextPopup(); }

    void NextPopup()   // UI thread
    {
        popupShowing = false;
        while (showQueue.Count > 0)
        {
            var m = showQueue.Dequeue();
            if (m.StillTrue != null && !m.StillTrue()) continue;
            if (Fullscreen.Active())
            {
                if (m.Key != null) lock (pending) if (!pending.ContainsKey(m.Key)) pending[m.Key] = m;   // try again later
                continue;
            }
            popupShowing = true;
            var p = new Popup(m.Title, m.Text, m.Accent);
            p.Run(delegate { ui.Post(__ => NextPopup(), null); });
            return;
        }
    }

    // ---- icon / menu text
    void Redraw()
    {
        ui.Post(_ =>
        {
            string rate = knownRate == Pulsar.R8000 ? "8K" : knownRate == Pulsar.R4000 ? "4K" : knownRate == Pulsar.R2000 ? "2K"
                        : knownRate == Pulsar.R1000 ? "1K" : knownRate < 0 ? "?" : "~";
            bool gaming = gameName != null;
            var old = currentIcon;
            bool lowBatt = battery >= 0 && !charging && battery <= cfg.BatteryWarn;
            currentIcon = MakeIcon(rate, gaming, exitLagState == 2, lowBatt);
            tray.Icon = currentIcon;
            if (old != null) { DestroyIcon(old.Handle); old.Dispose(); }
            string batt = battery < 0 ? "?" : battery + "%" + (charging ? "+" : "");
            // Windows limits tray tooltips to 63 characters.
            string tip = "Mouse " + Pulsar.Describe(knownRate) + (wantedRate >= 0 && wantedRate != knownRate ? "*" : "") + ", batt " + batt
                       + "\nExitLag: " + ExitLagText() + "\nGame: " + (gameName ?? "none");
            tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
            miGame.Text = "Game: " + (gameName ?? "none");
            miMouse.Text = "Mouse: " + Pulsar.Describe(knownRate) + (wantedRate >= 0 && wantedRate != knownRate ? "  (switching when mouse wakes)" : "");
            miBattery.Text = "Battery: " + (battery < 0 ? "unknown" : battery + "%" + (charging ? " (charging)" : lowBatt ? "  - plug it in!" : ""));
            miExitLag.Text = "ExitLag: " + ExitLagText();
            miObs.Text = "OBS: " + (cfg.SceneSwitching ? obsStatus : "scene switching off");
            miMic.Text = "Mic: " + micStatus;
            miExitLagRestart.Text = "Restart ExitLag routes" + (string.IsNullOrEmpty(exitLagKey) ? "  (set a shortcut in ExitLag first)" : "   (" + exitLagKey.ToUpperInvariant() + ")");
        }, null);
    }

    string ExitLagText()
    {
        switch (exitLagState) { case 1: return "signed in"; case 2: return "NOT signed in"; case 3: return "not running"; default: return "unknown"; }
    }

    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

    static Icon MakeIcon(string text, bool gaming, bool warn, bool lowBattery)
    {
        using (var bmp = new Bitmap(32, 32))
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            var bg = gaming ? Color.FromArgb(22, 163, 74) : Color.FromArgb(55, 65, 81);
            using (var path = Rounded(new Rectangle(0, 0, 31, 31), 7))
            using (var b = new SolidBrush(bg)) g.FillPath(b, path);
            using (var f = new Font("Segoe UI", text.Length > 1 ? 15f : 18f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString(text, f, Brushes.White, new RectangleF(0, 1, 32, 32), sf);
            if (warn) using (var r = new SolidBrush(Color.FromArgb(239, 68, 68))) g.FillEllipse(r, 20, 0, 12, 12);
            if (lowBattery) using (var o = new SolidBrush(Color.FromArgb(249, 115, 22))) g.FillRectangle(o, 3, 27, 26, 5);   // orange bar = low battery
            return Icon.FromHandle(bmp.GetHicon());
        }
    }

    static GraphicsPath Rounded(Rectangle r, int rad)
    {
        var p = new GraphicsPath(); int d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure(); return p;
    }

    // ---- device work (one thread so HID access is never concurrent)
    void Enqueue(Action a) { deviceQueue.Add(a); }

    void DeviceLoop()
    {
        Refresh();
        foreach (var a in deviceQueue.GetConsumingEnumerable())
        {
            deviceBusy = true;
            try { a(); } catch (Exception ex) { Log.Write("device error: " + ex.Message); }
            deviceBusy = false;
        }
    }

    // Reads rate + battery (one quick attempt each; a sleeping mouse just leaves the old values).
    void Refresh()
    {
        int r = Pulsar.Get(1);
        if (r >= 0) knownRate = r;
        var b = Pulsar.Battery();
        if (b != null) { battery = b[0]; charging = b[1] != 0; CheckBattery(); }
        Redraw();
    }

    void CheckBattery()
    {
        if (charging || battery < 0) { warnedLevel = 101; return; }
        if (battery > cfg.BatteryWarn + 5) warnedLevel = 101;   // recharged: arm the warnings again
        int level = battery <= cfg.BatteryWarn / 2 ? cfg.BatteryWarn / 2 : battery <= cfg.BatteryWarn ? cfg.BatteryWarn : 101;
        if (level < warnedLevel)
        {
            warnedLevel = level;
            Log.Write("battery low: " + battery + "%");
            NotifyImportant("battery", "Mouse battery " + battery + "%", "Plug in your Pulsar mouse soon.", Warn,
                            () => !charging && battery >= 0 && battery <= cfg.BatteryWarn);
            Sound.Alert();
        }
    }

    // Hotkey / double-click / menu. Runs at most one at a time: presses while one is running are dropped.
    // If the mouse is asleep the action is cancelled (nothing is sent, nothing is retried later).
    string GameRateText() { return "Game polling rate: " + Pulsar.Describe(cfg.GameRate); }

    // Tray menu > Game polling rate. Saved to the settings file. If a game is already running with the automatic
    // rate applied, the mouse switches right away; otherwise it's used at the next game start (and by the hotkey).
    void SetGameRate(int code)
    {
        foreach (ToolStripMenuItem item in miGameRate.DropDownItems) item.Checked = (int)item.Tag == code;
        if (cfg.GameRate == code) return;
        cfg.GameRate = code;
        miGameRate.Text = GameRateText();
        Log.Write("game polling rate " + Pulsar.Describe(code));
        Config.Save("GameRate", Pulsar.Describe(code).Replace(" Hz", ""));
        if (cfg.AutoPolling && gameName != null && !gamePollingPending) Enqueue(delegate { Auto(cfg.GameRate); });
    }

    void Manual(int target)   // target -1 = toggle
    {
        if (Interlocked.CompareExchange(ref manualBusy, 1, 0) != 0) return;
        Enqueue(delegate
        {
            try
            {
                wantedRate = -1;   // a manual choice overrides any pending automatic change
                int before = knownRate;
                int after = target < 0 ? Pulsar.Toggle(cfg.GameRate) : Pulsar.Set(target);
                if (after == Pulsar.ASLEEP)
                {
                    Log.Write("manual polling change cancelled: mouse asleep");
                    Sound.Nope();
                    Notify("Mouse is asleep", "Nothing changed. Move the mouse, then try again.", Info);
                }
                else if (after < 0) { Log.Write("manual polling change not confirmed"); Sound.Nope(); }
                else
                {
                    knownRate = after;
                    if (before != after) Log.Write("polling " + Pulsar.Describe(before) + " -> " + Pulsar.Describe(after) + " (manual)");
                    if (after == cfg.IdleRate) Sound.Down(); else Sound.Up();
                }
                Redraw();
            }
            finally { Interlocked.Exchange(ref manualBusy, 0); }
        });
    }

    // Automatic change (game start/close). If the mouse is asleep, wantedRate stays set and the watcher
    // tries once per tick until it works. Setting a fixed target is idempotent, so nothing piles up.
    int lastAutoLogTarget = -1; DateTime lastAutoLogAt = DateTime.MinValue;

    void Auto(int target)
    {
        wantedRate = target; Redraw();
        int before = knownRate;
        // Breadcrumb before touching the device: first attempt, then at most once a minute while retrying.
        if (target != lastAutoLogTarget || (DateTime.Now - lastAutoLogAt).TotalSeconds >= 60)
        { Log.Write("auto: setting mouse to " + Pulsar.Describe(target) + "..."); lastAutoLogTarget = target; lastAutoLogAt = DateTime.Now; }
        int after = Pulsar.Set(target);
        if (wantedRate != target) return;   // user changed it manually in the meantime
        if (after >= 0) knownRate = after;
        if (after == target)
        {
            wantedRate = -1;
            if (before != after) Log.Write("polling " + Pulsar.Describe(before) + " -> " + Pulsar.Describe(after) + " (auto)");
        }
        Redraw();
    }

    // ---- watcher
    void WatchLoop()
    {
        // Games are checked right away (so a restart mid-game doesn't flip OBS to the desktop scene);
        // only launching OBS waits StartupDelay after login.
        Log.Write("OBS starts in " + cfg.StartupDelay + "s if it isn't running");
        DateTime obsStartAt = DateTime.Now.AddSeconds(Math.Max(0, cfg.StartupDelay)); bool obsStarted = false;
        DateTime nextExitLagCheck = DateTime.Now.AddMinutes(5), nextRefresh = DateTime.Now.AddSeconds(30);
        string last = null;
        while (true)
        {
            try
            {
                if (!obsStarted && DateTime.Now >= obsStartAt)
                {
                    obsStarted = true;
                    if (Running(cfg.ObsProcess)) CheckRunningObsEncoder(); else StartObs();
                    CheckExitLag(false);
                }
                if (obsStarted) WatchObsCrash();
                string game = Games.FindRunning(cfg);
                if (game != null && last == null)
                {
                    Log.Write("game detected: " + game + " (mouse change in " + cfg.GameSettleSeconds + " s, once it has settled)");
                    gameSinceTicks = DateTime.Now.Ticks;
                    gameReady = false;
                    gameName = game; Redraw();
                    StartObs();
                    StartExitLag();
                    ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(Math.Max(4, cfg.GameSettleSeconds) * 1000); CheckExitLag(true); });
                    gamePollingPending = cfg.AutoPolling;
                }
                else if (game == null && last != null)
                {
                    Log.Write("game closed: " + last);
                    gameName = null; gamePollingPending = false; gameReady = false; Redraw();
                    if (cfg.AutoPolling) Enqueue(delegate { Auto(cfg.IdleRate); });
                }
                // Leave the mouse alone while a game (and its anti-cheat) starts up; switch once it has settled.
                if (gamePollingPending && gameName != null && GameSeconds() >= cfg.GameSettleSeconds)
                {
                    gamePollingPending = false;
                    Enqueue(delegate { Auto(cfg.GameRate); });
                }
                else if (game != null && game != last) { gameName = game; Redraw(); }
                last = game;
                firstScanDone = true;

                // retry a pending rate change (mouse was asleep)
                if (wantedRate >= 0 && !deviceBusy && deviceQueue.Count == 0) { int w = wantedRate; Enqueue(delegate { if (wantedRate == w) Auto(w); }); }
                if (DateTime.Now > nextRefresh && !deviceBusy && deviceQueue.Count == 0) { Enqueue(Refresh); nextRefresh = DateTime.Now.AddSeconds(30); }
                if (DateTime.Now > nextExitLagCheck) { CheckExitLag(false); nextExitLagCheck = DateTime.Now.AddMinutes(5); }
                if (HasPending()) ui.Post(_ => FlushPending(), null);   // show waiting popups once you're back on the desktop
            }
            catch (Exception ex) { Log.Write("watch error: " + ex.Message); }
            Thread.Sleep(cfg.PollSeconds * 1000);
        }
    }

    bool Running(string name) { var ps = Process.GetProcessesByName(name); foreach (var p in ps) p.Dispose(); return ps.Length > 0; }

    // Listing processes is relatively costly; the fast loops only need to know about OBS every 2 s.
    DateTime obsCheckedAt = DateTime.MinValue; volatile bool obsRunningCached;
    bool ObsRunning()
    {
        if ((DateTime.Now - obsCheckedAt).TotalSeconds >= 2) { obsRunningCached = Running(cfg.ObsProcess); obsCheckedAt = DateTime.Now; }
        return obsRunningCached;
    }

    // ---- OBS scene switching: game scene while a game window is in front, desktop scene otherwise.
    readonly ObsClient obs = new ObsClient();
    volatile string obsStatus = "not connected";

    void SceneLoop()
    {
        string applied = null, want = null; DateTime wantSince = DateTime.Now, nextConnect = DateTime.MinValue, nextPing = DateTime.Now;
        while (true)
        {
            Thread.Sleep(500);
            try
            {
                if (!firstScanDone) continue;   // don't pick a scene before we know whether a game is running
                IntPtr front = IntPtr.Zero;
                bool inFront = gameName != null && Games.GameInFront(cfg, out front);
                UpdateGameReady(inFront);
                if (!cfg.SceneSwitching) { applied = null; continue; }
                // Game scene as soon as a game is detected (screen capture off before the game sets up its display),
                // and until the game is ready. After that: game scene only while the game window is in front.
                string w = gameName != null && (!gameReady || inFront) ? "game" : "desktop";
                if (w != want) { want = w; wantSince = DateTime.Now; }
                // Going to the game scene happens immediately; going back to the desktop needs 1.5 s (no flicker on alt-tab).
                bool stable = want == "game" || (DateTime.Now - wantSince).TotalSeconds >= 1.5;

                if (!ObsRunning()) { if (obs.Connected) obs.Dispose(); applied = null; SetObsStatus("OBS not running"); continue; }
                if (!obs.Connected)
                {
                    applied = null;
                    if (DateTime.Now < nextConnect) continue;
                    string err;
                    if (!obs.Connect(out err)) { SetObsStatus("not connected (" + err + ")"); nextConnect = DateTime.Now.AddSeconds(10); continue; }
                    Log.Write("OBS: connected");
                    capturedWindow = IntPtr.Zero;
                    EnsureDesktopScene();
                    nextPing = DateTime.Now.AddSeconds(10);
                }
                if (DateTime.Now > nextPing) { obs.Request("GetVersion"); nextPing = DateTime.Now.AddSeconds(10); }   // notices OBS closing
                if (gameName == null) capturedWindow = IntPtr.Zero;
                else if (inFront && front != capturedWindow) { capturedWindow = front; PointGameCaptureAt(front); }
                if (stable && want != applied)
                {
                    ApplyScene(want);
                    if (cfg.SceneSound && applied != null)   // not on first connect
                    {
                        if (want == "game" && applied == "desktop") Sound.ToGame();
                        else if (want == "desktop" && applied == "game") Sound.ToDesktop();
                    }
                    applied = want;
                }
            }
            catch (Exception ex) { Log.Write("OBS: " + ex.Message); obs.Dispose(); applied = null; nextConnect = DateTime.Now.AddSeconds(5); SetObsStatus("not connected"); }
        }
    }

    // OBS's "Capture any fullscreen application" mode only hooks games OBS itself sees as fullscreen, which misses
    // borderless-fullscreen games (Deadlock) on launch and after alt-tab. Once a game's window is in front we know
    // exactly which window it is, so the game capture is switched to "capture specific window" for that game's exe
    // (works for borderless and exclusive fullscreen alike). Left alone if it already targets that exe.
    IntPtr capturedWindow;
    void PointGameCaptureAt(IntPtr window)
    {
        if (string.IsNullOrEmpty(cfg.GameCapture)) return;
        string exe, spec = Games.ObsWindowSpec(window, out exe);
        if (spec == null) return;
        try
        {
            var cur = (Dictionary<string, object>)obs.Request("GetInputSettings", new Dictionary<string, object> { { "inputName", cfg.GameCapture } })["inputSettings"];
            object mode, win;
            if (cur.TryGetValue("capture_mode", out mode) && (mode as string) == "window" && cur.TryGetValue("window", out win)
                && ((win as string) ?? "").EndsWith(":" + spec.Substring(spec.LastIndexOf(':') + 1), StringComparison.OrdinalIgnoreCase)) return;
            obs.Request("SetInputSettings", new Dictionary<string, object> { { "inputName", cfg.GameCapture }, { "inputSettings",
                new Dictionary<string, object> { { "capture_mode", "window" }, { "window", spec }, { "priority", 2 } } } });   // 2 = match by exe
            Log.Write("OBS: " + cfg.GameCapture + " now captures " + exe);
        }
        catch (Exception ex) { Log.Write("OBS: couldn't point '" + cfg.GameCapture + "' at " + exe + " (" + ex.Message + ")"); }
    }

    void SetObsStatus(string s) { if (s != obsStatus) { obsStatus = s; Redraw(); } }

    // A game is "ready" once its window has been in front for GameReadySeconds without a break (it has finished
    // starting up and set up its display), or as a backstop GameReadyMaxSeconds after it was detected.
    DateTime? inFrontSince;
    void UpdateGameReady(bool inFront)
    {
        if (gameName == null || gameReady) { inFrontSince = null; return; }
        if (inFront) { if (inFrontSince == null) inFrontSince = DateTime.Now; } else inFrontSince = null;
        bool byFront = inFrontSince != null && (DateTime.Now - inFrontSince.Value).TotalSeconds >= cfg.GameReadySeconds;
        bool byTime = GameSeconds() >= cfg.GameReadyMaxSeconds;
        if (byFront || byTime)
        {
            gameReady = true; inFrontSince = null;
            Log.Write("game ready (" + (byFront ? "in front " + cfg.GameReadySeconds + " s" : "running " + cfg.GameReadyMaxSeconds + " s") + "): alt-tab switching + mic check on");
        }
    }

    // ---- mic watchdog: Windows hears the mic (even room noise) but OBS's mic meter is at absolute zero -> OBS's mic is stuck.
    // Fix = what you do by hand: switch the device to Default and back. If it's still stuck, warn.
    // Muted in OBS, muted in Windows or a hardware mute all mean Windows hears nothing, so there's never a warning.
    volatile string micStatus = "not checked yet";
    volatile bool micBroken;

    void SetMicStatus(string s) { if (s != micStatus) { micStatus = s; Log.Write("mic check: " + s); Redraw(); } }

    void MicLoop()
    {
        var meters = new ObsClient();
        MicLevel win = null; string winDevice = null;
        var samples = new Queue<KeyValuePair<float, float>>();   // (windows peak, obs input peak), ~20 per second
        // OBS's "input peak" is measured before filters (noise gate), so a working mic always shows at least its
        // background noise (~-40 dB here). A stuck one shows exactly 0 while Windows still hears that noise floor.
        string device = null; bool muted = false; const double signalAt = 0.0003;   // -70 dB: any live mic is above this
        DateTime nextInfo = DateTime.MinValue, lastFix = DateTime.MinValue, lastAlert = DateTime.MinValue, nextConnect = DateTime.MinValue;
        int fixesSinceHealthy = 0;
        DateTime judgeAfter = DateTime.MinValue;
        while (true)
        {
            try
            {
                // Also paused until a game is ready, so nothing extra is touching audio devices while it starts up.
                if (!cfg.MicCheck || !ObsRunning() || (gameName != null && !gameReady))
                {
                    if (win != null) { win.Dispose(); win = null; winDevice = null; }
                    if (meters.Connected) meters.Dispose();
                    SetMicStatus(!cfg.MicCheck ? "check off" : !ObsRunning() ? "OBS not running" : "paused while the game starts");
                    Thread.Sleep(2000); continue;
                }
                if (!meters.Connected)
                {
                    if (DateTime.Now < nextConnect) { Thread.Sleep(1000); continue; }
                    string err;
                    if (!meters.Connect(out err, 1 << 16 /*InputVolumeMeters*/)) { nextConnect = DateTime.Now.AddSeconds(10); continue; }
                    nextInfo = DateTime.MinValue; samples.Clear();
                    judgeAfter = DateTime.Now.AddSeconds(30);   // OBS's audio reads silent while it starts up: don't judge yet
                }
                if (DateTime.Now > nextInfo)
                {
                    var s = (Dictionary<string, object>)meters.Request("GetInputSettings", new Dictionary<string, object> { { "inputName", cfg.MicInput } })["inputSettings"];
                    device = s.ContainsKey("device_id") ? s["device_id"] as string : "default";
                    muted = (bool)meters.Request("GetInputMute", new Dictionary<string, object> { { "inputName", cfg.MicInput } })["inputMuted"];
                    nextInfo = DateTime.Now.AddSeconds(30);
                    if (win == null || winDevice != device)
                    {
                        if (win != null) win.Dispose();
                        win = new MicLevel(device); winDevice = device; samples.Clear();
                    }
                }
                var msg = meters.NextMessage(3000);
                if (msg == null) continue;   // connection dropped; reconnects above
                if (Convert.ToInt32(msg["op"]) != 5) continue;
                var ev = (Dictionary<string, object>)msg["d"];
                if ((string)ev["eventType"] != "InputVolumeMeters") continue;

                float obsPeak = 0;
                foreach (Dictionary<string, object> inp in (System.Collections.ArrayList)((Dictionary<string, object>)ev["eventData"])["inputs"])
                    if ((string)inp["inputName"] == cfg.MicInput)
                        foreach (System.Collections.ArrayList ch in (System.Collections.ArrayList)inp["inputLevelsMul"])
                            obsPeak = Math.Max(obsPeak, Convert.ToSingle(ch[2]));   // [magnitude, peak, input peak]
                samples.Enqueue(new KeyValuePair<float, float>(win.Peak(), obsPeak));
                while (samples.Count > 80) samples.Dequeue();   // last ~4 s
                if (samples.Count < 80 || muted) { if (muted) SetMicStatus("muted in OBS"); continue; }
                if (DateTime.Now < judgeAfter) continue;

                int live = samples.Count(x => x.Key >= signalAt);   // Windows hears the mic (even just room noise)
                bool obsHeard = samples.Any(x => x.Value > 0f);       // OBS got anything at all
                if (obsHeard)
                {
                    if (micBroken) { Log.Write("mic: OBS hears the mic again"); }
                    micBroken = false; fixesSinceHealthy = 0; SetMicStatus("OK");
                    continue;
                }
                if (live < 60) continue;   // Windows hears nothing either: mic muted/off on purpose, nothing to fix

                // For ~4 s Windows heard the mic but OBS got absolute silence: OBS's mic is stuck.
                if (fixesSinceHealthy == 0 || (DateTime.Now - lastFix).TotalMinutes > 10)
                {
                    Log.Write("mic: talking but OBS hears nothing - resetting the mic device in OBS");
                    ResetMic(meters, device);
                    fixesSinceHealthy++; lastFix = DateTime.Now; samples.Clear();
                    SetMicStatus("was stuck, reset it");
                }
                else if ((DateTime.Now - lastAlert).TotalMinutes > 10)
                {
                    micBroken = true; lastAlert = DateTime.Now; samples.Clear();
                    Log.Write("mic: still nothing in OBS after the reset - warning");
                    SetMicStatus("OBS NOT hearing your mic");
                    Sound.MicProblem();
                    NotifyImportant("mic", "OBS isn't hearing your mic", "You're talking but OBS gets nothing, even after resetting it. Check Mic/Aux in OBS.", Bad, () => micBroken);
                }
            }
            catch (Exception ex)
            {
                Log.Write("mic check: " + ex.Message);
                if (win != null) { win.Dispose(); win = null; winDevice = null; }
                meters.Dispose(); nextConnect = DateTime.Now.AddSeconds(10);
            }
        }
    }

    // Your manual fix: switch the mic to another device (Default) and back.
    void ResetMic(ObsClient c, string device)
    {
        string other = "default";
        if (device == "default")
        {
            var items = (System.Collections.ArrayList)c.Request("GetInputPropertiesListPropertyItems", new Dictionary<string, object> { { "inputName", cfg.MicInput }, { "propertyName", "device_id" } })["propertyItems"];
            other = items.Cast<Dictionary<string, object>>().Select(i => i["itemValue"] as string).FirstOrDefault(v => !string.IsNullOrEmpty(v) && v != "default");
            if (other == null) return;
        }
        c.Request("SetInputSettings", new Dictionary<string, object> { { "inputName", cfg.MicInput }, { "inputSettings", new Dictionary<string, object> { { "device_id", other } } } });
        Thread.Sleep(1500);
        c.Request("SetInputSettings", new Dictionary<string, object> { { "inputName", cfg.MicInput }, { "inputSettings", new Dictionary<string, object> { { "device_id", device } } } });
    }

    void ApplyScene(string want)
    {
        Log.Write("OBS: switching to " + (want == "game" ? cfg.GameScene : cfg.DesktopScene) + "...");   // breadcrumb
        if (want == "game")
        {
            obs.Request("SetInputMute", new Dictionary<string, object> { { "inputName", cfg.DesktopAudio }, { "inputMuted", true } });
            obs.Request("SetCurrentProgramScene", new Dictionary<string, object> { { "sceneName", cfg.GameScene } });
        }
        else
        {
            obs.Request("SetCurrentProgramScene", new Dictionary<string, object> { { "sceneName", cfg.DesktopScene } });
            obs.Request("SetInputMute", new Dictionary<string, object> { { "inputName", cfg.DesktopAudio }, { "inputMuted", false } });
        }
        Log.Write("OBS: switched to " + (want == "game" ? cfg.GameScene + " (desktop audio muted)" : cfg.DesktopScene + " (desktop audio on)"));
        SetObsStatus(want == "game" ? "game scene" : "desktop scene");
    }

    // Creates the desktop scene with a capture of the primary monitor if it doesn't exist yet, and makes sure the
    // capture uses Windows Graphics Capture (method 2) rather than DXGI desktop duplication, which copes worse
    // with games switching in and out of exclusive fullscreen.
    void EnsureDesktopScene()
    {
        const string input = "Desktop Display";
        var list = obs.Request("GetSceneList");
        var scenes = ((System.Collections.ArrayList)list["scenes"]).Cast<Dictionary<string, object>>().Select(s => (string)s["sceneName"]).ToList();
        if (scenes.Contains(cfg.DesktopScene))
        {
            try
            {
                var cur = (Dictionary<string, object>)obs.Request("GetInputSettings", new Dictionary<string, object> { { "inputName", input } })["inputSettings"];
                if (!cur.ContainsKey("method") || Convert.ToInt32(cur["method"]) != 2)
                {
                    obs.Request("SetInputSettings", new Dictionary<string, object> { { "inputName", input }, { "inputSettings", new Dictionary<string, object> { { "method", 2 } } } });
                    Log.Write("OBS: desktop capture switched to Windows Graphics Capture");
                }
            }
            catch { }   // user renamed/replaced the source: leave it alone
            return;
        }
        Log.Write("OBS: creating scene '" + cfg.DesktopScene + "' with a main-monitor capture");
        obs.Request("CreateScene", new Dictionary<string, object> { { "sceneName", cfg.DesktopScene } });
        try
        {
            obs.Request("CreateInput", new Dictionary<string, object> { { "sceneName", cfg.DesktopScene }, { "inputName", input },
                { "inputKind", "monitor_capture" }, { "inputSettings", new Dictionary<string, object>() }, { "sceneItemEnabled", true } });
        }
        catch { obs.Request("CreateSceneItem", new Dictionary<string, object> { { "sceneName", cfg.DesktopScene }, { "sourceName", input } }); }
        try
        {
            var props = obs.Request("GetInputPropertiesListPropertyItems", new Dictionary<string, object> { { "inputName", input }, { "propertyName", "monitor_id" } });
            var items = ((System.Collections.ArrayList)props["propertyItems"]).Cast<Dictionary<string, object>>().ToList();
            var primary = items.FirstOrDefault(i => ((string)i["itemName"]).IndexOf("primary", StringComparison.OrdinalIgnoreCase) >= 0) ?? items.FirstOrDefault();
            if (primary != null)
            {
                obs.Request("SetInputSettings", new Dictionary<string, object> { { "inputName", input }, { "inputSettings", new Dictionary<string, object> { { "monitor_id", primary["itemValue"] }, { "method", 2 } } } });
                Log.Write("OBS: desktop scene captures " + primary["itemName"]);
            }
        }
        catch (Exception ex) { Log.Write("OBS: couldn't pick the main monitor (" + ex.Message + "), using OBS's default"); }
    }

    void StartObs()
    {
        if (Running(cfg.ObsProcess)) return;
        if (Interlocked.CompareExchange(ref obsStarting, 1, 0) != 0) return;   // a start (with its checks) is already underway
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { StartObsChecked(); }
            catch (Exception ex) { Log.Write("OBS start: " + ex.Message); }
            finally { Interlocked.Exchange(ref obsStarting, 0); }
        });
    }
    int obsStarting;

    // OBS writes %APPDATA%\obs-studio\.sentinel\run_<id> when it starts and deletes it when it closes normally. A file
    // left behind means it crashed (or was killed), and the next start stops at a "run in Safe Mode?" prompt, even
    // with --disable-shutdown-check, so OBS sits there unloaded (often hidden behind a game). Starts go through here
    // with OBS closed, so any marker left is stale: remove it.
    static readonly string ObsSentinelDir = Environment.ExpandEnvironmentVariables(@"%APPDATA%\obs-studio\.sentinel");
    void ClearObsCrashMarkers()
    {
        if (Running(cfg.ObsProcess)) return;
        try
        {
            if (!Directory.Exists(ObsSentinelDir)) return;
            int n = 0;
            foreach (var f in Directory.GetFiles(ObsSentinelDir, "run_*")) { try { File.Delete(f); n++; } catch { } }
            if (n > 0) Log.Write("OBS: cleared " + n + " crash marker" + (n > 1 ? "s" : "") + " (no Safe Mode prompt)");
        }
        catch (Exception ex) { Log.Write("OBS: couldn't clear crash markers (" + ex.Message + ")"); }
    }

    // True if an OBS that started around `since` left its run marker behind (it didn't close normally).
    static bool ObsLeftCrashMarker(DateTime since)
    {
        try
        {
            return Directory.Exists(ObsSentinelDir)
                && new DirectoryInfo(ObsSentinelDir).GetFiles("run_*").Any(f => f.CreationTime >= since.AddSeconds(-30));
        }
        catch { return false; }
    }

    // Restart OBS if it crashes. Quitting OBS normally (tray > Exit) deletes its marker, so that's left alone; so is
    // anything during Windows shutdown/sign-out and our own NVENC restarts. Gives up after 3 crashes in 15 minutes
    // (e.g. a game whose capture keeps crashing it) and says so.
    DateTime obsUpSince = DateTime.MinValue, obsGoneAt = DateTime.MinValue;
    readonly List<DateTime> obsCrashRestarts = new List<DateTime>();
    volatile bool sessionEnding;
    void WatchObsCrash()
    {
        if (Running(cfg.ObsProcess))
        {
            obsGoneAt = DateTime.MinValue;
            if (obsUpSince == DateTime.MinValue)
            {
                obsUpSince = DateTime.Now;
                try { foreach (var p in Process.GetProcessesByName(cfg.ObsProcess)) using (p) if (p.StartTime < obsUpSince) obsUpSince = p.StartTime; } catch { }
            }
            return;
        }
        if (obsUpSince == DateTime.MinValue) return;   // wasn't running
        if (sessionEnding || Volatile.Read(ref obsStarting) != 0) { obsUpSince = DateTime.MinValue; return; }
        if (obsGoneAt == DateTime.MinValue) { obsGoneAt = DateTime.Now; return; }
        if ((DateTime.Now - obsGoneAt).TotalSeconds < 5) return;   // give a Windows shutdown time to announce itself
        DateTime since = obsUpSince; obsUpSince = DateTime.MinValue; obsGoneAt = DateTime.MinValue;
        if (!ObsLeftCrashMarker(since)) { Log.Write("OBS closed"); return; }

        Log.Write("OBS crashed" + (gameName != null ? " (while " + gameName + " was running)" : ""));
        obsCrashRestarts.RemoveAll(t => (DateTime.Now - t).TotalMinutes > 15);
        if (obsCrashRestarts.Count >= 3)
        {
            Log.Write("OBS: crashed " + (obsCrashRestarts.Count + 1) + " times in 15 min - not restarting it again");
            Sound.ExitLagProblem();
            NotifyImportant("obscrash", "OBS keeps crashing", "Clips are NOT being saved. It crashed " + (obsCrashRestarts.Count + 1)
                + " times in 15 minutes, so it wasn't restarted. Start it from the tray menu.", Bad, () => !Running(cfg.ObsProcess));
            return;
        }
        obsCrashRestarts.Add(DateTime.Now);
        Log.Write("OBS: restarting after the crash");
        StartObs();
    }

    // Closes OBS and starts it again with the NVENC check (tray menu, or a running OBS found in the failed state).
    void RestartObs(string why)
    {
        if (Interlocked.CompareExchange(ref obsStarting, 1, 0) != 0) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                Log.Write("OBS: restarting (" + why + ")");
                foreach (var p in Process.GetProcessesByName(cfg.ObsProcess)) { try { p.Kill(); p.WaitForExit(10000); } catch { } finally { p.Dispose(); } }
                Thread.Sleep(3000);
                StartObsChecked();
            }
            catch (Exception ex) { Log.Write("OBS restart: " + ex.Message); }
            finally { Interlocked.Exchange(ref obsStarting, 0); }
        });
    }

    // If OBS is already running (e.g. the app was restarted), check that this OBS session loaded NVENC.
    void CheckRunningObsEncoder()
    {
        if (!Running(cfg.ObsProcess)) return;
        try
        {
            var log = new DirectoryInfo(Environment.ExpandEnvironmentVariables(@"%APPDATA%\obs-studio\logs")).GetFiles("*.txt").OrderByDescending(f => f.CreationTime).FirstOrDefault();
            if (log == null) return;
            string text;
            using (var fs = new FileStream(log.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var r = new StreamReader(fs)) text = r.ReadToEnd();
            if (!text.Contains("[obs-nvenc] NVENC version") && (text.Contains("Failed to initialize module 'obs-nvenc.dll'") || text.Contains("NVENC not supported")))
                RestartObs("the running OBS failed to load the NVIDIA encoder");
        }
        catch { }
    }

    // OBS tests NVENC at startup with a helper program on a short timer. Right after login, with everything else
    // starting too, that test sometimes times out: OBS then disables NVENC for the whole session ("Missing
    // Encoders" dialog) and the replay buffer can't run. So after starting OBS, read its log: if NVENC failed,
    // close OBS and start it again (a little later each time).
    void StartObsChecked()
    {
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            DateTime started = DateTime.Now;
            Log.Write("starting OBS (replay buffer, tray)" + (attempt > 1 ? " - attempt " + attempt : ""));
            ClearObsCrashMarkers();   // also the one our own kill below leaves
            if (!Tasks.Run(cfg.ObsTask)) { Log.Write("could not start OBS task '" + cfg.ObsTask + "'"); return; }
            string result = WaitForNvencResult(started, 60);
            if (result == "ok") { Log.Write("OBS: NVIDIA encoder loaded" + (attempt > 1 ? " on attempt " + attempt : "")); return; }
            if (result == "unknown") { Log.Write("OBS: couldn't tell whether NVENC loaded (no log line within 60 s)"); return; }
            Log.Write("OBS: NVIDIA encoder failed to load (startup test timed out) - restarting OBS");
            foreach (var p in Process.GetProcessesByName(cfg.ObsProcess)) { try { p.Kill(); p.WaitForExit(10000); } catch { } finally { p.Dispose(); } }
            Thread.Sleep(10000 * attempt);   // let the system settle a bit more each time
        }
        Log.Write("OBS: NVENC still failing after 3 starts - replay buffer is NOT recording");
        Sound.ExitLagProblem();
        NotifyImportant("nvenc", "OBS can't use the NVIDIA encoder", "Clips are NOT being saved. Restart OBS (or the PC); if it keeps happening, reinstall the NVIDIA driver.", Bad, null);
    }

    // Looks for OBS's log file from this start and returns "ok", "failed" or "unknown".
    static string WaitForNvencResult(DateTime started, int seconds)
    {
        string dir = Environment.ExpandEnvironmentVariables(@"%APPDATA%\obs-studio\logs");
        var until = DateTime.Now.AddSeconds(seconds);
        while (DateTime.Now < until)
        {
            Thread.Sleep(2000);
            try
            {
                var log = new DirectoryInfo(dir).GetFiles("*.txt").Where(f => f.CreationTime >= started.AddSeconds(-5)).OrderByDescending(f => f.CreationTime).FirstOrDefault();
                if (log == null) continue;
                string text;
                using (var fs = new FileStream(log.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var r = new StreamReader(fs)) text = r.ReadToEnd();
                if (text.Contains("[obs-nvenc] NVENC version")) return "ok";
                if (text.Contains("Failed to initialize module 'obs-nvenc.dll'") || text.Contains("NVENC not supported")) return "failed";
            }
            catch { }
        }
        return "unknown";
    }

    void StartExitLag()
    {
        if (cfg.ExitLagTask.Length == 0 || Running(cfg.ExitLagProcess)) return;
        Log.Write("starting ExitLag");
        if (!Tasks.Run(cfg.ExitLagTask)) Log.Write("could not start ExitLag task '" + cfg.ExitLagTask + "'");
    }

    // ExitLag's own "Shortcut to restart all connections" (ExitLag > Settings > General; internally "Tunnel Kick")
    // closes the game's connections so they reconnect over fresh routes. You press that key yourself (or a mouse
    // button bound to it): Vanguard blocks simulated key presses while VALORANT is in front, so the app never
    // presses it during play. It only listens for the key and plays a chime, so you know it went through.
    volatile string exitLagKey;   // e.g. "f8", read from ExitLag's settings (or ExitLagRestartKey=)
    string ExitLagKey()
    {
        if (!string.IsNullOrEmpty(cfg.ExitLagRestartKey)) return cfg.ExitLagRestartKey;
        return ExitLagLogin.ReadRestartKey(cfg.ExitLagDb);
    }

    void ExitLagKeyLoop()
    {
        DateTime nextRead = DateTime.MinValue; bool wasDown = false; uint vk = 0, mods = 0;
        while (true)
        {
            try
            {
                if (DateTime.Now > nextRead)   // pick up changes to the shortcut in ExitLag
                {
                    string k = ExitLagKey();
                    if (k != exitLagKey) { exitLagKey = k; Log.Write("ExitLag restart key: " + (k ?? "not set in ExitLag")); Redraw(); }
                    HotkeyWindow.Parse(k, out mods, out vk);
                    nextRead = DateTime.Now.AddMinutes(1);
                }
                if (vk == 0) { Thread.Sleep(1000); continue; }
                bool down = KeySender.IsDown((int)vk) && KeySender.ModsMatch(mods);
                if (down && !wasDown && Running(cfg.ExitLagProcess))
                {
                    Log.Write("ExitLag restart key pressed: routes restarting");
                    Sound.Routes();
                }
                wasDown = down;
            }
            catch (Exception ex) { Log.Write("ExitLag key watch: " + ex.Message); Thread.Sleep(5000); }
            Thread.Sleep(40);
        }
    }

    // Tray menu: press the key for you. Fine from the desktop (the key watcher above plays the chime).
    void RestartExitLagRoutes()
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            string k = exitLagKey;
            if (string.IsNullOrEmpty(k))
            {
                Log.Write("ExitLag restart: no shortcut set in ExitLag");
                Sound.Nope();
                NotifyImportant("exitlagkey", "ExitLag shortcut not set up", "In ExitLag: Settings > General > Shortcut to restart all connections, pick a key (e.g. F8).", Warn, null);
                return;
            }
            if (!Running(cfg.ExitLagProcess)) { Log.Write("ExitLag restart: ExitLag isn't running"); Sound.Nope(); return; }
            if (!KeySender.Tap(k)) { Log.Write("ExitLag restart: Windows refused the key press"); Sound.Nope(); }
        });
    }

    void CheckExitLag(bool announceGood)
    {
        int prev = exitLagState;
        int state;
        if (!Running(cfg.ExitLagProcess)) state = 3;
        else
        {
            bool? signedIn = ExitLagLogin.HasSavedLogin(cfg.ExitLagDb);
            state = signedIn == null ? 0 : signedIn.Value ? 1 : 2;
        }
        exitLagState = state;
        if (state != prev) { Log.Write("ExitLag: " + ExitLagText()); Redraw(); }
        if (state == 2 && (prev != 2 || announceGood))
        {
            Sound.ExitLagProblem();   // heard even mid-game; the popup waits for the desktop
            NotifyImportant("exitlag", "ExitLag is NOT signed in", "Routing isn't active. Open ExitLag from the tray and sign in.", Bad, () => exitLagState == 2);
        }
        else if (state == 3 && gameName != null && announceGood)
        {
            Sound.ExitLagProblem();
            NotifyImportant("exitlag", "ExitLag isn't running", "Starting it didn't work. Open ExitLag manually.", Bad, () => exitLagState == 3);
        }
    }
}

// ---------------------------------------------------------------- OBS remote control (obs-websocket v5)
// Talks to OBS's built-in websocket server on localhost. Port and password are read from OBS's own config.
class ObsClient : IDisposable
{
    System.Net.WebSockets.ClientWebSocket ws;
    readonly System.Web.Script.Serialization.JavaScriptSerializer json = new System.Web.Script.Serialization.JavaScriptSerializer();
    int nextId;
    public bool Connected { get { return ws != null && ws.State == System.Net.WebSockets.WebSocketState.Open; } }

    static string ConfigPath() { return Environment.ExpandEnvironmentVariables(@"%APPDATA%\obs-studio\plugin_config\obs-websocket\config.json"); }

    /// Reads {enabled, port, password} from OBS's websocket config, or null if missing.
    public static Dictionary<string, object> ReadConfig()
    {
        try { return new System.Web.Script.Serialization.JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(ConfigPath())); }
        catch { return null; }
    }

    public bool Connect(out string error) { return Connect(out error, 0); }

    /// eventSubscriptions: obs-websocket bitmask, e.g. 1 << 16 for the InputVolumeMeters stream.
    public bool Connect(out string error, int eventSubscriptions)
    {
        error = null;
        Dispose();
        var cfg = ReadConfig();
        if (cfg == null) { error = "OBS websocket config not found"; return false; }
        if (!(cfg.ContainsKey("server_enabled") && cfg["server_enabled"] is bool && (bool)cfg["server_enabled"])) { error = "OBS websocket server is turned off"; return false; }
        int port = cfg.ContainsKey("server_port") ? Convert.ToInt32(cfg["server_port"]) : 4455;
        string password = cfg.ContainsKey("server_password") ? cfg["server_password"] as string : null;
        bool authRequired = cfg.ContainsKey("auth_required") && cfg["auth_required"] is bool && (bool)cfg["auth_required"];
        try
        {
            ws = new System.Net.WebSockets.ClientWebSocket();
            ws.Options.AddSubProtocol("obswebsocket.json");
            if (!ws.ConnectAsync(new Uri("ws://127.0.0.1:" + port), CancellationToken.None).Wait(3000)) { error = "connect timeout"; return false; }
            var hello = Receive(3000);
            if (hello == null || Convert.ToInt32(hello["op"]) != 0) { error = "no Hello from OBS"; return false; }
            var hd = (Dictionary<string, object>)hello["d"];
            var identify = new Dictionary<string, object> { { "rpcVersion", 1 }, { "eventSubscriptions", eventSubscriptions } };
            if (hd.ContainsKey("authentication"))
            {
                if (string.IsNullOrEmpty(password) && authRequired) { error = "OBS wants a password but none is saved"; return false; }
                var a = (Dictionary<string, object>)hd["authentication"];
                identify["authentication"] = Auth(password ?? "", (string)a["salt"], (string)a["challenge"]);
            }
            Send(new Dictionary<string, object> { { "op", 1 }, { "d", identify } });
            var ident = Receive(3000);
            if (ident == null || Convert.ToInt32(ident["op"]) != 2) { error = "OBS rejected the login"; return false; }
            return true;
        }
        catch (Exception ex) { error = (ex.InnerException ?? ex).Message; Dispose(); return false; }
    }

    static string Auth(string password, string salt, string challenge)
    {
        using (var sha = System.Security.Cryptography.SHA256.Create())
        {
            string secret = Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(password + salt)));
            return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(secret + challenge)));
        }
    }

    /// Sends a request and returns responseData (empty dict if none). Throws on failure.
    public Dictionary<string, object> Request(string type, Dictionary<string, object> data = null)
    {
        string id = "ga" + Interlocked.Increment(ref nextId);
        var d = new Dictionary<string, object> { { "requestType", type }, { "requestId", id } };
        if (data != null) d["requestData"] = data;
        Send(new Dictionary<string, object> { { "op", 6 }, { "d", d } });
        var deadline = DateTime.UtcNow.AddSeconds(4);
        while (DateTime.UtcNow < deadline)
        {
            var msg = Receive((int)(deadline - DateTime.UtcNow).TotalMilliseconds);
            if (msg == null) break;
            if (Convert.ToInt32(msg["op"]) != 7) continue;
            var rd = (Dictionary<string, object>)msg["d"];
            if ((string)rd["requestId"] != id) continue;
            var st = (Dictionary<string, object>)rd["requestStatus"];
            if (!(bool)st["result"]) throw new Exception(type + " failed: " + (st.ContainsKey("comment") ? st["comment"] : st["code"]));
            return rd.ContainsKey("responseData") && rd["responseData"] != null ? (Dictionary<string, object>)rd["responseData"] : new Dictionary<string, object>();
        }
        throw new Exception(type + ": no answer from OBS");
    }

    void Send(object o)
    {
        var bytes = Encoding.UTF8.GetBytes(json.Serialize(o));
        ws.SendAsync(new ArraySegment<byte>(bytes), System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None).Wait(3000);
    }

    /// Next message from OBS (events included), or null on timeout/close (the connection is then dropped).
    public Dictionary<string, object> NextMessage(int timeoutMs) { return Receive(timeoutMs); }

    readonly byte[] buf = new byte[65536];
    readonly MemoryStream all = new MemoryStream();

    Dictionary<string, object> Receive(int timeoutMs)
    {
        all.SetLength(0);
        while (true)
        {
            var t = ws.ReceiveAsync(new ArraySegment<byte>(buf), CancellationToken.None);
            if (!t.Wait(Math.Max(1, timeoutMs))) { Dispose(); return null; }   // a timed-out receive can't be resumed: drop the connection
            if (t.Result.MessageType == System.Net.WebSockets.WebSocketMessageType.Close) { Dispose(); return null; }
            all.Write(buf, 0, t.Result.Count);
            if (t.Result.EndOfMessage) break;
        }
        return json.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(all.GetBuffer(), 0, (int)all.Length));
    }

    public void Dispose() { try { if (ws != null) ws.Dispose(); } catch { } ws = null; }
}

// ---------------------------------------------------------------- mic level through Windows
// Opens a shared capture stream on the mic (so Windows' level meter runs) and reads the peak level.
// Nothing is recorded: the audio data is never read, only the meter.
class MicLevel : IDisposable
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumeratorCom { }
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        void GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice { void Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface); }
    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioClient
    {
        void Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
        void GetBufferSize(out uint frames);
        void GetStreamLatency(out long latency);
        void GetCurrentPadding(out uint padding);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        void GetMixFormat(out IntPtr format);
        void GetDevicePeriod(out long def, out long min);
        void Start();
        void Stop();
    }
    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioMeterInformation { void GetPeakValue(out float peak); }

    IAudioClient client; IAudioMeterInformation meter; IMMDevice device;

    /// deviceId: OBS's device_id ("{0.0.1.00000000}.{guid}") or "default".
    public MicLevel(string deviceId)
    {
        var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
        if (string.IsNullOrEmpty(deviceId) || deviceId == "default") en.GetDefaultAudioEndpoint(1 /*capture*/, 0, out device);
        else en.GetDevice(deviceId, out device);
        Marshal.ReleaseComObject(en);
        object o;
        Guid iidClient = typeof(IAudioClient).GUID;
        device.Activate(ref iidClient, 23 /*CLSCTX_ALL*/, IntPtr.Zero, out o);
        client = (IAudioClient)o;
        IntPtr fmt; client.GetMixFormat(out fmt);
        try { client.Initialize(0 /*shared*/, 0, 10000000, 0, fmt, IntPtr.Zero); }
        finally { Marshal.FreeCoTaskMem(fmt); }
        client.Start();
        Guid iidMeter = typeof(IAudioMeterInformation).GUID;
        device.Activate(ref iidMeter, 23, IntPtr.Zero, out o);
        meter = (IAudioMeterInformation)o;
    }

    public float Peak() { float p; meter.GetPeakValue(out p); return p; }

    public void Dispose()
    {
        try { if (client != null) client.Stop(); } catch { }
        foreach (var c in new object[] { meter, client, device }) try { if (c != null) Marshal.ReleaseComObject(c); } catch { }
        meter = null; client = null; device = null;
    }
}

// ---------------------------------------------------------------- clip-saved sound
// Watches OBS's recording folder. When a new replay file appears, OBS has started saving it: ding.
// Then it waits for OBS to finish writing; if the file ends up empty or never finishes, plays the "nope" tone.
class ClipWatcher : IDisposable
{
    FileSystemWatcher fsw;
    readonly string prefix;
    readonly HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    static readonly string[] VideoExt = { ".mp4", ".mkv", ".mov", ".flv", ".ts", ".m3u8", ".fragmented_mp4" };

    public string Folder { get; private set; }

    public ClipWatcher(string folderOverride, string prefix)
    {
        this.prefix = prefix;
        Folder = !string.IsNullOrEmpty(folderOverride) ? folderOverride : ObsRecordingFolder();
        if (string.IsNullOrEmpty(Folder) || !Directory.Exists(Folder)) { Log.Write("clip sound: OBS clip folder not found (" + (Folder ?? "none") + ")"); return; }
        fsw = new FileSystemWatcher(Folder) { IncludeSubdirectories = false, NotifyFilter = NotifyFilters.FileName };
        fsw.Created += (s, e) => OnNew(e.FullPath);
        fsw.Renamed += (s, e) => OnNew(e.FullPath);
        fsw.EnableRaisingEvents = true;
        Log.Write("clip sound: watching " + Folder);
    }

    void OnNew(string path)
    {
        string name = Path.GetFileName(path);
        if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return;
        if (!VideoExt.Contains(Path.GetExtension(path).ToLowerInvariant())) return;
        lock (seen) { if (!seen.Add(path)) return; }
        Sound.Ding();
        Log.Write("clip saving: " + name);
        ThreadPool.QueueUserWorkItem(_ => WaitDone(path));
    }

    static void WaitDone(string path)
    {
        var start = DateTime.Now;
        while ((DateTime.Now - start).TotalMinutes < 3)
        {
            Thread.Sleep(1000);
            if (!File.Exists(path)) continue;   // may have been renamed; the rename is tracked separately
            try
            {
                // Succeeds only once OBS has closed the file (it holds it open for writing while saving).
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    long len = f.Length;
                    if (len > 0) { Log.Write(string.Format("clip saved: {0} ({1:N0} MB, {2:N0} s)", Path.GetFileName(path), len / 1048576.0, (DateTime.Now - start).TotalSeconds)); return; }
                }
            }
            catch (IOException) { }      // still being written
            catch (UnauthorizedAccessException) { }
        }
        if (File.Exists(path)) { Log.Write("clip may have FAILED (never finished or empty): " + Path.GetFileName(path)); Sound.Nope(); }
    }

    // Reads the clip folder from OBS's current profile (Advanced output -> RecFilePath, Simple -> FilePath).
    static string ObsRecordingFolder()
    {
        try
        {
            string obs = Environment.ExpandEnvironmentVariables(@"%APPDATA%\obs-studio");
            string profile = "Untitled";
            foreach (var l in File.ReadAllLines(Path.Combine(obs, "user.ini")).Concat(File.Exists(Path.Combine(obs, "global.ini")) ? File.ReadAllLines(Path.Combine(obs, "global.ini")) : new string[0]))
                if (l.StartsWith("ProfileDir=")) { profile = l.Substring(11).Trim(); break; }
            string ini = Path.Combine(obs, "basic", "profiles", profile, "basic.ini");
            if (!File.Exists(ini)) return null;
            string section = "", mode = "Simple", adv = null, simple = null;
            foreach (var raw in File.ReadAllLines(ini))
            {
                var l = raw.Trim();
                if (l.StartsWith("[")) { section = l; continue; }
                if (section == "[Output]" && l.StartsWith("Mode=")) mode = l.Substring(5);
                if (section == "[AdvOut]" && l.StartsWith("RecFilePath=")) adv = l.Substring(12);
                if (section == "[SimpleOutput]" && l.StartsWith("FilePath=")) simple = l.Substring(9);
            }
            string dir = mode == "Advanced" ? (adv ?? simple) : (simple ?? adv);
            return dir == null ? null : dir.Replace('/', '\\');
        }
        catch { return null; }
    }

    public void Dispose() { if (fsw != null) fsw.Dispose(); }
}

// ---------------------------------------------------------------- popups
// A small toast in the bottom-right corner. It can never take focus or receive clicks
// (WS_EX_NOACTIVATE + WS_EX_TRANSPARENT), so it can't tab you out of anything.
class Popup : Form
{
    readonly string title, body;
    readonly Color accent;
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 15 };
    int phase, ticks;   // 0 fade in, 1 hold, 2 fade out

    public Popup(string title, string body, Color accent)
    {
        this.title = title; this.body = body; this.accent = accent;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        BackColor = Color.FromArgb(31, 41, 55);
        Size = new Size(320, 74);
        Opacity = 0;
        var wa = Screen.PrimaryScreen.WorkingArea;
        Location = new Point(wa.Right - Width - 16, wa.Bottom - Height - 16);
        using (var p = RoundedPath(new Rectangle(0, 0, Width, Height), 10)) Region = new Region(p);
        timer.Tick += Step;
    }

    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x08000000 /*NOACTIVATE*/ | 0x00000080 /*TOOLWINDOW*/ | 0x00000008 /*TOPMOST*/ | 0x00000020 /*TRANSPARENT*/;
            return cp;
        }
    }

    public void Run(Action done) { FormClosed += delegate { done(); }; Show(); timer.Start(); }

    void Step(object s, EventArgs e)
    {
        ticks++;
        if (phase == 0) { Opacity = Math.Min(0.96, Opacity + 0.08); if (Opacity >= 0.96) { phase = 1; ticks = 0; } }
        else if (phase == 1) { if (ticks * timer.Interval >= 4000) phase = 2; }
        else { Opacity -= 0.05; if (Opacity <= 0.02) { timer.Stop(); Close(); } }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        using (var a = new SolidBrush(accent)) g.FillRectangle(a, 0, 0, 5, Height);
        using (var tf = new Font("Segoe UI Semibold", 11f))
        using (var bf = new Font("Segoe UI", 9.5f))
        using (var tb = new SolidBrush(Color.FromArgb(243, 244, 246)))
        using (var bb = new SolidBrush(Color.FromArgb(209, 213, 219)))
        {
            g.DrawString(title, tf, tb, new RectangleF(18, 11, Width - 28, 22));
            g.DrawString(body, bf, bb, new RectangleF(18, 34, Width - 28, Height - 38));
        }
    }

    protected override void Dispose(bool disposing) { if (disposing) timer.Dispose(); base.Dispose(disposing); }

    static GraphicsPath RoundedPath(Rectangle r, int rad)
    {
        var p = new GraphicsPath(); int d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d - 1, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d - 1, r.Bottom - d - 1, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d - 1, d, d, 90, 90);
        p.CloseFigure(); return p;
    }
}

// Is the user in something fullscreen (a game, a video, a presentation)? If so, popups wait.
static class Fullscreen
{
    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }

    public static bool Active()
    {
        int st;
        // 2 = fullscreen app, 3 = Direct3D exclusive fullscreen, 4 = presentation mode
        if (SHQueryUserNotificationState(out st) == 0 && (st == 2 || st == 3 || st == 4)) return true;
        // Borderless-fullscreen games: the foreground window covers its whole monitor.
        IntPtr h = GetForegroundWindow();
        if (h == IntPtr.Zero) return false;
        var cls = new StringBuilder(64); GetClassName(h, cls, 64);
        string c = cls.ToString();
        if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd") return false;   // desktop / wallpaper / taskbar
        RECT r; if (!GetWindowRect(h, out r)) return false;
        var mon = Screen.FromHandle(h).Bounds;
        return r.L <= mon.Left && r.T <= mon.Top && r.R >= mon.Right && r.B >= mon.Bottom;
    }
}

// ---------------------------------------------------------------- soft sounds
// Short sine tones with a gentle fade, played through the normal Windows mixer at a set volume
// (unlike Console.Beep, which is a loud square wave with no volume control).
static class Sound
{
    public static double Volume = 0.25;   // 0 = silent, 1 = full

    public static void Up()     { Play(new[] { 660.0, 880.0 }, 90); }     // switched to the game rate
    public static void Down()   { Play(new[] { 880.0, 660.0 }, 90); }     // switched to 1000 Hz
    public static void Nope()   { Play(new[] { 330.0 }, 160); }           // mouse asleep / failed
    public static void Alert()  { Play(new[] { 740.0, 740.0 }, 120); }    // low battery
    public static void ExitLagProblem() { Play(new[] { 784.0, 622.0, 494.0 }, 130); }   // ExitLag not signed in / not running
    public static void ToGame()  { Play(new[] { 587.0, 784.0, 988.0 }, 70); }          // OBS switched desktop -> game scene
    public static void ToDesktop() { Play(new[] { 988.0, 784.0, 587.0 }, 70); }        // OBS switched game -> desktop scene
    public static void Routes()  { Play(new[] { 523.0, 659.0, 523.0, 659.0 }, 55); }   // ExitLag told to restart its routes
    public static void MicProblem() { Play(new[] { 440.0, 330.0 }, 150); }             // OBS isn't hearing the mic

    // Clip saved: a short bell (two bright partials with a quick exponential decay).
    public static double ClipVolume = 0.35;

    public static void Ding()
    {
        double Volume = ClipVolume;
        if (Volume <= 0) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                const int rate = 44100; int n = rate * 450 / 1000;
                var samples = new short[n];
                double amp = 32767 * Math.Min(1.0, Volume) * 0.55;
                for (int i = 0; i < n; i++)
                {
                    double t = (double)i / rate;
                    double env = Math.Min(1.0, i / (rate * 0.003)) * Math.Exp(-t * 9);
                    double s = Math.Sin(2 * Math.PI * 1568 * t) * 0.7 + Math.Sin(2 * Math.PI * 2349 * t) * 0.3 * Math.Exp(-t * 6);
                    samples[i] = (short)(amp * env * s);
                }
                PlaySamples(samples, rate);
            }
            catch { }
        });
    }

    static void PlaySamples(short[] samples, int rate)
    {
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + samples.Length * 2); w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write(Encoding.ASCII.GetBytes("data")); w.Write(samples.Length * 2);
        foreach (var s in samples) w.Write(s);
        ms.Position = 0;
        using (var p = new System.Media.SoundPlayer(ms)) p.PlaySync();
    }

    static void Play(double[] freqs, int msEach)
    {
        if (Volume <= 0) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                const int rate = 44100;
                int per = rate * msEach / 1000, gap = rate * 25 / 1000, total = freqs.Length * (per + gap);
                var ms = new MemoryStream();
                var w = new BinaryWriter(ms);
                w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + total * 2); w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
                w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
                w.Write(Encoding.ASCII.GetBytes("data")); w.Write(total * 2);
                double amp = 32767 * Math.Min(1.0, Volume) * 0.6;
                foreach (double f in freqs)
                {
                    for (int i = 0; i < per; i++)
                    {
                        double env = Math.Min(1.0, Math.Min(i / (rate * 0.008), (per - i) / (rate * 0.04)));   // 8 ms attack, 40 ms fade
                        w.Write((short)(amp * env * Math.Sin(2 * Math.PI * f * i / rate)));
                    }
                    for (int i = 0; i < gap; i++) w.Write((short)0);
                }
                ms.Position = 0;
                using (var p = new System.Media.SoundPlayer(ms)) p.PlaySync();
            }
            catch { }
        });
    }
}

// ---------------------------------------------------------------- hotkey
class HotkeyWindow : NativeWindow, IDisposable
{
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hwnd, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    readonly Dictionary<int, Action> handlers = new Dictionary<int, Action>();
    int nextId = 1;
    public HotkeyWindow() { CreateHandle(new CreateParams()); }

    /// "ctrl+alt+p", "f8", "pause"... -> modifier flags + virtual-key code (vk 0 = not understood)
    public static void Parse(string spec, out uint mods, out uint vk)
    {
        mods = 0; vk = 0;
        foreach (var part in (spec ?? "").ToLowerInvariant().Split('+'))
        {
            string p = part.Trim();
            if (p == "") continue;
            if (p == "ctrl" || p == "control") mods |= 0x2;
            else if (p == "alt") mods |= 0x1;
            else if (p == "shift") mods |= 0x4;
            else if (p == "win") mods |= 0x8;
            else
            {
                string k = p.ToUpperInvariant(); uint n;
                if (k.Length == 1) vk = k[0];
                else if (k.StartsWith("F") && uint.TryParse(k.Substring(1), out n) && n >= 1 && n <= 24) vk = 0x6F + n;
                else { Keys parsed; if (Enum.TryParse(k, true, out parsed)) vk = (uint)parsed; }
            }
        }
    }

    public bool Register(string spec, Action onPress)
    {
        uint mods, vk; Parse(spec, out mods, out vk);
        if (vk == 0) return false;
        int id = nextId++;
        if (!RegisterHotKey(Handle, id, mods | 0x4000 /*MOD_NOREPEAT*/, vk)) return false;
        handlers[id] = onPress;
        return true;
    }

    protected override void WndProc(ref Message m)
    {
        Action a;
        if (m.Msg == 0x0312 && handlers.TryGetValue(m.WParam.ToInt32(), out a)) a();
        base.WndProc(ref m);
    }

    public void Dispose() { foreach (var id in handlers.Keys) UnregisterHotKey(Handle, id); DestroyHandle(); }
}

// Presses a key the way a keyboard would (so another app's global shortcut fires).
static class KeySender
{
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [StructLayout(LayoutKind.Sequential)] struct INPUT { public uint type; public KEYBDINPUT ki; public long pad1; }
    [StructLayout(LayoutKind.Sequential)] struct KEYBDINPUT { public ushort vk, scan; public uint flags, time; public IntPtr extra; }

    public static bool IsDown(int vk) { return (GetAsyncKeyState(vk) & 0x8000) != 0; }

    /// True if exactly the modifiers in mods (ctrl 0x2, alt 0x1, shift 0x4, win 0x8) are held.
    public static bool ModsMatch(uint mods)
    {
        bool ctrl = IsDown(0x11), alt = IsDown(0x12), shift = IsDown(0x10), win = IsDown(0x5B) || IsDown(0x5C);
        return ctrl == ((mods & 0x2) != 0) && alt == ((mods & 0x1) != 0) && shift == ((mods & 0x4) != 0) && win == ((mods & 0x8) != 0);
    }

    /// Waits (up to 2 s) until Ctrl/Alt/Shift/Win are released, so the target sees the plain key, then taps it.
    public static bool Tap(string spec)
    {
        uint mods, vk; HotkeyWindow.Parse(spec, out mods, out vk);
        if (vk == 0) return false;
        var until = DateTime.Now.AddSeconds(2);
        while (DateTime.Now < until && new[] { 0x10, 0x11, 0x12, 0x5B, 0x5C }.Any(k => (GetAsyncKeyState(k) & 0x8000) != 0)) Thread.Sleep(20);
        var list = new List<INPUT>();
        Action<ushort, bool> key = (v, up) => list.Add(new INPUT { type = 1, ki = new KEYBDINPUT { vk = v, flags = up ? 2u : 0u } });
        // modifiers that are part of the target shortcut itself (e.g. "ctrl+f8")
        var modKeys = new List<ushort>();
        if ((mods & 0x2) != 0) modKeys.Add(0x11); if ((mods & 0x1) != 0) modKeys.Add(0x12);
        if ((mods & 0x4) != 0) modKeys.Add(0x10); if ((mods & 0x8) != 0) modKeys.Add(0x5B);
        foreach (var m in modKeys) key(m, false);
        key((ushort)vk, false); key((ushort)vk, true);
        for (int i = modKeys.Count - 1; i >= 0; i--) key(modKeys[i], true);
        var arr = list.ToArray();
        return SendInput((uint)arr.Length, arr, Marshal.SizeOf(typeof(INPUT))) == arr.Length;
    }
}

// ---------------------------------------------------------------- scheduled tasks
static class Tasks
{
    /// Name of the first scheduled task whose name starts with prefix (e.g. ExitLag's "exitlag-<user SID>"), or null.
    public static string FindByPrefix(string prefix)
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe", "/Query /FO CSV /NH") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true };
            using (var p = Process.Start(psi))
            {
                string output = p.StandardOutput.ReadToEnd(); p.WaitForExit(15000);
                foreach (var line in output.Split('\n'))
                {
                    if (!line.StartsWith("\"")) continue;
                    string name = line.Substring(1, line.IndexOf('"', 1) - 1).TrimStart('\\');
                    if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return name;
                }
            }
        }
        catch { }
        return null;
    }

    public static bool Run(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe", "/Run /TN \"" + name + "\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            using (var p = Process.Start(psi)) { p.WaitForExit(15000); return p.ExitCode == 0; }
        }
        catch { return false; }
    }
}

// ---------------------------------------------------------------- game detection
static class Games
{
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

    static string PathOf(int pid)
    {
        IntPtr h = OpenProcess(0x1000, false, pid);   // PROCESS_QUERY_LIMITED_INFORMATION (works on elevated processes)
        if (h == IntPtr.Zero) return null;
        try { var sb = new StringBuilder(1024); int n = sb.Capacity; return QueryFullProcessImageName(h, 0, sb, ref n) ? sb.ToString() : null; }
        finally { CloseHandle(h); }
    }

    public static string FindRunning(Config c)
    {
        var ignore = new System.Text.RegularExpressions.Regex(c.IgnorePattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        foreach (var p in Process.GetProcesses())
        {
            try { if (IsGame(p.Id, p.ProcessName, c, ignore)) return p.ProcessName; }
            catch { }
            finally { p.Dispose(); }
        }
        return null;
    }

    static bool IsGame(int pid, string name, Config c, System.Text.RegularExpressions.Regex ignore)
    {
        if (c.GameProcesses.Any(g => string.Equals(g, name, StringComparison.OrdinalIgnoreCase))) return true;
        if (ignore.IsMatch(name)) return false;
        string path = PathOf(pid);
        if (path == null) return false;
        if (c.IgnoreFolders.Any(f => path.StartsWith(f, StringComparison.OrdinalIgnoreCase))) return false;
        return c.GameFolders.Any(f => path.StartsWith(f, StringComparison.OrdinalIgnoreCase));
    }

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);

    /// True if the window in front belongs to a game.
    public static bool GameInFront(Config c) { IntPtr h; return GameInFront(c, out h); }

    /// True if the window in front belongs to a game; window = that window.
    public static bool GameInFront(Config c, out IntPtr window)
    {
        window = GetForegroundWindow();
        uint pid; GetWindowThreadProcessId(window, out pid);
        if (pid == 0) return false;
        try
        {
            using (var p = Process.GetProcessById((int)pid))
                return IsGame(p.Id, p.ProcessName, c, new System.Text.RegularExpressions.Regex(c.IgnorePattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase));
        }
        catch { return false; }
    }

    /// The window in OBS's "title:class:exe" form (':' and '#' escaped the way OBS does), or null.
    public static string ObsWindowSpec(IntPtr window, out string exe)
    {
        exe = null;
        uint pid; GetWindowThreadProcessId(window, out pid);
        string path = pid == 0 ? null : PathOf((int)pid);
        if (path == null) return null;
        exe = Path.GetFileName(path);
        var title = new StringBuilder(512); GetWindowText(window, title, title.Capacity);
        var cls = new StringBuilder(256); GetClassName(window, cls, cls.Capacity);
        Func<string, string> enc = s => s.Replace("#", "#22").Replace(":", "#3A");
        return enc(title.ToString()) + ":" + enc(cls.ToString()) + ":" + enc(exe);
    }
}

// ---------------------------------------------------------------- ExitLag login check
// ExitLag keeps your login as an encrypted token (user_blob.jwt_token_enc) in its local SQLite database.
// This only checks whether a token is saved; it never reads or decodes it. Uses Windows' built-in winsqlite3.dll.
static class ExitLagLogin
{
    [DllImport("winsqlite3.dll")] static extern int sqlite3_open_v2(byte[] filename, out IntPtr db, int flags, IntPtr vfs);
    [DllImport("winsqlite3.dll")] static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int n, out IntPtr stmt, IntPtr tail);
    [DllImport("winsqlite3.dll")] static extern int sqlite3_step(IntPtr stmt);
    [DllImport("winsqlite3.dll")] static extern int sqlite3_column_int(IntPtr stmt, int col);
    [DllImport("winsqlite3.dll")] static extern int sqlite3_finalize(IntPtr stmt);
    [DllImport("winsqlite3.dll")] static extern int sqlite3_close(IntPtr db);

    static byte[] Utf8(string s) { return Encoding.UTF8.GetBytes(s + "\0"); }

    /// ExitLag's "restart all connections" shortcut (table tunnel_kick_integer: is_enabled, key_code, modifiers;
    /// Qt key codes) as a spec like "f8" or "ctrl+f8", or null if it isn't set/enabled.
    public static string ReadRestartKey(string dbPath)
    {
        var v = QueryInts(dbPath, "select name, value from tunnel_kick_integer");
        if (v == null) return null;
        long enabled, key, mods;
        if (!v.TryGetValue("is_enabled", out enabled) || enabled == 0 || !v.TryGetValue("key_code", out key)) return null;
        v.TryGetValue("modifiers", out mods);
        string name;
        if (key >= 0x01000030 && key <= 0x01000047) name = "f" + (key - 0x01000030 + 1);          // F1..F24
        else if ((key >= 'A' && key <= 'Z') || (key >= '0' && key <= '9')) name = ((char)key).ToString().ToLowerInvariant();
        else
        {
            var special = new Dictionary<long, string> { { 0x01000008, "pause" }, { 0x01000006, "insert" }, { 0x01000007, "delete" },
                { 0x01000010, "home" }, { 0x01000011, "end" }, { 0x01000016, "pageup" }, { 0x01000017, "pagedown" }, { 0x01000026, "scroll" } };
            if (!special.TryGetValue(key, out name)) return null;
        }
        string prefix = ((mods & 0x04000000) != 0 ? "ctrl+" : "") + ((mods & 0x08000000) != 0 ? "alt+" : "") + ((mods & 0x02000000) != 0 ? "shift+" : "");
        return prefix + name;
    }

    // Copies the live database (ExitLag keeps it open) and runs a 2-column (name, integer) query.
    static Dictionary<string, long> QueryInts(string dbPath, string sql)
    {
        if (!File.Exists(dbPath)) return null;
        string tmp = Path.Combine(Path.GetTempPath(), "ga_exitlag_keys.db");
        try
        {
            using (var src = new FileStream(dbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var dst = File.Create(tmp)) src.CopyTo(dst);
            if (File.Exists(dbPath + "-wal"))
                using (var src = new FileStream(dbPath + "-wal", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var dst = File.Create(tmp + "-wal")) src.CopyTo(dst);
            IntPtr db;
            if (sqlite3_open_v2(Utf8(tmp), out db, 0x2, IntPtr.Zero) != 0) { sqlite3_close(db); return null; }
            try
            {
                IntPtr st;
                if (sqlite3_prepare_v2(db, Utf8(sql), -1, out st, IntPtr.Zero) != 0) return null;
                var result = new Dictionary<string, long>();
                try
                {
                    while (sqlite3_step(st) == 100)
                        result[Marshal.PtrToStringAnsi(sqlite3_column_text(st, 0)) ?? ""] = sqlite3_column_int64(st, 1);
                }
                finally { sqlite3_finalize(st); }
                return result;
            }
            finally { sqlite3_close(db); }
        }
        catch { return null; }
        finally { try { File.Delete(tmp); File.Delete(tmp + "-wal"); File.Delete(tmp + "-shm"); } catch { } }
    }

    [DllImport("winsqlite3.dll")] static extern IntPtr sqlite3_column_text(IntPtr stmt, int col);
    [DllImport("winsqlite3.dll")] static extern long sqlite3_column_int64(IntPtr stmt, int col);

    public static bool? HasSavedLogin(string dbPath)
    {
        if (!File.Exists(dbPath)) return null;
        string tmp = Path.Combine(Path.GetTempPath(), "ga_exitlag_check.db");
        try
        {
            // ExitLag keeps the file open; copy it with shared read so we never touch the live database.
            using (var src = new FileStream(dbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var dst = File.Create(tmp)) src.CopyTo(dst);
            string wal = dbPath + "-wal";
            if (File.Exists(wal))
                using (var src = new FileStream(wal, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var dst = File.Create(tmp + "-wal")) src.CopyTo(dst);
            else if (File.Exists(tmp + "-wal")) File.Delete(tmp + "-wal");

            IntPtr db;
            if (sqlite3_open_v2(Utf8(tmp), out db, 0x2 /*READWRITE (needed to replay wal)*/, IntPtr.Zero) != 0) { sqlite3_close(db); return null; }
            try
            {
                IntPtr st;
                if (sqlite3_prepare_v2(db, Utf8("select count(*) from user_blob where name='jwt_token_enc' and length(value) > 0"), -1, out st, IntPtr.Zero) != 0) return null;
                try { return sqlite3_step(st) == 100 /*ROW*/ && sqlite3_column_int(st, 0) > 0; }
                finally { sqlite3_finalize(st); }
            }
            finally { sqlite3_close(db); }
        }
        catch (Exception ex) { Log.Write("ExitLag check failed: " + ex.Message); return null; }
        finally { try { File.Delete(tmp); File.Delete(tmp + "-wal"); File.Delete(tmp + "-shm"); } catch { } }
    }
}

// ---------------------------------------------------------------- Pulsar mouse protocol
// Captured from the official Pulsar (cMouse) app. 17-byte reports on the vendor HID collection (VID 3710, MI_01, COL05):
//   [0]=0x08 report id, [1]=cmd, [2..4]=address, [5]=length, [6..15]=data, [16]=0x55 - sum(bytes 0..15)
//   cmd 0x02 = "driver connected" flag (data 1/0), 0x03 = status, 0x07 = write, 0x08 = read
//   address 0x0000 = polling rate: data [rate, 0x55 - rate]; 0x01 = 1000 Hz, 0x10 = 2000 Hz, 0x20 = 4000 Hz (the verified ones)
static class Pulsar
{
    public const int R1000 = 0x01, R2000 = 0x10, R4000 = 0x20, R8000 = 0x40;
    static readonly object gate = new object();

    public static int CodeFor(string hz, int fallback)
    {
        hz = hz.ToLowerInvariant().Replace("hz", "").Trim();
        if (hz == "1000" || hz == "1k") return R1000;
        if (hz == "2000" || hz == "2k") return R2000;
        if (hz == "4000" || hz == "4k") return R4000;
        return fallback;
    }

    public static string Describe(int r)
    {
        switch (r)
        {
            case 0x01: return "1000 Hz"; case 0x02: return "500 Hz"; case 0x04: return "250 Hz"; case 0x08: return "125 Hz";
            case 0x10: return "2000 Hz"; case 0x20: return "4000 Hz"; case 0x40: return "8000 Hz";
            case -1: return "unknown"; default: return "code 0x" + r.ToString("x2");
        }
    }

    public const int ASLEEP = -2;   // mouse didn't answer the quick probe: nothing was sent

    /// Current rate code, or -1 if the mouse didn't answer. Each attempt waits ~0.5 s.
    public static int Get(int attempts) { return Session(s => s.ReadRate(attempts)); }

    /// Sets the rate if the mouse answers a quick probe (~1 s). Returns the rate read back,
    /// ASLEEP if the mouse didn't answer (nothing written), or -1 if the write didn't verify.
    public static int Set(int target) { return Session(s => SetIn(s, target, -1)); }

    /// Flips 1000 <-> `high` (the game rate) based on a fresh read. Returns new rate, ASLEEP, or -1.
    public static int Toggle(int high) { return Session(s => SetIn(s, -1, high)); }

    static int SetIn(Dev s, int target, int high)
    {
        int cur = s.ReadRate(2);
        if (cur < 0) return ASLEEP;
        if (target < 0) target = cur == high ? R1000 : high;
        if (cur == target) return cur;
        s.Send(Packet(0x07, 0x0000, new byte[] { (byte)target, (byte)(0x55 - target) }));
        Thread.Sleep(60);
        int after = s.ReadRate(3);
        return after;
    }

    /// Battery: { percent, charging (1/0), millivolts } or null if the mouse didn't answer.
    public static int[] Battery() { return SessionObj(s => s.ReadBattery()); }

    static int Session(Func<Dev, int> body)
    {
        int[] r = SessionObj(s => new[] { body(s) });
        return r == null ? -1 : r[0];
    }

    static int[] SessionObj(Func<Dev, int[]> body)
    {
        lock (gate)
        {
            string path = FindDevicePath();
            if (path == null) return null;
            using (var dev = Dev.Open(path))
            {
                if (dev == null) return null;
                bool wasOn = dev.DriverModeOn();
                if (!wasOn) { dev.Send(Packet(0x02, 0x0000, new byte[] { 1 })); Thread.Sleep(30); }
                try { return body(dev); }
                finally { if (!wasOn) { try { dev.Send(Packet(0x02, 0x0000, new byte[] { 0 })); } catch { } } }
            }
        }
    }

    static byte[] Packet(byte cmd, int addr, byte[] data)
    {
        var p = new byte[17];
        p[0] = 0x08; p[1] = cmd; p[3] = (byte)(addr >> 8); p[4] = (byte)addr; p[5] = (byte)data.Length;
        Array.Copy(data, 0, p, 6, data.Length);
        int sum = 0; for (int i = 0; i < 16; i++) sum += p[i];
        p[16] = (byte)(0x55 - sum);
        return p;
    }

    class Dev : IDisposable
    {
        SafeFileHandle h; FileStream fs; IAsyncResult pending; byte[] pendingBuf;

        public static Dev Open(string path)
        {
            var h = CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero);
            if (h.IsInvalid) return null;
            return new Dev { h = h, fs = new FileStream(h, FileAccess.ReadWrite, 17, true) };
        }

        public void Send(byte[] p) { fs.Write(p, 0, p.Length); fs.Flush(); }

        // One outstanding read at a time, so a late reply is never lost to an abandoned read.
        byte[] Next(int ms)
        {
            if (pending == null) { pendingBuf = new byte[17]; pending = fs.BeginRead(pendingBuf, 0, 17, null, null); }
            if (!pending.AsyncWaitHandle.WaitOne(Math.Max(0, ms))) return null;
            int n = fs.EndRead(pending); pending = null;
            return n >= 8 ? pendingBuf : null;
        }

        public int ReadRate(int attempts)
        {
            for (int a = 0; a < attempts; a++)
            {
                Send(Packet(0x08, 0x0000, new byte[] { 0, 0 }));
                var deadline = DateTime.UtcNow.AddMilliseconds(500);
                while (DateTime.UtcNow < deadline)
                {
                    var b = Next((int)(deadline - DateTime.UtcNow).TotalMilliseconds);
                    if (b != null && b[0] == 0x08 && b[1] == 0x08 && b[3] == 0 && b[4] == 0 && (byte)(b[6] + b[7]) == 0x55) return b[6];
                }
            }
            return -1;
        }

        // cmd 0x04 reply: data[0] = battery %, data[1] = charging flag, data[2..3] = millivolts (big endian)
        public int[] ReadBattery()
        {
            Send(Packet(0x04, 0x0000, new byte[0]));
            var deadline = DateTime.UtcNow.AddMilliseconds(500);
            while (DateTime.UtcNow < deadline)
            {
                var b = Next((int)(deadline - DateTime.UtcNow).TotalMilliseconds);
                if (b != null && b[0] == 0x08 && b[1] == 0x04 && b[5] >= 2 && b[6] <= 100) return new[] { (int)b[6], (int)b[7], (b[8] << 8) | b[9] };
            }
            return null;
        }

        public bool DriverModeOn()
        {
            Send(Packet(0x03, 0x0000, new byte[0]));
            var deadline = DateTime.UtcNow.AddMilliseconds(400);
            while (DateTime.UtcNow < deadline)
            {
                var b = Next((int)(deadline - DateTime.UtcNow).TotalMilliseconds);
                if (b != null && b[0] == 0x08 && b[1] == 0x03) return b[6] == 1;
            }
            return false;
        }

        public void Dispose() { try { fs.Dispose(); } catch { } try { h.Dispose(); } catch { } }
    }

    // ---- HID discovery
    [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid g);
    [DllImport("setupapi.dll", SetLastError = true)] static extern IntPtr SetupDiGetClassDevs(ref Guid g, IntPtr e, IntPtr hwnd, int flags);
    [DllImport("setupapi.dll", SetLastError = true)] static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr info, ref Guid g, int idx, ref SP_DEVICE_INTERFACE_DATA d);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SP_DEVICE_INTERFACE_DATA d, IntPtr detail, int size, out int req, IntPtr info);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);
    [StructLayout(LayoutKind.Sequential)] struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid g; public int flags; public IntPtr reserved; }

    // Prefers the wireless receiver; falls back to the mouse on its cable.
    static string FindDevicePath()
    {
        Guid g; HidD_GetHidGuid(out g);
        IntPtr set = SetupDiGetClassDevs(ref g, IntPtr.Zero, IntPtr.Zero, 0x12);
        var found = new List<string>();
        try
        {
            for (int i = 0; ; i++)
            {
                var d = new SP_DEVICE_INTERFACE_DATA(); d.cbSize = Marshal.SizeOf(d);
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref g, i, ref d)) break;
                int req; SetupDiGetDeviceInterfaceDetail(set, ref d, IntPtr.Zero, 0, out req, IntPtr.Zero);
                IntPtr buf = Marshal.AllocHGlobal(req);
                try
                {
                    Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetail(set, ref d, buf, req, out req, IntPtr.Zero)) continue;
                    string p = Marshal.PtrToStringUni(new IntPtr(buf.ToInt64() + 4)).ToLowerInvariant();
                    if (p.Contains("vid_3710") && p.Contains("mi_01") && p.Contains("col05")) found.Add(p);
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return found.FirstOrDefault(p => p.Contains("pid_5406")) ?? found.FirstOrDefault();
    }
}
