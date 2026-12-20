using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;

namespace Dozer
{
    public class TrayApp : ApplicationContext
    {
        readonly NotifyIcon icon;
        readonly ContextMenuStrip menu;
        readonly Engine engine;
        readonly Control ui;
        readonly Icon icoNormal, icoPaused, icoError;
        readonly Image dotRunning, dotIdle, dotSleeping, dotPinned;
        public const string CommandEventName = "Local\\Dozer.Command";
        public static string CommandFile { get { return Path.Combine(Paths.Dir, "command.txt"); } }
        FileSystemWatcher watcher;
        System.Windows.Forms.Timer reloadTimer;

        public TrayApp()
        {
            ui = new Control();
            ui.CreateControl();

            icoNormal = MakeIcon(Color.FromArgb(29, 99, 237));
            icoPaused = MakeIcon(Color.FromArgb(120, 120, 120));
            icoError = MakeIcon(Color.FromArgb(224, 120, 20));
            dotRunning = MakeDot(Color.FromArgb(34, 160, 80));
            dotIdle = MakeDot(Color.FromArgb(230, 170, 30));
            dotSleeping = MakeDot(Color.FromArgb(140, 110, 220));
            dotPinned = MakeDot(Color.FromArgb(29, 99, 237));

            engine = new Engine();
            engine.Changed += () => Post(UpdateIcon);
            engine.Notify = (title, text) => Post(() => Balloon(title, text));

            menu = new ContextMenuStrip();
            menu.ShowImageMargin = true;
            menu.Opening += (s, e) => { BuildMenu(); e.Cancel = false; };

            icon = new NotifyIcon();
            icon.Icon = icoNormal;
            icon.Text = "Dozer";
            icon.ContextMenuStrip = menu;
            icon.MouseUp += (s, e) =>
            {
                if (e.Button != MouseButtons.Left) return;
                var mi = typeof(NotifyIcon).GetMethod("ShowContextMenu", BindingFlags.Instance | BindingFlags.NonPublic);
                if (mi != null) mi.Invoke(icon, null);
            };
            icon.Visible = true;

            WatchConfig();
            StartDumpListener();
            Autostart.EnsureRegistered();
            engine.Start();
        }

        void Post(Action a)
        {
            try { if (ui.IsHandleCreated) ui.BeginInvoke(a); } catch { }
        }

        void Balloon(string title, string text)
        {
            icon.BalloonTipTitle = title;
            icon.BalloonTipText = text;
            icon.BalloonTipIcon = ToolTipIcon.None;
            icon.ShowBalloonTip(5000);
        }

        void UpdateIcon()
        {
            var snap = engine.Snapshot;
            int awake = snap.Count(g => !g.Sleeping);
            int asleep = snap.Count(g => g.Sleeping);
            string tip;
            if (engine.DockerStatus != null)
            {
                icon.Icon = icoError;
                tip = "Dozer: " + engine.DockerStatus;
            }
            else
            {
                icon.Icon = engine.Cfg.Paused ? icoPaused : icoNormal;
                tip = "Dozer: " + awake + " running, " + asleep + " sleeping" + (engine.Cfg.Paused ? " (paused)" : "");
            }
            icon.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
        }

        // ------------------------------------------------------------------ menu

        void BuildMenu()
        {
            menu.SuspendLayout();
            foreach (ToolStripItem it in menu.Items) it.Dispose();
            menu.Items.Clear();
            var cfg = engine.Cfg;
            var snap = engine.Snapshot;

            var title = new ToolStripMenuItem("Dozer  -  stops idle Docker containers");
            title.Enabled = false;
            title.Font = new Font(menu.Font, FontStyle.Bold);
            menu.Items.Add(title);
            if (engine.DockerStatus != null) AddInfo(engine.DockerStatus);
            else if (cfg.Paused) AddInfo("Paused: nothing is stopped automatically");
            menu.Items.Add(new ToolStripSeparator());

            if (snap.Count == 0) AddInfo("No running containers");
            foreach (var g in snap) menu.Items.Add(GroupItem(g, cfg));

            menu.Items.Add(new ToolStripSeparator());
            var idle = new ToolStripMenuItem("Stop after idle for");
            foreach (int m in new[] { 5, 10, 15, 20, 30, 45, 60, 120, 240 })
            {
                int minutes = m;
                var it = new ToolStripMenuItem(m < 60 ? m + " minutes" : (m / 60) + (m == 60 ? " hour" : " hours"));
                it.Checked = cfg.IdleMinutes == m;
                it.Click += (s, e) => { engine.Cfg.IdleMinutes = minutes; engine.SaveConfig(); };
                idle.DropDownItems.Add(it);
            }
            if (!new[] { 5, 10, 15, 20, 30, 45, 60, 120, 240 }.Contains(cfg.IdleMinutes))
            {
                var custom = new ToolStripMenuItem(cfg.IdleMinutes + " minutes (custom)");
                custom.Checked = true;
                idle.DropDownItems.Add(custom);
            }
            menu.Items.Add(idle);

            menu.Items.Add(Toggle("Start containers on first request", cfg.WakeOnAccess, v =>
            {
                engine.Cfg.WakeOnAccess = v; engine.SaveConfig();
            }));
            menu.Items.Add(Toggle("Pause automatic stopping", cfg.Paused, v =>
            {
                engine.Cfg.Paused = v; engine.SaveConfig(); UpdateIcon();
            }));
            menu.Items.Add(Toggle("Notifications", cfg.Notifications, v =>
            {
                engine.Cfg.Notifications = v; engine.SaveConfig();
            }));
            bool? auto = Autostart.IsEnabled();
            var startup = Toggle("Start with Windows", auto == true, v => Autostart.SetEnabled(v));
            startup.Enabled = auto != null || true;
            menu.Items.Add(startup);

            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(Action("Check now", () => engine.PollSoon()));
            menu.Items.Add(Action("Open settings file", () => OpenFile(Paths.Config)));
            menu.Items.Add(Action("Open log", () => OpenFile(Paths.LogFile)));
            menu.Items.Add(Action("Exit", ExitApp));
            menu.ResumeLayout();
        }

        ToolStripMenuItem GroupItem(GroupView g, Config cfg)
        {
            string state;
            Image dot;
            if (g.Waking) { state = "starting..."; dot = dotSleeping; }
            else if (g.Sleeping)
            {
                state = "sleeping" + (g.SleepingSince > DateTime.MinValue ? " since " + g.SleepingSince.ToString("HH:mm") : "");
                dot = dotSleeping;
            }
            else if (g.NeverStop) { state = "always on"; dot = dotPinned; }
            else if (g.KeptFor.Count > 0 && (DateTime.Now - g.LastActivity).TotalMinutes >= 1.5)
            {
                state = "idle, kept on for " + string.Join(", ", g.KeptFor);
                dot = dotIdle;
            }
            else
            {
                double idleMin = (DateTime.Now - g.LastActivity).TotalMinutes;
                if (idleMin < 1.5) { state = "in use"; dot = dotRunning; }
                else
                {
                    int left = (int)Math.Ceiling(cfg.IdleMinutes - idleMin);
                    state = "idle " + (int)idleMin + " min" + (cfg.Paused ? "" : ", stops in " + Math.Max(left, 0) + " min");
                    dot = dotIdle;
                }
            }
            var item = new ToolStripMenuItem(g.Name + "   -   " + state);
            item.Image = dot;

            if (g.Sleeping)
            {
                AddInfo(item, g.Total + " container(s) stopped" + (string.IsNullOrEmpty(g.SleepReason) ? "" : " (" + g.SleepReason + ")"));
                AddInfo(item, g.Ports.Count > 0 && cfg.WakeOnAccess
                    ? "Starts on a request to port " + string.Join(", ", g.Ports)
                    : "Start it from here or from Docker");
            }
            else
            {
                AddInfo(item, g.Running + " of " + g.Total + " container(s) running");
                if (g.Ports.Count > 0) AddInfo(item, "Ports: " + string.Join(", ", g.Ports));
                if (!string.IsNullOrEmpty(g.LastReason))
                    AddInfo(item, "Last activity " + g.LastActivity.ToString("HH:mm") + ": " + g.LastReason);
            }
            if (g.DependsOn.Count > 0) AddInfo(item, "Uses: " + string.Join(", ", g.DependsOn));
            item.DropDownItems.Add(new ToolStripSeparator());

            string name = g.Name;
            if (g.Sleeping) item.DropDownItems.Add(Action("Start now", () => engine.WakeNow(name)));
            else item.DropDownItems.Add(Action("Stop now", () => engine.StopNow(name)));
            item.DropDownItems.Add(Toggle("Never stop automatically", g.NeverStop, v => engine.SetNeverStop(name, v)));
            return item;
        }

        void AddInfo(string text)
        {
            var it = new ToolStripMenuItem(text);
            it.Enabled = false;
            menu.Items.Add(it);
        }

        static void AddInfo(ToolStripMenuItem parent, string text)
        {
            var it = new ToolStripMenuItem(text);
            it.Enabled = false;
            parent.DropDownItems.Add(it);
        }

        static ToolStripMenuItem Action(string text, Action a)
        {
            var it = new ToolStripMenuItem(text);
            it.Click += (s, e) => a();
            return it;
        }

        static ToolStripMenuItem Toggle(string text, bool value, Action<bool> set)
        {
            var it = new ToolStripMenuItem(text);
            it.Checked = value;
            it.Click += (s, e) => set(!value);
            return it;
        }

        static void OpenFile(string path)
        {
            try
            {
                if (!File.Exists(path)) File.WriteAllText(path, "");
                Process.Start("notepad.exe", "\"" + path + "\"");
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "Dozer"); }
        }

        void WatchConfig()
        {
            reloadTimer = new System.Windows.Forms.Timer();
            reloadTimer.Interval = 800;
            reloadTimer.Tick += (s, e) => { reloadTimer.Stop(); engine.ReloadConfig(); UpdateIcon(); };
            try
            {
                watcher = new FileSystemWatcher(Paths.Dir, "config.json");
                watcher.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName;
                watcher.Changed += (s, e) => Post(() => { reloadTimer.Stop(); reloadTimer.Start(); });
                watcher.Created += (s, e) => Post(() => { reloadTimer.Stop(); reloadTimer.Start(); });
                watcher.EnableRaisingEvents = true;
            }
            catch (Exception ex) { Log.Warn("cannot watch config.json: " + ex.Message); }
        }

        void StartDumpListener()
        {
            var ev = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.AutoReset, CommandEventName);
            var t = new System.Threading.Thread(() =>
            {
                while (ev.WaitOne()) Post(RunCommand);
            });
            t.IsBackground = true;
            t.Start();
        }

        void RunCommand()
        {
            string cmd;
            try { cmd = File.ReadAllText(CommandFile).Trim(); File.Delete(CommandFile); }
            catch { return; }
            Log.Info("command: " + cmd);
            int sp = cmd.IndexOf(' ');
            string verb = sp < 0 ? cmd : cmd.Substring(0, sp);
            string arg = sp < 0 ? "" : cmd.Substring(sp + 1).Trim();
            if (verb == "dump-menu") DumpMenu();
            else if (verb == "stop" && arg.Length > 0) engine.StopNow(arg);
            else if (verb == "wake" && arg.Length > 0) engine.WakeNow(arg);
        }

        /// <summary>Writes the current menu as text to %USERPROFILE%\.dozer\menu.txt (Dozer.exe --dump-menu).</summary>
        void DumpMenu()
        {
            BuildMenu();
            var sb = new System.Text.StringBuilder();
            DumpItems(menu.Items, sb, 0);
            File.WriteAllText(Path.Combine(Paths.Dir, "menu.txt"), sb.ToString());
        }

        static void DumpItems(ToolStripItemCollection items, System.Text.StringBuilder sb, int depth)
        {
            string pad = new string(' ', depth * 2);
            foreach (ToolStripItem it in items)
            {
                if (it is ToolStripSeparator) { sb.Append(pad).AppendLine("----"); continue; }
                var mi = it as ToolStripMenuItem;
                sb.Append(pad);
                if (mi != null && mi.Checked) sb.Append("[x] ");
                if (!it.Enabled) sb.Append("(i) ");
                sb.AppendLine(it.Text);
                if (mi != null && mi.DropDownItems.Count > 0) DumpItems(mi.DropDownItems, sb, depth + 1);
            }
        }

        void ExitApp()
        {
            Log.Info("exit requested");
            engine.Shutdown();
            if (watcher != null) watcher.Dispose();
            icon.Visible = false;
            icon.Dispose();
            ExitThread();
        }

        // ------------------------------------------------------------------ drawing

        public static Icon MakeIcon(Color color)
        {
            using (var bmp = new Bitmap(32, 32))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.Clear(Color.Transparent);
                    using (var b = new SolidBrush(color)) g.FillEllipse(b, 1, 1, 30, 30);
                    using (var f = new Font("Segoe UI", 20, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var sf = new StringFormat())
                    {
                        sf.Alignment = StringAlignment.Center;
                        sf.LineAlignment = StringAlignment.Center;
                        g.DrawString("z", f, Brushes.White, new RectangleF(0, -2, 32, 32), sf);
                    }
                }
                return Icon.FromHandle(bmp.GetHicon());
            }
        }

        static Image MakeDot(Color color)
        {
            var bmp = new Bitmap(16, 16);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var b = new SolidBrush(color)) g.FillEllipse(b, 4, 4, 8, 8);
            }
            return bmp;
        }
    }
}
