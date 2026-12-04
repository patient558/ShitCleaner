using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ShitCleaner
{
    internal sealed class AppsView : UserControl
    {
        readonly DbListView list = new DbListView { Dock = DockStyle.Fill, View = View.Details,
            FullRowSelect = true, MultiSelect = false, HideSelection = false };
        readonly TextBox filter = new TextBox { Width = Theme.S(210) };
        readonly Label status = new Label { Dock = DockStyle.Bottom, Height = Theme.S(28), AutoEllipsis = true };
        readonly Button reload, uninstall, portable;
        readonly ImageList icons;
        readonly List<Bitmap> iconBitmaps = new List<Bitmap>();
        readonly Dictionary<InstalledApp, ListViewItem> rows = new Dictionary<InstalledApp, ListViewItem>();
        CancellationTokenSource metadataWork;
        List<InstalledApp> apps = new List<InstalledApp>();
        bool busy, loaded, storeAvailable;

        public AppsView()
        {
            Dock = DockStyle.Fill;
            int iconSize = Math.Min(256, Theme.S(20));
            icons = new ImageList { ImageSize = new Size(iconSize, iconSize), ColorDepth = ColorDepth.Depth32Bit };
            icons.Images.Add(SystemIcons.Application);
            list.SmallImageList = icons;
            list.Columns.Add("Приложение", Theme.S(325));
            list.Columns.Add("Размер", Theme.S(95));
            list.Columns.Add("Издатель", Theme.S(220));
            list.Columns.Add("Версия", Theme.S(125));
            list.Columns.Add("Тип", Theme.S(130));
            var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, BackColor = Theme.BarBg,
                Padding = new Padding(Theme.S(10)) };
            reload = Theme.Btn("Обновить список", Color.White, Color.Black, (s, e) => RefreshApps());
            uninstall = Theme.Btn("Удалить приложение…", Theme.Accent, Color.White, (s, e) => UninstallSelected());
            portable = Theme.Btn("Удалить portable…", Color.White, Color.Black, (s, e) => PickPortable());
            bar.Controls.AddRange(new Control[] { new Label { Text = "Поиск", AutoSize = true,
                Margin = new Padding(0, Theme.S(6), Theme.S(6), 0) }, filter, reload, uninstall, portable });
            Controls.Add(list);
            Controls.Add(status);
            Controls.Add(bar);
            filter.TextChanged += (s, e) => Populate();
            list.SelectedIndexChanged += (s, e) => UpdateButtons();
            VisibleChanged += (s, e) => { if (Visible && !loaded && !busy) RefreshApps(); };
            UpdateButtons();
        }

        InstalledApp Selected { get { return list.SelectedItems.Count == 0 ? null : (InstalledApp)list.SelectedItems[0].Tag; } }

        void UpdateButtons()
        {
            var app = Selected;
            reload.Enabled = portable.Enabled = !busy;
            uninstall.Enabled = !busy && app != null && app.CanUninstall;
        }

        void Populate()
        {
            string query = filter.Text.Trim();
            list.BeginUpdate();
            list.Items.Clear();
            rows.Clear();
            foreach (var app in apps)
            {
                if (app.Name.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) < 0 &&
                    (app.Publisher ?? "").IndexOf(query, StringComparison.CurrentCultureIgnoreCase) < 0) continue;
                var row = new ListViewItem(new[] { app.Name, app.SizeText, app.Publisher ?? "", app.Version ?? "", app.Type },
                    app.ImageIndex) { Tag = app };
                list.Items.Add(row);
                rows.Add(app, row);
            }
            list.EndUpdate();
            if (!busy) Summary();
            UpdateButtons();
        }

        void Summary()
        {
            status.Text = "Приложений: " + list.Items.Count +
                (storeAvailable ? "" : " • список Microsoft Store недоступен") +
                (Selected != null && !Selected.CanUninstall ? " • команда удаления недоступна" : "");
        }

        async void RefreshApps()
        {
            busy = true;
            UpdateButtons();
            status.Text = "Читаю список установленных приложений…";
            try
            {
                var inventory = await Task.Run(() =>
                {
                    bool store;
                    return Tuple.Create(AppInventory.List(out store), store);
                });
                if (IsDisposed) return;
                if (metadataWork != null) metadataWork.Cancel();
                ResetIcons();
                apps = inventory.Item1;
                storeAvailable = inventory.Item2;
                loaded = true;
                Populate();
                LoadMetadata(apps);
            }
            catch (Exception ex) { if (!IsDisposed) MessageBox.Show(this, ex.Message, "Список приложений"); }
            finally
            {
                busy = false;
                if (!IsDisposed) { Summary(); UpdateButtons(); }
            }
        }

        void ResetIcons()
        {
            list.Items.Clear();
            icons.Images.Clear();
            foreach (var bitmap in iconBitmaps) bitmap.Dispose();
            iconBitmaps.Clear();
            icons.Images.Add(SystemIcons.Application);
        }

        async void LoadMetadata(List<InstalledApp> inventory)
        {
            var work = new CancellationTokenSource();
            metadataWork = work;
            var token = work.Token;
            int pixels = icons.ImageSize.Width;
            IProgress<Tuple<InstalledApp, Bitmap>> iconProgress = new Progress<Tuple<InstalledApp, Bitmap>>(item =>
            {
                if (IsDisposed || token.IsCancellationRequested || apps != inventory)
                {
                    item.Item2.Dispose();
                    return;
                }
                icons.Images.Add(item.Item2);
                iconBitmaps.Add(item.Item2);
                item.Item1.ImageIndex = icons.Images.Count - 1;
                ListViewItem row;
                if (rows.TryGetValue(item.Item1, out row)) row.ImageIndex = item.Item1.ImageIndex;
            });
            IProgress<Tuple<InstalledApp, string>> sizeProgress = new Progress<Tuple<InstalledApp, string>>(item =>
            {
                if (IsDisposed || token.IsCancellationRequested || apps != inventory) return;
                item.Item1.SizeText = item.Item2;
                ListViewItem row;
                if (rows.TryGetValue(item.Item1, out row)) row.SubItems[1].Text = item.Item2;
            });

            try
            {
                var images = Task.Run(() =>
                {
                    foreach (var app in inventory)
                    {
                        token.ThrowIfCancellationRequested();
                        var bitmap = AppMetadata.LoadIcon(app, pixels);
                        if (bitmap != null) iconProgress.Report(Tuple.Create(app, bitmap));
                    }
                }, token);
                var sizes = Task.Run(() =>
                {
                    var locations = AppMetadata.InstallFolders(inventory);
                    var shared = new HashSet<string>(locations.Values.Where(p => p != null)
                        .GroupBy(p => p, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1)
                        .Select(g => g.Key), StringComparer.OrdinalIgnoreCase);
                    foreach (var app in inventory)
                    {
                        token.ThrowIfCancellationRequested();
                        string folder = locations[app];
                        sizeProgress.Report(Tuple.Create(app, AppMetadata.LoadSize(app, shared.Contains(folder) ? null : folder, token)));
                    }
                }, token);
                await Task.WhenAll(images, sizes);
            }
            catch (OperationCanceledException) { }
            catch (Exception)
            {
                if (!IsDisposed && !token.IsCancellationRequested)
                    foreach (var app in inventory.Where(app => app.SizeText == "…"))
                        sizeProgress.Report(Tuple.Create(app, AppMetadata.LoadSize(app, null, token)));
            }
            finally
            {
                if (metadataWork == work) metadataWork = null;
                work.Dispose();
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (metadataWork != null) metadataWork.Cancel();
                list.SmallImageList = null;
                icons.Dispose();
                foreach (var bitmap in iconBitmaps) bitmap.Dispose();
            }
            base.Dispose(disposing);
        }

        async void UninstallSelected()
        {
            var app = Selected;
            if (app == null || !app.CanUninstall) return;
            string command = app.Package == null ? app.Exe + " " + app.Arguments : app.Package;
            if (MessageBox.Show(this, "Запустить удаление «" + app.Name + "»?\n\n" + command,
                "Удаление приложения", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2)
                != DialogResult.Yes) return;

            busy = true;
            UpdateButtons();
            status.Text = "Ожидаю завершения удаления «" + app.Name + "»…";
            try
            {
                int code = await Task.Run(() => app.Uninstall());
                if (IsDisposed) return;
                bool success = code == 0 || (app.Msi && (code == 1641 || code == 3010));
                if (code == 0) status.Text = "Проверяю, завершилось ли удаление «" + app.Name + "»…";
                bool removed = code == 0 && await Task.Run(() => app.WaitForRegistrationRemoval());
                if (IsDisposed) return;
                if (removed) OfferScan(app);
                else
                {
                    string message = !success ? "Деинсталлятор завершился с кодом " + code + "." :
                        code == 0 ? "Деинсталлятор сообщил об успехе, но запись приложения осталась в Windows. Удаление пока не подтверждено." :
                        "Для завершения удаления Windows требуется перезагрузка.";
                    MessageBox.Show(this, message, "Удаление приложения");
                }
            }
            catch (Exception ex) { if (!IsDisposed) MessageBox.Show(this, ex.Message, "Удаление приложения"); }
            finally
            {
                busy = false;
                if (!IsDisposed) RefreshApps();
            }
        }

        void PickPortable()
        {
            using (var picker = new OpenFileDialog { Filter = "Приложения (*.exe)|*.exe", CheckFileExists = true })
            {
                if (picker.ShowDialog(this) != DialogResult.OK) return;
                if (!AppResidues.IsLocalPath(picker.FileName))
                {
                    MessageBox.Show(this, "Выберите EXE на локальном диске.", "Portable-приложение");
                    return;
                }

                if (MessageBox.Show(this, "Переместить portable-приложение в Корзину?\n\n" + picker.FileName,
                    "Удаление приложения", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2)
                    != DialogResult.Yes) return;
                if (!AppResidues.PlainPath(picker.FileName) || !Native.Recycle(picker.FileName) || File.Exists(picker.FileName))
                {
                    MessageBox.Show(this, "Перемещение EXE в Корзину не подтверждено.", "Удаление приложения");
                    return;
                }
                OfferScan(new InstalledApp { Name = Path.GetFileNameWithoutExtension(picker.FileName), Portable = picker.FileName });
            }
        }

        void OfferScan(InstalledApp app)
        {
            if (MessageBox.Show(this, "Удаление завершено. Запустить поиск остатков на дисках и в реестре?",
                "Поиск остатков", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            using (var dialog = new AppScanDialog(app, apps, FindForm().Font))
                dialog.ShowDialog(this);
        }
    }

    internal sealed class AppScanDialog : Form
    {
        readonly InstalledApp app;
        readonly AppResidues scanner;
        readonly CancellationTokenSource cancellation = new CancellationTokenSource();
        readonly DbListView list = new DbListView { Dock = DockStyle.Fill, View = View.Details,
            FullRowSelect = true, CheckBoxes = true, HideSelection = false };
        readonly DbListView readOnlyList = new DbListView { Dock = DockStyle.Fill, View = View.Details,
            FullRowSelect = true, HideSelection = false };
        readonly TabControl resultsTabs = new TabControl { Dock = DockStyle.Fill };
        readonly TabPage selectablePage = new TabPage("Доступно для удаления");
        readonly TabPage readOnlyPage = new TabPage("Только просмотр");
        readonly Label status = new Label { Dock = DockStyle.Bottom, Height = Theme.S(42), AutoEllipsis = true };
        readonly Button remove, selectAll, cancel, copy;
        bool busy, closeAfterWork, settingChecks;

        public AppScanDialog(InstalledApp app, List<InstalledApp> installed, Font font)
        {
            this.app = app;
            scanner = new AppResidues(app, installed);
            Text = "Остатки — " + app.Name;
            Font = font;
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(Theme.S(1020), Theme.S(570));
            MinimumSize = new Size(Theme.S(670), Theme.S(350));
            foreach (var view in new[] { list, readOnlyList })
            {
                view.Columns.Add("Причина", Theme.S(250));
                view.Columns.Add("Действие", Theme.S(132));
                view.Columns.Add("Путь", Theme.S(620));
                view.SelectedIndexChanged += (s, e) => UpdateButtons();
            }
            selectablePage.Controls.Add(list);
            readOnlyPage.Controls.Add(readOnlyList);
            resultsTabs.TabPages.AddRange(new[] { selectablePage, readOnlyPage });
            resultsTabs.SelectedIndexChanged += (s, e) => UpdateButtons();

            var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, BackColor = Theme.BarBg,
                Padding = new Padding(Theme.S(10)) };
            remove = Theme.Btn("Удалить отмеченное…", Theme.Accent, Color.White, (s, e) => RemoveSelected());
            selectAll = Theme.Btn("Выбрать всё", Color.White, Color.Black, (s, e) => SelectAll());
            cancel = Theme.Btn("Остановить поиск", Color.White, Color.Black, (s, e) => cancellation.Cancel());
            copy = Theme.Btn("Копировать путь", Color.White, Color.Black, (s, e) => CopyPath());
            bar.Controls.AddRange(new Control[] { remove, selectAll, cancel, copy });
            Controls.Add(resultsTabs);
            Controls.Add(status);
            Controls.Add(bar);
            list.ItemChecked += (s, e) => { if (!settingChecks) UpdateButtons(); };
            Shown += (s, e) => Scan();
            FormClosing += (s, e) =>
            {
                if (!busy) return;
                e.Cancel = true;
                closeAfterWork = true;
                if (cancel.Enabled) cancellation.Cancel();
            };
            FormClosed += (s, e) => cancellation.Dispose();
            UpdateButtons();
        }

        DbListView ActiveList { get { return resultsTabs.SelectedTab == readOnlyPage ? readOnlyList : list; } }

        void UpdateButtons()
        {
            remove.Enabled = !busy && list.CheckedItems.Count > 0;
            selectAll.Enabled = !busy && list.Items.Count > 0 && list.CheckedItems.Count < list.Items.Count;
            copy.Enabled = ActiveList.SelectedItems.Count > 0;
        }

        void SelectAll()
        {
            if (busy) return;
            resultsTabs.SelectedTab = selectablePage;
            settingChecks = true;
            list.BeginUpdate();
            try
            {
                foreach (ListViewItem row in list.Items) row.Checked = true;
            }
            finally
            {
                list.EndUpdate();
                settingChecks = false;
                UpdateButtons();
            }
        }

        void CopyPath()
        {
            var selected = ActiveList.SelectedItems;
            if (selected.Count == 0) return;
            try { Clipboard.SetText(((AppMatch)selected[0].Tag).Path); }
            catch (System.Runtime.InteropServices.ExternalException) { status.Text = "Буфер обмена занят. Повторите попытку."; }
        }

        async void Scan()
        {
            busy = true;
            UpdateButtons();
            status.Text = "Ищу совпадения на локальных дисках и в реестре…";
            var token = cancellation.Token;
            var progress = new Progress<string>(message => { if (!IsDisposed && cancel.Enabled) status.Text = message; });
            var report = (IProgress<string>)progress;
            try
            {
                var files = Task.Run(() => scanner.Files(token, report.Report), token);
                var registry = Task.Run(() => scanner.Registry(token, report.Report), token);
                await Task.WhenAll(files, registry);
                var results = files.Result.Matches.Concat(registry.Result.Matches);
                ShowResults(results);
                long found = files.Result.Found + registry.Result.Found;
                status.Text = string.Format("Совпадений: {0:N0} • Можно отметить: {1:N0} • Только просмотр: {2:N0} • Пропущено при обходе: {3:N0}\nПроверено: {4:N0} файлов и папок, {5:N0} ключей реестра.",
                    found, list.Items.Count, readOnlyList.Items.Count, files.Result.Unreadable + registry.Result.Unreadable,
                    files.Result.Visited, registry.Result.Visited);
            }
            catch (OperationCanceledException) { status.Text = "Поиск остановлен."; }
            catch (Exception ex) { status.Text = "Поиск прерван: " + ex.Message; }
            finally
            {
                busy = false;
                cancel.Enabled = false;
                UpdateButtons();
                if (closeAfterWork) Close();
            }
        }

        void ShowResults(IEnumerable<AppMatch> results)
        {
            list.BeginUpdate();
            readOnlyList.BeginUpdate();
            try
            {
                foreach (var match in results)
                {
                    string action = match.CanRemove ? (match.IsRegistry ? "Удалить" : "В Корзину") : "Только просмотр";
                    string reason = match.NeedsReview ? "Проверьте • " + match.Reason :
                        match.CanRemove ? match.Reason : match.BlockedReason;
                    var targetList = match.CanRemove ? list : readOnlyList;
                    targetList.Items.Add(new ListViewItem(new[] { reason, action, match.Path }) { Tag = match });
                }
                if (list.Items.Count == 0 && readOnlyList.Items.Count > 0) resultsTabs.SelectedTab = readOnlyPage;
            }
            finally
            {
                readOnlyList.EndUpdate();
                list.EndUpdate();
            }
        }

        async void RemoveSelected()
        {
            if (busy) return;
            var selected = list.CheckedItems.Cast<ListViewItem>().Where(i => ((AppMatch)i.Tag).CanRemove).ToList();
            if (selected.Count == 0) return;
            int reviewCount = selected.Count(i => ((AppMatch)i.Tag).NeedsReview);
            string review = reviewCount == 0 ? "" : "\n\nПозиций с пометкой «Проверьте»: " + reviewCount +
                ". Они могут относиться к другой программе. Перед удалением проверьте пути.";
            if (MessageBox.Show(this, "Обработать отмеченные позиции (" + selected.Count + ") для «" + app.Name +
                "»?\n\nФайлы и папки будут отправлены в Корзину. Изменения реестра выполняются без резервной копии." + review,
                "Подтверждение очистки", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2)
                != DialogResult.Yes) return;

            busy = true;
            list.Enabled = false;
            UpdateButtons();
            status.Text = "Удаляю выбранные остатки…";
            var completed = new TaskCompletionSource<Tuple<List<ListViewItem>, Dictionary<ListViewItem, string>>>();
            var work = selected.Select(i => Tuple.Create(i, (AppMatch)i.Tag)).ToList();
            var worker = new Thread(() =>
            {
                var removed = new List<ListViewItem>();
                var recycled = new List<string>();
                var failures = new Dictionary<ListViewItem, string>();
                foreach (var item in work.OrderBy(pair => pair.Item2.Path.Length))
                {
                    AppMatch match = item.Item2;
                    try
                    {
                        bool covered = !match.IsRegistry && recycled.Any(p =>
                            match.Path.StartsWith(p + "\\", StringComparison.OrdinalIgnoreCase));
                        if (!covered && !match.Remove()) continue;
                        removed.Add(item.Item1);
                        if (!match.IsRegistry && match.IsDirectory && !covered) recycled.Add(match.Path);
                    }
                    catch (Exception ex)
                    {
                        failures.Add(item.Item1, ex.Message);
                    }
                }
                completed.SetResult(Tuple.Create(removed, failures));
            }) { IsBackground = true };
            worker.SetApartmentState(ApartmentState.STA);
            try
            {
                worker.Start();
                var result = await completed.Task;
                foreach (var row in result.Item1) list.Items.Remove(row);
                foreach (var failure in result.Item2)
                {
                    failure.Key.SubItems[0].Text = failure.Value;
                    failure.Key.SubItems[1].Text = "Ошибка";
                }
                status.Text = "Обработано: " + result.Item1.Count + " • Не удалось обработать: " + (selected.Count - result.Item1.Count) +
                    (result.Item2.Count == 0 ? "" : "\n" + result.Item2.First().Value);
            }
            catch (Exception ex) { status.Text = "Очистка прервана: " + ex.Message; }
            finally
            {
                busy = false;
                list.Enabled = true;
                UpdateButtons();
                if (closeAfterWork) Close();
            }
        }
    }
}


