using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace MacBar
{
    /// <summary>
    /// One node of a monitor's zone layout. A leaf (no children) is a zone; any other node splits its
    /// area in two, side by side ("cols") or stacked ("rows"), with Ratio going to the first half.
    /// </summary>
    public class ZNode
    {
        public string Dir { get; set; }
        public double Ratio { get; set; }
        public ZNode A { get; set; }
        public ZNode B { get; set; }

        public ZNode() { Dir = ""; Ratio = 0.5; }
        public bool Leaf() { return A == null || B == null; }
    }

    /// <summary>The saved layout of one monitor, remembered by the monitor's position and size.</summary>
    public class MonitorZones
    {
        public string Device { get; set; }
        public int L { get; set; }
        public int T { get; set; }
        public int W { get; set; }
        public int H { get; set; }
        public ZNode Root { get; set; }
    }

    /// <summary>A connected monitor: full rectangle and work area (the part not taken by the bars), in pixels.</summary>
    public class ZoneMonitor
    {
        public string Device;
        public int L, T, W, H;
        public int WL, WT, WW, WH;
        public bool Primary;
    }

    public struct ZRect
    {
        public int L, T, W, H;
        public ZRect(int l, int t, int w, int h) { L = l; T = t; W = w; H = h; }
        public int R { get { return L + W; } }
        public int B { get { return T + H; } }
    }

    /// <summary>
    /// Window zones: every monitor is split into preset zones; a dragged window lands in the zone under the
    /// mouse, and Win + arrow keys move the focused window from zone to zone (MacBar's own FancyZones).
    /// </summary>
    public static class Zones
    {
        public static List<MonitorZones> All = new List<MonitorZones>();
        public static event Action Changed;

        /// <summary>Read by the keyboard hook thread: Win + arrow keys belong to zones.</summary>
        public static volatile bool KeysOn;

        static string FilePath { get { return Path.Combine(Settings.Dir, "zones.json"); } }

        public static void Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    var list = new JavaScriptSerializer().Deserialize<List<MonitorZones>>(File.ReadAllText(FilePath));
                    if (list != null) All = list.Where(m => m != null && m.Root != null).ToList();
                }
            }
            catch (Exception ex) { App.Trace("zones load failed: " + ex.Message); }
        }

        public static void Save()
        {
            if (!Demo.On)
            {
                try
                {
                    Directory.CreateDirectory(Settings.Dir);
                    string tmp = FilePath + ".tmp";
                    File.WriteAllText(tmp, new JavaScriptSerializer().Serialize(All));
                    if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null); else File.Move(tmp, FilePath);
                }
                catch (Exception ex) { App.Trace("zones save failed: " + ex.Message); }
            }
            cache.Clear();
            if (Changed != null) Changed();
        }

        // ---------------------------------------------------------------- native

        [StructLayout(LayoutKind.Sequential)] struct R { public int L, T, Rt, B; public int W { get { return Rt - L; } } public int H { get { return B - T; } } }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct MONITORINFOEX { public int cbSize; public R rcMonitor, rcWork; public int dwFlags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice; }
        delegate bool MonitorEnumProc(IntPtr h, IntPtr hdc, ref R r, IntPtr data);

        [DllImport("user32.dll")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr ctx);
        [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc cb, IntPtr data);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr h, ref MONITORINFOEX mi);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out R r);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr h);
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out R r, int size);

        const uint SWP_NOZORDER = 4, SWP_NOACTIVATE = 0x10, SWP_NOOWNERZORDER = 0x200, SWP_SHOWWINDOW = 0x40;
        const uint EVENT_SYSTEM_MOVESIZESTART = 0x000A, EVENT_SYSTEM_MOVESIZEEND = 0x000B;
        const int WM_NCHITTEST = 0x84, HTCAPTION = 2, SW_SHOWNOACTIVATE = 4, VK_SHIFT = 0x10;
        const long WS_THICKFRAME = 0x00040000, WS_CHILD = 0x40000000;
        static readonly IntPtr PerMonitorV2 = new IntPtr(-4);
        static readonly uint myPid = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;

        /// <summary>Runs code with physical-pixel coordinates (every window and monitor at its real size).</summary>
        static void Physical(Action f)
        {
            IntPtr old = IntPtr.Zero;
            try { old = SetThreadDpiAwarenessContext(PerMonitorV2); } catch { }
            try { f(); }
            finally { if (old != IntPtr.Zero) try { SetThreadDpiAwarenessContext(old); } catch { } }
        }

        // ---------------------------------------------------------------- monitors and layouts

        public static List<ZoneMonitor> Monitors()
        {
            var list = new List<ZoneMonitor>();
            Physical(delegate
            {
                EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, delegate (IntPtr h, IntPtr hdc, ref R r, IntPtr d)
                {
                    var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf(typeof(MONITORINFOEX)) };
                    if (GetMonitorInfo(h, ref mi))
                    {
                        R work = mi.rcWork;
                        if ((mi.dwFlags & 1) != 0)
                        {
                            // Windows' work area can be stale for a moment (MacBar or Explorer just started, a UAC
                            // prompt): the strips MacBar reserves are always kept clear, whatever it says.
                            work.T = Math.Max(work.T, mi.rcMonitor.T + App.Instance.TopReservedPx);
                            work.B = Math.Min(work.B, mi.rcMonitor.B - App.Instance.DockReservedPx);
                        }
                        list.Add(new ZoneMonitor
                        {
                            Device = mi.szDevice, Primary = (mi.dwFlags & 1) != 0,
                            L = mi.rcMonitor.L, T = mi.rcMonitor.T, W = mi.rcMonitor.W, H = mi.rcMonitor.H,
                            WL = work.L, WT = work.T, WW = work.W, WH = work.H,
                        });
                    }
                    return true;
                }, IntPtr.Zero);
            });
            return list.OrderBy(m => m.L).ThenBy(m => m.T).ToList();
        }

        /// <summary>The layout for a monitor: same position and size, else same name and size, else a default.</summary>
        public static MonitorZones For(ZoneMonitor m)
        {
            var z = All.FirstOrDefault(x => x.L == m.L && x.T == m.T && x.W == m.W && x.H == m.H)
                 ?? All.FirstOrDefault(x => x.Device == m.Device && x.W == m.W && x.H == m.H);
            if (z != null) return z;
            z = new MonitorZones { Device = m.Device, L = m.L, T = m.T, W = m.W, H = m.H, Root = DefaultFor(m) };
            All.Add(z);
            return z;
        }

        static ZNode DefaultFor(ZoneMonitor m)
        {
            if (m.H > m.W) return Rows(3);                  // portrait
            if (m.W >= m.H * 2) return Grid(3, 2);          // ultrawide
            return Columns(2);
        }

        public static ZNode Columns(int n) { return Strip("cols", n, delegate { return new ZNode(); }); }
        public static ZNode Rows(int n) { return Strip("rows", n, delegate { return new ZNode(); }); }
        public static ZNode Grid(int cols, int rows) { return Strip("cols", cols, delegate { return Rows(rows); }); }

        /// <summary>A wide zone in the middle with a narrow one on each side.</summary>
        public static ZNode Priority()
        {
            return new ZNode { Dir = "cols", Ratio = 0.25, A = new ZNode(), B = new ZNode { Dir = "cols", Ratio = 2.0 / 3, A = new ZNode(), B = new ZNode() } };
        }

        /// <summary>n equal parts in a row: split off 1/n, then split the rest the same way.</summary>
        static ZNode Strip(string dir, int n, Func<ZNode> part)
        {
            if (n <= 1) return part();
            return new ZNode { Dir = dir, Ratio = 1.0 / n, A = part(), B = Strip(dir, n - 1, part) };
        }

        /// <summary>Every zone of a layout as a fraction of the area (x, y, width, height from 0 to 1).</summary>
        public static List<Rect> Fractions(ZNode root)
        {
            var list = new List<Rect>();
            Walk(root, new Rect(0, 0, 1, 1), delegate (ZNode n, Rect r) { if (n.Leaf()) list.Add(r); });
            return list;
        }

        public static void Walk(ZNode n, Rect r, Action<ZNode, Rect> visit)
        {
            if (n == null) return;
            visit(n, r);
            if (n.Leaf()) return;
            double k = Math.Max(0.05, Math.Min(0.95, n.Ratio));
            if (n.Dir == "rows")
            {
                Walk(n.A, new Rect(r.X, r.Y, r.Width, r.Height * k), visit);
                Walk(n.B, new Rect(r.X, r.Y + r.Height * k, r.Width, r.Height * (1 - k)), visit);
            }
            else
            {
                Walk(n.A, new Rect(r.X, r.Y, r.Width * k, r.Height), visit);
                Walk(n.B, new Rect(r.X + r.Width * k, r.Y, r.Width * (1 - k), r.Height), visit);
            }
        }

        static readonly Dictionary<string, List<ZRect>> cache = new Dictionary<string, List<ZRect>>();

        /// <summary>A monitor's zones in pixels, with the gap taken out between zones and around the edge.</summary>
        public static List<ZRect> Rects(ZoneMonitor m)
        {
            int gap = Math.Max(0, Math.Min(48, App.Instance.S.ZonesGap));
            string key = m.L + "," + m.T + "," + m.WL + "," + m.WT + "," + m.WW + "," + m.WH + "," + gap;
            List<ZRect> list;
            if (cache.TryGetValue(key, out list)) return list;
            list = new List<ZRect>();
            double half = gap / 2.0;
            double ax = m.WL + half, ay = m.WT + half, aw = m.WW - gap, ah = m.WH - gap;
            foreach (var f in Fractions(For(m).Root))
            {
                int l = (int)Math.Round(ax + f.X * aw + half), t = (int)Math.Round(ay + f.Y * ah + half);
                int r = (int)Math.Round(ax + (f.X + f.Width) * aw - half), b = (int)Math.Round(ay + (f.Y + f.Height) * ah - half);
                list.Add(new ZRect(l, t, Math.Max(40, r - l), Math.Max(40, b - t)));
            }
            cache[key] = list;
            return list;
        }

        // ---------------------------------------------------------------- dragging

        static WinEventProc proc; // kept alive for the hook's lifetime
        static IntPtr hook;
        static DispatcherTimer timer;
        static List<ZoneMonitor> dragMons;
        static IntPtr dragHwnd;
        static R startRect;
        static POINT startCursor;
        static bool dragMoved, dragIsMove, dragWasZoomed;
        static bool hasTarget;
        static ZRect target;
        /// <summary>The size a window had before it was first put in a zone, to give back when it is dragged out.</summary>
        static readonly Dictionary<IntPtr, SIZE> sizeBefore = new Dictionary<IntPtr, SIZE>();

        public static void Start(Dispatcher ui)
        {
            SettingsChanged();
            if (hook != IntPtr.Zero) return;
            proc = OnWinEvent;
            hook = Native.SetWinEventHook(EVENT_SYSTEM_MOVESIZESTART, EVENT_SYSTEM_MOVESIZEEND, IntPtr.Zero, proc, 0, 0, 0 /* out of context */);
            timer = new DispatcherTimer(DispatcherPriority.Input, ui) { Interval = TimeSpan.FromMilliseconds(16) };
            timer.Tick += delegate { Physical(DragTick); };
        }

        public static void Stop()
        {
            if (hook != IntPtr.Zero) { Native.UnhookWinEvent(hook); hook = IntPtr.Zero; }
            if (timer != null) timer.Stop();
            ZoneOverlay.Destroy();
            KeysOn = false;
        }

        public static void SettingsChanged()
        {
            var s = App.Instance.S;
            KeysOn = s.ZonesEnabled && s.ZonesWinArrows;
            cache.Clear();
        }

        static bool CanSnap(IntPtr h)
        {
            if (h == IntPtr.Zero || !Native.IsWindow(h) || !Native.IsWindowVisible(h) || Native.IsIconic(h)) return false;
            if (Native.GetPid(h) == myPid) return false;
            long style = Native.GetWindowLongPtr(h, -16).ToInt64();
            if ((style & WS_THICKFRAME) == 0 || (style & WS_CHILD) != 0) return false; // fixed-size windows keep their size
            string cls = Native.GetClass(h);
            return cls != "Progman" && cls != "WorkerW" && cls != "Shell_TrayWnd" && cls != "Shell_SecondaryTrayWnd";
        }

        static void OnWinEvent(IntPtr hk, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
        {
            if (idObject != 0 || hwnd == IntPtr.Zero) return;
            try
            {
                if (evt == EVENT_SYSTEM_MOVESIZESTART) Physical(delegate { DragStart(hwnd); });
                else if (evt == EVENT_SYSTEM_MOVESIZEEND && hwnd == dragHwnd) Physical(DragEnd);
            }
            catch (Exception ex) { App.Trace("zones: " + ex.Message); }
        }

        static void DragStart(IntPtr h)
        {
            dragHwnd = IntPtr.Zero; hasTarget = false;
            if (!App.Instance.S.ZonesEnabled || !CanSnap(h)) return;
            Native.GetCursorPos(out startCursor);
            // Dragging an edge or corner is a resize, not a move: leave it alone.
            IntPtr hit;
            IntPtr pos = new IntPtr((int)(((uint)(ushort)(short)startCursor.Y << 16) | (ushort)(short)startCursor.X));
            IntPtr ok = Native.SendMessageTimeout(h, WM_NCHITTEST, IntPtr.Zero, pos, 2 /* ABORTIFHUNG */, 40, out hit);
            int code = ok != IntPtr.Zero ? hit.ToInt32() : 0;
            if (code >= 10 && code <= 17) return;
            dragIsMove = code == HTCAPTION;
            dragHwnd = h;
            dragMoved = false;
            dragWasZoomed = IsZoomed(h);
            GetWindowRect(h, out startRect);
            dragMons = Monitors(); // the screens don't change during one drag
            timer.Start();
        }

        /// <summary>While a window is being dragged: show the zones of the monitor under the mouse and light up the one it's over.</summary>
        static void DragTick()
        {
            if (dragHwnd == IntPtr.Zero) { timer.Stop(); return; }
            if (!Native.IsWindow(dragHwnd)) { CancelDrag(); return; }
            POINT p; Native.GetCursorPos(out p);
            if (!dragMoved)
            {
                if (Math.Abs(p.X - startCursor.X) < 12 && Math.Abs(p.Y - startCursor.Y) < 12) return; // a click on the title bar isn't a drag
                dragMoved = true;
            }
            var s = App.Instance.S;
            bool shift = GetAsyncKeyState(VK_SHIFT) < 0;
            bool active = s.ZonesEnabled && (s.ZonesShiftOnly ? shift : !shift);
            if (active && !dragIsMove && !dragWasZoomed)
            {
                // No clear answer from the hit test: a window that changes size while dragged is being resized.
                R now; GetWindowRect(dragHwnd, out now);
                if (now.W != startRect.W || now.H != startRect.H) active = false;
            }
            if (!active) { hasTarget = false; ZoneOverlay.Hide(); return; }

            var mon = MonitorAt(dragMons ?? Monitors(), p.X, p.Y);
            if (mon == null) return;
            var rects = Rects(mon);
            int best = -1; long bestD = long.MaxValue;
            for (int i = 0; i < rects.Count; i++)
            {
                var z = rects[i];
                long dx = p.X < z.L ? z.L - p.X : p.X > z.R ? p.X - z.R : 0, dy = p.Y < z.T ? z.T - p.Y : p.Y > z.B ? p.Y - z.B : 0;
                long d = dx * dx + dy * dy;
                if (d < bestD) { bestD = d; best = i; }
            }
            if (best < 0) return;
            hasTarget = true; target = rects[best];
            ZoneOverlay.Show(rects, best);
        }

        static void CancelDrag()
        {
            timer.Stop();
            dragHwnd = IntPtr.Zero; hasTarget = false;
            ZoneOverlay.Hide();
        }

        static void DragEnd()
        {
            IntPtr h = dragHwnd;
            if (h == IntPtr.Zero) return;
            DragTick(); // where the mouse is right now
            bool snap = hasTarget, moved = dragMoved;
            ZRect t = target;
            CancelDrag();
            if (!moved || !Native.IsWindow(h)) return;
            if (snap)
            {
                if (!sizeBefore.ContainsKey(h) && !dragWasZoomed) sizeBefore[h] = new SIZE { cx = startRect.W, cy = startRect.H };
                Place(h, t);
                // Windows may still be finishing its own drop (it maximizes a window dropped at the top edge), and
                // some apps move themselves once more: look again shortly and put it back if it isn't in the zone.
                int checks = 0;
                var again = new DispatcherTimer(DispatcherPriority.Normal, App.Instance.Dispatcher) { Interval = TimeSpan.FromMilliseconds(120) };
                again.Tick += delegate
                {
                    if (++checks >= 2 || dragHwnd == h) again.Stop();
                    if (dragHwnd == h) return; // already being dragged again
                    Physical(delegate
                    {
                        if (!Native.IsWindow(h)) return;
                        R f = Frame(h);
                        if (IsZoomed(h) || Math.Abs(f.L - t.L) > 2 || Math.Abs(f.T - t.T) > 2 || Math.Abs(f.W - t.W) > 2 || Math.Abs(f.H - t.H) > 2) Place(h, t);
                    });
                };
                again.Start();
                return;
            }
            // Dropped outside the zones on purpose: give the window its old size back, under the mouse.
            SIZE old;
            if (sizeBefore.TryGetValue(h, out old))
            {
                sizeBefore.Remove(h);
                R wr; GetWindowRect(h, out wr);
                if (wr.W > 0 && (wr.W != old.cx || wr.H != old.cy) && !IsZoomed(h))
                {
                    POINT p; Native.GetCursorPos(out p);
                    int left = p.X - (int)((p.X - wr.L) * (double)old.cx / wr.W);
                    SetWindowPos(h, IntPtr.Zero, left, wr.T, old.cx, old.cy, SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
                }
            }
            Forget();
        }

        static void Forget()
        {
            foreach (var dead in sizeBefore.Keys.Where(k => !Native.IsWindow(k)).ToList()) sizeBefore.Remove(dead);
        }

        static ZoneMonitor MonitorAt(List<ZoneMonitor> mons, int x, int y)
        {
            foreach (var m in mons) if (x >= m.L && x < m.L + m.W && y >= m.T && y < m.T + m.H) return m;
            return mons.OrderBy(m => Math.Abs(m.L + m.W / 2 - x) + Math.Abs(m.T + m.H / 2 - y)).FirstOrDefault();
        }

        /// <summary>The window's visible edges (without the invisible resize borders).</summary>
        static R Frame(IntPtr h)
        {
            R wr, fr;
            GetWindowRect(h, out wr);
            if (DwmGetWindowAttribute(h, 9 /* EXTENDED_FRAME_BOUNDS */, out fr, 16) != 0) fr = wr;
            return fr;
        }

        /// <summary>Moves a window so its visible edges land exactly on the zone.</summary>
        static void Place(IntPtr h, ZRect t)
        {
            if (!Native.IsWindow(h) || Native.IsIconic(h)) return;
            if (IsZoomed(h)) Native.ShowWindow(h, SW_SHOWNOACTIVATE);
            for (int pass = 0; pass < 2; pass++) // twice: crossing to a monitor with another scale resizes the frame
            {
                R wr, fr;
                GetWindowRect(h, out wr);
                if (DwmGetWindowAttribute(h, 9, out fr, 16) != 0) fr = wr;
                int dl = fr.L - wr.L, dt = fr.T - wr.T, dr = wr.Rt - fr.Rt, db = wr.B - fr.B;
                if (!SetWindowPos(h, IntPtr.Zero, t.L - dl, t.T - dt, t.W + dl + dr, t.H + dt + db, SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER)) break;
            }
        }

        // ---------------------------------------------------------------- keyboard

        /// <summary>
        /// Win + arrow: moves the focused window to the next zone in that direction, across monitors.
        /// A window that isn't in a zone yet goes into the one it covers most.
        /// </summary>
        public static void MoveFocused(int dx, int dy)
        {
            if (!App.Instance.S.ZonesEnabled) return;
            Physical(delegate
            {
                IntPtr h = Native.GetForegroundWindow();
                if (!CanSnap(h)) return;
                bool zoomed = IsZoomed(h);
                R f = Frame(h);
                var all = new List<ZRect>();
                foreach (var m in Monitors()) all.AddRange(Rects(m));
                if (all.Count == 0) return;

                int cur = -1;
                if (!zoomed)
                    for (int i = 0; i < all.Count; i++)
                        if (Math.Abs(all[i].L - f.L) <= 12 && Math.Abs(all[i].T - f.T) <= 12 && Math.Abs(all[i].R - f.Rt) <= 12 && Math.Abs(all[i].B - f.B) <= 12) { cur = i; break; }

                int pick = -1;
                if (cur < 0)
                {
                    long bestArea = -1;
                    for (int i = 0; i < all.Count; i++)
                    {
                        long w = Math.Min(all[i].R, f.Rt) - Math.Max(all[i].L, f.L), hh = Math.Min(all[i].B, f.B) - Math.Max(all[i].T, f.T);
                        long area = w > 0 && hh > 0 ? w * hh : 0;
                        if (area > bestArea) { bestArea = area; pick = i; }
                    }
                }
                else
                {
                    var c = all[cur];
                    double cx = c.L + c.W / 2.0, cy = c.T + c.H / 2.0, best = double.MaxValue;
                    for (int i = 0; i < all.Count; i++)
                    {
                        if (i == cur) continue;
                        var z = all[i];
                        double along = dx != 0 ? (z.L + z.W / 2.0 - cx) * dx : (z.T + z.H / 2.0 - cy) * dy;
                        double across = dx != 0 ? Math.Abs(z.T + z.H / 2.0 - cy) : Math.Abs(z.L + z.W / 2.0 - cx);
                        if (along <= 1) continue;
                        // Prefer a zone that lines up with this one over a nearer one off to the side.
                        bool overlaps = dx != 0 ? z.T < c.B && z.B > c.T : z.L < c.R && z.R > c.L;
                        double score = along + across * 2 + (overlaps ? 0 : 100000);
                        if (score < best) { best = score; pick = i; }
                    }
                }
                if (pick < 0) return;
                if (!sizeBefore.ContainsKey(h) && !zoomed && cur < 0) sizeBefore[h] = new SIZE { cx = f.W, cy = f.H };
                Place(h, all[pick]);
                Forget();
            });
        }

        // ---------------------------------------------------------------- overlay

        /// <summary>
        /// Shows a monitor's zones while a window is dragged over it: one plain see-through window per zone.
        /// Plain layered windows are blended by the graphics card, so showing them and lighting one up costs
        /// next to nothing (one big transparent WPF sheet was redrawn in software and made dragging stutter).
        /// </summary>
        static class ZoneOverlay
        {
            [DllImport("user32.dll")] static extern bool SetLayeredWindowAttributes(IntPtr h, uint key, byte alpha, uint flags);
            [DllImport("gdi32.dll")] static extern IntPtr CreateSolidBrush(uint colorRef);
            [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);

            const string Cls = "MacBarZone";
            const byte Dim = 50, Lit = 150;
            const int WS_EX_LAYERED = 0x80000, WS_EX_TRANSPARENT = 0x20;
            static WndProcDelegate wndProc; // kept alive for the window class
            static bool registered;
            static readonly List<IntPtr> wins = new List<IntPtr>();
            static List<ZRect> shownRects;
            static int shown, lit = -1;

            static void Ensure(int n)
            {
                IntPtr inst = Native.GetModuleHandle(null);
                if (!registered)
                {
                    wndProc = delegate (IntPtr h, int msg, IntPtr w, IntPtr l) { return Native.DefWindowProc(h, msg, w, l); };
                    var wc = new WNDCLASSEX
                    {
                        cbSize = Marshal.SizeOf(typeof(WNDCLASSEX)), lpfnWndProc = wndProc, hInstance = inst,
                        hbrBackground = CreateSolidBrush(0x00FF840A), // the accent blue, as 0x00BBGGRR
                        lpszClassName = Cls,
                    };
                    Native.RegisterClassEx(ref wc);
                    registered = true;
                }
                while (wins.Count < n)
                {
                    // Click-through, never focused, not in Alt+Tab, above everything.
                    IntPtr h = Native.CreateWindowEx(WS_EX_LAYERED | WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST,
                        Cls, "", Native.WS_POPUP, 0, 0, 10, 10, IntPtr.Zero, IntPtr.Zero, inst, IntPtr.Zero);
                    if (h == IntPtr.Zero) break;
                    int round = 2; // rounded corners (Windows 11)
                    try { DwmSetWindowAttribute(h, 33, ref round, 4); } catch { }
                    wins.Add(h);
                }
            }

            public static void Show(List<ZRect> rects, int highlight)
            {
                if (!ReferenceEquals(rects, shownRects) || shown == 0)
                {
                    Ensure(rects.Count);
                    int n = Math.Min(rects.Count, wins.Count);
                    for (int i = 0; i < n; i++)
                    {
                        SetLayeredWindowAttributes(wins[i], 0, i == highlight ? Lit : Dim, 2 /* LWA_ALPHA */);
                        SetWindowPos(wins[i], Native.HWND_TOPMOST, rects[i].L, rects[i].T, rects[i].W, rects[i].H, SWP_NOACTIVATE | SWP_SHOWWINDOW);
                    }
                    for (int i = n; i < shown && i < wins.Count; i++) Native.ShowWindow(wins[i], Native.SW_HIDE);
                    shown = n; shownRects = rects; lit = highlight;
                    return;
                }
                if (highlight == lit) return;
                if (lit >= 0 && lit < shown) SetLayeredWindowAttributes(wins[lit], 0, Dim, 2);
                lit = highlight;
                if (lit >= 0 && lit < shown) SetLayeredWindowAttributes(wins[lit], 0, Lit, 2);
            }

            public static void Hide()
            {
                for (int i = 0; i < shown && i < wins.Count; i++) Native.ShowWindow(wins[i], Native.SW_HIDE);
                shown = 0; shownRects = null; lit = -1;
            }

            public static void Destroy()
            {
                foreach (var h in wins) Native.DestroyWindow(h);
                wins.Clear(); shown = 0; shownRects = null; lit = -1;
            }
        }
    }
}