using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Management;
using System.Text;
using System.Threading;

namespace ThinkPadFan
{
    public sealed class Status
    {
        public string State = "starting";   // hold | hot | paused | nosensor | error | unsupported | suspended | starting
        public int Rpm = -1, Temp = -1, Level = -1, Target = -1, BaseRpm = -1, Kicks = 0;
        public string LastEvent = "";
        public string Model = "";

        public string Serialize()
        {
            return string.Format("state={0}|rpm={1}|temp={2}|level={3}|target={4}|base={5}|kicks={6}|model={7}|event={8}",
                State, Rpm, Temp, Level, Target, BaseRpm, Kicks, (Model ?? "").Replace("|", "/"), (LastEvent ?? "").Replace("|", "/").Replace("\n", " "));
        }
    }

    // Fan hold + pulsing detection loop.
    //  - Normal: hold the fan at HoldLevel; re-assert within 1 s if the firmware changes it.
    //  - Pulsing: once a stable baseline RPM is known, an RPM drop of KickDrop for 2 consecutive seconds (or FastDrop in a
    //    single sample) switches to the partner level (HoldLevel-1, or 2 when HoldLevel is 1). After ReturnSeconds of
    //    stable running on the partner level, it goes back to HoldLevel.
    //  - Hot: at HotTemp or above, hand the fan to firmware auto (0x80) until CoolTemp or below.
    //  - Safety: temperature unreadable (3 samples), repeated EC errors, pause, suspend, stop and crash all write 0x80 (best effort).
    public sealed class FanController
    {
        // Models verified by hand (first 4 chars of the machine type). Others need AllowUnknownModel=1.
        static readonly string[] VerifiedModels = { "21MA" };   // ThinkPad E16 Gen 2 (Intel)

        const int BaseWindowSeconds = 5;      // baseline = median RPM over this window, after SettleSeconds
        const int BaseMaxSpread = 200;        // window max-min above this = still ramping, measure again
        const int BaseMaxRetries = 6;         // ...but accept the median after this many windows
        const int TempFailLimit = 3;          // consecutive failed temperature reads before handing back to firmware
        const int ErrorReleaseLimit = 3;      // consecutive EC errors before handing back to firmware

        readonly string _modulePath;
        readonly object _lock = new object();
        readonly Status _status = new Status();
        readonly ManualResetEvent _wake = new ManualResetEvent(false);
        readonly ManualResetEvent _suspendAck = new ManualResetEvent(false);
        Thread _thread;
        volatile bool _stop, _reopen, _suspend;

        Config _cfg;
        DateTime _cfgStamp;
        Ec _ec;
        bool _sane;
        string _state = "starting";
        int _cur;
        DateTime _setAt;
        int? _base;
        int _low, _badTemp, _baseTries;
        DateTime _stableSince, _stopAt;
        volatile bool _stopRequested, _realignRequested, _resumeRequested;
        readonly List<DateTime> _realigns = new List<DateTime>();
        List<int> _samples = new List<int>();
        DateTime _lastRecord = DateTime.MinValue, _lastFightLog = DateTime.MinValue;

        public FanController(string modulePath) { _modulePath = modulePath; }

        public Status Snapshot()
        {
            lock (_lock)
            {
                return new Status { State = _status.State, Rpm = _status.Rpm, Temp = _status.Temp, Level = _status.Level, Target = _status.Target,
                    BaseRpm = _status.BaseRpm, Kicks = _status.Kicks, LastEvent = _status.LastEvent, Model = _status.Model };
            }
        }

        public void Start() { _stop = false; _thread = new Thread(Run) { IsBackground = true, Name = "FanController" }; _thread.Start(); }

        // Returns once the loop has exited (it writes 0x80 in its finally). If it doesn't exit in time, release directly.
        public void Stop()
        {
            _stop = true; _wake.Set();
            if (_thread != null && !_thread.Join(8000)) { Log("loop did not exit in time -> releasing directly"); ReleaseDirect(); }
        }

        public void RequestReopen() { _reopen = true; _wake.Set(); }

        // Called before sleep/hibernate: hand the fan to firmware and wait (up to 3 s) until done.
        public void Suspend()
        {
            _suspendAck.Reset(); _suspend = true; _wake.Set();
            if (!_suspendAck.WaitOne(3000)) ReleaseDirect();
        }
        public void Resume() { _suspend = false; _reopen = true; _wake.Set(); }

        // Pipe commands. Saved to config.ini so they survive a reboot.
        // Both also end a manual fan stop.
        public void SetHold(int level) { var c = Config.Load(); c.HoldLevel = level; c.Enabled = true; c.Save(); RequestResume(); }
        public void SetEnabled(bool on) { var c = Config.Load(); c.Enabled = on; c.Save(); RequestResume(); }

        // Last resort when the loop thread is stuck or the process is dying: a fresh EC handle, write 0x80.
        public void ReleaseDirect()
        {
            if (!_sane) return;
            try { using (var ec = new Ec(_modulePath)) ec.SetFanLevel(Ec.LevelAuto); Log("released to firmware auto (direct)"); } catch { }
        }

        public static string LogPath { get { return Path.Combine(Config.Dir, "fan.log"); } }
        public static string CsvPath { get { return Path.Combine(Config.Dir, "fan.csv"); } }
        static readonly object LogSync = new object();

        public static void Log(string msg)
        {
            lock (LogSync)
            {
                try
                {
                    Directory.CreateDirectory(Config.Dir);
                    File.AppendAllText(LogPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + msg + Environment.NewLine, new UTF8Encoding(true));
                    TrimFile(LogPath, 1024 * 1024, 3000);
                }
                catch { }
            }
        }

        static void TrimFile(string path, long max, int keep)
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length < max) return;
            var lines = File.ReadAllLines(path, Encoding.UTF8);
            var head = path.EndsWith(".csv") ? new[] { lines[0] } : new string[0];
            File.WriteAllLines(path, head.Concat(lines.Skip(Math.Max(1, lines.Length - keep))), new UTF8Encoding(true));
        }

        void Event(string msg)
        {
            Log(msg);
            lock (_lock) _status.LastEvent = DateTime.Now.ToString("HH:mm:ss") + " " + msg;
        }

        // ACPI thermal zones (the highest one). Note: this is not the CPU package sensor.
        static int ReadTemp()
        {
            try
            {
                using (var s = new ManagementObjectSearcher(@"root\cimv2", "SELECT Temperature FROM Win32_PerfFormattedData_Counters_ThermalZoneInformation"))
                {
                    int best = -1;
                    foreach (ManagementObject o in s.Get())
                    {
                        int k = Convert.ToInt32(o["Temperature"]);
                        if (k > 200 && k < 400) best = Math.Max(best, k - 273);
                    }
                    return best;
                }
            }
            catch { return -1; }
        }

        public static string ReadModel(out string family, out string vendor)
        {
            family = ""; vendor = "";
            try
            {
                using (var s = new ManagementObjectSearcher("SELECT Manufacturer, Model, SystemFamily FROM Win32_ComputerSystem"))
                    foreach (ManagementObject o in s.Get())
                    {
                        vendor = (o["Manufacturer"] ?? "").ToString().Trim();
                        family = (o["SystemFamily"] ?? "").ToString().Trim();
                        return (o["Model"] ?? "").ToString().Trim();
                    }
            }
            catch { }
            return "";
        }

        public static bool IsVerifiedModel(string model)
        {
            return VerifiedModels.Any(p => model.StartsWith(p, StringComparison.OrdinalIgnoreCase));
        }

        // Read-only check that the EC looks like a ThinkPad fan register layout. Returns null if OK.
        public static string Sanity(Ec ec)
        {
            for (int i = 0; i < 3; i++)
            {
                byte lv = ec.FanLevel;
                int rpm = ec.FanRpm;
                if (!(lv == 0x80 || lv == 0x40 || lv <= 7)) return string.Format("fan level register has an unexpected value (0x{0:X2})", lv);
                if (rpm > 8000) return string.Format("RPM register has an unexpected value ({0})", rpm);
                Thread.Sleep(200);
            }
            return null;
        }

        void SetTarget(int l) { _cur = l; _setAt = DateTime.Now; _base = null; _low = 0; _baseTries = 0; _samples = new List<int>(); }

        void WriteLevel(int l) { _ec.SetFanLevel((byte)l); }

        void OpenEc()
        {
            CloseEc();
            _ec = new Ec(_modulePath);
        }

        void CloseEc()
        {
            if (_ec != null) { try { _ec.Dispose(); } catch { } _ec = null; }
        }

        void ReleaseToAuto()
        {
            if (!_sane) return;
            try { if (_ec == null) OpenEc(); _ec.SetFanLevel(Ec.LevelAuto); } catch { ReleaseDirect(); }
        }

        void Wait(int ms) { _wake.WaitOne(ms); _wake.Reset(); }

        void Run()
        {
            try { Config.SecureDir(); } catch (Exception e) { Log("could not secure data folder: " + e.Message); }
            string family, vendor;
            string model = ReadModel(out family, out vendor);
            lock (_lock) _status.Model = (family + " " + model).Trim();
            try { _cfg = Config.Load(); _cfgStamp = File.GetLastWriteTimeUtc(Config.FilePath); }
            catch (Exception e) { _cfg = new Config(); Log("config load failed, using defaults: " + e.Message); }
            Log(string.Format("start v{3}: {0} {1} ({2})", vendor, family, model, typeof(FanController).Assembly.GetName().Version.ToString(3)));

            if (!vendor.StartsWith("LENOVO", StringComparison.OrdinalIgnoreCase) || (!IsVerifiedModel(model) && !_cfg.AllowUnknownModel))
            {
                Unsupported("model not in the verified list; not controlling. Run probe/test, then set AllowUnknownModel=1 in config.ini.");
                return;
            }

            int errors = 0;
            try
            {
                while (!_stop)
                {
                    if (_suspend)
                    {
                        if (_state != "suspended") { ReleaseToAuto(); CloseEc(); _state = "suspended"; Log("suspend -> firmware auto"); lock (_lock) _status.State = _state; }
                        _suspendAck.Set();
                        Wait(1000);
                        continue;
                    }
                    try
                    {
                        if (_ec == null || _reopen)
                        {
                            _reopen = false;
                            OpenEc();
                            string bad = Sanity(_ec);
                            if (bad != null) { CloseEc(); _sane = false; Unsupported("EC check failed: " + bad + " -> not controlling."); return; }
                            _sane = true;
                            if (_state == "suspended" || _state == "error") _state = "starting";
                        }
                        ReloadConfigIfChanged();

                        int rpm = _ec.FanRpm;
                        int lv = _ec.FanLevel;
                        int t = ReadTemp();
                        errors = 0;
                        _badTemp = t < 0 ? _badTemp + 1 : 0;

                        Step(rpm, lv, t);

                        lock (_lock)
                        {
                            _status.State = _state; _status.Rpm = rpm; _status.Temp = t; _status.Level = lv;
                            _status.Target = _state == "hold" ? _cur : -1; _status.BaseRpm = _base ?? -1;
                        }
                        Record(t, rpm, lv);
                    }
                    catch (Exception e)
                    {
                        errors++;
                        if (errors == 1 || errors == 10 || errors % 300 == 0) Event("EC error (" + errors + "): " + e.Message);
                        if (errors == ErrorReleaseLimit) { ReleaseToAuto(); _state = "starting"; Event("repeated EC errors -> firmware auto"); }
                        lock (_lock) _status.State = "error";
                        if (errors >= 10 && errors % 10 == 0) _reopen = true;
                    }
                    Wait(1000);
                }
            }
            finally
            {
                ReleaseToAuto();
                CloseEc();
                Log("stopped (firmware auto)");
            }
        }

        void Unsupported(string why)
        {
            Event(why);
            lock (_lock) _status.State = "unsupported";
            while (!_stop) { if (_suspend) _suspendAck.Set(); Wait(1000); }
        }

        void Step(int rpm, int lv, int t)
        {
            // Fan stopped on purpose (realign or manual stop). Restart as soon as a limit is hit.
            if (_state == "realign" || _state == "stopped")
            {
                bool realign = _state == "realign";
                double secs = (DateTime.Now - _stopAt).TotalSeconds;
                string why = null;
                if (t < 0 && _badTemp >= TempFailLimit) why = "temperature unreadable";
                else if (t >= (realign ? _cfg.RealignMaxTemp : _cfg.StopMaxTemp)) why = t + "°C";
                else if (realign && rpm == 0 && secs >= 1) why = "fan at 0 rpm after " + (int)secs + " s";
                else if (realign && secs >= _cfg.RealignMaxSeconds) why = "time limit";
                else if (!realign && secs >= _cfg.StopMaxMinutes * 60) why = "time limit";
                else if (!realign && _resumeRequested) why = "resume requested";
                if (why != null)
                {
                    _resumeRequested = false;
                    Event((realign ? "realign" : "stop") + " done (" + why + ") -> restarting");
                    _state = "starting";   // re-decides hold/hot/paused from the current temperature and config
                }
                else
                {
                    if (lv != 0x00) _ec.StopFan();   // firmware restarted it: keep it stopped until a limit is hit
                    return;
                }
            }
            if (_stopRequested)
            {
                _stopRequested = false;
                if (t >= 0 && t < _cfg.StopMaxTemp)
                {
                    _ec.StopFan(); _stopAt = DateTime.Now; _state = "stopped";
                    Event(string.Format("fan stopped by user ({0}°C; restarts at {1}°C or after {2} min)", t, _cfg.StopMaxTemp, _cfg.StopMaxMinutes));
                    return;
                }
                Event(string.Format("stop refused: {0}°C is not below {1}°C", t, _cfg.StopMaxTemp));
            }
            if (_realignRequested)
            {
                _realignRequested = false;
                if (t >= 0 && t < _cfg.RealignMaxTemp) { StartRealign("requested by user", t); return; }
                Event(string.Format("realign refused: {0}°C is not below {1}°C", t, _cfg.RealignMaxTemp));
            }

            if (!_cfg.Enabled)
            {
                if (_state != "paused") { WriteLevel(Ec.LevelAuto); _state = "paused"; Event("paused -> firmware auto"); }
                return;
            }
            if (_badTemp >= TempFailLimit)
            {
                if (_state != "nosensor") { WriteLevel(Ec.LevelAuto); _state = "nosensor"; Event("temperature unreadable -> firmware auto"); }
                return;
            }
            if (t < 0) return;   // one failed read: keep the current state, decide on the next sample

            if (_state == "starting" || _state == "paused" || _state == "nosensor")
            {
                if (t >= _cfg.HotTemp)
                {
                    if (lv != Ec.LevelAuto) WriteLevel(Ec.LevelAuto);
                    _state = "hot"; Event(t + "°C -> firmware auto until " + _cfg.CoolTemp + "°C");
                    return;
                }
                // Bring the fan to the held level from standstill: a spinning fan that is moved to a new speed
                // tends to dip and roar, while a restart from 0 rpm comes up clean.
                _realigns.RemoveAll(x => (DateTime.Now - x).TotalMinutes > 5);
                if (rpm > 0 && lv != _cfg.HoldLevel && _cfg.Realign && t < _cfg.RealignMaxTemp && _realigns.Count < 3)
                {
                    StartRealign("clean start", t);
                    return;
                }
                Hold(_cfg.HoldLevel);
                return;
            }

            if (_state == "hot")
            {
                if (t <= _cfg.CoolTemp) { Hold(_cfg.HoldLevel); Event(t + "°C -> holding level " + _cur); }
                return;
            }

            // _state == "hold"
            if (t >= _cfg.HotTemp)
            {
                WriteLevel(Ec.LevelAuto); _state = "hot"; Event("hot " + t + "°C -> firmware auto");
                return;
            }
            if (lv != _cur)
            {
                WriteLevel(_cur); SetTarget(_cur);
                if ((DateTime.Now - _lastFightLog).TotalSeconds >= 60) { Event(string.Format("firmware changed it to 0x{0:X2} -> re-holding level {1}", lv, _cur)); _lastFightLog = DateTime.Now; }
                return;
            }

            // Baseline: median RPM over a BaseWindowSeconds window after SettleSeconds. If the window still spans more than
            // BaseMaxSpread (fan still ramping after a level change), measure again.
            double age = (DateTime.Now - _setAt).TotalSeconds;
            if (_base == null)
            {
                if (age >= _cfg.SettleSeconds) _samples.Add(rpm);
                if (age >= _cfg.SettleSeconds + BaseWindowSeconds)
                {
                    if (_samples.Count == 0) { _setAt = DateTime.Now.AddSeconds(-_cfg.SettleSeconds); return; }
                    int spread = _samples.Max() - _samples.Min();
                    if (spread > BaseMaxSpread && ++_baseTries < BaseMaxRetries)
                    {
                        _samples.Clear(); _setAt = DateTime.Now.AddSeconds(-_cfg.SettleSeconds);
                        return;
                    }
                    var sorted = _samples.OrderBy(x => x).ToList();
                    _base = sorted[sorted.Count / 2];
                    _stableSince = DateTime.Now;
                    Log(string.Format("level {0} baseline {1} rpm (spread {2})", _cur, _base, spread));
                }
                return;
            }

            bool fast = rpm <= _base - _cfg.FastDrop;
            _low = rpm <= _base - _cfg.KickDrop ? _low + 1 : 0;
            if (fast || _low >= 2)
            {
                lock (_lock) _status.Kicks++;
                string what = string.Format("pulsing ({0} rpm < baseline {1}{2})", rpm, _base, fast ? ", sharp drop" : "");
                // Preferred fix: let the fan spin down to 0 and restart it (a restart from standstill comes up clean,
                // while a level change on a spinning, pulsing fan tends to make it dip further).
                _realigns.RemoveAll(x => (DateTime.Now - x).TotalMinutes > 5);
                if (_cfg.Realign && t < _cfg.RealignMaxTemp && _realigns.Count < 3) { StartRealign(what, t); return; }
                int next = _cur == _cfg.HoldLevel ? PartnerLevel(_cfg.HoldLevel) : _cfg.HoldLevel;
                Event(string.Format("{0} -> level {1} -> {2}", what, _cur, next));
                WriteLevel(next); SetTarget(next);
                return;
            }
            if (_low > 0) _stableSince = DateTime.Now;

            // On the partner level and running steadily for ReturnSeconds: go back to the configured level.
            if (_cur != _cfg.HoldLevel && (DateTime.Now - _stableSince).TotalSeconds >= _cfg.ReturnSeconds)
            {
                Log(string.Format("stable for {0} s on level {1} -> back to level {2}", _cfg.ReturnSeconds, _cur, _cfg.HoldLevel));
                WriteLevel(_cfg.HoldLevel); SetTarget(_cfg.HoldLevel);
            }
        }

        // Level to switch to when the held level starts pulsing: one lower, or 2 when holding level 1.
        static int PartnerLevel(int hold) { return hold > 1 ? hold - 1 : 2; }

        void StartRealign(string why, int t)
        {
            _ec.StopFan(); _stopAt = DateTime.Now; _state = "realign";
            _realigns.Add(DateTime.Now);
            Event(string.Format("{0} -> realign: stopping fan ({1}°C), restart at level {2}", why, t, _cfg.HoldLevel));
        }

        // Pipe commands (applied by the loop on its next step)
        public void RequestStop() { _stopRequested = true; _wake.Set(); }
        public void RequestRealign() { _realignRequested = true; _wake.Set(); }
        public void RequestResume() { _resumeRequested = true; _wake.Set(); }

        void Hold(int level)
        {
            SetTarget(level); WriteLevel(_cur); _state = "hold";
            Event("holding level " + _cur);
        }

        void Record(int t, int rpm, int lv)
        {
            if ((DateTime.Now - _lastRecord).TotalSeconds < _cfg.RecordEvery) return;
            _lastRecord = DateTime.Now;
            try
            {
                if (!File.Exists(CsvPath)) File.WriteAllText(CsvPath, "time,tempC,rpm,register,state" + Environment.NewLine, new UTF8Encoding(true));
                File.AppendAllText(CsvPath, string.Format("{0:yyyy-MM-dd HH:mm:ss},{1},{2},0x{3:X2},{4}{5}", DateTime.Now, t, rpm, lv, _state, Environment.NewLine));
                TrimFile(CsvPath, 5 * 1024 * 1024, 50000);
            }
            catch { }   // e.g. fan.csv open in Excel: skip this record, don't treat as an EC error
        }

        void ReloadConfigIfChanged()
        {
            DateTime stamp;
            try { stamp = File.GetLastWriteTimeUtc(Config.FilePath); } catch { return; }
            if (stamp == _cfgStamp) return;
            Config next;
            try { next = Config.Load(); } catch (Exception e) { Log("config reload failed, retrying: " + e.Message); return; }
            _cfgStamp = stamp;
            var old = _cfg;
            _cfg = next;
            Log(string.Format("config: level {0}, hot {1}°C/{2}°C, enabled {3}", _cfg.HoldLevel, _cfg.HotTemp, _cfg.CoolTemp, _cfg.Enabled));
            if (_cfg.Enabled && _state == "hold" && old.HoldLevel != _cfg.HoldLevel) Hold(_cfg.HoldLevel);
        }
    }
}
