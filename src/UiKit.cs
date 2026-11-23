using System;
using System.Drawing;
using System.Windows.Forms;

namespace ShitCleaner
{
    internal static class Theme
    {
        public static readonly Color HeaderBg = Color.FromArgb(22, 24, 29);
        public static readonly Color BarBg = Color.FromArgb(244, 245, 247);
        public static readonly Color Accent = Color.FromArgb(37, 99, 235);
        public static readonly Color Green = Color.FromArgb(22, 163, 74);
        public static readonly Color SafeText = Color.FromArgb(21, 128, 61);
        public static readonly Color Orange = Color.FromArgb(180, 83, 9);
        public static readonly Color Muted = Color.FromArgb(125, 130, 138);
        public static readonly Color Border = Color.FromArgb(208, 212, 218);
        public static readonly Color Bar = Color.FromArgb(96, 165, 250);

        public static float K = 1f; // DPI scale
        public static int S(int v) { return (int)Math.Round(v * K); }

        public static Button Btn(string text, Color bg, Color fg, EventHandler click)
        {
            var b = new Button
            {
                Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlatStyle = FlatStyle.Flat, BackColor = bg, ForeColor = fg, UseVisualStyleBackColor = false,
                Padding = new Padding(S(10), S(4), S(10), S(4)), Margin = new Padding(0, 0, S(8), 0),
                Cursor = Cursors.Hand
            };
            b.FlatAppearance.BorderColor = bg == Color.White ? Border : bg;
            b.FlatAppearance.BorderSize = 1;
            if (click != null) b.Click += click;
            return b;
        }
    }

    internal sealed class DbListView : ListView
    {
        public DbListView() { DoubleBuffered = true; }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { Native.SetWindowTheme(Handle, "Explorer", null); } catch { }
        }
    }

    /// <summary>
    /// Replacement for ListView's built-in item tooltips, which tend to get stuck on screen.
    /// Shows the tip only while the mouse is over an item and hides it on leave, click, wheel or key press.
    /// </summary>
    internal sealed class HoverTip
    {
        readonly ToolTip tip = new ToolTip { InitialDelay = 400, ReshowDelay = 100, ShowAlways = false, UseAnimation = false, UseFading = false };
        readonly ListView lv;
        readonly Func<ListViewItem, string> text;
        readonly Timer delay = new Timer { Interval = 450 };
        ListViewItem cur;
        Point last;

        public HoverTip(ListView lv, Func<ListViewItem, string> text)
        {
            this.lv = lv;
            this.text = text;
            lv.ShowItemToolTips = false;
            lv.MouseMove += OnMove;
            lv.MouseLeave += (s, e) => Hide();
            lv.MouseDown += (s, e) => Hide();
            lv.MouseWheel += (s, e) => Hide();
            lv.KeyDown += (s, e) => Hide();
            lv.Leave += (s, e) => Hide();
            lv.VisibleChanged += (s, e) => Hide();
            delay.Tick += (s, e) => Show();
        }

        void OnMove(object sender, MouseEventArgs e)
        {
            var it = lv.GetItemAt(e.X, e.Y);
            last = e.Location;
            if (it == cur) return;
            Hide();
            cur = it;
            if (it != null) delay.Start();
        }

        void Show()
        {
            delay.Stop();
            if (cur == null || !lv.IsHandleCreated) return;
            // the cursor must still be on the same item
            var p = lv.PointToClient(Cursor.Position);
            if (!lv.ClientRectangle.Contains(p) || lv.GetItemAt(p.X, p.Y) != cur) { Hide(); return; }
            string t = text(cur);
            if (!string.IsNullOrEmpty(t)) tip.Show(t, lv, last.X + Theme.S(14), last.Y + Theme.S(18), 10000);
        }

        public void Hide()
        {
            delay.Stop();
            cur = null;
            try { tip.Hide(lv); } catch { }
        }
    }
}
