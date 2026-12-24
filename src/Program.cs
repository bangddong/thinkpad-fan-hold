using System;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ThinkPadFan
{
    // Named pipe protocol (one request line -> one reply line)
    //   STATUS          -> state=..|rpm=..|...
    //   HOLD <1-7>      -> OK   (change the fixed level, saved to config.ini)
    //   PAUSE / RESUME  -> OK   (firmware auto control / hold again)
    //   STOP            -> OK   (stop the fan until StopMaxTemp / StopMaxMinutes / RESUME / HOLD)
    //   REALIGN         -> OK   (stop the fan until 0 rpm, then restart at HoldLevel)
    // Any interactive local user may send these. Remote (network) clients are denied.
    public static class PipeServer
    {
        public const string Name = "ThinkPadFan";
        const int MaxLine = 64;

        public static void Run(FanController fc, Func<bool> stopping)
        {
            var sec = new PipeSecurity();
            sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
            sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
            sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
            sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
            while (!stopping())
            {
                NamedPipeServerStream p = null;
                try
                {
                    p = new NamedPipeServerStream(Name, PipeDirection.InOut, 8, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 1024, 1024, sec);
                    var ar = p.BeginWaitForConnection(null, null);
                    while (!ar.AsyncWaitHandle.WaitOne(500)) if (stopping()) { p.Dispose(); return; }
                    p.EndWaitForConnection(ar);
                    var conn = p; p = null;
                    ThreadPool.QueueUserWorkItem(_ => Serve(conn, fc));   // a silent client can't block the next one
                }
                catch (Exception e) { if (p != null) p.Dispose(); FanController.Log("pipe error: " + e.Message); Thread.Sleep(500); }
            }
        }

        static void Serve(NamedPipeServerStream p, FanController fc)
        {
            using (p)
            {
                try
                {
                    var buf = new byte[MaxLine];
                    int n = 0;
                    var deadline = DateTime.UtcNow.AddSeconds(2);
                    while (n < MaxLine)
                    {
                        Task<int> t = p.ReadAsync(buf, n, MaxLine - n);
                        int left = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                        if (left <= 0 || !t.Wait(left)) return;
                        if (t.Result == 0) break;
                        n += t.Result;
                        if (Array.IndexOf(buf, (byte)'\n', 0, n) >= 0) break;
                    }
                    string req = Encoding.UTF8.GetString(buf, 0, n).Split('\n')[0].Trim();
                    byte[] reply = Encoding.UTF8.GetBytes(Handle(fc, req) + "\n");
                    p.Write(reply, 0, reply.Length);
                    p.WaitForPipeDrain();
                }
                catch { }
            }
        }

        static string Handle(FanController fc, string req)
        {
            var parts = req.Split(' ');
            switch (parts[0].ToUpperInvariant())
            {
                case "STATUS": return fc.Snapshot().Serialize();
                case "HOLD":
                    int n;
                    if (parts.Length == 2 && int.TryParse(parts[1], out n) && n >= 1 && n <= 7) { fc.SetHold(n); return "OK"; }
                    return "ERR level 1-7";
                case "PAUSE": fc.SetEnabled(false); return "OK";
                case "RESUME": fc.SetEnabled(true); return "OK";
                case "STOP": fc.RequestStop(); return "OK";         // guarded: refused at/above StopMaxTemp, auto-restarts
                case "REALIGN": fc.RequestRealign(); return "OK";   // stop until 0 rpm, then restart at HoldLevel
                default: return "ERR unknown";
            }
        }
    }

    public sealed class FanService : ServiceBase
    {
        public const string SvcName = "ThinkPadFan";
        FanController _fc;
        Thread _pipe;
        volatile bool _stopping;

        public FanService()
        {
            ServiceName = SvcName;
            CanStop = true; CanShutdown = true; CanHandlePowerEvent = true;
        }

        protected override void OnStart(string[] args)
        {
            _stopping = false;
            _fc = new FanController(Program.ModulePath);
            Program.Current = _fc;
            _fc.Start();
            _pipe = new Thread(() => PipeServer.Run(_fc, () => _stopping)) { IsBackground = true, Name = "Pipe" };
            _pipe.Start();
        }

        protected override void OnStop()
        {
            RequestAdditionalTime(15000);
            _stopping = true;
            if (_fc != null) _fc.Stop();
        }
        protected override void OnShutdown() { OnStop(); }

        protected override bool OnPowerEvent(PowerBroadcastStatus s)
        {
            if (_fc == null) return true;
            if (s == PowerBroadcastStatus.Suspend) { FanController.Log("suspend"); _fc.Suspend(); }
            else if (s == PowerBroadcastStatus.ResumeSuspend || s == PowerBroadcastStatus.ResumeAutomatic) { FanController.Log("resume -> reopen EC"); _fc.Resume(); }
            return true;
        }
    }

    public static class Program
    {
        public static string ModulePath { get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "LpcACPIEC.bin"); } }
        internal static FanController Current;

        static int Main(string[] args)
        {
            // If anything crashes the process, try to hand the fan back to firmware first.
            AppDomain.CurrentDomain.UnhandledException += (s, e) => {
                FanController.Log("crash: " + e.ExceptionObject);
                if (Current != null) Current.ReleaseDirect();
            };

            string cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "help";
            // "service" is the registered argument; no argument without a console (older installs) also means service.
            if (cmd == "service" || (args.Length == 0 && !Environment.UserInteractive)) { ServiceBase.Run(new FanService()); return 0; }

            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
            try
            {
                switch (cmd)
                {
                    case "probe": return Probe();
                    case "test": return Test();
                    case "console": return RunConsole();
                    default:
                        Console.WriteLine("ThinkPadFanService.exe [probe | test | console]");
                        Console.WriteLine("  probe   : read-only check of the model and EC fan registers (safe)");
                        Console.WriteLine("  test    : briefly set level 1 -> 3 -> auto and check that RPM follows");
                        Console.WriteLine("  console : run in a console instead of as a service (Ctrl+C stops and restores auto)");
                        Console.WriteLine("  (install as a service with install.ps1; the service runs with the 'service' argument)");
                        return 0;
                }
            }
            catch (Exception e) { Console.WriteLine("error: " + e.Message); return 1; }
        }

        static int Probe()
        {
            string fam, vendor;
            string model = FanController.ReadModel(out fam, out vendor);
            Console.WriteLine("model    : {0} {1} ({2})", vendor, fam, model);
            Console.WriteLine("verified : {0}", FanController.IsVerifiedModel(model) ? "yes" : "no (needs AllowUnknownModel=1)");
            using (var ec = new Ec(ModulePath))
            {
                for (int i = 0; i < 3; i++)
                {
                    Console.WriteLine("fan level 0x{0:X2}, RPM {1}", ec.FanLevel, ec.FanRpm);
                    Thread.Sleep(700);
                }
                string bad = FanController.Sanity(ec);
                Console.WriteLine(bad == null
                    ? "EC values look normal -> this model likely uses the same registers. Confirm with 'test'."
                    : "WARNING: " + bad + " -> do not use this program on this model.");
                return bad == null ? 0 : 2;
            }
        }

        static int Test()
        {
            using (var ec = new Ec(ModulePath))
            {
                string bad = FanController.Sanity(ec);
                if (bad != null) { Console.WriteLine("aborted: " + bad); return 2; }
                try
                {
                    foreach (byte l in new byte[] { 1, 3 })
                    {
                        ec.SetFanLevel(l);
                        Console.Write("level {0}: ", l);
                        for (int i = 0; i < 6; i++) { Thread.Sleep(1000); Console.Write("{0} ", ec.FanRpm); }
                        Console.WriteLine();
                    }
                }
                finally { ec.SetFanLevel(Ec.LevelAuto); Console.WriteLine("back to firmware auto (0x{0:X2})", ec.FanLevel); }
                Console.WriteLine("If level 3 RPM is higher than level 1, fan control works on this machine.");
                return 0;
            }
        }

        static int RunConsole()
        {
            var fc = new FanController(ModulePath);
            Current = fc;
            bool stop = false;
            Console.CancelKeyPress += (s, e) => { e.Cancel = true; stop = true; };
            fc.Start();
            var pipe = new Thread(() => PipeServer.Run(fc, () => stop)) { IsBackground = true };
            pipe.Start();
            while (!stop) { Thread.Sleep(2000); Console.WriteLine(fc.Snapshot().Serialize()); }
            fc.Stop();
            return 0;
        }
    }
}
