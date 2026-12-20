using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Dozer
{
    public class TrafficSample
    {
        /// <summary>Key: "DZ_n|sourceIp" (or "DZ_n|*" for the catch-all rule). Value: cumulative bytes.</summary>
        public Dictionary<string, long> Rules = new Dictionary<string, long>();
        /// <summary>Key: container id. Value: cumulative CPU time in nanoseconds.</summary>
        public Dictionary<string, long> CpuNs = new Dictionary<string, long>();
        public bool HookOk;
    }

    /// <summary>
    /// Measures, per group, the bytes that arrive from outside the group (Windows host, other groups,
    /// anything else) on connections that were opened from outside. It uses counting-only iptables rules
    /// inside the Docker VM, managed through a tiny privileged helper container.
    /// </summary>
    public static class Traffic
    {
        public const string HelperName = "dozer-helper";
        const string Exec = "exec -i " + HelperName + " nsenter -t 1 -m -n sh -s";

        public static string LastError;

        public static bool EnsureHelper(List<ContainerInfo> all)
        {
            var h = all.FirstOrDefault(c => c.IsHelper);
            if (h != null && h.Running) return true;
            CmdResult r;
            if (h != null)
            {
                r = DockerCli.Run("start " + h.Id, null, 30000);
            }
            else
            {
                Log.Info("Creating helper container " + HelperName);
                r = DockerCli.Run("run -d --name " + HelperName +
                    " --restart unless-stopped --privileged --pid=host --network none" +
                    " --memory 16m --label dozer.helper=1 alpine:latest sleep infinity", null, 180000);
            }
            if (!r.Ok)
            {
                LastError = "helper container: " + DockerCli.FirstLine(r.Err);
                Log.Warn(LastError);
                return false;
            }
            return true;
        }

        /// <summary>Rebuilds the counting rules. groupIndex maps group name to chain number.</summary>
        public static bool Apply(Dictionary<string, int> groupIndex, List<ContainerInfo> running, ICollection<string> gateways)
        {
            var sb = new StringBuilder();
            sb.Append("iptables -N DOZER 2>/dev/null\n");
            sb.Append("iptables -F DOZER\n");
            sb.Append("for c in $(iptables -S | sed -n 's/^-N \\(DZ_[0-9][0-9]*\\)$/\\1/p'); do iptables -F $c; iptables -X $c; done\n");
            sb.Append("iptables -C DOCKER-USER -m conntrack --ctdir ORIGINAL -j DOZER 2>/dev/null || iptables -I DOCKER-USER 1 -m conntrack --ctdir ORIGINAL -j DOZER\n");
            sb.Append("iptables -C OUTPUT -m conntrack --ctdir ORIGINAL -j DOZER 2>/dev/null || iptables -I OUTPUT 1 -m conntrack --ctdir ORIGINAL -j DOZER\n");
            sb.Append("iptables-restore --noflush <<'EOF'\n*filter\n");
            foreach (var g in groupIndex) sb.Append(":DZ_").Append(g.Value).Append(" - [0:0]\n");
            foreach (var g in groupIndex)
            {
                string chain = "DZ_" + g.Value;
                foreach (var c in running)
                    foreach (string ip in c.Ips)
                        sb.Append("-A ").Append(chain).Append(" -s ").Append(ip).Append("/32 -j RETURN\n");
                foreach (string gw in gateways)
                    sb.Append("-A ").Append(chain).Append(" -s ").Append(gw).Append("/32 -j RETURN\n");
                sb.Append("-A ").Append(chain).Append(" -j RETURN\n");
            }
            foreach (var c in running)
            {
                int idx;
                if (!groupIndex.TryGetValue(c.Group, out idx)) continue;
                foreach (string ip in c.Ips)
                    sb.Append("-A DOZER -d ").Append(ip).Append("/32 -j DZ_").Append(idx).Append('\n');
            }
            sb.Append("COMMIT\nEOF\n");
            sb.Append("[ $? -eq 0 ] && echo DOZER_APPLIED\n");

            var r = DockerCli.Run(Exec, sb.ToString(), 30000);
            if (!r.Out.Contains("DOZER_APPLIED"))
            {
                LastError = "could not apply counting rules: " + DockerCli.FirstLine(r.Err);
                Log.Warn(LastError + " " + r.Out.Trim());
                return false;
            }
            LastError = null;
            return true;
        }

        /// <summary>Removes the counting rules (used on exit is not required; kept for uninstall).</summary>
        public static void Remove()
        {
            const string script =
                "iptables -D DOCKER-USER -m conntrack --ctdir ORIGINAL -j DOZER 2>/dev/null\n" +
                "iptables -D OUTPUT -m conntrack --ctdir ORIGINAL -j DOZER 2>/dev/null\n" +
                "iptables -F DOZER 2>/dev/null; iptables -X DOZER 2>/dev/null\n" +
                "for c in $(iptables -S | sed -n 's/^-N \\(DZ_[0-9][0-9]*\\)$/\\1/p'); do iptables -F $c; iptables -X $c; done\n";
            DockerCli.Run(Exec, script, 30000);
        }

        static readonly Regex RuleRx = new Regex(@"^\[(\d+):(\d+)\] -A (DZ_\d+)(?: -s ([0-9\.]+)/32)? -j RETURN", RegexOptions.Compiled);

        public static TrafficSample Read(IEnumerable<string> containerIds)
        {
            var sb = new StringBuilder();
            sb.Append("iptables -C DOCKER-USER -m conntrack --ctdir ORIGINAL -j DOZER 2>/dev/null && echo HOOK_OK\n");
            sb.Append("iptables-save -c -t filter | grep -- '-A DZ_'\n");
            sb.Append("echo CPU_BEGIN\n");
            var ids = containerIds.ToList();
            if (ids.Count > 0)
            {
                sb.Append("for id in ").Append(string.Join(" ", ids)).Append("; do\n");
                sb.Append(" f=/sys/fs/cgroup/cpuacct/docker/$id/cpuacct.usage; g=/sys/fs/cgroup/docker/$id/cpu.stat\n");
                sb.Append(" if [ -r $f ]; then echo \"$id ns $(cat $f)\"; elif [ -r $g ]; then echo \"$id us $(grep usage_usec $g | cut -d' ' -f2)\"; fi\n");
                sb.Append("done\n");
            }
            var r = DockerCli.Run(Exec, sb.ToString(), 20000);
            if (r.TimedOut || !r.Out.Contains("CPU_BEGIN"))
            {
                LastError = "could not read counters: " + DockerCli.FirstLine(r.Err);
                return null;
            }
            var s = new TrafficSample();
            bool cpu = false;
            foreach (string raw in r.Out.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                if (line == "HOOK_OK") { s.HookOk = true; continue; }
                if (line == "CPU_BEGIN") { cpu = true; continue; }
                if (!cpu)
                {
                    var m = RuleRx.Match(line);
                    if (!m.Success) continue;
                    string key = m.Groups[3].Value + "|" + (m.Groups[4].Success ? m.Groups[4].Value : "*");
                    long bytes = long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                    long prev;
                    s.Rules[key] = s.Rules.TryGetValue(key, out prev) ? prev + bytes : bytes;
                }
                else
                {
                    var parts = line.Split(' ');
                    long v;
                    if (parts.Length == 3 && long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out v))
                        s.CpuNs[parts[0]] = parts[1] == "us" ? v * 1000 : v;
                }
            }
            LastError = null;
            return s;
        }
    }
}
