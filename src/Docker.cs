using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace Dozer
{
    public class ContainerInfo
    {
        public string Id, Name, Status, Image, Health, Group;
        public bool Running, IsHelper;
        public int RestartCount;
        public Dictionary<string, string> Labels = new Dictionary<string, string>();
        public List<int> Ports = new List<int>();
        public List<string> Ips = new List<string>();
        public List<string> Gateways = new List<string>();
        public List<string> Env = new List<string>();

        public string Label(string key)
        {
            string v;
            return Labels.TryGetValue(key, out v) ? v : null;
        }
    }

    public class CmdResult
    {
        public int Code = -1;
        public string Out = "";
        public string Err = "";
        public bool TimedOut;
        public bool Ok { get { return Code == 0 && !TimedOut; } }
    }

    /// <summary>Thin wrapper around the docker CLI.</summary>
    public static class DockerCli
    {
        static string exe;

        public static string Exe
        {
            get { if (exe == null) exe = Find(); return exe; }
        }

        static string Find()
        {
            string path = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string d in path.Split(';'))
            {
                try
                {
                    string p = Path.Combine(d.Trim().Trim('"'), "docker.exe");
                    if (File.Exists(p)) return p;
                }
                catch { }
            }
            string pf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                @"Docker\Docker\resources\bin\docker.exe");
            return File.Exists(pf) ? pf : "docker.exe";
        }

        public static CmdResult Run(string args, string stdin, int timeoutMs)
        {
            var res = new CmdResult();
            var psi = new ProcessStartInfo(Exe, args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.RedirectStandardInput = stdin != null;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
            var so = new StringBuilder();
            var se = new StringBuilder();
            try
            {
                using (var p = new Process())
                {
                    p.StartInfo = psi;
                    p.OutputDataReceived += (s, e) => { if (e.Data != null) lock (so) so.Append(e.Data).Append('\n'); };
                    p.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (se) se.Append(e.Data).Append('\n'); };
                    p.Start();
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    if (stdin != null)
                    {
                        p.StandardInput.Write(stdin.Replace("\r\n", "\n"));
                        p.StandardInput.Close();
                    }
                    if (!p.WaitForExit(timeoutMs))
                    {
                        try { p.Kill(); } catch { }
                        res.TimedOut = true;
                    }
                    else
                    {
                        p.WaitForExit();
                        res.Code = p.ExitCode;
                    }
                }
            }
            catch (Exception ex)
            {
                res.Err = ex.Message;
                return res;
            }
            lock (so) res.Out = so.ToString();
            lock (se) res.Err = se.ToString().Trim();
            return res;
        }

        /// <summary>Returns every container (running or not), or null if Docker is unreachable.</summary>
        public static List<ContainerInfo> InspectAll(out string error)
        {
            error = null;
            var ps = Run("ps -aq --no-trunc", null, 20000);
            if (!ps.Ok)
            {
                error = ps.TimedOut ? "docker ps timed out" : FirstLine(ps.Err);
                return null;
            }
            var ids = new List<string>();
            foreach (string line in ps.Out.Split('\n'))
                if (line.Trim().Length > 0) ids.Add(line.Trim());
            var list = new List<ContainerInfo>();
            if (ids.Count == 0) return list;

            var ins = Run("inspect " + string.Join(" ", ids), null, 30000);
            // A container can disappear between ps and inspect: inspect then fails but still prints the rest.
            if (ins.Out.Trim().Length == 0)
            {
                error = "docker inspect failed: " + FirstLine(ins.Err);
                return null;
            }
            var ser = new JavaScriptSerializer();
            ser.MaxJsonLength = int.MaxValue;
            var arr = ser.DeserializeObject(ins.Out) as object[];
            if (arr == null) { error = "unexpected docker inspect output"; return null; }

            foreach (object o in arr)
            {
                var c = new ContainerInfo();
                c.Id = S(Get(o, "Id"));
                c.Name = (S(Get(o, "Name")) ?? "").TrimStart('/');
                c.Status = S(Get(o, "State", "Status"));
                c.Running = Equals(Get(o, "State", "Running"), true);
                c.Health = S(Get(o, "State", "Health", "Status"));
                object rc = Get(o, "RestartCount");
                c.RestartCount = rc == null ? 0 : Convert.ToInt32(rc, CultureInfo.InvariantCulture);
                c.Image = S(Get(o, "Config", "Image"));
                var env = Get(o, "Config", "Env") as object[];
                if (env != null) foreach (object e in env) c.Env.Add(S(e));

                var labels = Get(o, "Config", "Labels") as Dictionary<string, object>;
                if (labels != null)
                    foreach (var kv in labels) c.Labels[kv.Key] = S(kv.Value);
                c.IsHelper = c.Label("dozer.helper") == "1";

                var pb = Get(o, "HostConfig", "PortBindings") as Dictionary<string, object>;
                if (pb != null)
                {
                    foreach (var kv in pb)
                    {
                        if (!kv.Key.EndsWith("/tcp", StringComparison.OrdinalIgnoreCase)) continue;
                        var binds = kv.Value as object[];
                        if (binds == null) continue;
                        foreach (object b in binds)
                        {
                            int port;
                            if (int.TryParse(S(Get(b, "HostPort")), out port) && port > 0 && !c.Ports.Contains(port))
                                c.Ports.Add(port);
                        }
                    }
                }

                var nets = Get(o, "NetworkSettings", "Networks") as Dictionary<string, object>;
                if (nets != null)
                {
                    foreach (var kv in nets)
                    {
                        string ip = S(Get(kv.Value, "IPAddress"));
                        string gw = S(Get(kv.Value, "Gateway"));
                        if (!string.IsNullOrEmpty(ip)) c.Ips.Add(ip);
                        if (!string.IsNullOrEmpty(gw)) c.Gateways.Add(gw);
                    }
                }
                list.Add(c);
            }
            return list;
        }

        public static object Get(object o, params string[] path)
        {
            foreach (string k in path)
            {
                var d = o as Dictionary<string, object>;
                if (d == null) return null;
                object v;
                if (!d.TryGetValue(k, out v)) return null;
                o = v;
            }
            return o;
        }

        static string S(object o)
        {
            return o == null ? null : Convert.ToString(o, CultureInfo.InvariantCulture);
        }

        public static string FirstLine(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            int i = s.IndexOf('\n');
            return (i < 0 ? s : s.Substring(0, i)).Trim();
        }
    }
}
