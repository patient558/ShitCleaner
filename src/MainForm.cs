using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace ShitCleaner
{
    internal sealed class MainForm : Form
    {
        readonly bool elevated = Program.IsElevated();
        readonly DbListView lv = new DbListView();
        readonly Button btnScan, btnClean, btnNone, btnAdmin;
        readonly Label lblStatus = new Label(), lblTotal = new Label();
        readonly ProgressBar pb = new ProgressBar();
        readonly Throttle uiThrottle = new Throttle(50);
        readonly HoverTip hover;

        List<Finding> findings = new List<Finding>();
        bool busy, populating;

        static int S(int v) { return Theme.S(v); }

        public MainForm()
        {
            using (var g = CreateGraphics()) Theme.K = g.DpiX / 96f;

            Text = elevated ? "Shit Cleaner — администратор" : "Shit Cleaner";
            Font = new Font("Segoe UI", 9f);
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(S(1150), S(720));
            MinimumSize = new Size(S(800), S(500));
            BackColor = Color.White;
            Icon = AppIcon.Make();

            // header
            var header = new Panel { Dock = DockStyle.Top, Height = S(70), BackColor = Theme.HeaderBg };
            header.Controls.Add(new Label
            {
                Text = "Shit Cleaner", ForeColor = Color.White, AutoSize = true,
                Font = new Font("Segoe UI Semibold", 15f), Location = new Point(S(18), S(9))
            });
            header.Controls.Add(new Label
            {
                Text = "Кэш, временные файлы, шейдеры, глубокая очистка Windows и остатки программ. Ничего не сохраняет и не логирует.",
                ForeColor = Color.FromArgb(160, 166, 175), AutoSize = true, Location = new Point(S(20), S(44))
            });

            var tabs = new TabControl { Dock = DockStyle.Fill, Padding = new Point(S(14), S(5)) };
            var junkPage = new TabPage("Мусор") { BackColor = Color.White };
            var diskPage = new TabPage("Что занимает диск") { BackColor = Color.White };
            tabs.TabPages.Add(junkPage);
            diskPage.Controls.Add(new DiskView(elevated));

            var appsPage = new TabPage("Приложения") { BackColor = Color.White };
            appsPage.Controls.Add(new AppsView());
            tabs.TabPages.Add(appsPage);
            tabs.TabPages.Add(diskPage);

            // junk toolbar
            var bar = new FlowLayoutPanel
            {
                Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = Theme.BarBg, Padding = new Padding(S(12), S(9), S(12), S(9)), WrapContents = true
            };
            btnScan = Theme.Btn("Сканировать", Theme.Accent, Color.White, (s, e) => StartScan());
            btnClean = Theme.Btn("Очистить выбранное", Theme.Green, Color.White, (s, e) => StartClean());
            btnNone = Theme.Btn("Снять все отметки", Color.White, Color.Black, (s, e) => UncheckAll());
            btnAdmin = Theme.Btn("Запустить от администратора", Color.FromArgb(255, 244, 229), Theme.Orange, (s, e) => RestartAsAdmin());
            btnAdmin.FlatAppearance.BorderColor = Color.FromArgb(245, 200, 150);
            btnAdmin.Visible = !elevated;
            bar.Controls.AddRange(new Control[] { btnScan, btnClean, btnNone, btnAdmin });

            pb.Dock = DockStyle.Top;
            pb.Height = S(4);
            pb.Style = ProgressBarStyle.Marquee;
            pb.MarqueeAnimationSpeed = 25;
            pb.Visible = false;

            // junk list (nothing is pre-checked: the user decides)
            lv.Dock = DockStyle.Fill;
            lv.View = View.Details;
            lv.CheckBoxes = true;
            lv.FullRowSelect = true;
            lv.ShowGroups = true;
            lv.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            lv.BorderStyle = BorderStyle.None;
            lv.HideSelection = false;
            lv.Columns.Add("Что найдено", S(360));
            lv.Columns.Add("Размер", S(95), HorizontalAlignment.Right);
            lv.Columns.Add("Файлов", S(80), HorizontalAlignment.Right);
            lv.Columns.Add("Риск", S(95));
            lv.Columns.Add("Описание", S(480));
            lv.ItemCheck += OnItemCheck;
            lv.ItemChecked += (s, e) => { if (!populating) UpdateTotal(); };
            lv.DoubleClick += (s, e) => OpenSelected();
            lv.Resize += (s, e) => FitColumns();
            lv.ContextMenuStrip = BuildMenu();
            hover = new HoverTip(lv, TipOf);

            var bottom = new Panel { Dock = DockStyle.Bottom, Height = S(36), BackColor = Theme.BarBg, Padding = new Padding(S(14), 0, S(14), 0) };
            lblStatus.Dock = DockStyle.Fill;
            lblStatus.TextAlign = ContentAlignment.MiddleLeft;
            lblStatus.ForeColor = Theme.Muted;
            lblStatus.AutoEllipsis = true;
            lblTotal.Dock = DockStyle.Right;
            lblTotal.Width = S(360);
            lblTotal.TextAlign = ContentAlignment.MiddleRight;
            lblTotal.Font = new Font("Segoe UI Semibold", 10f);
            bottom.Controls.Add(lblStatus);
            bottom.Controls.Add(lblTotal);

            // dock order: last added docks first
            junkPage.Controls.Add(lv);
            junkPage.Controls.Add(bottom);
            junkPage.Controls.Add(pb);
            junkPage.Controls.Add(bar);

            Controls.Add(tabs);
            Controls.Add(header);

            tabs.SelectedIndexChanged += (s, e) => hover.Hide();
            Deactivate += (s, e) => hover.Hide();
            Shown += (s, e) => StartScan();
            UpdateTotal();
        }

        ContextMenuStrip BuildMenu()
        {
            var m = new ContextMenuStrip();
            m.Items.Add("Открыть в Проводнике", null, (s, e) => OpenSelected());
            m.Items.Add("Копировать пути", null, (s, e) => CopyPaths());
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("Отметить всю группу", null, (s, e) => CheckGroup(true));
            m.Items.Add("Снять отметки в группе", null, (s, e) => CheckGroup(false));
            m.Opening += (s, e) => { hover.Hide(); if (lv.SelectedItems.Count == 0) e.Cancel = true; };
            return m;
        }

        void FitColumns()
        {
            int used = 0;
            for (int i = 0; i < lv.Columns.Count - 1; i++) used += lv.Columns[i].Width;
            lv.Columns[lv.Columns.Count - 1].Width = Math.Max(S(160), lv.ClientSize.Width - used - S(4));
        }

        static string TipOf(ListViewItem it)
        {
            var f = it.Tag as Finding;
            if (f == null) return null;
            var lines = f.Targets.Take(12).Select(t => t.Display).ToList();
            if (f.Targets.Count > 12) lines.Add("… и ещё " + (f.Targets.Count - 12));
            return string.Join("\n", lines);
        }

        // ---------------- state ----------------

        bool IsBlocked(Finding f)
        {
            if (elevated) return false;
            return (f.Denied && f.Bytes == 0) || f.AdminToDelete;
        }

        string NoteOf(Finding f)
        {
            if (!elevated)
            {
                if (f.Denied && f.Bytes == 0) return "Нужны права администратора — нажмите «Запустить от администратора»";
                if (f.AdminToDelete) return f.Note + " · нужны права администратора";
                if (f.Denied) return f.Note + " · часть файлов видна только администратору";
            }
            return f.Note;
        }

        void Ui(Action a)
        {
            if (IsDisposed || Disposing) return;
            try { BeginInvoke(a); }
            catch (InvalidOperationException) { } // includes ObjectDisposedException
        }

        void SetBusy(bool b, string status)
        {
            busy = b;
            btnScan.Enabled = !b;
            btnNone.Enabled = !b;
            btnAdmin.Enabled = !b;
            lv.Enabled = !b;
            pb.Visible = b;
            if (b) hover.Hide();
            if (status != null) lblStatus.Text = status;
            UpdateTotal();
        }

        void UpdateTotal()
        {
            long bytes = 0; int n = 0; bool unknown = false;
            foreach (ListViewItem it in lv.CheckedItems)
            {
                var f = (Finding)it.Tag;
                bytes += f.Bytes;
                if (f.UnknownSize) unknown = true;
                n++;
            }
            lblTotal.Text = n == 0 ? "Ничего не выбрано"
                : "Выбрано: " + Fmt.Size(bytes) + (unknown ? "+" : "") + "  (" + Fmt.Plural(n, "пункт", "пункта", "пунктов") + ")";
            btnClean.Enabled = !busy && n > 0;
        }

        // ---------------- scan ----------------

        void StartScan()
        {
            if (busy) return;
            pb.Style = ProgressBarStyle.Marquee;
            SetBusy(true, "Сканирование…");
            var sw = Stopwatch.StartNew();
            bool adm = elevated;
            var th = new Thread(() =>
            {
                List<Finding> res = null;
                Exception err = null;
                try { res = Scanner.Run(adm, msg => { if (uiThrottle.Ok()) Ui(() => { if (busy) lblStatus.Text = msg; }); }); }
                catch (Exception ex) { err = ex; }
                Ui(() =>
                {
                    if (err != null)
                    {
                        SetBusy(false, "Ошибка сканирования: " + err.Message);
                        return;
                    }
                    findings = res;
                    Populate();
                    long total = findings.Sum(f => f.Bytes);
                    SetBusy(false, string.Format("Сканирование заняло {0:0.0} с · всего найдено {1} · отметьте то, что хотите удалить{2}",
                        sw.Elapsed.TotalSeconds, Fmt.Size(total),
                        elevated ? "" : " · без прав администратора часть системных пунктов недоступна"));
                });
            });
            th.IsBackground = true;
            th.Priority = ThreadPriority.BelowNormal;
            th.Start();
        }

        void Populate()
        {
            populating = true;
            hover.Hide();
            lv.BeginUpdate();
            try
            {
                lv.Items.Clear();
                lv.Groups.Clear();
                var visible = findings.Where(f => f.Bytes > 0 || f.UnknownSize || !elevated)
                                      .OrderBy(f => Groups.Index(f.Group))
                                      .ThenByDescending(f => f.Bytes).ToList();
                foreach (var g in visible.GroupBy(f => f.Group))
                {
                    long sum = g.Sum(f => f.Bytes);
                    var grp = new ListViewGroup(g.Key, g.Key + "   ·   " + Fmt.Size(sum));
                    lv.Groups.Add(grp);
                    foreach (var f in g)
                    {
                        bool blocked = IsBlocked(f);
                        var it = new ListViewItem(f.Name, grp) { Tag = f, Checked = false, UseItemStyleForSubItems = false };
                        it.SubItems.Add(f.UnknownSize ? "—" : f.Bytes == 0 && f.Denied ? "?" : Fmt.Size(f.Bytes));
                        it.SubItems.Add(f.Files > 0 ? f.Files.ToString("N0") : "");
                        var risk = it.SubItems.Add(f.Safe ? "Безопасно" : "Проверьте");
                        it.SubItems.Add(NoteOf(f));
                        Color fore = blocked ? Theme.Muted
                            : (f.Group == Groups.Leftovers || f.Group == Groups.Games) ? Theme.Orange
                            : SystemColors.WindowText;
                        foreach (ListViewItem.ListViewSubItem si in it.SubItems) si.ForeColor = fore;
                        risk.ForeColor = blocked ? Theme.Muted : f.Safe ? Theme.SafeText : Theme.Orange;
                        lv.Items.Add(it);
                    }
                }
            }
            finally
            {
                lv.EndUpdate();
                populating = false;
            }
            FitColumns();
            UpdateTotal();
        }

        void OnItemCheck(object sender, ItemCheckEventArgs e)
        {
            if (populating || e.NewValue != CheckState.Checked) return;
            var f = lv.Items[e.Index].Tag as Finding;
            if (f != null && IsBlocked(f)) e.NewValue = CheckState.Unchecked;
        }

        void UncheckAll()
        {
            populating = true;
            lv.BeginUpdate();
            foreach (ListViewItem it in lv.Items) it.Checked = false;
            lv.EndUpdate();
            populating = false;
            UpdateTotal();
        }

        void CheckGroup(bool on)
        {
            if (lv.SelectedItems.Count == 0) return;
            var grp = lv.SelectedItems[0].Group;
            populating = true;
            foreach (ListViewItem it in grp.Items)
                it.Checked = on && !IsBlocked((Finding)it.Tag);
            populating = false;
            UpdateTotal();
        }

        void OpenSelected()
        {
            if (lv.SelectedItems.Count == 0) return;
            var t = ((Finding)lv.SelectedItems[0].Tag).Targets[0];
            string path = t.Mode == CleanMode.RecycleBin ? "shell:RecycleBinFolder" : t.Path;
            if (t.Mode == CleanMode.Custom && !System.IO.Directory.Exists(path) && !System.IO.File.Exists(path)) return;
            try
            {
                if (System.IO.File.Exists(path)) Process.Start("explorer.exe", "/select,\"" + path + "\"");
                else Process.Start("explorer.exe", "\"" + path + "\"");
            }
            catch { }
        }

        void CopyPaths()
        {
            var lines = new List<string>();
            foreach (ListViewItem it in lv.SelectedItems)
                foreach (var t in ((Finding)it.Tag).Targets)
                {
                    if (t.Mode == CleanMode.FileList && t.FileList != null) lines.AddRange(t.FileList);
                    else lines.Add(t.Display);
                }
            if (lines.Count > 0) try { Clipboard.SetText(string.Join(Environment.NewLine, lines)); } catch { }
        }

        void RestartAsAdmin()
        {
            try
            {
                Process.Start(new ProcessStartInfo(Application.ExecutablePath) { UseShellExecute = true, Verb = "runas" });
                Close();
            }
            catch (Win32Exception) { } // user pressed "No" in UAC
        }

        // ---------------- clean ----------------

        void StartClean()
        {
            if (busy) return;
            hover.Hide();
            var sel = lv.CheckedItems.Cast<ListViewItem>().Select(i => (Finding)i.Tag).ToList();
            if (sel.Count == 0) return;

            long bytes = sel.Sum(f => f.Bytes);
            bool recycles = sel.Any(f => f.Targets.Any(t => t.Mode == CleanMode.Recycle));
            bool slow = sel.Any(f => f.UnknownSize || f.Targets.Any(t => t.Mode == CleanMode.ForceDir || t.Mode == CleanMode.Custom));
            var risky = sel.Where(f => !f.Safe).Select(f => f.Name).ToList();
            var running = RunningApps(sel);

            var msg = "Будет очищено " + Fmt.Plural(sel.Count, "пункт", "пункта", "пунктов") + ", примерно " + Fmt.Size(bytes) + ".\n\n" +
                      "• Кэш, временные и системные файлы удаляются сразу, без Корзины.\n";
            if (recycles) msg += "• Остатки программ и игр перемещаются в Корзину — их можно восстановить.\n";
            if (slow) msg += "• Среди выбранного есть системные операции (DISM, драйверы, Windows.old) — это может занять от нескольких минут до получаса.\n";
            if (risky.Count > 0)
                msg += "\nПункты с пометкой «Проверьте»:\n  " + string.Join("\n  ", risky.Take(8)) + (risky.Count > 8 ? "\n  …" : "") + "\n";
            if (running.Count > 0)
                msg += "\nСейчас запущены: " + string.Join(", ", running) + ".\nЛучше закрыть их — иначе часть их файлов будет занята и пропущена.\n";
            msg += "\nПродолжить?";
            if (MessageBox.Show(this, msg, "Очистка", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            int total = sel.Sum(f => f.Targets.Count);
            pb.Style = ProgressBarStyle.Continuous;
            pb.Maximum = Math.Max(1, total);
            pb.Value = 0;
            SetBusy(true, "Очистка…");

            var th = new Thread(() =>
            {
                CleanReport rep = null;
                try
                {
                    rep = Cleaner.Run(sel, (d, t, text) =>
                    {
                        if (uiThrottle.Ok() || d == t || text.StartsWith("Выполняется") || text.StartsWith("Удаление C"))
                            Ui(() => { pb.Value = Math.Min(pb.Maximum, d); lblStatus.Text = text; });
                    });
                }
                catch (Exception ex) { rep = new CleanReport(); Ui(() => MessageBox.Show(this, ex.Message, "Ошибка")); }
                Ui(() =>
                {
                    SetBusy(false, "Освобождено " + Fmt.Size(rep.Freed));
                    string text = "Освобождено: " + Fmt.Size(rep.Freed) + ".";
                    if (rep.Failed > 0)
                        text += "\n\nПропущено: " + Fmt.Plural(rep.Failed, "объект", "объекта", "объектов") +
                                " — заняты запущенными программами или защищены системой. Это нормально; часть освободится после перезагрузки.";
                    MessageBox.Show(this, text, "Готово", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    StartScan();
                });
            });
            th.IsBackground = true;
            th.SetApartmentState(ApartmentState.STA); // shell file operations
            th.Start();
        }

        static List<string> RunningApps(List<Finding> sel)
        {
            var res = new List<string>();
            foreach (var f in sel)
            {
                foreach (var p in f.Processes)
                {
                    Process[] ps = null;
                    try { ps = Process.GetProcessesByName(p); } catch { }
                    if (ps == null) continue;
                    bool any = ps.Length > 0;
                    foreach (var x in ps) x.Dispose();
                    if (any) { res.Add(f.Name); break; }
                }
            }
            return res;
        }
    }

    /// <summary>Window icon drawn at runtime (no resource files).</summary>
    internal static class AppIcon
    {
        public static Icon Make()
        {
            // the same multi-size icon that is embedded into the .exe (app.ico)
            try
            {
                using (var s = typeof(AppIcon).Assembly.GetManifestResourceStream("ShitCleaner.app.ico"))
                    if (s != null) return new Icon(s);
            }
            catch { }
            try
            {
                using (var bmp = new Bitmap(32, 32))
                {
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                        g.Clear(Color.Transparent);
                        using (var b = new SolidBrush(Color.FromArgb(22, 163, 74)))
                            g.FillEllipse(b, 1, 1, 30, 30);
                        using (var pen = new Pen(Color.White, 3f))
                        {
                            g.DrawLine(pen, 21, 6, 13, 18);
                            g.DrawLine(pen, 9, 17, 18, 24);
                        }
                        using (var b = new SolidBrush(Color.White))
                            g.FillPolygon(b, new[] { new Point(8, 18), new Point(17, 25), new Point(11, 28), new Point(5, 23) });
                    }
                    return Icon.FromHandle(bmp.GetHicon());
                }
            }
            catch { return null; }
        }
    }
}
