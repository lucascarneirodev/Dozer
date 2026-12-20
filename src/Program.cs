using System;
using System.Reflection;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("Dozer")]
[assembly: AssemblyDescription("Stops idle Docker containers and starts them again on the first request.")]
[assembly: AssemblyProduct("Dozer")]
[assembly: AssemblyVersion("0.1.0.0")]
[assembly: AssemblyFileVersion("0.1.0.0")]

namespace Dozer
{
    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--uninstall")
            {
                Autostart.Remove();
                Traffic.Remove();
                DockerCli.Run("rm -f " + Traffic.HelperName, null, 60000);
                return 0;
            }

            if (args.Length > 0 && (args[0] == "--dump-menu" || args[0] == "--stop" || args[0] == "--wake"))
            {
                // Sends a command to the running instance:
                //   --dump-menu      writes the tray menu to %USERPROFILE%\.dozer\menu.txt
                //   --stop <group>   stops a group now (it wakes on the next request)
                //   --wake <group>   starts a sleeping group now
                Paths.Ensure();
                EventWaitHandle ev;
                if (!EventWaitHandle.TryOpenExisting(TrayApp.CommandEventName, out ev))
                {
                    Console.Error.WriteLine("Dozer is not running.");
                    return 1;
                }
                string cmd = args[0].TrimStart('-') + (args.Length > 1 ? " " + args[1] : "");
                System.IO.File.WriteAllText(TrayApp.CommandFile, cmd);
                ev.Set();
                return 0;
            }

            bool created;
            using (var mutex = new Mutex(true, "Local\\Dozer.SingleInstance", out created))
            {
                if (!created) return 0;
                Paths.Ensure();
                Log.Info("Dozer " + Assembly.GetExecutingAssembly().GetName().Version + " starting");
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += (s, e) => Log.Error("UI error: " + e.Exception);
                AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.Error("unhandled: " + e.ExceptionObject);
                Application.Run(new TrayApp());
                Log.Info("Dozer stopped");
            }
            return 0;
        }
    }

    /// <summary>Registers a per-user logon task (no administrator rights needed).</summary>
    public static class Autostart
    {
        const string TaskName = "Dozer";

        static dynamic Folder()
        {
            dynamic svc = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service"));
            svc.Connect();
            return svc.GetFolder("\\");
        }

        static dynamic Find()
        {
            try { return Folder().GetTask(TaskName); }
            catch { return null; }
        }

        public static bool? IsEnabled()
        {
            try
            {
                dynamic t = Find();
                if (t == null) return false;
                return (bool)t.Enabled;
            }
            catch { return null; }
        }

        /// <summary>Creates the task on first run, and keeps it pointing at this exe.</summary>
        public static void EnsureRegistered()
        {
            try
            {
                string exe = Application.ExecutablePath;
                dynamic t = Find();
                if (t != null)
                {
                    string xml = t.Xml;
                    if (xml.IndexOf(exe, StringComparison.OrdinalIgnoreCase) >= 0) return;
                }
                Register(exe, t == null || (bool)t.Enabled);
            }
            catch (Exception ex) { Log.Warn("autostart: " + ex.Message); }
        }

        public static void SetEnabled(bool value)
        {
            try
            {
                dynamic t = Find();
                if (t == null) { if (value) Register(Application.ExecutablePath, true); return; }
                t.Enabled = value;
                Log.Info("start with Windows: " + (value ? "on" : "off"));
            }
            catch (Exception ex)
            {
                Log.Warn("autostart: " + ex.Message);
                MessageBox.Show("Could not change the startup task: " + ex.Message, "Dozer");
            }
        }

        static void Register(string exe, bool enabled)
        {
            string user = WindowsIdentity.GetCurrent().Name;
            dynamic svc = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service"));
            svc.Connect();
            dynamic def = svc.NewTask(0);
            def.RegistrationInfo.Description = "Dozer: stops idle Docker containers and starts them again on demand.";
            def.Settings.Enabled = enabled;
            def.Settings.ExecutionTimeLimit = "PT0S";
            def.Settings.DisallowStartIfOnBatteries = false;
            def.Settings.StopIfGoingOnBatteries = false;
            def.Settings.MultipleInstances = 2; // ignore new
            def.Settings.RestartCount = 3;
            def.Settings.RestartInterval = "PT1M";
            dynamic trigger = def.Triggers.Create(9); // logon
            trigger.UserId = user;
            trigger.Delay = "PT20S";
            def.Principal.UserId = user;
            def.Principal.LogonType = 3; // interactive token
            def.Principal.RunLevel = 0;  // least privilege
            dynamic action = def.Actions.Create(0);
            action.Path = exe;
            svc.GetFolder("\\").RegisterTaskDefinition(TaskName, def, 6, null, null, 3, null);
            Log.Info("registered startup task for " + exe);
        }

        public static void Remove()
        {
            try { Folder().DeleteTask(TaskName, 0); } catch { }
        }
    }
}
