using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace ShitCleaner
{
    /// <summary>"What takes space" tab: whole drive map with drill-down, hidden and system folders included.</summary>
    internal sealed class DiskView : UserControl
    {
        sealed class Row
        {
            public DNode Node;     // null for the "other files" row
            public long Bytes;
            public double Share;
        }

        readonly ComboBox cbDrive = new ComboBox();
        readonly Button btnScan, btnUp, btnBig;
        readonly Label lblPath = new Label(), lblInfo = new Label();
        readonly DbListView lv = new DbListView();
        readonly ProgressBar pb = new ProgressBar();
        readonly System.Windows.Forms.Timer tick = new System.Windows.Forms.Timer { Interval = 200 };
        readonly bool elevated;

        DiskMap map;          // the running or finished scan
        DNode root, cur;
        bool bigMode, busy;
        Stopwatch sw;

        public DiskView(bool elevated)
        {
            this.elevated = elevated;
            Dock = DockStyle.Fill;
            BackColor = Color.White;

            var bar = new FlowLayoutPanel
            {
                Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = Theme.BarBg, Padding = new Padding(Theme.S(12), Theme.S(9), Theme.S(12), Theme.S(9)), WrapContents = true
            };
            cbDrive.DropDownStyle = ComboBoxStyle.DropDownList;
            cbDrive.Width = Theme.S(230);
            cbDrive.Margin = new Padding(0, Theme.S(4), Theme.S(8), 0);
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
                    cbDrive.Items.Add(new DriveItem(d));
                }
                catch { }
            }
            string sys = Path.GetPathRoot(P.Win);
            for (int i = 0; i < cbDrive.Items.Count; i++)
                if (string.Equals(((DriveItem)cbDrive.Items[i]).Root, sys, StringComparison.OrdinalIgnoreCase)) cbDrive.SelectedIndex = i;
            if (cbDrive.SelectedIndex < 0 && cbDrive.Items.Count > 0) cbDrive.SelectedIndex = 0;

            btnScan = Theme.Btn("Анализировать диск", Theme.Accent, Color.White, (s, e) => StartScan());
            btnUp = Theme.Btn("↑ Вверх", Color.White, Color.Black, (s, e) => GoUp());
            btnBig = Theme.Btn("Самые большие файлы", Color.White, Color.Black, (s, e) => ToggleBig());
            btnUp.Enabled = btnBig.Enabled = false;
            bar.Controls.AddRange(new Control[] { cbDrive, btnScan, btnUp, btnBig });

            lblPath.Dock = DockStyle.Top;
            lblPath.Height = Theme.S(30);
            lblPath.Padding = new Padding(Theme.S(14), 0, Theme.S(14), 0);
            lblPath.TextAlign = ContentAlignment.MiddleLeft;
            lblPath.Font = new Font("Segoe UI Semibold", 10f);
            lblPath.AutoEllipsis = true;
            lblPath.Text = "Выберите диск и нажмите «Анализировать диск». Учитываются все папки, включая скрытые и системные.";

            pb.Dock = DockStyle.Top;
            pb.Height = Theme.S(4);
            pb.Style = ProgressBarStyle.Marquee;
            pb.MarqueeAnimationSpeed = 25;
            pb.Visible = false;

            lv.Dock = DockStyle.Fill;
            lv.View = View.Details;
            lv.FullRowSelect = true;
            lv.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            lv.BorderStyle = BorderStyle.None;
            lv.HideSelection = false;
            lv.MultiSelect = false;
            lv.Columns.Add("Имя", Theme.S(380));
            lv.Columns.Add("Размер", Theme.S(95), HorizontalAlignment.Right);
            lv.Columns.Add("Доля", Theme.S(150));
            lv.Columns.Add("Файлов", Theme.S(85), HorizontalAlignment.Right);
            lv.Columns.Add("Изменено", Theme.S(95));
            lv.Columns.Add("Примечание", Theme.S(300));
            lv.OwnerDraw = true;
            lv.DrawColumnHeader += (s, e) => e.DrawDefault = true;
            lv.DrawItem += (s, e) => { };
            lv.DrawSubItem += DrawSubItem;
            lv.DoubleClick += (s, e) => OpenRow();
            lv.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) OpenRow();
                else if (e.KeyCode == Keys.Back) GoUp();
            };
            lv.Resize += (s, e) => FitColumns();
            lv.ContextMenuStrip = BuildMenu();
            new HoverTip(lv, it =>
            {
                var r = it.Tag as Row;
                return r == null || r.Node == null ? null : r.Node.FullPath;
            });

            var bottom = new Panel { Dock = DockStyle.Bottom, Height = Theme.S(36), BackColor = Theme.BarBg, Padding = new Padding(Theme.S(14), 0, Theme.S(14), 0) };
            lblInfo.Dock = DockStyle.Fill;
            lblInfo.TextAlign = ContentAlignment.MiddleLeft;
            lblInfo.ForeColor = Theme.Muted;
            lblInfo.AutoEllipsis = true;
            lblInfo.Text = elevated ? "" : "Без прав администратора часть системных папок недоступна, их размер не будет учтён";
            bottom.Controls.Add(lblInfo);

            Controls.Add(lv);
            Controls.Add(bottom);
            Controls.Add(pb);
            Controls.Add(lblPath);
            Controls.Add(bar);

            tick.Tick += (s, e) =>
            {
                if (map != null && busy)
                    lblInfo.Text = string.Format("Сканирование… {0}, {1} файлов, {2:0} с",
                        Fmt.Size(Interlocked.Read(ref map.ScannedBytes)), Interlocked.Read(ref map.ScannedFiles).ToString("N0"), sw.Elapsed.TotalSeconds);
            };
        }

        sealed class DriveItem
        {
            public readonly string Root, Text;
            public DriveItem(DriveInfo d)
            {
                Root = d.RootDirectory.FullName;
                string label = "";
                try { label = d.VolumeLabel; } catch { }
                Text = Root.TrimEnd('\\') + (label.Length > 0 ? " " + label : "") + " — свободно " + Fmt.Size(d.AvailableFreeSpace) + " из " + Fmt.Size(d.TotalSize);
            }
            public override string ToString() { return Text; }
        }

        ContextMenuStrip BuildMenu()
        {
            var m = new ContextMenuStrip();
            m.Items.Add("Открыть", null, (s, e) => OpenRow());
            m.Items.Add("Показать в Проводнике", null, (s, e) => ShowInExplorer());
            m.Items.Add("Копировать путь", null, (s, e) =>
            {
                var r = Selected();
                if (r != null && r.Node != null) try { Clipboard.SetText(r.Node.FullPath); } catch { }
            });
            m.Opening += (s, e) => { var r = Selected(); if (r == null || r.Node == null) e.Cancel = true; };
            return m;
        }

        Row Selected()
        {
            return lv.SelectedItems.Count == 0 ? null : lv.SelectedItems[0].Tag as Row;
        }

        void FitColumns()
        {
            int used = 0;
            for (int i = 0; i < lv.Columns.Count - 1; i++) used += lv.Columns[i].Width;
            lv.Columns[lv.Columns.Count - 1].Width = Math.Max(Theme.S(150), lv.ClientSize.Width - used - Theme.S(4));
        }

        // ---------------- scanning ----------------

        void StartScan()
        {
            if (busy || cbDrive.SelectedItem == null) return;
            string rootPath = ((DriveItem)cbDrive.SelectedItem).Root;
            busy = true;
            btnScan.Enabled = btnUp.Enabled = btnBig.Enabled = cbDrive.Enabled = false;
            pb.Visible = true;
            lv.Items.Clear();
            lblPath.Text = "Сканирование " + rootPath + "…";
            map = new DiskMap();
            sw = Stopwatch.StartNew();
            tick.Start();
            var m = map;
            var th = new Thread(() =>
            {
                DNode r = null;
                try { r = m.Build(rootPath); } catch { }
                Ui(() =>
                {
                    tick.Stop();
                    busy = false;
                    pb.Visible = false;
                    btnScan.Enabled = cbDrive.Enabled = true;
                    if (r == null) { lblInfo.Text = "Не удалось просканировать диск"; return; }
                    root = r;
                    bigMode = false;
                    btnBig.Enabled = true;
                    Show(root);
                    string info = string.Format("Готово за {0:0.0} с · {1} в {2} файлах", sw.Elapsed.TotalSeconds, Fmt.Size(root.Bytes), root.Files.ToString("N0"));
                    if (root.DeniedInside > 0)
                        info += " · недоступно папок: " + root.DeniedInside + (elevated ? " (защищены системой)" : " — запустите от администратора");
                    info += " · WinSxS и часть системных файлов считаются с жёсткими ссылками, их реальный размер меньше";
                    lblInfo.Text = info;
                });
            });
            th.IsBackground = true;
            th.Priority = ThreadPriority.BelowNormal;
            th.Start();
        }

        void Ui(Action a)
        {
            if (IsDisposed) return;
            try { BeginInvoke(a); } catch (InvalidOperationException) { }
        }

        // ---------------- navigation ----------------

        void Show(DNode node)
        {
            cur = node;
            bigMode = false;
            btnBig.Text = "Самые большие файлы";
            btnUp.Enabled = node.Parent != null;
            lblPath.Text = node.FullPath + "   ·   " + Fmt.Size(node.Bytes);

            var rows = new List<Row>();
            long kids = 0;
            if (node.Kids != null)
                foreach (var k in node.Kids)
                {
                    rows.Add(new Row { Node = k, Bytes = k.Bytes });
                    kids += k.Bytes;
                }
            long rest = node.Bytes - kids;
            if (rest > 0) rows.Add(new Row { Bytes = rest });
            rows = rows.OrderByDescending(r => r.Bytes).ToList();
            foreach (var r in rows) r.Share = node.Bytes > 0 ? (double)r.Bytes / node.Bytes : 0;
            Fill(rows, false);
        }

        void ToggleBig()
        {
            if (root == null) return;
            if (bigMode) { Show(cur ?? root); return; }
            bigMode = true;
            btnBig.Text = "← К папкам";
            btnUp.Enabled = false;
            var files = map.BigFiles.OrderByDescending(f => f.Bytes).Take(500).ToList();
            lblPath.Text = "Самые большие файлы на " + root.FullPath + " (от 50 МБ)";
            long max = files.Count > 0 ? files[0].Bytes : 1;
            Fill(files.Select(f => new Row { Node = f, Bytes = f.Bytes, Share = root.Bytes > 0 ? (double)f.Bytes / root.Bytes : 0 }).ToList(), true);
        }

        void Fill(List<Row> rows, bool fullNames)
        {
            lv.BeginUpdate();
            lv.Items.Clear();
            foreach (var r in rows)
            {
                var n = r.Node;
                string name = n == null ? "[файлы в этой папке и мелкие папки]" : fullNames ? n.FullPath : n.Name;
                var it = new ListViewItem(name) { Tag = r };
                it.SubItems.Add(Fmt.Size(r.Bytes));
                it.SubItems.Add("");
                it.SubItems.Add(n == null ? "" : n.Files.ToString("N0"));
                it.SubItems.Add(n == null || n.WriteFt <= 0 ? "" : DateTime.FromFileTimeUtc(n.WriteFt).ToLocalTime().ToString("dd.MM.yyyy"));
                it.SubItems.Add(n == null ? "" : NoteOf(n));
                if (n == null) it.ForeColor = Theme.Muted;
                else if (n.IsFile) it.ForeColor = Color.FromArgb(60, 64, 72);
                else if (n.Denied) it.ForeColor = Theme.Orange;
                lv.Items.Add(it);
            }
            lv.EndUpdate();
            FitColumns();
        }

        static string NoteOf(DNode n)
        {
            var parts = new List<string>();
            if (!n.IsFile) parts.Add("папка");
            if (n.Hidden) parts.Add("скрытая");
            if (n.IsSystem) parts.Add("системная");
            if (n.Denied) parts.Add("нет доступа");
            else if (n.DeniedInside > 0) parts.Add("недоступно внутри: " + n.DeniedInside);
            string known = Known(n);
            if (known != null) parts.Add(known);
            return string.Join(" · ", parts);
        }

        /// <summary>Plain-language hints for well-known big items.</summary>
        static string Known(DNode n)
        {
            switch (n.Name.ToLowerInvariant())
            {
                case "pagefile.sys": return "файл подкачки (нужен системе)";
                case "hiberfil.sys": return "гибернация — можно отключить во вкладке «Мусор»";
                case "swapfile.sys": return "файл подкачки приложений Store";
                case "winsxs": return "хранилище компонентов — чистится через DISM во вкладке «Мусор»";
                case "windows.old": return "старая Windows — можно удалить во вкладке «Мусор»";
                case "system volume information": return "точки восстановления";
                case "$recycle.bin": return "корзины всех пользователей";
                case "installer": return n.Parent != null && n.Parent.Name.Equals("Windows", StringComparison.OrdinalIgnoreCase) ? "кэш установщиков; брошенные — во вкладке «Мусор»" : null;
                case "driverstore": return "драйверы; старые версии — во вкладке «Мусор»";
                case "softwaredistribution": return "Центр обновления";
                default: return null;
            }
        }

        void OpenRow()
        {
            var r = Selected();
            if (r == null || r.Node == null) return;
            if (r.Node.IsFile) { ShowInExplorer(); return; }
            if (bigMode) return;
            if (r.Node.Kids == null) { ShowInExplorer(); return; }
            Show(r.Node);
        }

        void GoUp()
        {
            if (bigMode || cur == null || cur.Parent == null) return;
            var from = cur;
            Show(cur.Parent);
            foreach (ListViewItem it in lv.Items)
                if (((Row)it.Tag).Node == from) { it.Selected = true; it.Focused = true; it.EnsureVisible(); break; }
        }

        void ShowInExplorer()
        {
            var r = Selected();
            if (r == null || r.Node == null) return;
            try { Process.Start("explorer.exe", "/select,\"" + r.Node.FullPath + "\""); } catch { }
        }

        // ---------------- share bar ----------------

        void DrawSubItem(object sender, DrawListViewSubItemEventArgs e)
        {
            if (e.ColumnIndex != 2) { e.DrawDefault = true; return; }
            var r = e.Item.Tag as Row;
            var rc = e.Bounds;
            bool sel = e.Item.Selected;
            using (var bg = new SolidBrush(sel ? Color.FromArgb(204, 232, 255) : lv.BackColor))
                e.Graphics.FillRectangle(bg, rc);
            if (r == null) return;
            int pad = Theme.S(4);
            var track = new Rectangle(rc.X + pad, rc.Y + pad + 1, Math.Max(0, rc.Width - pad * 2 - Theme.S(48)), Math.Max(2, rc.Height - pad * 2 - 2));
            using (var tb = new SolidBrush(Color.FromArgb(232, 236, 241))) e.Graphics.FillRectangle(tb, track);
            int w = (int)Math.Round(track.Width * Math.Min(1.0, r.Share));
            if (w > 0) using (var fb = new SolidBrush(r.Node == null ? Theme.Border : Theme.Bar)) e.Graphics.FillRectangle(fb, new Rectangle(track.X, track.Y, w, track.Height));
            var textRc = new Rectangle(track.Right + pad, rc.Y, rc.Right - track.Right - pad, rc.Height);
            TextRenderer.DrawText(e.Graphics, (r.Share * 100).ToString("0.0") + " %", lv.Font, textRc, Theme.Muted,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }
    }
}
