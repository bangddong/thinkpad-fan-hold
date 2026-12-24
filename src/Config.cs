using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace ThinkPadFan
{
    // %ProgramData%\ThinkPadFan\config.ini (key=value). The service re-reads it when it changes.
    public sealed class Config
    {
        public int HoldLevel = 2;          // fixed level in normal operation (1..7). Level 1 collapsed twice in testing, level 2 held steady.
        public int HotTemp = 75;           // at or above this temperature, hand the fan back to firmware auto
        public int CoolTemp = 65;          // at or below this temperature, hold again
        public int KickDrop = 150;         // RPM drop below the baseline (2 samples in a row) that counts as pulsing
        public int FastDrop = 300;         // RPM drop below the baseline that triggers a switch on a single sample
        public int ReturnSeconds = 120;    // after a switch, steady running this long on the partner level -> back to HoldLevel
        public bool Realign = true;        // on pulsing: stop the fan (0 rpm) and restart it at HoldLevel, instead of switching levels
        public int RealignMaxTemp = 70;    // never stop the fan at or above this temperature (switch levels instead)
        public int RealignMaxSeconds = 10; // restart after the fan reaches 0 rpm, or after this long at the latest
        public int StopMaxTemp = 70;       // manual stop: restart the fan at or above this temperature
        public int StopMaxMinutes = 10;    // manual stop: restart the fan after this long at the latest
        public int SettleSeconds = 15;     // wait after a level change before measuring the baseline
        public int RecordEvery = 2;        // fan.csv interval (seconds)
        public bool Enabled = true;        // false = paused, firmware auto control
        public bool AllowUnknownModel = false; // run on models not in the verified list (check with probe first)

        static readonly object Sync = new object();

        public static string Dir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ThinkPadFan"); } }
        public static string FilePath { get { return Path.Combine(Dir, "config.ini"); } }

        // Data folder: SYSTEM/Administrators full control, Users read-only, no inherited "Users: create files" from ProgramData.
        // Called by the service (SYSTEM) at start so a standard user can't plant config.ini or links in it.
        public static void SecureDir()
        {
            Directory.CreateDirectory(Dir);
            var sec = new DirectorySecurity();
            sec.SetAccessRuleProtection(true, false);
            var inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
            sec.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
            Directory.SetAccessControl(Dir, sec);
            foreach (var f in Directory.GetFiles(Dir))
            {
                var fs = File.GetAccessControl(f);
                fs.SetAccessRuleProtection(false, false);
                fs.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
                foreach (FileSystemAccessRule r in fs.GetAccessRules(true, false, typeof(SecurityIdentifier))) fs.RemoveAccessRule(r);
                File.SetAccessControl(f, fs);
            }
        }

        public static Config Load()
        {
            lock (Sync)
            {
                var c = new Config();
                if (!File.Exists(FilePath)) { c.SaveLocked(); return c; }
                foreach (var raw in File.ReadAllLines(FilePath, Encoding.UTF8))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                    int eq = line.IndexOf('=');
                    if (eq < 0) continue;
                    string k = line.Substring(0, eq).Trim(), v = line.Substring(eq + 1).Trim();
                    int n; bool b = v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase);
                    switch (k)
                    {
                        case "HoldLevel": if (int.TryParse(v, out n) && n >= 1 && n <= 7) c.HoldLevel = n; break;
                        case "HotTemp": if (int.TryParse(v, out n) && n >= 50 && n <= 95) c.HotTemp = n; break;
                        case "CoolTemp": if (int.TryParse(v, out n) && n >= 40 && n <= 90) c.CoolTemp = n; break;
                        case "KickDrop": if (int.TryParse(v, out n) && n >= 50) c.KickDrop = n; break;
                        case "FastDrop": if (int.TryParse(v, out n) && n >= 100) c.FastDrop = n; break;
                        case "ReturnSeconds": if (int.TryParse(v, out n) && n >= 30) c.ReturnSeconds = n; break;
                        case "Realign": c.Realign = b; break;
                        case "RealignMaxTemp": if (int.TryParse(v, out n) && n >= 40 && n <= 80) c.RealignMaxTemp = n; break;
                        case "RealignMaxSeconds": if (int.TryParse(v, out n) && n >= 3 && n <= 30) c.RealignMaxSeconds = n; break;
                        case "StopMaxTemp": if (int.TryParse(v, out n) && n >= 40 && n <= 70) c.StopMaxTemp = n; break;
                        case "StopMaxMinutes": if (int.TryParse(v, out n) && n >= 1 && n <= 30) c.StopMaxMinutes = n; break;
                        case "SettleSeconds": if (int.TryParse(v, out n) && n >= 5) c.SettleSeconds = n; break;
                        case "RecordEvery": if (int.TryParse(v, out n) && n >= 1) c.RecordEvery = n; break;
                        case "Enabled": c.Enabled = b; break;
                        case "AllowUnknownModel": c.AllowUnknownModel = b; break;
                    }
                }
                if (c.CoolTemp >= c.HotTemp) c.CoolTemp = c.HotTemp - 5;
                return c;
            }
        }

        public void Save() { lock (Sync) SaveLocked(); }

        // Write to a temp file and swap it in, so a reader never sees a half-written file.
        void SaveLocked()
        {
            Directory.CreateDirectory(Dir);
            var sb = new StringBuilder();
            sb.AppendLine("# ThinkPad fan control service settings. Changes apply within a few seconds (edit as administrator).");
            sb.AppendLine("# Fixed level in normal operation (1-7). RPM on E16 Gen 2: 1~2500 2~2800 3~3100 4~3400 5~3700");
            sb.AppendLine("HoldLevel=" + HoldLevel);
            sb.AppendLine("# At or above HotTemp (C, 50-95) hand the fan to firmware auto; hold again at or below CoolTemp (40-90)");
            sb.AppendLine("HotTemp=" + HotTemp);
            sb.AppendLine("CoolTemp=" + CoolTemp);
            sb.AppendLine("# While holding, an RPM drop of KickDrop (>=50) below the baseline for 2 s, or FastDrop (>=100) in one sample,");
            sb.AppendLine("# switches to the partner level (HoldLevel-1, or 2 for level 1); back to HoldLevel after ReturnSeconds (>=30) steady");
            sb.AppendLine("KickDrop=" + KickDrop);
            sb.AppendLine("FastDrop=" + FastDrop);
            sb.AppendLine("ReturnSeconds=" + ReturnSeconds);
            sb.AppendLine("# Realign=1: on pulsing, stop the fan until 0 rpm (max RealignMaxSeconds, 3-30) and restart it at HoldLevel.");
            sb.AppendLine("# Never stops the fan at or above RealignMaxTemp (40-80); switches levels instead.");
            sb.AppendLine("Realign=" + (Realign ? 1 : 0));
            sb.AppendLine("RealignMaxTemp=" + RealignMaxTemp);
            sb.AppendLine("RealignMaxSeconds=" + RealignMaxSeconds);
            sb.AppendLine("# Manual stop (tray 'Stop fan'): restarts at StopMaxTemp (40-70) or after StopMaxMinutes (1-30)");
            sb.AppendLine("StopMaxTemp=" + StopMaxTemp);
            sb.AppendLine("StopMaxMinutes=" + StopMaxMinutes);
            sb.AppendLine("SettleSeconds=" + SettleSeconds);
            sb.AppendLine("RecordEvery=" + RecordEvery);
            sb.AppendLine("# 0 = paused (firmware auto control)");
            sb.AppendLine("Enabled=" + (Enabled ? 1 : 0));
            sb.AppendLine("# 1 = run on models not in the verified list (run 'ThinkPadFanService.exe probe' and 'test' first)");
            sb.AppendLine("AllowUnknownModel=" + (AllowUnknownModel ? 1 : 0));
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(true));
            if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null);
            else File.Move(tmp, FilePath);
        }
    }
}
