using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace MacBar
{
    /// <summary>
    /// Editor for window zones. Pick a monitor, start from a preset, then shape it: click a zone to split
    /// it, drag the line between two zones to resize them, right-click a zone to remove it.
    /// </summary>
    public class ZonesWindow : Window
    {
        List<ZoneMonitor> mons;
        ZoneMonitor sel;
        MonitorZones cur;

        readonly Canvas map = new Canvas { Height = 96 };
        readonly Grid previewHost = new Grid { Margin = new Thickness(24, 6, 24, 6) };
        readonly Canvas preview = new Canvas { Background = Brushes.Transparent, ClipToBounds = true };
        readonly TextBlock title = new TextBlock { FontSize = 15, FontWeight = FontWeights.SemiBold };

        ZNode dragNode;      // the split whose line is being dragged
        Rect dragRect;       // that split's area, as fractions of the preview
        bool pressed, dragged;
        Point pressAt;

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        static SolidColorBrush B(byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); return x; }
        static SolidColorBrush A(byte a, Color c) { var x = new SolidColorBrush(Color.FromArgb(a, c.R, c.G, c.B)); x.Freeze(); return x; }
        static Brush WindowBg { get { return Theme.Dark ? B(0x24, 0x24, 0x26) : B(0xF6, 0xF6, 0xF7); } }
        static Brush CardBg { get { return Theme.Dark ? B(0x31, 0x31, 0x34) : Brushes.White; } }
        static Brush CardLine { get { return Theme.Dark ? B(0x3C, 0x3C, 0x40) : B(0xE4, 0xE4, 0xE7); } }
        static Brush Sub { get { return Theme.FgAlpha(0x8C); } }

        public ZonesWindow()
        {
            Title = "Zones";
            Width = 980; Height = 760; MinWidth = 720; MinHeight = 520;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            FontFamily = Theme.Font; FontSize = 13;
            UseLayoutRounding = true;
            Background = WindowBg; Foreground = Theme.Fg;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
            SourceInitialized += delegate
            {
                try { int on = Theme.Dark ? 1 : 0; DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref on, 4); } catch { }
            };

            var root = new DockPanel();

            var top = new StackPanel { Margin = new Thickness(24, 18, 24, 0) };
            top.Children.Add(new TextBlock { Text = "Monitor", FontSize = 13.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 0, 0, 8) });
            top.Children.Add(new Border { Background = CardBg, BorderBrush = CardLine, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Padding = new Thickness(14), Child = map });
            DockPanel.SetDock(top, Dock.Top);
            root.Children.Add(top);

            var head = new DockPanel { Margin = new Thickness(26, 18, 24, 2) };
            var presets = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
            DockPanel.SetDock(presets, Dock.Right);
            // Any even grid: set the number of columns and rows, the layout follows at once.
            presets.Children.Add(Stepper("Columns", colsText, delegate (int d) { SetGrid(cols + d, rows); }));
            presets.Children.Add(Stepper("Rows", rowsText, delegate (int d) { SetGrid(cols, rows + d); }));
            presets.Children.Add(Preset("Wide middle", delegate { return Zones.Priority(); }));
            presets.Children.Add(Preset("One zone", delegate { return new ZNode(); }));
            head.Children.Add(presets);
            title.VerticalAlignment = VerticalAlignment.Center;
            head.Children.Add(title);
            DockPanel.SetDock(head, Dock.Top);
            root.Children.Add(head);

            var hint = new TextBlock
            {
                Text = "Click a zone to split it (hold Shift to split the other way). Drag the line between two zones to resize them. Right-click a zone to remove it.",
                Foreground = Sub, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(26, 4, 24, 18),
            };
            DockPanel.SetDock(hint, Dock.Bottom);
            root.Children.Add(hint);

            previewHost.Children.Add(preview);
            preview.HorizontalAlignment = HorizontalAlignment.Center; preview.VerticalAlignment = VerticalAlignment.Center;
            root.Children.Add(previewHost);
            Content = root;

            previewHost.SizeChanged += delegate { Draw(); };
            map.SizeChanged += delegate { DrawMap(); };
            preview.MouseLeftButtonDown += OnDown;
            preview.MouseMove += OnMove;
            preview.MouseLeftButtonUp += OnUp;
            preview.MouseRightButtonUp += OnRight;
            preview.LostMouseCapture += delegate { pressed = false; dragNode = null; };

            mons = Zones.Monitors();
            Select(mons.FirstOrDefault(m => m.Primary) ?? mons.FirstOrDefault());
        }

        void Select(ZoneMonitor m)
        {
            sel = m;
            cur = m != null ? Zones.For(m) : null;
            title.Text = m == null ? "" : m.W + " × " + m.H + (m.Primary ? "  ·  main display" : "");
            SyncCounts();
            DrawMap(); Draw();
        }

        Border Preset(string text, Func<ZNode> make)
        {
            Brush normal = Theme.FgAlpha(0x12), hover = Theme.FgAlpha(0x20);
            var b = new Border
            {
                Child = new TextBlock { Text = text, FontWeight = FontWeights.SemiBold, Foreground = Theme.Fg },
                Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(6, 0, 0, 6), CornerRadius = new CornerRadius(8), Background = normal, Cursor = Cursors.Hand,
            };
            b.MouseEnter += delegate { b.Background = hover; };
            b.MouseLeave += delegate { b.Background = normal; };
            b.MouseLeftButtonUp += delegate { if (cur == null) return; cur.Root = make(); Commit(); };
            return b;
        }

        void Commit() { Zones.Save(); SyncCounts(); Draw(); }

        // ---------------------------------------------------------------- columns and rows

        const int MaxCols = 8, MaxRows = 6;
        int cols = 1, rows = 1;
        readonly TextBlock colsText = new TextBlock(), rowsText = new TextBlock();

        void SetGrid(int c, int r)
        {
            if (cur == null) return;
            c = Math.Max(1, Math.Min(MaxCols, c)); r = Math.Max(1, Math.Min(MaxRows, r));
            if (c == cols && r == rows && IsEvenGrid()) return;
            cur.Root = Zones.Grid(c, r);
            Commit();
        }

        /// <summary>Shows how many columns and rows the current layout has (counted from where its zones start).</summary>
        void SyncCounts()
        {
            if (cur == null) return;
            var f = Zones.Fractions(cur.Root);
            cols = Math.Max(1, Math.Min(MaxCols, f.Select(z => Math.Round(z.X, 3)).Distinct().Count()));
            rows = Math.Max(1, Math.Min(MaxRows, f.Select(z => Math.Round(z.Y, 3)).Distinct().Count()));
            colsText.Text = cols.ToString(); rowsText.Text = rows.ToString();
        }

        /// <summary>True when the layout is exactly the even grid the two numbers describe (not a hand-shaped one).</summary>
        bool IsEvenGrid()
        {
            var f = Zones.Fractions(cur.Root);
            if (f.Count != cols * rows) return false;
            return f.All(z => Math.Abs(z.Width - 1.0 / cols) < 0.002 && Math.Abs(z.Height - 1.0 / rows) < 0.002);
        }

        /// <summary>A label with a number between a minus and a plus button.</summary>
        FrameworkElement Stepper(string label, TextBlock value, Action<int> step)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 0, 0, 6) };
            row.Children.Add(new TextBlock { Text = label, Foreground = Sub, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            var box = new StackPanel { Orientation = Orientation.Horizontal };
            box.Children.Add(StepButton("−", delegate { step(-1); }));
            value.Width = 26; value.TextAlignment = TextAlignment.Center; value.FontWeight = FontWeights.SemiBold; value.VerticalAlignment = VerticalAlignment.Center;
            box.Children.Add(value);
            box.Children.Add(StepButton("+", delegate { step(1); }));
            row.Children.Add(new Border { Child = box, CornerRadius = new CornerRadius(8), Background = Theme.FgAlpha(0x12), Padding = new Thickness(2) });
            return row;
        }

        Border StepButton(string glyph, Action click)
        {
            Brush hover = Theme.FgAlpha(0x22);
            var b = new Border
            {
                Child = new TextBlock { Text = glyph, FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = Theme.Fg, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, -2, 0, 0) },
                Width = 26, Height = 24, CornerRadius = new CornerRadius(6), Background = Brushes.Transparent, Cursor = Cursors.Hand,
            };
            b.MouseEnter += delegate { b.Background = hover; };
            b.MouseLeave += delegate { b.Background = Brushes.Transparent; };
            b.MouseLeftButtonUp += delegate (object o, MouseButtonEventArgs e) { e.Handled = true; click(); };
            return b;
        }

        // ---------------------------------------------------------------- monitor picker

        /// <summary>All monitors drawn to scale where they sit on the desk; click one to edit its zones.</summary>
        void DrawMap()
        {
            map.Children.Clear();
            if (mons == null || mons.Count == 0 || map.ActualWidth < 10) return;
            int l = mons.Min(m => m.L), t = mons.Min(m => m.T), r = mons.Max(m => m.L + m.W), b = mons.Max(m => m.T + m.H);
            double k = Math.Min(map.ActualWidth / Math.Max(1, r - l), map.ActualHeight / Math.Max(1, b - t));
            double ox = (map.ActualWidth - (r - l) * k) / 2, oy = (map.ActualHeight - (b - t) * k) / 2;
            foreach (var m in mons)
            {
                var mon = m;
                bool on = sel != null && mon.L == sel.L && mon.T == sel.T;
                var tile = new Border
                {
                    Width = Math.Max(8, mon.W * k - 4), Height = Math.Max(8, mon.H * k - 4), CornerRadius = new CornerRadius(5), Cursor = Cursors.Hand,
                    Background = on ? (Brush)A(0x40, Theme.Accent) : Theme.FgAlpha(0x10),
                    BorderBrush = on ? (Brush)A(0xFF, Theme.Accent) : Theme.FgAlpha(0x50), BorderThickness = new Thickness(on ? 2 : 1),
                    Child = new TextBlock { Text = mon.W + " × " + mon.H, FontSize = 11, Foreground = on ? Theme.Fg : Sub, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center },
                };
                tile.MouseLeftButtonUp += delegate { Select(mon); };
                Canvas.SetLeft(tile, ox + (mon.L - l) * k + 2); Canvas.SetTop(tile, oy + (mon.T - t) * k + 2);
                map.Children.Add(tile);
            }
        }

        // ---------------------------------------------------------------- layout preview

        void Draw()
        {
            preview.Children.Clear();
            if (sel == null || cur == null || previewHost.ActualWidth < 40 || previewHost.ActualHeight < 40) return;
            // The preview has the shape of the monitor's usable area.
            double k = Math.Min(previewHost.ActualWidth / sel.WW, previewHost.ActualHeight / sel.WH);
            preview.Width = Math.Floor(sel.WW * k); preview.Height = Math.Floor(sel.WH * k);
            double w = preview.Width, h = preview.Height;

            var back = new Border { Width = w, Height = h, CornerRadius = new CornerRadius(12), Background = Theme.FgAlpha(Theme.Dark ? (byte)0x0C : (byte)0x08) };
            preview.Children.Add(back);

            int n = 0;
            foreach (var f in Zones.Fractions(cur.Root))
            {
                n++;
                var text = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
                text.Children.Add(new TextBlock { Text = n.ToString(), FontSize = 26, FontWeight = FontWeights.SemiBold, Foreground = Theme.FgAlpha(0xB0), HorizontalAlignment = HorizontalAlignment.Center });
                if (f.Width * w > 90 && f.Height * h > 70)
                    text.Children.Add(new TextBlock { Text = Math.Round(f.Width * sel.WW) + " × " + Math.Round(f.Height * sel.WH), FontSize = 11.5, Foreground = Sub, HorizontalAlignment = HorizontalAlignment.Center });
                var zone = new Border
                {
                    Width = Math.Max(4, f.Width * w - 8), Height = Math.Max(4, f.Height * h - 8), CornerRadius = new CornerRadius(9),
                    Background = CardBg, BorderBrush = A(0xB0, Theme.Accent), BorderThickness = new Thickness(1.5), Child = text, IsHitTestVisible = false,
                };
                Canvas.SetLeft(zone, f.X * w + 4); Canvas.SetTop(zone, f.Y * h + 4);
                preview.Children.Add(zone);
            }
        }

        /// <summary>The split whose dividing line is under the point (in preview pixels), if any.</summary>
        ZNode SplitAt(Point p, out Rect area)
        {
            ZNode found = null; Rect foundRect = new Rect();
            double w = preview.Width, h = preview.Height;
            Zones.Walk(cur.Root, new Rect(0, 0, 1, 1), delegate (ZNode n, Rect r)
            {
                if (n.Leaf()) return;
                double k = Math.Max(0.05, Math.Min(0.95, n.Ratio));
                bool hit = n.Dir == "rows"
                    ? Math.Abs(p.Y - (r.Y + r.Height * k) * h) <= 6 && p.X >= r.X * w && p.X <= (r.X + r.Width) * w
                    : Math.Abs(p.X - (r.X + r.Width * k) * w) <= 6 && p.Y >= r.Y * h && p.Y <= (r.Y + r.Height) * h;
                if (hit) { found = n; foundRect = r; }   // the deepest match wins: it is the shortest line
            });
            area = foundRect;
            return found;
        }

        ZNode LeafAt(Point p, out Rect area)
        {
            ZNode found = null; Rect foundRect = new Rect();
            double fx = p.X / preview.Width, fy = p.Y / preview.Height;
            Zones.Walk(cur.Root, new Rect(0, 0, 1, 1), delegate (ZNode n, Rect r)
            {
                if (n.Leaf() && fx >= r.X && fx <= r.X + r.Width && fy >= r.Y && fy <= r.Y + r.Height) { found = n; foundRect = r; }
            });
            area = foundRect;
            return found;
        }

        void OnDown(object o, MouseButtonEventArgs e)
        {
            if (cur == null) return;
            pressAt = e.GetPosition(preview);
            pressed = true; dragged = false;
            dragNode = SplitAt(pressAt, out dragRect);
            preview.CaptureMouse();
        }

        void OnMove(object o, MouseEventArgs e)
        {
            if (cur == null) return;
            Point p = e.GetPosition(preview);
            if (!pressed)
            {
                Rect r; ZNode n = SplitAt(p, out r);
                preview.Cursor = n == null ? Cursors.Hand : n.Dir == "rows" ? Cursors.SizeNS : Cursors.SizeWE;
                return;
            }
            if (dragNode == null) return;
            if (!dragged && Math.Abs(p.X - pressAt.X) < 3 && Math.Abs(p.Y - pressAt.Y) < 3) return;
            dragged = true;
            double k = dragNode.Dir == "rows"
                ? (p.Y / preview.Height - dragRect.Y) / dragRect.Height
                : (p.X / preview.Width - dragRect.X) / dragRect.Width;
            // Settle on the common splits when close to one.
            foreach (double s in new[] { 0.25, 1.0 / 3, 0.5, 2.0 / 3, 0.75 }) if (Math.Abs(k - s) < 0.012) k = s;
            dragNode.Ratio = Math.Max(0.1, Math.Min(0.9, k));
            Draw();
        }

        void OnUp(object o, MouseButtonEventArgs e)
        {
            if (!pressed || cur == null) { preview.ReleaseMouseCapture(); return; }
            bool wasDrag = dragged, onLine = dragNode != null;
            pressed = false; dragNode = null;
            preview.ReleaseMouseCapture();
            if (wasDrag) { Commit(); return; }
            if (onLine) return;
            // A plain click splits the zone: across its longer side, or the other way with Shift.
            Rect r; ZNode leaf = LeafAt(e.GetPosition(preview), out r);
            if (leaf == null) return;
            bool wide = r.Width * sel.WW >= r.Height * sel.WH;
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) wide = !wide;
            if ((wide ? r.Width * sel.WW : r.Height * sel.WH) < 240) return; // too small to split again
            leaf.Dir = wide ? "cols" : "rows"; leaf.Ratio = 0.5; leaf.A = new ZNode(); leaf.B = new ZNode();
            Commit();
        }

        void OnRight(object o, MouseButtonEventArgs e)
        {
            if (cur == null) return;
            Rect r; ZNode leaf = LeafAt(e.GetPosition(preview), out r);
            if (leaf == null || leaf == cur.Root) return;
            // Removing a zone hands its space to its neighbour: the parent split becomes that neighbour.
            ZNode parent = null;
            Zones.Walk(cur.Root, new Rect(0, 0, 1, 1), delegate (ZNode n, Rect rr) { if (!n.Leaf() && (n.A == leaf || n.B == leaf)) parent = n; });
            if (parent == null) return;
            ZNode keep = parent.A == leaf ? parent.B : parent.A;
            parent.Dir = keep.Dir; parent.Ratio = keep.Ratio; parent.A = keep.A; parent.B = keep.B;
            Commit();
        }
    }
}
