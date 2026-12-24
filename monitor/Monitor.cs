using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Forms.DataVisualization.Charting;

namespace ThinkPadFan.Monitor
{
    // Korean UI on Korean Windows, English otherwise.
    static class L
    {
        static readonly bool Ko = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ko";
        public static string T(string ko, string en) { return Ko ? ko : en; }
    }

    static class Pipe
    {
        // Called from a worker thread only. Short connect timeout and a deadline on the reply.
        public static string Call(string req)
        {
            try
            {
                using (var p = new NamedPipeClientStream(".", "ThinkPadFan", PipeDirection.InOut, PipeOptions.Asynchronous))
                {
                    p.Connect(200);
                    byte[] q = Encoding.UTF8.GetBytes(req + "\n");
                    p.Write(q, 0, q.Length);
                    var buf = new byte[4096];
                    int n = 0;
                    var deadline = DateTime.UtcNow.AddMilliseconds(1500);
                    while (n < buf.Length)
                    {
                        int left = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                        if (left <= 0) return null;
                        Task<int> t = p.ReadAsync(buf, n, buf.Length - n);
                        if (!t.Wait(left)) return null;
                        if (t.Result == 0) break;
                        n += t.Result;
                        if (Array.IndexOf(buf, (byte)'\n', 0, n) >= 0) break;
                    }
                    return Encoding.UTF8.GetString(buf, 0, n).Split('\n')[0].Trim();
                }
            }
            catch { return null; }
        }

        public static Dictionary<string, string> Parse(string s)
        {
            if (s == null || !s.StartsWith("state=")) return null;
            var d = new Dictionary<string, string>();
            foreach (var kv in s.Split('|'))
            {
                int i = kv.IndexOf('=');
                if (i > 0) d[kv.Substring(0, i)] = kv.Substring(i + 1);
            }
            return d;
        }
    }

    sealed class MainForm : Form
    {
        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        const int WM_SETICON = 0x80;

        readonly NotifyIcon _tray = new NotifyIcon();
        readonly System.Threading.Timer _poll;
        readonly Label _temp, _rpm, _level, _state;
        readonly Label _event = new Label();
        readonly Chart _chart = new Chart();
        readonly Series _sRpm, _sTemp;
        readonly ChartArea _area;
        readonly List<Button> _buttons = new List<Button>();
        readonly List<ToolStripItem> _menuCmds = new List<ToolStripItem>();
        bool _exit;
        int _polling;
        string _lastEvent = "", _lastIconKey = "";
        DateTime _lastBalloon = DateTime.MinValue;
        Icon _icon;
        IntPtr _hBig, _hSmall;
        string _iconText = "?"; Color _iconColor = Color.Gray;

        static string StateText(string st)
        {
            switch (st)
            {
                case "hold": return L.T("고정", "Holding");
                case "hot": return L.T("고온-자동", "Hot: auto");
                case "paused": return L.T("일시중지", "Paused");
                case "nosensor": return L.T("온도 없음", "No temp");
                case "error": return L.T("EC 오류", "EC error");
                case "unsupported": return L.T("미지원 기종", "Unsupported");
                case "suspended": return L.T("절전", "Suspended");
                case "starting": return L.T("시작 중", "Starting");
                case "realign": return L.T("재정렬 중", "Realigning");
                case "stopped": return L.T("팬 정지", "Fan stopped");
                default: return st;
            }
        }

        public MainForm(bool startHidden)
        {
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = L.T("ThinkPad 팬 모니터", "ThinkPad Fan Monitor");
            Font = new Font(L.T("Malgun Gothic", "Segoe UI"), 10);
            ClientSize = new Size(740, 600);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false;

            _temp = Tile(L.T("온도", "Temp"), 10); _rpm = Tile("RPM", 192); _level = Tile(L.T("팬 레벨", "Fan level"), 374); _state = Tile(L.T("상태", "State"), 556);

            _chart.Location = new Point(10, 85); _chart.Size = new Size(720, 330);
            _area = new ChartArea("a");
            _area.AxisX.LabelStyle.Format = "HH:mm";
            _area.AxisX.MajorGrid.LineColor = Color.Gainsboro; _area.AxisY.MajorGrid.LineColor = Color.Gainsboro;
            _area.AxisY.Title = "RPM"; _area.AxisY.Minimum = 0; _area.AxisY.Maximum = 5500;
            _area.AxisY2.Enabled = AxisEnabled.True; _area.AxisY2.Title = "°C"; _area.AxisY2.Minimum = 30; _area.AxisY2.Maximum = 100;
            _area.AxisY2.MajorGrid.Enabled = false;
            _chart.ChartAreas.Add(_area);
            _chart.Legends.Add(new Legend { Docking = Docking.Top });
            _sRpm = new Series("RPM") { ChartType = SeriesChartType.Line, XValueType = ChartValueType.DateTime, BorderWidth = 2, Color = Color.SteelBlue };
            _sTemp = new Series(L.T("온도", "Temp")) { ChartType = SeriesChartType.Line, XValueType = ChartValueType.DateTime, BorderWidth = 2, Color = Color.OrangeRed, YAxisType = AxisType.Secondary };
            _chart.Series.Add(_sRpm); _chart.Series.Add(_sTemp);
            Controls.Add(_chart);

            int x = 10;
            for (int lv = 1; lv <= 5; lv++)
            {
                int l = lv;
                AddButton(L.T("레벨 " + lv, "Hold " + lv), "HOLD " + l, x, 96); x += 102;
            }
            AddButton(L.T("일시중지", "Pause (auto)"), "PAUSE", x, 110); x += 116;
            AddButton(L.T("재개", "Resume"), "RESUME", x, 92);
            AddButton(L.T("굉음 멈추기 (정지 후 재시작)", "Fix roar (stop && restart)"), "REALIGN", 10, 260, 467);
            AddButton(L.T("팬 정지 (안전 한도까지)", "Stop fan (within limits)"), "STOP", 276, 220, 467);

            _event.Location = new Point(10, 510); _event.Size = new Size(720, 80);
            Controls.Add(_event);

            var menu = new ContextMenuStrip();
            menu.Items.Add(L.T("열기", "Open"), null, (s, e) => ShowWindow());
            menu.Items.Add(new ToolStripSeparator());
            _menuCmds.Add(menu.Items.Add(L.T("굉음 멈추기 (팬 정지 후 재시작)", "Fix roar (stop fan, then restart)"), null, (s, e) => Command("REALIGN")));
            _menuCmds.Add(menu.Items.Add(L.T("팬 정지 (안전 한도까지)", "Stop fan (within safety limits)"), null, (s, e) => Command("STOP")));
            menu.Items.Add(new ToolStripSeparator());
            for (int lv = 1; lv <= 5; lv++) { int l = lv; _menuCmds.Add(menu.Items.Add(L.T("레벨 " + lv + " 고정", "Hold level " + lv), null, (s, e) => Command("HOLD " + l))); }
            _menuCmds.Add(menu.Items.Add(L.T("일시중지 (펌웨어 자동, 재부팅 후에도 유지)", "Pause (firmware auto, persists)"), null, (s, e) => Command("PAUSE")));
            _menuCmds.Add(menu.Items.Add(L.T("재개", "Resume"), null, (s, e) => Command("RESUME")));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(L.T("로그 폴더 열기", "Open log folder"), null, (s, e) => OpenLogFolder());
            menu.Items.Add(L.T("모니터 종료", "Exit monitor"), null, (s, e) => { _exit = true; Close(); });
            _tray.ContextMenuStrip = menu;
            _tray.DoubleClick += (s, e) => ShowWindow();
            _tray.Text = "ThinkPad Fan";
            SetIcons("?", Color.Gray);
            _tray.Visible = true;

            LoadHistory();
            _hiddenStart = startHidden;
            _poll = new System.Threading.Timer(_ => Poll(), null, 300, 1000);
        }

        void AddButton(string text, string cmd, int x, int w, int y = 425)
        {
            var b = new Button { Text = text, Location = new Point(x, y), Size = new Size(w, 36) };
            b.Click += (s, e) => Command(cmd);
            Controls.Add(b); _buttons.Add(b);
        }

        bool _hiddenStart;
        protected override void SetVisibleCore(bool value)
        {
            // Started with /tray: tray icon only, no window.
            if (_hiddenStart) { _hiddenStart = false; value = false; if (!IsHandleCreated) CreateHandle(); }
            base.SetVisibleCore(value);
        }

        Label Tile(string title, int x)
        {
            var box = new GroupBox { Text = title, Location = new Point(x, 8), Size = new Size(175, 70) };
            var lbl = new Label { Font = new Font(Font.FontFamily, 18, FontStyle.Bold), Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, Text = "-" };
            box.Controls.Add(lbl); Controls.Add(box);
            return lbl;
        }

        public void ShowWindow() { Show(); WindowState = FormWindowState.Normal; Activate(); }

        void OpenLogFolder()
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ThinkPadFan");
            if (Directory.Exists(dir)) System.Diagnostics.Process.Start(dir);
            else Warn(L.T("로그 폴더가 아직 없습니다: ", "Log folder does not exist yet: ") + dir);
        }

        void Warn(string msg)
        {
            if (Visible) MessageBox.Show(this, msg, "ThinkPad Fan", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            else MessageBox.Show(msg, "ThinkPad Fan", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        // Commands run on a worker thread; the result comes back to the UI thread.
        void Command(string c)
        {
            Task.Run(() => Pipe.Call(c)).ContinueWith(t => {
                if (IsDisposed) return;
                BeginInvoke((Action)(() => {
                    if (t.Result != "OK") Warn(L.T("서비스에 명령을 보내지 못했습니다: ", "Could not send the command to the service: ") + (t.Result ?? L.T("연결 실패", "no connection")));
                }));
            });
        }

        // Fill the chart with the last 10 minutes from the service's fan.csv, so it isn't empty when the monitor starts.
        void LoadHistory()
        {
            try
            {
                string csv = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"ThinkPadFan\fan.csv");
                string tail;
                using (var fs = new FileStream(csv, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    fs.Seek(-Math.Min(fs.Length, 64 * 1024), SeekOrigin.End);
                    using (var r = new StreamReader(fs, Encoding.UTF8)) tail = r.ReadToEnd();
                }
                var cut = DateTime.Now.AddMinutes(-10);
                foreach (var line in tail.Split('\n'))
                {
                    var f = line.Split(',');
                    DateTime t; int temp, rpm;
                    if (f.Length < 5 || !DateTime.TryParseExact(f[0], "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out t)) continue;
                    if (t < cut || !int.TryParse(f[1], out temp) || !int.TryParse(f[2], out rpm)) continue;
                    if (rpm >= 0) _sRpm.Points.AddXY(t, rpm);
                    if (temp >= 0) _sTemp.Points.AddXY(t, temp);
                }
            }
            catch { }   // no log yet: start with an empty chart
        }

        void Poll()
        {
            if (Interlocked.Exchange(ref _polling, 1) == 1) return;   // previous poll still running
            try
            {
                var d = Pipe.Parse(Pipe.Call("STATUS"));
                if (!IsDisposed && IsHandleCreated) BeginInvoke((Action)(() => Apply(d)));
            }
            catch { }
            finally { Interlocked.Exchange(ref _polling, 0); }
        }

        static int Int(Dictionary<string, string> d, string k)
        {
            string v; int n;
            return d.TryGetValue(k, out v) && int.TryParse(v, out n) ? n : -1;
        }
        static string Str(Dictionary<string, string> d, string k)
        {
            string v; return d.TryGetValue(k, out v) ? v : "";
        }

        void Apply(Dictionary<string, string> d)
        {
            try
            {
                var now = DateTime.Now;
                if (d == null)
                {
                    _temp.Text = _rpm.Text = _level.Text = "-"; _state.Text = L.T("서비스 꺼짐", "No service"); _state.ForeColor = Color.Gray;
                    _tray.Text = L.T("ThinkPad 팬: 서비스에 연결 안 됨", "ThinkPad Fan: service not running");
                    if (_lastIconKey != "off") { SetIcons("!", Color.Gray); _lastIconKey = "off"; }
                    return;
                }
                int rpm = Int(d, "rpm"), temp = Int(d, "temp"), lv = Int(d, "level");
                string st = Str(d, "state");
                string lvText = lv < 0 ? "-" : lv == 0x80 ? L.T("자동", "Auto") : lv == 0x40 ? L.T("최대", "Max") : lv == 0 ? L.T("정지", "Off") : lv.ToString();
                _temp.Text = temp >= 0 ? temp + " °C" : "-";
                _rpm.Text = rpm >= 0 ? rpm.ToString() : "-";
                _level.Text = lvText;
                string stText = StateText(st);
                _state.Text = stText;
                Color c = st == "hold" ? Color.SeaGreen : st == "hot" ? Color.OrangeRed : st == "paused" ? Color.SteelBlue
                        : st == "realign" || st == "stopped" ? Color.MediumPurple : Color.DimGray;
                _state.ForeColor = c;

                bool canControl = st != "unsupported";
                foreach (var b in _buttons) b.Enabled = canControl;
                foreach (var m in _menuCmds) m.Enabled = canControl;

                string tip = string.Format("{0} rpm · {1}°C · {2} ({3})", rpm, temp, stText, lvText);
                _tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
                string iconText = lv == 0x80 ? "A" : lv >= 0 && lv <= 7 ? lv.ToString() : "?";
                string key = iconText + st;
                if (key != _lastIconKey) { SetIcons(iconText, c); _lastIconKey = key; }

                if (rpm >= 0) _sRpm.Points.AddXY(now, rpm);
                if (temp >= 0) _sTemp.Points.AddXY(now, temp);
                double cut = now.AddMinutes(-10).ToOADate();
                foreach (var s in new[] { _sRpm, _sTemp }) while (s.Points.Count > 0 && s.Points[0].XValue < cut) s.Points.RemoveAt(0);
                _area.AxisX.Minimum = cut; _area.AxisX.Maximum = now.ToOADate();

                string ev = Str(d, "event"), bas = Str(d, "base");
                if (ev.Contains("EC error (1)")) ev = "";   // single read collision, already retried: harmless, only in fan.log
                _event.Text = string.Format(L.T("모델: {0}   출렁임 대응: {1}회   기준 회전수: {2}\n최근: {3}", "Model: {0}   Pulsing fixes: {1}   Baseline: {2}\nLast: {3}"),
                    Str(d, "model"), Str(d, "kicks"), bas == "-1" || bas == "" ? "-" : bas + " rpm", ev == "" ? "-" : ev);
                // Balloon on pulsing, at most once per 10 minutes
                if (ev != _lastEvent && _lastEvent != "" && ev.Contains("pulsing") && (now - _lastBalloon).TotalMinutes >= 10)
                {
                    _tray.ShowBalloonTip(3000, L.T("팬 출렁임 감지", "Fan pulsing detected"), ev, ToolTipIcon.Info);
                    _lastBalloon = now;
                }
                _lastEvent = ev;
            }
            catch { }
        }

        static IntPtr RenderIcon(string text, Color color, int size)
        {
            using (var bmp = new Bitmap(size, size))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                float m = size / 32f;
                using (var br = new SolidBrush(color)) g.FillEllipse(br, 1 * m, 1 * m, 30 * m, 30 * m);
                using (var f = new Font("Segoe UI", 15 * m, FontStyle.Bold, GraphicsUnit.Point))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString(text, f, Brushes.White, new RectangleF(0, 1 * m, size, size), sf);
                return bmp.GetHicon();
            }
        }

        // Tray icon and taskbar button share the same picture: the fan level (A = auto) on a state-colored circle.
        void SetIcons(string text, Color color)
        {
            int traySize = Math.Max(16, SystemInformation.SmallIconSize.Width);
            IntPtr h = RenderIcon(text, color, traySize);
            var old = _icon;
            _icon = (Icon)Icon.FromHandle(h).Clone();
            DestroyIcon(h);
            _tray.Icon = _icon; Icon = _icon;
            if (old != null) old.Dispose();
            _iconText = text; _iconColor = color;
            ApplyWindowIcon();
        }

        void ApplyWindowIcon()
        {
            if (!IsHandleCreated) return;
            IntPtr big = RenderIcon(_iconText, _iconColor, 64), small = RenderIcon(_iconText, _iconColor, 32);
            SendMessage(Handle, WM_SETICON, (IntPtr)1, big);
            SendMessage(Handle, WM_SETICON, (IntPtr)0, small);
            if (_hBig != IntPtr.Zero) DestroyIcon(_hBig);
            if (_hSmall != IntPtr.Zero) DestroyIcon(_hSmall);
            _hBig = big; _hSmall = small;
        }

        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); ApplyWindowIcon(); }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // Closing the window hides it to the tray. Exit is in the tray menu.
            if (!_exit && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); return; }
            _poll.Dispose();
            _tray.Visible = false;
            base.OnFormClosing(e);
        }
    }

    static class Program
    {
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main(string[] args)
        {
            bool created;
            using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\ThinkPadFanMonitorShow"))
            using (var m = new Mutex(true, @"Local\ThinkPadFanMonitor", out created))
            {
                bool hidden = args.Any(a => a.Equals("/tray", StringComparison.OrdinalIgnoreCase));
                if (!created)
                {
                    if (!hidden) show.Set();   // already running (e.g. in the tray): ask it to show its window
                    return;
                }
                SetProcessDPIAware();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                var form = new MainForm(hidden);
                var waiter = new Thread(() => {
                    while (true)
                    {
                        show.WaitOne();
                        try { if (form.IsDisposed) return; form.BeginInvoke((Action)form.ShowWindow); } catch { return; }
                    }
                }) { IsBackground = true };
                waiter.Start();
                Application.Run(form);
            }
        }
    }
}
