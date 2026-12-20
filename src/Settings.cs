using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace Dozer
{
    public static class Paths
    {
        public static readonly string Dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dozer");
        public static string Config { get { return Path.Combine(Dir, "config.json"); } }
        public static string State { get { return Path.Combine(Dir, "state.json"); } }
        public static string LogFile { get { return Path.Combine(Dir, "dozer.log"); } }

        public static void Ensure() { Directory.CreateDirectory(Dir); }
    }

    public static class Log
    {
        static readonly object Sync = new object();
        public static bool Verbose;

        public static void Info(string m) { Write("INFO ", m); }
        public static void Warn(string m) { Write("WARN ", m); }
        public static void Error(string m) { Write("ERROR", m); }
        public static void Debug(string m) { if (Verbose) Write("DEBUG", m); }

        static void Write(string level, string m)
        {
            lock (Sync)
            {
                try
                {
                    var fi = new FileInfo(Paths.LogFile);
                    if (fi.Exists && fi.Length > 1024 * 1024)
                    {
                        string old = Path.Combine(Paths.Dir, "dozer.old.log");
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(Paths.LogFile, old);
                    }
                    File.AppendAllText(Paths.LogFile,
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + level + " " + m + Environment.NewLine);
                }
                catch { }
            }
        }
    }

    public class Config
    {
        /// <summary>Minutes without outside traffic (and without CPU work) before a group is stopped.</summary>
        public int IdleMinutes { get; set; }
        /// <summary>How often Docker is checked.</summary>
        public int PollSeconds { get; set; }
        /// <summary>Hold the published ports of stopped groups and start them on the first connection.</summary>
        public bool WakeOnAccess { get; set; }
        public bool Notifications { get; set; }
        /// <summary>When true nothing is stopped automatically (waking still works).</summary>
        public bool Paused { get; set; }
        /// <summary>Outside traffic above this rate counts as activity.</summary>
        public int ActivityBytesPerMinute { get; set; }
        /// <summary>A group using more than this share of one CPU core counts as busy.</summary>
        public int CpuActivePercent { get; set; }
        /// <summary>Stop a group when one container restarts this many times within 10 minutes (0 = off).</summary>
        public int CrashLoopRestarts { get; set; }
        public int StopTimeoutSeconds { get; set; }
        public int WakeTimeoutSeconds { get; set; }
        public bool Verbose { get; set; }
        /// <summary>Groups that are never stopped automatically.</summary>
        public List<string> NeverStop { get; set; }
        /// <summary>Container name to group name, to override automatic grouping.</summary>
        public Dictionary<string, string> GroupOverrides { get; set; }

        public Config()
        {
            IdleMinutes = 15;
            PollSeconds = 60;
            WakeOnAccess = true;
            Notifications = true;
            Paused = false;
            ActivityBytesPerMinute = 128;
            CpuActivePercent = 15;
            CrashLoopRestarts = 5;
            StopTimeoutSeconds = 10;
            WakeTimeoutSeconds = 120;
            Verbose = false;
            NeverStop = new List<string>();
            GroupOverrides = new Dictionary<string, string>();
        }

        public static Config Load()
        {
            Config c = null;
            try
            {
                if (File.Exists(Paths.Config))
                    c = new JavaScriptSerializer().Deserialize<Config>(File.ReadAllText(Paths.Config));
            }
            catch (Exception ex)
            {
                Log.Warn("config.json is invalid, using defaults: " + ex.Message);
            }
            bool save = c == null;
            if (c == null) c = new Config();
            if (c.NeverStop == null) c.NeverStop = new List<string>();
            if (c.GroupOverrides == null) c.GroupOverrides = new Dictionary<string, string>();
            c.IdleMinutes = Math.Max(1, c.IdleMinutes);
            c.PollSeconds = Math.Max(15, Math.Min(600, c.PollSeconds));
            c.StopTimeoutSeconds = Math.Max(1, c.StopTimeoutSeconds);
            c.WakeTimeoutSeconds = Math.Max(10, c.WakeTimeoutSeconds);
            c.ActivityBytesPerMinute = Math.Max(0, c.ActivityBytesPerMinute);
            if (save) c.Save();
            return c;
        }

        public void Save()
        {
            try { File.WriteAllText(Paths.Config, Json.Pretty(new JavaScriptSerializer().Serialize(this))); }
            catch (Exception ex) { Log.Warn("could not save config: " + ex.Message); }
        }
    }

    public class SleepingGroup
    {
        public string Name { get; set; }
        public List<string> ContainerIds { get; set; }
        public List<string> ContainerNames { get; set; }
        public List<int> Ports { get; set; }
        public string StoppedAt { get; set; }
        public string Reason { get; set; }
    }

    public class DepEdge
    {
        public string From { get; set; }
        public string To { get; set; }
        public string LastSeen { get; set; }
    }

    public class State
    {
        public List<SleepingGroup> Sleeping { get; set; }
        public List<DepEdge> Dependencies { get; set; }

        public State()
        {
            Sleeping = new List<SleepingGroup>();
            Dependencies = new List<DepEdge>();
        }

        public static State Load()
        {
            State s = null;
            try
            {
                if (File.Exists(Paths.State))
                    s = new JavaScriptSerializer().Deserialize<State>(File.ReadAllText(Paths.State));
            }
            catch (Exception ex) { Log.Warn("state.json is invalid, starting fresh: " + ex.Message); }
            if (s == null) s = new State();
            if (s.Sleeping == null) s.Sleeping = new List<SleepingGroup>();
            if (s.Dependencies == null) s.Dependencies = new List<DepEdge>();
            foreach (var g in s.Sleeping)
            {
                if (g.ContainerIds == null) g.ContainerIds = new List<string>();
                if (g.ContainerNames == null) g.ContainerNames = new List<string>();
                if (g.Ports == null) g.Ports = new List<int>();
            }
            return s;
        }

        public void Save()
        {
            try { File.WriteAllText(Paths.State, Json.Pretty(new JavaScriptSerializer().Serialize(this))); }
            catch (Exception ex) { Log.Warn("could not save state: " + ex.Message); }
        }
    }

    public static class Json
    {
        /// <summary>Indents compact JSON so the files are easy to edit by hand.</summary>
        public static string Pretty(string json)
        {
            var sb = new StringBuilder();
            int indent = 0;
            bool inString = false;
            for (int i = 0; i < json.Length; i++)
            {
                char ch = json[i];
                if (inString)
                {
                    sb.Append(ch);
                    if (ch == '\\' && i + 1 < json.Length) { sb.Append(json[++i]); continue; }
                    if (ch == '"') inString = false;
                    continue;
                }
                switch (ch)
                {
                    case '"': inString = true; sb.Append(ch); break;
                    case '{':
                    case '[':
                        char close = ch == '{' ? '}' : ']';
                        if (i + 1 < json.Length && json[i + 1] == close) { sb.Append(ch).Append(close); i++; break; }
                        sb.Append(ch).Append('\n'); indent++; sb.Append(new string(' ', indent * 2)); break;
                    case '}':
                    case ']':
                        sb.Append('\n'); indent--; sb.Append(new string(' ', indent * 2)).Append(ch); break;
                    case ',':
                        sb.Append(ch).Append('\n').Append(new string(' ', indent * 2)); break;
                    case ':':
                        sb.Append(": "); break;
                    default:
                        sb.Append(ch); break;
                }
            }
            return sb.ToString();
        }
    }
}
