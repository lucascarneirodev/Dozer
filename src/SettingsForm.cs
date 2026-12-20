using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace Dozer
{
    public enum GroupKind { InUse, Idle, Sleeping, Waking, AlwaysOn }

    /// <summary>Shared wording for a group's state (tray menu and window).</summary>
    public static class GroupText
    {
        public static string State(GroupView g, Config cfg, out GroupKind kind)
        {
            if (g.Waking) { kind = GroupKind.Waking; return "starting..."; }
            if (g.Sleeping)
            {
                kind = GroupKind.Sleeping;
                return "sleeping" + (g.SleepingSince > DateTime.MinValue ? " since " + g.SleepingSince.ToString("HH:mm") : "");
            }
            if (g.NeverStop) { kind = GroupKind.AlwaysOn; return "always on"; }
            double idleMin = (DateTime.Now - g.LastActivity).TotalMinutes;
            if (idleMin < 1.5) { kind = GroupKind.InUse; return "in use"; }
            kind = GroupKind.Idle;
            if (g.KeptFor.Count > 0) return "idle, kept on for " + string.Join(", ", g.KeptFor);
            int left = Math.Max(0, (int)Math.Ceiling(cfg.IdleMinutes - idleMin));
            return "idle " + (int)idleMin + " min" + (cfg.Paused ? "" : ", stops in " + left + " min");
        }

        public static Color ColorOf(GroupKind k)
        {
            switch (k)
            {
                case GroupKind.InUse: return Color.FromArgb(34, 160, 80);
                case GroupKind.Idle: return Color.FromArgb(230, 170, 30);
                case GroupKind.AlwaysOn: return Color.FromArgb(29, 99, 237);
                default: return Color.FromArgb(140, 110, 220);
            }
        }
    }

    /// <summary>The Dozer window: containers, settings and log.</summary>
    public class SettingsForm : Form
    {
        readonly Engine engine;
        readonly ListView list;
        readonly Button btnStop, btnStart;
        readonly CheckBox chkNever;
        readonly Label lblStatus, lblDetails;
        readonly Timer refresh;
        readonly TabControl tabs;
        readonly TextBox logBox;
        readonly ImageList dots;

        NumericUpDown numIdle, numPoll, numBytes, numCpu, numCrash, numStopTimeout, numWakeTimeout;
        CheckBox chkWake, chkPaused, chkNotify, chkStartup, chkVerbose;
        Label lblSaved;
        bool loadingSettings;

        public SettingsForm(Engine engine, Icon appIcon)
        {
            this.engine = engine;
            Text = "Dozer";
            Icon = appIcon;
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Segoe UI", 9f);
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(820, 520);
            MinimumSize = new Size(640, 420);

            dots = new ImageList();
            dots.ImageSize = new Size(16, 16);
            dots.ColorDepth = ColorDepth.Depth32Bit;
            foreach (GroupKind k in Enum.GetValues(typeof(GroupKind))) dots.Images.Add(k.ToString(), Dot(GroupText.ColorOf(k)));

            tabs = new TabControl();
            tabs.Dock = DockStyle.Fill;
            tabs.Padding = new Point(14, 5);

            // ---------------------------------------------------------- Containers
            var pageGroups = new TabPage("Containers");
            pageGroups.Padding = new Padding(10);
            list = new ListView();
            list.Dock = DockStyle.Fill;
            list.View = View.Details;
            list.FullRowSelect = true;
            list.MultiSelect = false;
            list.HideSelection = false;
            list.SmallImageList = dots;
            list.Columns.Add("Group", 190);
            list.Columns.Add("State", 230);
            list.Columns.Add("Last activity", 200);
            list.Columns.Add("Ports", 120);
            list.SelectedIndexChanged += (s, e) => UpdateButtons();
            list.DoubleClick += (s, e) => { var g = Selected(); if (g != null && g.Sleeping) engine.WakeNow(g.Name); };

            lblDetails = new Label();
            lblDetails.Dock = DockStyle.Bottom;
            lblDetails.Height = 44;
            lblDetails.Padding = new Padding(0, 6, 0, 0);
            lblDetails.ForeColor = SystemColors.GrayText;

            var actions = new FlowLayoutPanel();
            actions.Dock = DockStyle.Bottom;
            actions.Height = 40;
            actions.Padding = new Padding(0, 6, 0, 0);
            btnStop = MakeButton("Stop now", (s, e) => { var g = Selected(); if (g != null) engine.StopNow(g.Name); });
            btnStart = MakeButton("Start now", (s, e) => { var g = Selected(); if (g != null) engine.WakeNow(g.Name); });
            chkNever = new CheckBox();
            chkNever.Text = "Never stop automatically";
            chkNever.AutoSize = true;
            chkNever.Margin = new Padding(16, 7, 3, 3);
            chkNever.Click += (s, e) => { var g = Selected(); if (g != null) { engine.SetNeverStop(g.Name, chkNever.Checked); RefreshList(); } };
            actions.Controls.AddRange(new Control[] { btnStop, btnStart, chkNever });

            pageGroups.Controls.Add(list);
            pageGroups.Controls.Add(lblDetails);
            pageGroups.Controls.Add(actions);

            // ---------------------------------------------------------- Settings
            var pageSettings = new TabPage("Settings");
            pageSettings.Padding = new Padding(14);
            pageSettings.AutoScroll = true;
            pageSettings.Controls.Add(BuildSettings());

            // ---------------------------------------------------------- Log
            var pageLog = new TabPage("Log");
            pageLog.Padding = new Padding(10);
            logBox = new TextBox();
            logBox.Dock = DockStyle.Fill;
            logBox.Multiline = true;
            logBox.ReadOnly = true;
            logBox.ScrollBars = ScrollBars.Both;
            logBox.WordWrap = false;
            logBox.Font = new Font("Consolas", 9f);
            logBox.BackColor = SystemColors.Window;
            var logActions = new FlowLayoutPanel();
            logActions.Dock = DockStyle.Bottom;
            logActions.Height = 40;
            logActions.Padding = new Padding(0, 6, 0, 0);
            logActions.Controls.Add(MakeButton("Refresh", (s, e) => LoadLog()));
            logActions.Controls.Add(MakeButton("Open log file", (s, e) => Open(Paths.LogFile)));
            logActions.Controls.Add(MakeButton("Open data folder", (s, e) => Open(Paths.Dir)));
            pageLog.Controls.Add(logBox);
            pageLog.Controls.Add(logActions);

            tabs.TabPages.AddRange(new[] { pageGroups, pageSettings, pageLog });
            tabs.SelectedIndexChanged += (s, e) =>
            {
                if (tabs.SelectedTab == pageLog) LoadLog();
                if (tabs.SelectedTab == pageSettings) LoadSettings();
            };

            lblStatus = new Label();
            lblStatus.Dock = DockStyle.Bottom;
            lblStatus.Height = 28;
            lblStatus.Padding = new Padding(12, 0, 0, 0);
            lblStatus.TextAlign = ContentAlignment.MiddleLeft;
            lblStatus.BackColor = SystemColors.ControlLight;

            Controls.Add(tabs);
            Controls.Add(lblStatus);

            refresh = new Timer();
            refresh.Interval = 2000;
            refresh.Tick += (s, e) => { RefreshList(); if (tabs.SelectedTab == pageLog) LoadLog(); };
            VisibleChanged += (s, e) =>
            {
                refresh.Enabled = Visible;
                if (Visible) { RefreshList(); LoadSettings(); }
            };
            FormClosing += (s, e) =>
            {
                if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); }
            };
        }

        /// <summary>Selects a tab by name: containers, settings or log.</summary>
        public void SelectTab(string name)
        {
            foreach (TabPage p in tabs.TabPages)
                if (string.Equals(p.Text, name, StringComparison.OrdinalIgnoreCase)) tabs.SelectedTab = p;
        }

        Control BuildSettings()
        {
            var t = new TableLayoutPanel();
            t.Dock = DockStyle.Top;
            t.AutoSize = true;
            t.ColumnCount = 2;
            t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            AddHeader(t, "Automatic stopping");
            numIdle = AddNumber(t, "Stop a group after it is idle for", 1, 1440, "minutes");
            numPoll = AddNumber(t, "Check Docker every", 15, 600, "seconds");
            chkPaused = AddCheck(t, "Pause automatic stopping (waking still works)");

            AddHeader(t, "Waking");
            chkWake = AddCheck(t, "Start a sleeping group on the first request to one of its ports");

            AddHeader(t, "App");
            chkNotify = AddCheck(t, "Show notifications when groups stop or start");
            chkStartup = AddCheck(t, "Start Dozer when I sign in to Windows");

            AddHeader(t, "Advanced");
            numBytes = AddNumber(t, "Outside traffic that counts as activity", 0, 1000000, "bytes per minute");
            numCpu = AddNumber(t, "CPU use that counts as activity (0 = off)", 0, 1000, "% of one core");
            numCrash = AddNumber(t, "Stop a crash-looping group after (0 = off)", 0, 100, "restarts in 10 minutes");
            numStopTimeout = AddNumber(t, "Time containers get to shut down", 1, 600, "seconds");
            numWakeTimeout = AddNumber(t, "Time a waking request waits for an answer", 10, 900, "seconds");
            chkVerbose = AddCheck(t, "Detailed log (every measurement)");

            var buttons = new FlowLayoutPanel();
            buttons.AutoSize = true;
            buttons.Margin = new Padding(0, 16, 0, 0);
            buttons.Controls.Add(MakeButton("Open settings file", (s, e) => Open(Paths.Config)));
            lblSaved = new Label();
            lblSaved.AutoSize = true;
            lblSaved.Margin = new Padding(12, 9, 3, 3);
            lblSaved.ForeColor = SystemColors.GrayText;
            lblSaved.Text = "Changes are saved automatically.";
            buttons.Controls.Add(lblSaved);
            t.Controls.Add(buttons, 0, t.RowCount);
            t.SetColumnSpan(buttons, 2);
            t.RowCount++;
            return t;
        }

        static void AddHeader(TableLayoutPanel t, string text)
        {
            var l = new Label();
            l.Text = text;
            l.AutoSize = true;
            l.Font = new Font("Segoe UI Semibold", 10f);
            l.Margin = new Padding(0, t.RowCount == 0 ? 0 : 14, 0, 4);
            t.Controls.Add(l, 0, t.RowCount);
            t.SetColumnSpan(l, 2);
            t.RowCount++;
        }

        NumericUpDown AddNumber(TableLayoutPanel t, string label, int min, int max, string unit)
        {
            var l = new Label();
            l.Text = label;
            l.AutoSize = true;
            l.Margin = new Padding(12, 7, 12, 3);
            var n = new NumericUpDown();
            n.Minimum = min;
            n.Maximum = max;
            n.Width = 90;
            n.TextAlign = HorizontalAlignment.Right;
            n.ValueChanged += (s, e) => SaveSettings();
            var u = new Label();
            u.Text = unit;
            u.AutoSize = true;
            u.Margin = new Padding(6, 7, 3, 3);
            u.ForeColor = SystemColors.GrayText;
            var f = new FlowLayoutPanel();
            f.AutoSize = true;
            f.Margin = new Padding(0, 2, 0, 2);
            f.Controls.Add(n);
            f.Controls.Add(u);
            t.Controls.Add(l, 0, t.RowCount);
            t.Controls.Add(f, 1, t.RowCount);
            t.RowCount++;
            return n;
        }

        CheckBox AddCheck(TableLayoutPanel t, string text)
        {
            var c = new CheckBox();
            c.Text = text;
            c.AutoSize = true;
            c.Margin = new Padding(12, 5, 3, 3);
            c.CheckedChanged += (s, e) => SaveSettings();
            t.Controls.Add(c, 0, t.RowCount);
            t.SetColumnSpan(c, 2);
            t.RowCount++;
            return c;
        }

        static Button MakeButton(string text, EventHandler click)
        {
            var b = new Button();
            b.Text = text;
            b.AutoSize = true;
            b.Padding = new Padding(8, 2, 8, 2);
            b.Click += click;
            return b;
        }

        // ------------------------------------------------------------------ data

        GroupView Selected()
        {
            if (list.SelectedItems.Count == 0) return null;
            return list.SelectedItems[0].Tag as GroupView;
        }

        public void RefreshList()
        {
            var cfg = engine.Cfg;
            var snap = engine.Snapshot;
            string selected = Selected() != null ? Selected().Name : null;
            list.BeginUpdate();
            // Update rows in place so the selection and scroll position stay put.
            while (list.Items.Count > snap.Count) list.Items.RemoveAt(list.Items.Count - 1);
            for (int i = 0; i < snap.Count; i++)
            {
                var g = snap[i];
                GroupKind kind;
                string state = GroupText.State(g, cfg, out kind);
                string last = g.Sleeping
                    ? (string.IsNullOrEmpty(g.SleepReason) ? "" : "stopped: " + g.SleepReason)
                    : g.LastActivity.ToString("HH:mm") + (string.IsNullOrEmpty(g.LastReason) ? "" : "  " + g.LastReason);
                string ports = string.Join(", ", g.Ports);
                ListViewItem it;
                if (i < list.Items.Count) it = list.Items[i];
                else { it = new ListViewItem(new[] { "", "", "", "" }); list.Items.Add(it); }
                it.Text = g.Name;
                it.SubItems[1].Text = state;
                it.SubItems[2].Text = last;
                it.SubItems[3].Text = ports;
                it.ImageKey = kind.ToString();
                it.Tag = g;
                it.Selected = g.Name == selected;
            }
            list.EndUpdate();

            int awake = snap.Count(g => !g.Sleeping), asleep = snap.Count(g => g.Sleeping);
            lblStatus.Text = engine.DockerStatus != null
                ? "  " + engine.DockerStatus
                : "  " + awake + " group(s) running, " + asleep + " sleeping"
                  + (cfg.Paused ? "   |   automatic stopping is paused" : "   |   stops after " + cfg.IdleMinutes + " min idle");
            lblStatus.ForeColor = engine.DockerStatus != null ? Color.FromArgb(190, 90, 0) : SystemColors.ControlText;
            UpdateButtons();
        }

        void UpdateButtons()
        {
            var g = Selected();
            btnStop.Enabled = g != null && !g.Sleeping && !g.Waking;
            btnStart.Enabled = g != null && g.Sleeping && !g.Waking;
            chkNever.Enabled = g != null;
            chkNever.Checked = g != null && g.NeverStop;
            if (g == null)
            {
                lblDetails.Text = "Select a group to stop or start it. Sleeping groups start by themselves on the first request to one of their ports.";
                return;
            }
            var parts = new List<string>();
            parts.Add(g.Sleeping ? g.Total + " container(s) stopped" : g.Running + " of " + g.Total + " container(s) running");
            if (g.DependsOn.Count > 0) parts.Add("uses " + string.Join(", ", g.DependsOn));
            if (g.KeptFor.Count > 0) parts.Add("needed by " + string.Join(", ", g.KeptFor));
            if (g.Sleeping && g.Ports.Count > 0)
                parts.Add(engine.Cfg.WakeOnAccess ? "starts on a request to port " + string.Join(", ", g.Ports) : "waking on request is off");
            lblDetails.Text = g.Name + ": " + string.Join("  |  ", parts);
        }

        /// <summary>Shows values changed outside the window (menu or config.json).</summary>
        public void ReloadSettings()
        {
            if (numIdle.Focused || numPoll.Focused || numBytes.Focused || numCpu.Focused ||
                numCrash.Focused || numStopTimeout.Focused || numWakeTimeout.Focused) return; // user is typing
            LoadSettings();
            RefreshList();
        }

        void LoadSettings()
        {
            loadingSettings = true;
            try
            {
                var c = engine.Cfg;
                SetNum(numIdle, c.IdleMinutes);
                SetNum(numPoll, c.PollSeconds);
                SetNum(numBytes, c.ActivityBytesPerMinute);
                SetNum(numCpu, c.CpuActivePercent);
                SetNum(numCrash, c.CrashLoopRestarts);
                SetNum(numStopTimeout, c.StopTimeoutSeconds);
                SetNum(numWakeTimeout, c.WakeTimeoutSeconds);
                chkPaused.Checked = c.Paused;
                chkWake.Checked = c.WakeOnAccess;
                chkNotify.Checked = c.Notifications;
                chkVerbose.Checked = c.Verbose;
                bool? auto = Autostart.IsEnabled();
                chkStartup.Checked = auto == true;
            }
            finally { loadingSettings = false; }
        }

        static void SetNum(NumericUpDown n, int v)
        {
            n.Value = Math.Max(n.Minimum, Math.Min(n.Maximum, v));
        }

        void SaveSettings()
        {
            if (loadingSettings) return;
            var c = engine.Cfg;
            c.IdleMinutes = (int)numIdle.Value;
            c.PollSeconds = (int)numPoll.Value;
            c.ActivityBytesPerMinute = (int)numBytes.Value;
            c.CpuActivePercent = (int)numCpu.Value;
            c.CrashLoopRestarts = (int)numCrash.Value;
            c.StopTimeoutSeconds = (int)numStopTimeout.Value;
            c.WakeTimeoutSeconds = (int)numWakeTimeout.Value;
            c.Paused = chkPaused.Checked;
            c.WakeOnAccess = chkWake.Checked;
            c.Notifications = chkNotify.Checked;
            c.Verbose = chkVerbose.Checked;
            engine.SaveConfig();
            if (Autostart.IsEnabled() != chkStartup.Checked) Autostart.SetEnabled(chkStartup.Checked);
            lblSaved.Text = "Saved at " + DateTime.Now.ToString("HH:mm:ss") + ".";
        }

        void LoadLog()
        {
            try
            {
                string text;
                using (var fs = new FileStream(Paths.LogFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs))
                    text = sr.ReadToEnd();
                var lines = text.Split('\n');
                string tail = string.Join("\n", lines.Skip(Math.Max(0, lines.Length - 400))).Replace("\r", "").Replace("\n", Environment.NewLine);
                if (tail == logBox.Text) return;
                logBox.Text = tail;
                logBox.SelectionStart = logBox.TextLength;
                logBox.ScrollToCaret();
            }
            catch (Exception ex) { logBox.Text = "Cannot read the log: " + ex.Message; }
        }

        static void Open(string path)
        {
            try
            {
                if (Directory.Exists(path)) Process.Start("explorer.exe", "\"" + path + "\"");
                else
                {
                    if (!File.Exists(path)) File.WriteAllText(path, "");
                    Process.Start("notepad.exe", "\"" + path + "\"");
                }
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "Dozer"); }
        }

        static Image Dot(Color color)
        {
            var bmp = new Bitmap(16, 16);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var b = new SolidBrush(color)) g.FillEllipse(b, 3, 3, 10, 10);
            }
            return bmp;
        }
    }
}
