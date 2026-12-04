using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace ShitCleaner
{
    internal sealed class AppMatch
    {
        public string Path, Reason, Value, RegistryPath;
        public RegistryHive Hive;
        public RegistryView View;
        public object Expected;
        public bool IsDirectory;
        public bool EmptyKeyOnly;
        public string BlockedReason;
        public bool CanRemove;
        public bool NeedsReview;
        public bool IsRegistry { get { return RegistryPath != null; } }

        public bool Remove()
        {
            if (!CanRemove) return false;
            if (!IsRegistry)
                {
                if (!AppResidues.PathExists(Path)) return true;
                if (!AppResidues.PlainPath(Path)) throw new IOException("Путь недоступен или содержит ссылку.");
                int shellCode;
                if (!Native.Recycle(Path, out shellCode))
                    throw new IOException(shellCode == 0 ? "Операция отменена Windows." :
                        "Корзина Windows вернула ошибку 0x" + shellCode.ToString("X") + ".");
                if (AppResidues.PathExists(Path)) throw new IOException("После перемещения объект остался на месте.");
                return true;
            }

            using (var root = RegistryKey.OpenBaseKey(Hive, View))
            using (var key = root.OpenSubKey(RegistryPath, true))
            {
                if (key == null) return true;
                if (Value != null)
                {
                    object actual = key.GetValue(Value, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    if (actual == null) return true;
                    if (!System.Collections.StructuralComparisons.StructuralEqualityComparer.Equals(Expected, actual))
                        throw new IOException("Значение реестра изменилось после сканирования.");
                    key.DeleteValue(Value, false);
                    return true;
                }
                if (EmptyKeyOnly)
                {
                    if (key.ValueCount != 0 || key.SubKeyCount != 0)
                        throw new IOException("Ключ реестра изменился после сканирования.");
                    root.DeleteSubKey(RegistryPath, false);
                }
                else root.DeleteSubKeyTree(RegistryPath, false);
                return true;
            }
        }
    }

    internal sealed class AppScanResult
    {
        const int DisplayLimit = 2000;
        public readonly List<AppMatch> Matches = new List<AppMatch>();
        public long Found, Visited, Unreadable;
        int removable;

        public void Add(AppMatch match)
        {
            Found++;
            if (!match.CanRemove)
            {
                if (Matches.Count < DisplayLimit) Matches.Add(match);
                return;
            }
            if (removable == DisplayLimit) return;
            if (Matches.Count == DisplayLimit) Matches.RemoveAt(Matches.Count - 1);
            Matches.Insert(removable++, match);
        }
    }

    internal sealed class AppResidues
    {
        readonly InstalledApp app;
        readonly string location;
        readonly string[] shortcutRoots = { P.Home + @"\Desktop",
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu) };
        readonly HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> sharedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly bool uniqueName;
        readonly string currentSid;
        readonly bool machineWritable = Program.IsElevated();

        public AppResidues(InstalledApp app, IEnumerable<InstalledApp> installed)
        {
            this.app = app;
            using (var identity = System.Security.Principal.WindowsIdentity.GetCurrent()) currentSid = identity.User.Value;
            var others = installed.Where(other => other != app && !SameRegistration(app, other)).ToList();
            string name = Normalize(app.Name);
            uniqueName = !others.Any(other => Normalize(other.Name) == name);
            AddName(app.Name);
            AddName(app.Family);
            AddName(app.Package);
            if (app.IconExe != null) AddName(Stem(System.IO.Path.GetFileName(app.IconExe)));
            string rawPath = (app.Location ?? "").Trim().Trim('"');
            if (IsLocalPath(rawPath))
            {
                string full = System.IO.Path.GetFullPath(rawPath).TrimEnd('\\');
                if (full.Length > 3) location = full;
            }
            foreach (var other in others)
            {
                string path = (other.Location ?? "").Trim().Trim('"').TrimEnd('\\');
                if (IsLocalPath(path)) sharedFolders.Add(path);
            }
        }

        static bool SameRegistration(InstalledApp a, InstalledApp b)
        {
            if (a.Package != null) return a.Package == b.Package;
            return a.Key != null && a.Key == b.Key && a.Hive == b.Hive && a.View == b.View;
        }

        void AddName(string name)
        {
            string normalized = Normalize(name);
            if (normalized.Length >= 4) names.Add(normalized);
        }

        static string Normalize(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            var result = new StringBuilder(name.Length);
            foreach (char c in name) if (char.IsLetterOrDigit(c)) result.Append(c);
            return result.ToString();
        }

        internal static bool IsLocalPath(string path)
        {
            return path != null && path.Length >= 3 && char.IsLetter(path[0]) &&
                path[1] == ':' && path[2] == '\\' && path.IndexOfAny(new[] { '"', '*', '?', '\0', '/' }) < 0 &&
                path.IndexOf(':', 2) < 0 && !path.Split('\\').Any(s => s == "." || s == "..");
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        static extern uint GetFileAttributesW(string path);

        internal static bool PathExists(string path)
        {
            uint attrs = GetFileAttributesW(FastFs.Lp(path));
            if (attrs != uint.MaxValue) return true;
            int error = Marshal.GetLastWin32Error();
            if (error == 2 || error == 3) return false;
            throw new System.ComponentModel.Win32Exception(error);
        }

        internal static bool PlainPath(string path)
        {
            if (!IsLocalPath(path)) return false;
            for (string part = path; part.Length > 3; part = part.Substring(0, part.LastIndexOf('\\') + 1).TrimEnd('\\'))
            {
                uint attr = GetFileAttributesW(FastFs.Lp(part));
                if (attr == uint.MaxValue || (attr & Native.ATTR_REPARSE) != 0 ||
                    (part == path && (attr & Native.ATTR_SYSTEM) != 0)) return false;
            }
            return true;
        }

        static bool Within(string path, string folder)
        {
            return !string.IsNullOrEmpty(folder) && (path.Equals(folder, StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
        }

        static string Stem(string name)
        {
            int dot = name.LastIndexOf('.');
            return dot > 0 ? name.Substring(0, dot) : name;
        }

        bool Named(string name) { return names.Contains(Normalize(name)); }

        bool NamedAppData(string name)
        {
            string primary = app.Name.Trim();
            if (primary.Length < 4 || !name.StartsWith(primary, StringComparison.OrdinalIgnoreCase) ||
                name.Length <= primary.Length) return false;
            return name[primary.Length] == '-' || name[primary.Length] == '_';
        }

        bool AppData(string path)
        {
            return path.Equals(P.L, StringComparison.OrdinalIgnoreCase) || path.Equals(P.R, StringComparison.OrdinalIgnoreCase) ||
                path.Equals(P.LL, StringComparison.OrdinalIgnoreCase) || path.Equals(P.PD, StringComparison.OrdinalIgnoreCase);
        }

        bool ProtectedPath(string path)
        {
            return Within(path, P.Win) || Within(path, System.IO.Path.Combine(P.PF64, "WindowsApps")) ||
                Within(path, System.IO.Path.Combine(P.PF64, "Common Files")) ||
                Within(path, System.IO.Path.Combine(P.PF86, "Common Files")) ||
                path.IndexOf(@"\$Recycle.Bin\", StringComparison.OrdinalIgnoreCase) >= 0 ||
                path.IndexOf(@"\System Volume Information\", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        bool RemovableFolder(string path)
        {
            if (!uniqueName || SharesInstallFolder(path)) return false;
            return Within(path, P.L) || Within(path, P.R) || Within(path, P.LL) || Within(path, P.PD) ||
                Within(path, P.PF64) || Within(path, P.PF86) || Within(path, location);
        }

        bool SharesInstallFolder(string path)
        {
            return sharedFolders.Any(other => Within(other, path) || Within(path, other));
        }

        static bool IsProfileOrCommonRoot(string path)
        {
            return new[] { P.Home, P.Users, P.L, P.R, P.LL, P.PD, P.PF64, P.PF86,
                System.IO.Path.Combine(P.Home, "AppData") }.Contains(path, StringComparer.OrdinalIgnoreCase);
        }

        public AppScanResult Files(CancellationToken token, Action<string> status)
        {
            var result = new AppScanResult();
            var dirs = new Stack<string>();
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType != DriveType.Fixed && drive.DriveType != DriveType.Removable &&
                    drive.DriveType != DriveType.Ram) continue;
                try { if (drive.IsReady) dirs.Push(drive.Name.TrimEnd('\\')); else result.Unreadable++; }
                catch (IOException) { result.Unreadable++; }
            }

            var throttle = new Throttle(350);
            while (dirs.Count != 0)
            {
                token.ThrowIfCancellationRequested();
                string dir = dirs.Pop();
                if (throttle.Ok()) status("Файлы и папки: " + result.Visited.ToString("N0") + " • " + dir);
                WIN32_FIND_DATA item;
                IntPtr handle = Native.FindFirstFileExW(FastFs.Lp(dir) + @"\*", 1, out item, 0, IntPtr.Zero, 2);
                if (handle == Native.INVALID)
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error != 2) result.Unreadable++;
                    continue;
                }

                try
                {
                    do
                    {
                        token.ThrowIfCancellationRequested();
                        string name = item.cFileName;
                        if (name == "." || name == "..") continue;
                        result.Visited++;
                        string path = dir + "\\" + name;
                        bool folder = (item.dwFileAttributes & Native.ATTR_DIRECTORY) != 0;
                        bool link = (item.dwFileAttributes & Native.ATTR_REPARSE) != 0;
                        if (folder && !link) dirs.Push(path);
                        else if (folder) result.Unreadable++;

                        bool exact = Named(folder ? name : Stem(name)) || Named(name);
                        bool registered = path.Equals(location, StringComparison.OrdinalIgnoreCase) ||
                            path.Equals(app.Portable, StringComparison.OrdinalIgnoreCase) ||
                            path.Equals(app.IconExe, StringComparison.OrdinalIgnoreCase);
                        bool namespacedData = NamedAppData(name) &&
                            (dir.Equals(P.L, StringComparison.OrdinalIgnoreCase) ||
                             dir.Equals(P.R, StringComparison.OrdinalIgnoreCase) ||
                             dir.Equals(P.PD, StringComparison.OrdinalIgnoreCase));
                        bool profileData = uniqueName && name.StartsWith("." + app.Name, StringComparison.OrdinalIgnoreCase) &&
                            dir.Equals(P.Home, StringComparison.OrdinalIgnoreCase) &&
                            (exact || name.Equals("." + app.Name + ".json", StringComparison.OrdinalIgnoreCase) ||
                                      name.Equals("." + app.Name + ".json.backup", StringComparison.OrdinalIgnoreCase));
                        if (!exact && !registered && !namespacedData && !profileData) continue;
                        if (path.IndexOf(@"\$Recycle.Bin\", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                        bool safePath = !link && (item.dwFileAttributes & Native.ATTR_SYSTEM) == 0 &&
                            !ProtectedPath(path) && !IsProfileOrCommonRoot(path) && PlainPath(path);
                        bool portable = path.Equals(app.Portable, StringComparison.OrdinalIgnoreCase);
                        bool shortcut = name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) &&
                            shortcutRoots.Any(root => Within(path, root));
                        bool owned = portable || profileData ||
                            (RemovableFolder(path) && (folder || registered || AppData(dir) || Within(path, location))) ||
                            (uniqueName && exact && shortcut);
                        bool selectable = safePath && !SharesInstallFolder(path);
                        result.Add(new AppMatch
                        {
                            Path = path, IsDirectory = folder, CanRemove = selectable, NeedsReview = selectable && !owned,
                            Reason = registered ? "Путь приложения" :
                                namespacedData || profileData ? "Локальные данные приложения" : "Совпадение имени",
                            BlockedReason = !safePath ? "Защищённый путь или ссылка" : "Папка используется установленной программой"
                        });
                    } while (Native.FindNextFileW(handle, out item));
                    if (Marshal.GetLastWin32Error() != 18) result.Unreadable++;
                }
                finally { Native.FindClose(handle); }
            }
            return result;
        }

        internal static string[] Strings(object value)
        {
            if (value is string) return new[] { (string)value };
            return value as string[] ?? new string[0];
        }

        bool ReferencesApp(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            if (text.Equals(app.Name, StringComparison.OrdinalIgnoreCase)) return true;
            return PathReference(text, location) || PathReference(text, app.Portable) || PathReference(text, app.IconExe) ||
                (app.Family != null && text.Equals(app.Family, StringComparison.OrdinalIgnoreCase)) ||
                (app.Package != null && text.Equals(app.Package, StringComparison.OrdinalIgnoreCase));
        }

        static bool PathReference(string text, string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            int index = text.IndexOf(path, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return false;
            int end = index + path.Length;
            return (index == 0 || "\"' =,;".IndexOf(text[index - 1]) >= 0) &&
                (end == text.Length || "\\\"' ,;".IndexOf(text[end]) >= 0);
        }

        bool SoftwarePath(RegistryHive hive, string path)
        {
            string software = hive == RegistryHive.Users ? path.Substring(path.IndexOf('\\') + 1) : path;
            if (!software.StartsWith(@"Software\", StringComparison.OrdinalIgnoreCase)) return false;
            string[] parts = software.Split('\\');
            int first = parts[1].Equals("WOW6432Node", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
            if (parts.Length <= first ||
                new[] { "Microsoft", "Classes", "Policies", "Clients", "RegisteredApplications", "ODBC",
                    "Windows", "MozillaPlugins" }.Contains(parts[first], StringComparer.OrdinalIgnoreCase)) return false;
            return parts.Length == first + 1 ||
                (parts.Length == first + 2 && !string.IsNullOrWhiteSpace(app.Publisher) &&
                 Normalize(parts[first]).Equals(Normalize(app.Publisher), StringComparison.OrdinalIgnoreCase));
        }

        public AppScanResult Registry(CancellationToken token, Action<string> status)
        {
            var result = new AppScanResult();
            var throttle = new Throttle(350);
            foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.Users })
            foreach (var view in AppInventory.Views)
            {
                using (var root = RegistryKey.OpenBaseKey(hive, view))
                    ScanKey(root, "", hive, view, false, 0, result, token, status, throttle);
            }
            return result;
        }

        void ScanKey(RegistryKey key, string path, RegistryHive hive, RegistryView view, bool insideApp, int depth,
            AppScanResult result, CancellationToken token, Action<string> status, Throttle throttle)
        {
            token.ThrowIfCancellationRequested();
            if (depth > 256) { result.Unreadable++; return; }
            result.Visited++;
            if (throttle.Ok()) status("Ключи реестра: " + result.Visited.ToString("N0"));
            int lastSeparator = path.LastIndexOf('\\');
            bool exact = Named(path.Substring(lastSeparator + 1));
            bool scoped = uniqueName && (insideApp || (exact && SoftwarePath(hive, path)));
            bool registered = app.Key != null && RegistrationMatches(hive, view, path);
            bool attributable = scoped;
            bool writable = hive == RegistryHive.Users ? Within(path, currentSid) :
                machineWritable;
            string[] children;
            string[] values;
            try { children = key.GetSubKeyNames(); values = key.GetValueNames(); }
            catch (Exception ex)
            {
                if (!AppInventory.IsAccessError(ex)) throw;
                result.Unreadable++;
                return;
            }

            bool emptyUrlAssociation = exact && hive == RegistryHive.Users && children.Length == 0 && values.Length == 0 &&
                lastSeparator > 0 && path.Substring(0, lastSeparator).Equals(
                    currentSid + @"\Software\Microsoft\Windows\Shell\Associations\UrlAssociations",
                    StringComparison.OrdinalIgnoreCase);
            bool ownedKey = writable && uniqueName && (registered || (exact && (attributable || emptyUrlAssociation)));
            if (exact || registered)
                result.Add(new AppMatch
                {
                    Path = key.Name + " [" + view + "]",
                    Reason = registered ? "Запись установленного приложения" : "Имя ключа совпадает",
                    RegistryPath = path, Hive = hive, View = view,
                    CanRemove = ownedKey, EmptyKeyOnly = emptyUrlAssociation, BlockedReason = "Общий или защищённый ключ"
                });

            if (ownedKey) return;

            foreach (string value in values)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    object data = key.GetValue(value, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    string[] strings = Strings(data);
                    bool reference = strings.Any(ReferencesApp);
                    if (!reference && !Named(value) && !attributable) continue;

                    bool removable = writable && uniqueName && data != null && (attributable ||
                        IsAppRegistrationValue(path, value, reference));
                    result.Add(new AppMatch
                    {
                        Path = key.Name + " [" + view + "] → " + (value.Length == 0 ? "(По умолчанию)" : value),
                        Reason = reference ? "Ссылка на приложение" :
                            attributable ? "Значение в ключе приложения" : "Имя значения совпадает",
                        RegistryPath = path, Hive = hive, View = view, Value = value, Expected = removable ? data : null,
                        CanRemove = removable, BlockedReason = "Общая или защищённая запись реестра"
                    });
                }
                catch (Exception ex)
                {
                    if (!AppInventory.IsAccessError(ex)) throw;
                    result.Unreadable++;
                }
            }

            foreach (string name in children)
            {
                try
                {
                    using (var child = key.OpenSubKey(name))
                    {
                        if (child == null) result.Unreadable++;
                        else ScanKey(child, path.Length == 0 ? name : path + "\\" + name,
                            hive, view, attributable, depth + 1, result, token, status, throttle);
                    }
                }
                catch (Exception ex)
                {
                    if (!AppInventory.IsAccessError(ex)) throw;
                    result.Unreadable++;
                }
            }
        }

        bool IsAppRegistrationValue(string path, string value, bool reference)
        {
            if (!reference && !Named(value) && !ReferencesApp(value)) return false;
            return path.EndsWith(@"\CurrentVersion\Run", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(@"\CurrentVersion\RunOnce", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(@"\Shell\MuiCache", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(@"\RegisteredApplications", StringComparison.OrdinalIgnoreCase);
        }

        bool RegistrationMatches(RegistryHive hive, RegistryView view, string path)
        {
            if (view != app.View) return false;
            if (hive == app.Hive) return path.Equals(app.Key, StringComparison.OrdinalIgnoreCase);
            if (hive != RegistryHive.Users || app.Hive != RegistryHive.CurrentUser) return false;
            string sid = System.Security.Principal.WindowsIdentity.GetCurrent().User.Value;
            return path.Equals(currentSid + "\\" + app.Key, StringComparison.OrdinalIgnoreCase);
        }
    }
}






