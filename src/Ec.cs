using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

namespace ThinkPadFan
{
    // ThinkPad embedded controller (EC) access through the PawnIO driver + LpcACPIEC module.
    // Only the standard ACPI EC ports (0x62/0x66) are used.
    public sealed class Ec : IDisposable
    {
        public static string PawnIoDir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO"); } }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool SetDllDirectory(string path);
        [DllImport("PawnIOLib.dll", CallingConvention = CallingConvention.StdCall)] static extern int pawnio_open(out IntPtr h);
        [DllImport("PawnIOLib.dll", CallingConvention = CallingConvention.StdCall)] static extern int pawnio_load(IntPtr h, byte[] blob, UIntPtr size);
        [DllImport("PawnIOLib.dll", CallingConvention = CallingConvention.StdCall)] static extern int pawnio_execute(IntPtr h, [MarshalAs(UnmanagedType.LPStr)] string name,
            long[] input, UIntPtr inSize, long[] output, UIntPtr outSize, out UIntPtr retSize);
        [DllImport("PawnIOLib.dll", CallingConvention = CallingConvention.StdCall)] static extern int pawnio_close(IntPtr h);

        // ThinkPad EC registers (verified in the E16 Gen 2 DSDT: HFSP=0x2F fan level, HSPD=0x84..0x85 RPM)
        public const byte RegFanLevel = 0x2F;
        public const byte RegRpmLo = 0x84, RegRpmHi = 0x85;
        public const byte LevelAuto = 0x80;

        const byte DATA = 0x62, CMD = 0x66;
        const byte OBF = 0x01, IBF = 0x02;
        IntPtr _h;
        readonly Mutex _mutex;

        public static bool PawnIoInstalled { get { return File.Exists(Path.Combine(PawnIoDir, "PawnIOLib.dll")); } }

        public Ec(string modulePath)
        {
            if (!PawnIoInstalled) throw new FileNotFoundException("PawnIO is not installed (https://pawnio.eu)", Path.Combine(PawnIoDir, "PawnIOLib.dll"));
            SetDllDirectory(PawnIoDir);
            try
            {
                Check(pawnio_open(out _h), "pawnio_open");
                byte[] blob = File.ReadAllBytes(modulePath);
                Check(pawnio_load(_h, blob, (UIntPtr)blob.Length), "pawnio_load");
                _mutex = OpenEcMutex();
            }
            catch
            {
                if (_h != IntPtr.Zero) { pawnio_close(_h); _h = IntPtr.Zero; }
                throw;
            }
        }

        // Name shared with other EC users (FanControl, LibreHardwareMonitor ...). Opened to everyone so that
        // user-mode tools can still synchronize with this service running as SYSTEM.
        static Mutex OpenEcMutex()
        {
            var sec = new MutexSecurity();
            sec.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), MutexRights.FullControl, AccessControlType.Allow));
            bool created;
            try { return new Mutex(false, @"Global\Access_EC", out created, sec); }
            catch (UnauthorizedAccessException) { return Mutex.OpenExisting(@"Global\Access_EC"); }
        }

        static void Check(int hr, string what) { if (hr < 0) throw new IOException(what + " failed: 0x" + hr.ToString("X8")); }

        byte In(byte port)
        {
            long[] o = new long[1]; UIntPtr r;
            Check(pawnio_execute(_h, "ioctl_pio_read", new long[] { port }, (UIntPtr)1, o, (UIntPtr)1, out r), "pio_read");
            return (byte)o[0];
        }
        void Out(byte port, byte v)
        {
            long[] o = new long[1]; UIntPtr r;
            Check(pawnio_execute(_h, "ioctl_pio_write", new long[] { port, v }, (UIntPtr)2, o, (UIntPtr)0, out r), "pio_write");
        }
        void WaitIbfClear() { for (int i = 0; i < 2000; i++) { if ((In(CMD) & IBF) == 0) return; Thread.SpinWait(200); } throw new TimeoutException("EC IBF"); }
        void WaitObfSet() { for (int i = 0; i < 2000; i++) { if ((In(CMD) & OBF) != 0) return; Thread.SpinWait(200); } throw new TimeoutException("EC OBF"); }
        void DrainObf() { if ((In(CMD) & OBF) != 0) In(DATA); }   // discard a stale byte left by another EC user

        T Locked<T>(Func<T> f)
        {
            bool got;
            try { got = _mutex.WaitOne(200); } catch (AbandonedMutexException) { got = true; }
            if (!got) throw new TimeoutException("Access_EC mutex");
            try { return f(); } finally { _mutex.ReleaseMutex(); }
        }

        // Collisions with Windows' own ACPI EC driver cause occasional timeouts, so retry a few times.
        static T Retry<T>(Func<T> f)
        {
            Exception last = null;
            for (int i = 0; i < 5; i++) { try { return f(); } catch (TimeoutException e) { last = e; Thread.Sleep(5); } }
            throw last;
        }

        byte ReadRaw(byte addr)
        {
            DrainObf();
            WaitIbfClear(); Out(CMD, 0x80);
            WaitIbfClear(); Out(DATA, addr);
            WaitObfSet(); return In(DATA);
        }

        public byte Read(byte addr) { return Retry(() => Locked(() => ReadRaw(addr))); }

        void Write(byte addr, byte value)
        {
            Retry(() => Locked(() => {
                DrainObf();
                WaitIbfClear(); Out(CMD, 0x81);
                WaitIbfClear(); Out(DATA, addr);
                WaitIbfClear(); Out(DATA, value);
                WaitIbfClear(); return 0;
            }));
        }

        public byte FanLevel { get { return Read(RegFanLevel); } }

        // Read hi, lo, hi under one lock so a carry between the two bytes can't produce a torn value.
        public int FanRpm
        {
            get
            {
                return Retry(() => Locked(() => {
                    for (int i = 0; i < 3; i++)
                    {
                        byte h1 = ReadRaw(RegRpmHi), lo = ReadRaw(RegRpmLo), h2 = ReadRaw(RegRpmHi);
                        if (h1 == h2) return lo | (h1 << 8);
                    }
                    throw new TimeoutException("RPM unstable");
                }));
            }
        }

        // The only way to change the fan register. Accepts 1..7 or 0x80 (auto); 0x00 (fan stop) is rejected.
        // Reads the register back to confirm the write.
        public void SetFanLevel(byte level)
        {
            if (level == 0 || (level > 7 && level != LevelAuto)) throw new ArgumentOutOfRangeException("level");
            Write(RegFanLevel, level);
            byte back = Read(RegFanLevel);
            if (back != level) throw new IOException(string.Format("fan level write not applied (wrote 0x{0:X2}, read 0x{1:X2})", level, back));
        }

        // Fan stop (0x00). Only for the controller's realign / guarded stop, which always restart the fan
        // within a time and temperature limit. Not reachable through SetFanLevel.
        public void StopFan()
        {
            Write(RegFanLevel, 0x00);
            byte back = Read(RegFanLevel);
            if (back != 0x00) throw new IOException(string.Format("fan stop not applied (read 0x{0:X2})", back));
        }

        public void Dispose()
        {
            if (_h != IntPtr.Zero) { pawnio_close(_h); _h = IntPtr.Zero; }
            if (_mutex != null) _mutex.Dispose();
        }
    }
}
