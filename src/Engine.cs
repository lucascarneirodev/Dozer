using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;

namespace Dozer
{
    public class GroupView
    {
        public string Name;
        public int Running, Total;
        public bool Sleeping, Waking, NeverStop;
        public DateTime LastActivity;
        public string LastReason;
        public List<int> Ports = new List<int>();
        public DateTime SleepingSince;
        public string SleepReason;
        public List<string> DependsOn = new List<string>();
        public List<string> KeptFor = new List<string>();
    }

    /// <summary>Watches Docker, stops idle groups and wakes them on demand.</summary>
    public class Engine
    {
        public Config Cfg;
        readonly State st;
        readonly object sync = new object();

        readonly ConcurrentDictionary<string, DateTime> lastActivity = new ConcurrentDictionary<string, DateTime>();
        readonly ConcurrentDictionary<string, string> lastReason = new ConcurrentDictionary<string, string>();
        Dictionary<string, long> prevRules;
        Dictionary<string, long> prevCpu;
        DateTime prevAt;
        DateTime lastPollAt;
        bool wakeActive;
        readonly Dictionary<string, int> prevRestarts = new Dictionary<string, int>();
        readonly Dictionary<string, List<DateTime>> restartEvents = new Dictionary<string, List<DateTime>>();
        string ruleSignature;
        Dictionary<string, string> chainToGroup = new Dictionary<string, string>();
        readonly Dictionary<int, WakeListener> listeners = new Dictionary<int, WakeListener>();
        readonly Dictionary<string, ManualResetEvent> waking = new Dictionary<string, ManualResetEvent>();
        List<ContainerInfo> lastContainers = new List<ContainerInfo>();
        string lastDepSig;
        volatile Dictionary<string, HashSet<string>> configDeps = new Dictionary<string, HashSet<string>>();

        Timer timer;
        readonly object pollLock = new object();

        public volatile string DockerStatus = "Starting...";
        public volatile List<GroupView> Snapshot = new List<GroupView>();
        public event Action Changed;
        public Action<string, string> Notify;

        static readonly Regex DataStoreName = new Regex(@"(^|[-_])(db|database|postgres|postgresql|mysql|mariadb|mongo|mongodb|redis|valkey|rabbitmq|kafka|zookeeper|etcd|minio)([-_]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public Engine()
        {
            Cfg = Config.Load();
            Log.Verbose = Cfg.Verbose;
            st = State.Load();
        }

        public void Start()
        {
            lock (sync)
            {
                wakeActive = Cfg.WakeOnAccess;
                if (Cfg.WakeOnAccess)
                    foreach (var g in st.Sleeping) OpenListeners(g);
            }
            BuildSnapshot();
            timer = new Timer(Tick, null, 1000, Cfg.PollSeconds * 1000);
        }

        public void Shutdown()
        {
            if (timer != null) timer.Dispose();
            lock (sync)
            {
                foreach (var l in listeners.Values) l.Stop();
                listeners.Clear();
            }
        }

        public void ReloadConfig()
        {
            var c = Config.Load();
            lock (sync)
            {
                Cfg = c;
                Log.Verbose = c.Verbose;
                // Compare with what is actually active: menu and window edit Cfg in place before saving.
                if (c.WakeOnAccess != wakeActive)
                {
                    wakeActive = c.WakeOnAccess;
                    if (c.WakeOnAccess) foreach (var g in st.Sleeping) OpenListeners(g);
                    else { foreach (var l in listeners.Values) l.Stop(); listeners.Clear(); }
                }
            }
            if (timer != null) timer.Change(1000, Cfg.PollSeconds * 1000);
            Log.Info("settings reloaded");
        }

        public void SaveConfig()
        {
            Cfg.Save();
        }

        public void PollSoon()
        {
            if (timer != null) timer.Change(200, Cfg.PollSeconds * 1000);
        }

        void Tick(object _)
        {
            if (!Monitor.TryEnter(pollLock)) return;
            try { Poll(); }
            catch (Exception ex) { Log.Error("poll failed: " + ex); }
            finally { Monitor.Exit(pollLock); RaiseChanged(); }
        }

        void RaiseChanged()
        {
            var h = Changed;
            if (h != null) try { h(); } catch { }
        }

        void Say(string title, string text)
        {
            Log.Info(title + ": " + text);
            if (Cfg.Notifications && Notify != null) try { Notify(title, text); } catch { }
        }

        // ------------------------------------------------------------------ grouping

        public string GroupOf(ContainerInfo c)
        {
            string g;
            if (Cfg.GroupOverrides.TryGetValue(c.Name, out g) && !string.IsNullOrEmpty(g)) return g;
            g = c.Label("dozer.group");
            if (!string.IsNullOrEmpty(g)) return g;
            string project = c.Label("com.docker.compose.project");
            // Supabase CLI stacks are labelled with the app's compose project; keep them as their own group.
            if (c.Name.StartsWith("supabase_", StringComparison.OrdinalIgnoreCase))
                return "supabase-" + (project ?? c.Name.Substring(c.Name.LastIndexOf('_') + 1));
            if (!string.IsNullOrEmpty(project)) return project;
            int i = c.Name.IndexOfAny(new[] { '-', '_', '.' });
            return i > 0 ? c.Name.Substring(0, i) : c.Name;
        }

        bool IsNeverStop(string group)
        {
            lock (sync) return Cfg.NeverStop.Any(n => string.Equals(n, group, StringComparison.OrdinalIgnoreCase));
        }

        IEnumerable<string> DependenciesOf(string group)
        {
            DateTime limit = DateTime.Now.AddDays(-30);
            var result = new List<string>();
            lock (sync)
                result.AddRange(st.Dependencies
                    .Where(d => d.From == group && ParseTime(d.LastSeen) > limit)
                    .Select(d => d.To));
            HashSet<string> fromConfig;
            if (configDeps.TryGetValue(group, out fromConfig)) result.AddRange(fromConfig);
            return result.Where(d => d != group).Distinct().ToList();
        }

        static DateTime ParseTime(string s)
        {
            DateTime t;
            return DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out t) ? t : DateTime.MinValue;
        }

        static string Now() { return DateTime.Now.ToString("o", CultureInfo.InvariantCulture); }

        // ------------------------------------------------------------------ polling

        void Poll()
        {
            DateTime now = DateTime.Now;
            // After sleep/hibernation nothing could have used the containers: restart the idle clocks.
            if (lastPollAt != default(DateTime) && (now - lastPollAt).TotalSeconds > Math.Max(180, Cfg.PollSeconds * 3))
            {
                Log.Info("resumed after " + (int)(now - lastPollAt).TotalMinutes + " min without checks; idle timers restarted");
                foreach (string k in lastActivity.Keys.ToList()) lastActivity[k] = now;
                prevRules = null;
                prevCpu = null;
            }
            lastPollAt = now;
            string err;
            var all = DockerCli.InspectAll(out err);
            if (all == null)
            {
                DockerStatus = "Docker is not running (" + err + ")";
                ruleSignature = null;
                prevRules = null;
                prevCpu = null;
                lastActivity.Clear(); // give everything a fresh grace period when Docker comes back
                BuildSnapshot();
                return;
            }
            DockerStatus = null;

            if (!Traffic.EnsureHelper(all)) DockerStatus = Traffic.LastError;

            var cs = all.Where(c => !c.IsHelper).ToList();
            foreach (var c in cs) c.Group = GroupOf(c);
            lastContainers = cs;
            configDeps = FindConfigDependencies(cs);
            string depSig = string.Join("; ", configDeps.OrderBy(k => k.Key).Select(k => k.Key + " -> " + string.Join(", ", k.Value.OrderBy(x => x))));
            if (depSig != lastDepSig) { lastDepSig = depSig; Log.Info("dependencies from container settings: " + (depSig.Length > 0 ? depSig : "none")); }

            lock (sync)
            {
                // Groups started outside Dozer (Docker Desktop, CLI, compose) are no longer asleep.
                foreach (var sg in st.Sleeping.ToList())
                {
                    if (waking.ContainsKey(sg.Name)) continue;
                    var mine = cs.Where(c => sg.ContainerIds.Contains(c.Id)).ToList();
                    if (mine.Count == 0)
                    {
                        Log.Info(sg.Name + ": its containers were removed, forgetting it");
                        RemoveSleeping(sg);
                    }
                    else if (mine.Any(c => c.Running))
                    {
                        Log.Info(sg.Name + ": started outside Dozer");
                        RemoveSleeping(sg);
                        lastActivity[sg.Name] = now;
                    }
                }
            }

            var running = cs.Where(c => c.Running).ToList();
            var withIp = running.Where(c => c.Ips.Count > 0).ToList();
            var runningGroups = running.Select(c => c.Group).Distinct().OrderBy(x => x).ToList();
            var gateways = new HashSet<string>(withIp.SelectMany(c => c.Gateways));

            // (Re)build the counting rules when the set of running containers or their addresses changes.
            string sig = string.Join(";", withIp.OrderBy(c => c.Id).Select(c => c.Group + "=" + string.Join(",", c.Ips)))
                         + "|" + string.Join(",", gateways.OrderBy(x => x));
            if (sig != ruleSignature && DockerStatus == null)
            {
                var index = new Dictionary<string, int>();
                int n = 0;
                foreach (string g in withIp.Select(c => c.Group).Distinct().OrderBy(x => x)) index[g] = n++;
                if (Traffic.Apply(index, withIp, gateways))
                {
                    ruleSignature = sig;
                    chainToGroup = index.ToDictionary(kv => "DZ_" + kv.Value, kv => kv.Key);
                    prevRules = null;
                    Log.Debug("counting rules rebuilt for " + index.Count + " groups");
                }
                else DockerStatus = Traffic.LastError;
            }

            TrafficSample sample = DockerStatus == null ? Traffic.Read(running.Select(c => c.Id)) : null;
            if (sample != null && !sample.HookOk) ruleSignature = null; // Docker VM restarted: re-apply next time

            var ipGroup = new Dictionary<string, string>();
            foreach (var c in withIp) foreach (string ip in c.Ips) ipGroup[ip] = c.Group;

            double elapsed = prevAt == default(DateTime) ? 0 : (now - prevAt).TotalSeconds;
            var activeNow = new Dictionary<string, string>();

            foreach (string g in runningGroups)
                if (!lastActivity.ContainsKey(g)) { lastActivity[g] = now; lastReason[g] = "first seen"; }

            if (sample != null && elapsed > 0)
            {
                double threshold = Cfg.ActivityBytesPerMinute * elapsed / 60.0;
                var outside = new Dictionary<string, long>();
                var host = new Dictionary<string, long>();
                var fromGroups = new Dictionary<string, Dictionary<string, long>>();

                if (prevRules != null)
                {
                    foreach (var kv in sample.Rules)
                    {
                        long prev;
                        if (!prevRules.TryGetValue(kv.Key, out prev) || kv.Value < prev) continue;
                        long delta = kv.Value - prev;
                        if (delta == 0) continue;
                        string[] parts = kv.Key.Split('|');
                        string dest;
                        if (!chainToGroup.TryGetValue(parts[0], out dest)) continue;
                        string src = parts[1];
                        string srcGroup;
                        if (src != "*" && ipGroup.TryGetValue(src, out srcGroup))
                        {
                            if (srcGroup == dest) continue; // internal traffic does not count
                            if (!fromGroups.ContainsKey(dest)) fromGroups[dest] = new Dictionary<string, long>();
                            long cur;
                            fromGroups[dest].TryGetValue(srcGroup, out cur);
                            fromGroups[dest][srcGroup] = cur + delta;
                        }
                        else if (src != "*" && gateways.Contains(src))
                        {
                            long cur; host.TryGetValue(dest, out cur); host[dest] = cur + delta;
                        }
                        long o; outside.TryGetValue(dest, out o); outside[dest] = o + delta;
                    }
                }

                foreach (string g in runningGroups)
                {
                    long ext; outside.TryGetValue(g, out ext);
                    long fromHost; host.TryGetValue(g, out fromHost);
                    double cpu = 0;
                    if (prevCpu != null)
                    {
                        long ns = 0;
                        foreach (var c in running.Where(x => x.Group == g))
                        {
                            long a, b;
                            if (sample.CpuNs.TryGetValue(c.Id, out a) && prevCpu.TryGetValue(c.Id, out b) && a >= b) ns += a - b;
                        }
                        cpu = ns / (elapsed * 1e9) * 100.0;
                    }

                    Dictionary<string, long> fg;
                    if (fromGroups.TryGetValue(g, out fg))
                        foreach (var kv in fg)
                            if (kv.Value > threshold) RecordDependency(kv.Key, g);

                    string reason = null;
                    if (ext > threshold)
                        reason = fromHost > threshold ? "requests from Windows" :
                                 fg != null && fg.Count > 0 ? "used by " + string.Join(", ", fg.Where(x => x.Value > 0).Select(x => x.Key)) :
                                 "incoming traffic";
                    else if (Cfg.CpuActivePercent > 0 && cpu >= Cfg.CpuActivePercent)
                        reason = string.Format(CultureInfo.InvariantCulture, "busy ({0:0}% CPU)", cpu);
                    if (reason != null) activeNow[g] = reason;

                    Log.Debug(string.Format(CultureInfo.InvariantCulture,
                        "{0}: outside={1} B (host {2} B) cpu={3:0.0}%{4}", g, ext, fromHost, cpu,
                        reason != null ? " -> active: " + reason : ""));
                }

                // A group in use keeps the groups it depends on awake.
                foreach (string a in activeNow.Keys.ToList())
                    MarkDependencies(a, activeNow, new HashSet<string>());
            }

            foreach (var kv in activeNow)
            {
                lastActivity[kv.Key] = now;
                lastReason[kv.Key] = kv.Value;
            }

            if (sample != null)
            {
                prevRules = sample.Rules;
                prevCpu = sample.CpuNs;
                prevAt = now;
            }

            // Crash-loop guard: a container that keeps restarting is never idle, so stop its group.
            if (Cfg.CrashLoopRestarts > 0)
            {
                foreach (var c in cs)
                {
                    int before;
                    if (prevRestarts.TryGetValue(c.Id, out before) && c.RestartCount > before)
                    {
                        List<DateTime> ev;
                        if (!restartEvents.TryGetValue(c.Id, out ev)) restartEvents[c.Id] = ev = new List<DateTime>();
                        for (int i = 0; i < c.RestartCount - before && i < 100; i++) ev.Add(now);
                    }
                    prevRestarts[c.Id] = c.RestartCount;
                }
                foreach (var kv in restartEvents.ToList())
                {
                    kv.Value.RemoveAll(t => (now - t).TotalMinutes > 10);
                    if (kv.Value.Count < Cfg.CrashLoopRestarts) continue;
                    var c = cs.FirstOrDefault(x => x.Id == kv.Key);
                    if (c == null || IsNeverStop(c.Group) || !running.Any(x => x.Group == c.Group)) continue;
                    kv.Value.Clear();
                    StopGroup(c.Group, "crash loop: " + c.Name + " restarted " + Cfg.CrashLoopRestarts + "+ times in 10 min", false);
                }
            }

            // A running group must not depend on a sleeping one (for example after a manual start).
            foreach (string g in runningGroups)
            {
                foreach (string d in DependenciesOf(g))
                {
                    bool asleep;
                    lock (sync) asleep = st.Sleeping.Any(s => s.Name == d && !(s.Reason ?? "").StartsWith("crash loop")) && !waking.ContainsKey(d);
                    if (!asleep) continue;
                    string dep = d, user = g;
                    ThreadPool.QueueUserWorkItem(_ => Wake(dep, "needed by " + user));
                }
            }

            // Idle stop.
            if (!Cfg.Paused && DockerStatus == null)
            {
                foreach (string g in runningGroups)
                {
                    if (IsNeverStop(g)) continue;
                    lock (sync) { if (waking.ContainsKey(g)) continue; }
                    DateTime last;
                    if (!lastActivity.TryGetValue(g, out last)) continue;
                    if ((now - last).TotalMinutes < Cfg.IdleMinutes) continue;
                    var users = UsersOf(g, runningGroups);
                    if (users.Count > 0) { Log.Debug(g + ": idle, kept running for " + string.Join(", ", users)); continue; }
                    StopGroup(g, "idle for " + Cfg.IdleMinutes + " min", false);
                }
            }

            BuildSnapshot();
        }

        static readonly Regex HostDockerInternal = new Regex(@"host\.docker\.internal:(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// Dependencies declared in container settings: an environment value that names a container of another
        /// group (e.g. http://supabase_kong_x:8000, redis://app-redis:6379) or host.docker.internal:PORT where
        /// PORT is published by another group.
        /// </summary>
        static Dictionary<string, HashSet<string>> FindConfigDependencies(List<ContainerInfo> cs)
        {
            var deps = new Dictionary<string, HashSet<string>>();
            var portGroup = new Dictionary<int, string>();
            foreach (var c in cs) foreach (int p in c.Ports) if (!portGroup.ContainsKey(p) || c.Running) portGroup[p] = c.Group;
            var names = cs.Where(c => c.Name.Length >= 4).ToList();
            foreach (var c in cs)
            {
                foreach (string e in c.Env)
                {
                    int eq = e.IndexOf('=');
                    if (eq < 0) continue;
                    string v = e.Substring(eq + 1);
                    if (v.Length < 4) continue;
                    foreach (var other in names)
                    {
                        if (other.Group == c.Group) continue;
                        int i = v.IndexOf(other.Name, StringComparison.OrdinalIgnoreCase);
                        while (i >= 0)
                        {
                            bool startOk = i == 0 || !IsNameChar(v[i - 1]);
                            int end = i + other.Name.Length;
                            bool endOk = end >= v.Length || !IsNameChar(v[end]);
                            if (startOk && endOk) { Add(deps, c.Group, other.Group); break; }
                            i = v.IndexOf(other.Name, i + 1, StringComparison.OrdinalIgnoreCase);
                        }
                    }
                    foreach (Match m in HostDockerInternal.Matches(v))
                    {
                        string g;
                        if (portGroup.TryGetValue(int.Parse(m.Groups[1].Value), out g) && g != c.Group) Add(deps, c.Group, g);
                    }
                }
            }
            return deps;
        }

        static bool IsNameChar(char ch) { return char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' || ch == '.'; }

        static void Add(Dictionary<string, HashSet<string>> d, string from, string to)
        {
            HashSet<string> set;
            if (!d.TryGetValue(from, out set)) d[from] = set = new HashSet<string>();
            set.Add(to);
        }

        /// <summary>Running groups that depend on this group.</summary>
        List<string> UsersOf(string group, IEnumerable<string> runningGroups)
        {
            return runningGroups.Where(r => r != group && DependenciesOf(r).Contains(group)).ToList();
        }

        void MarkDependencies(string group, Dictionary<string, string> active, HashSet<string> seen)
        {
            if (!seen.Add(group)) return;
            foreach (string d in DependenciesOf(group))
            {
                if (!active.ContainsKey(d)) active[d] = "used by " + group;
                MarkDependencies(d, active, seen);
            }
        }

        void RecordDependency(string from, string to)
        {
            lock (sync)
            {
                var e = st.Dependencies.FirstOrDefault(d => d.From == from && d.To == to);
                bool isNew = e == null;
                if (isNew)
                {
                    e = new DepEdge { From = from, To = to };
                    st.Dependencies.Add(e);
                    Log.Info("learned dependency: " + from + " -> " + to);
                }
                DateTime last = ParseTime(e.LastSeen);
                e.LastSeen = Now();
                if (isNew || (DateTime.Now - last).TotalHours > 1) st.Save();
            }
        }

        // ------------------------------------------------------------------ stop / wake

        /// <summary>Stops a group now (from the menu). Runs on a worker thread.</summary>
        public void StopNow(string group)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Monitor.Enter(pollLock);
                try
                {
                    string err;
                    var all = DockerCli.InspectAll(out err);
                    if (all != null)
                    {
                        var cs = all.Where(c => !c.IsHelper).ToList();
                        foreach (var c in cs) c.Group = GroupOf(c);
                        lastContainers = cs;
                        StopGroup(group, "stopped from the menu", true);
                    }
                }
                finally { Monitor.Exit(pollLock); BuildSnapshot(); RaiseChanged(); }
            });
        }

        void StopGroup(string group, string reason, bool manual)
        {
            var members = lastContainers.Where(c => c.Group == group && c.Running).ToList();
            if (members.Count == 0) return;
            // Data stores last, so apps can shut down cleanly.
            var ordered = members.OrderBy(c => DataStoreName.IsMatch(c.Name) ? 1 : 0).ToList();
            Log.Info("stopping " + group + " (" + reason + "): " + string.Join(", ", ordered.Select(c => c.Name)));
            var r = DockerCli.Run("stop -t " + Cfg.StopTimeoutSeconds + " " + string.Join(" ", ordered.Select(c => c.Id)),
                null, (Cfg.StopTimeoutSeconds + 60) * 1000);
            if (!r.Ok)
            {
                Say("Dozer could not stop " + group, DockerCli.FirstLine(r.Err));
                return;
            }
            var ports = members.SelectMany(c => c.Ports).Distinct().OrderBy(p => p).ToList();
            lock (sync)
            {
                var sg = st.Sleeping.FirstOrDefault(s => s.Name == group);
                if (sg == null)
                {
                    sg = new SleepingGroup { Name = group, ContainerIds = new List<string>(), ContainerNames = new List<string>(), Ports = new List<int>() };
                    st.Sleeping.Add(sg);
                }
                foreach (var c in members)
                {
                    if (!sg.ContainerIds.Contains(c.Id)) sg.ContainerIds.Add(c.Id);
                    if (!sg.ContainerNames.Contains(c.Name)) sg.ContainerNames.Add(c.Name);
                }
                foreach (int p in ports) if (!sg.Ports.Contains(p)) sg.Ports.Add(p);
                sg.StoppedAt = Now();
                sg.Reason = reason;
                st.Save();
                if (Cfg.WakeOnAccess) OpenListeners(sg);
            }
            DateTime removed; lastActivity.TryRemove(group, out removed);
            foreach (var c in members) restartEvents.Remove(c.Id);
            string wake = Cfg.WakeOnAccess && ports.Count > 0
                ? " It starts again on the next request to port " + string.Join(", ", ports) + "."
                : "";
            Say("Stopped " + group, char.ToUpper(reason[0]) + reason.Substring(1) + "." + wake);
        }

        void OpenListeners(SleepingGroup sg)
        {
            foreach (int port in sg.Ports)
            {
                if (listeners.ContainsKey(port)) continue;
                var l = new WakeListener(sg.Name, port, OnWakeConnection);
                if (l.Start()) listeners[port] = l;
            }
        }

        void CloseListeners(string group)
        {
            foreach (var kv in listeners.Where(x => x.Value.Group == group).ToList())
            {
                kv.Value.Stop();
                listeners.Remove(kv.Key);
            }
        }

        void RemoveSleeping(SleepingGroup sg)
        {
            st.Sleeping.Remove(sg);
            CloseListeners(sg.Name);
            st.Save();
        }

        void OnWakeConnection(WakeListener l, TcpClient client)
        {
            Log.Debug("connection on port " + l.Port + " for sleeping group " + l.Group);
            if (Wake(l.Group, "request on port " + l.Port))
                Bridge.Run(client, l.Port, Cfg.WakeTimeoutSeconds);
            else
                try { client.Close(); } catch { }
        }

        public void WakeNow(string group)
        {
            ThreadPool.QueueUserWorkItem(_ => { Wake(group, "started from the menu"); RaiseChanged(); });
        }

        /// <summary>Starts a sleeping group (and the groups it depends on). Blocks until ready.</summary>
        public bool Wake(string group, string why)
        {
            ManualResetEvent ev;
            bool owner = false;
            lock (sync)
            {
                if (!waking.TryGetValue(group, out ev))
                {
                    if (!st.Sleeping.Any(s => s.Name == group)) return true; // already awake
                    ev = new ManualResetEvent(false);
                    waking[group] = ev;
                    owner = true;
                }
            }
            if (!owner)
            {
                ev.WaitOne(TimeSpan.FromSeconds(Cfg.WakeTimeoutSeconds + 30));
                lock (sync) return !st.Sleeping.Any(s => s.Name == group);
            }

            BuildSnapshot();
            RaiseChanged();
            try
            {
                foreach (string dep in DependenciesOf(group))
                {
                    bool sleeping;
                    lock (sync) sleeping = st.Sleeping.Any(s => s.Name == dep);
                    if (sleeping) Wake(dep, "needed by " + group);
                }

                SleepingGroup sg;
                lock (sync) sg = st.Sleeping.FirstOrDefault(s => s.Name == group);
                if (sg == null) return true;

                var ordered = sg.ContainerIds
                    .Select((id, i) => new { id, name = i < sg.ContainerNames.Count ? sg.ContainerNames[i] : "" })
                    .OrderBy(x => DataStoreName.IsMatch(x.name) ? 0 : 1)
                    .Select(x => x.id).ToList();
                Log.Info("waking " + group + " (" + why + ")");
                var r = DockerCli.Run("start " + string.Join(" ", ordered), null, Cfg.WakeTimeoutSeconds * 1000);
                if (!r.Ok)
                {
                    Say("Dozer could not start " + group, DockerCli.FirstLine(r.Err));
                    return false;
                }
                WaitHealthy(ordered, DateTime.Now.AddSeconds(Math.Min(90, Cfg.WakeTimeoutSeconds)));
                lock (sync)
                {
                    RemoveSleeping(sg);
                    lastActivity[group] = DateTime.Now;
                    lastReason[group] = why;
                }
                ruleSignature = null;
                Say("Woke " + group, char.ToUpper(why[0]) + why.Substring(1) + ".");
                return true;
            }
            catch (Exception ex)
            {
                Log.Error("wake " + group + " failed: " + ex);
                return false;
            }
            finally
            {
                lock (sync) waking.Remove(group);
                ev.Set();
                BuildSnapshot();
                RaiseChanged();
                PollSoon();
            }
        }

        static void WaitHealthy(List<string> ids, DateTime deadline)
        {
            while (DateTime.Now < deadline)
            {
                var r = DockerCli.Run("inspect -f \"{{.State.Running}} {{if .State.Health}}{{.State.Health.Status}}{{end}}\" " + string.Join(" ", ids), null, 15000);
                if (!r.Ok) return;
                var lines = r.Out.Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
                bool ready = lines.All(x => x.StartsWith("true") && !x.EndsWith("starting"));
                if (ready) return;
                Thread.Sleep(1000);
            }
        }

        // ------------------------------------------------------------------ UI data

        public void SetNeverStop(string group, bool value)
        {
            lock (sync)
            {
                Cfg.NeverStop.RemoveAll(n => string.Equals(n, group, StringComparison.OrdinalIgnoreCase));
                if (value) Cfg.NeverStop.Add(group);
            }
            Cfg.Save();
            if (!value) lastActivity[group] = DateTime.Now;
            BuildSnapshot();
        }

        void BuildSnapshot()
        {
            var views = new List<GroupView>();
            var cs = lastContainers ?? new List<ContainerInfo>();
            List<SleepingGroup> sleeping;
            HashSet<string> wakingNow;
            lock (sync)
            {
                sleeping = st.Sleeping.ToList();
                wakingNow = new HashSet<string>(waking.Keys);
            }
            foreach (var grp in cs.Where(c => c.Running).GroupBy(c => c.Group))
            {
                var v = new GroupView();
                v.Name = grp.Key;
                v.Running = grp.Count();
                v.Total = cs.Count(c => c.Group == grp.Key);
                v.NeverStop = IsNeverStop(grp.Key);
                v.Ports = grp.SelectMany(c => c.Ports).Distinct().OrderBy(p => p).ToList();
                DateTime t;
                v.LastActivity = lastActivity.TryGetValue(grp.Key, out t) ? t : DateTime.Now;
                string r;
                v.LastReason = lastReason.TryGetValue(grp.Key, out r) ? r : "";
                v.Waking = wakingNow.Contains(grp.Key);
                v.DependsOn = DependenciesOf(grp.Key).ToList();
                v.KeptFor = UsersOf(grp.Key, cs.Where(c => c.Running).Select(c => c.Group).Distinct());
                views.Add(v);
            }
            foreach (var sg in sleeping)
            {
                if (views.Any(x => x.Name == sg.Name)) continue;
                var v = new GroupView();
                v.Name = sg.Name;
                v.Sleeping = true;
                v.Waking = wakingNow.Contains(sg.Name);
                v.Total = sg.ContainerIds.Count;
                v.Ports = sg.Ports.ToList();
                v.SleepingSince = ParseTime(sg.StoppedAt);
                v.SleepReason = sg.Reason;
                v.NeverStop = IsNeverStop(sg.Name);
                v.DependsOn = DependenciesOf(sg.Name).ToList();
                views.Add(v);
            }
            Snapshot = views.OrderBy(v => v.Sleeping ? 1 : 0).ThenBy(v => v.Name).ToList();
        }
    }
}
