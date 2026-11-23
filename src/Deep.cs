using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Security.Principal;
using System.ServiceProcess;
using Microsoft.Win32;

namespace ShitCleaner
{
    /// <summary>Runs Windows' own tools hidden, without any console window.</summary>
    internal static class SysTool
    {
        /// <summary>Path to a System32 tool that also works from a 32-bit process on 64-bit Windows.</summary>
        public static string Exe(string name)
        {
            string dir = (!Environment.Is64BitProcess && Environment.Is64BitOperatingSystem) ? "Sysnative" : "System32";
            return Path.Combine(P.Win, dir, name);
        }

        public static int Run(string exe, string args, int timeoutMs)
        {
            try
            {
                var psi = new ProcessStartInfo(exe, args)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                using (var p = Process.Start(psi))
                {
                    // drain output so the tool never blocks on a full pipe; output itself is discarded
                    p.OutputDataReceived += (s, e) => { };
                    p.ErrorDataReceived += (s, e) => { };
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } return -1; }
                    return p.ExitCode;
                }
            }
            catch { return -1; }
        }
    }

    /// <summary>The deep end of Windows: things that need admin rights and Windows' own tools.</summary>
    internal static class Deep
    {
        const string G = Groups.Deep;

        public static void Build(List<Finding> list, bool elevated)
        {
            Act(list, OldWindows);
            Act(list, l => InstallerOrphans(l));
            Act(list, l => OldDrivers(l));
            Act(list, l => RestorePoints(l, elevated));
            Act(list, Hibernation);
            Act(list, SearchIndex);
            Act(list, ComponentStore);
            Act(list, OtherRecycleBins);
            Act(list, DeletedProfiles);
            Act(list, PackageCache);
        }

        static void Act(List<Finding> list, Action<List<Finding>> a)
        {
            try { a(list); } catch { }
        }

        static Finding New(string name, string note, bool safe)
        {
            return new Finding { Group = G, Name = name, Note = note, Safe = safe, AdminToDelete = true };
        }

        static Target Measured(string path, CleanMode mode)
        {
            var t = new Target(path, mode);
            long b, f, n;
            int r = FastFs.Tree(path, 0, out b, out f, out n);
            t.Bytes = b; t.Files = f; t.Denied = r == FastFs.Denied;
            return t;
        }

        // ---------- previous Windows and upgrade leftovers ----------

        static void OldWindows(List<Finding> list)
        {
            string root = P.SysDrive;
            string old = Path.Combine(root, "Windows.old");
            if (Directory.Exists(old))
            {
                var f = New("Windows.old — предыдущая версия Windows",
                    "Остаётся после крупного обновления. После удаления откат на прошлую версию станет невозможен", false);
                f.Targets.Add(Measured(old, CleanMode.ForceDir));
                list.Add(f);
            }

            var g = New("Временные файлы установки и обновления Windows",
                "$Windows.~BT, $Windows.~WS, $GetCurrent, ESD и т.п. — остатки обновлений системы", true);
            foreach (var n in new[] { "$Windows.~BT", "$Windows.~WS", "$WINDOWS.~Q", "$Windows.~LS", "$GetCurrent", "$SysReset", "ESD", "Windows10Upgrade", "$WinREAgent" })
            {
                string p = Path.Combine(root, n);
                if (Directory.Exists(p)) g.Targets.Add(Measured(p, CleanMode.ForceDir));
            }
            if (g.Targets.Count > 0) list.Add(g);
        }

        // ---------- Windows Installer cache ----------

        static void InstallerOrphans(List<Finding> list)
        {
            string inst = Path.Combine(P.Win, "Installer");
            if (!Directory.Exists(inst)) return;

            // every .msi/.msp still registered to an installed product or patch
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool readOk = false;
            using (var b = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var ud = b.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData"))
            {
                if (ud != null)
                {
                    readOk = true;
                    foreach (var sid in ud.GetSubKeyNames())
                    {
                        using (var prods = ud.OpenSubKey(sid + @"\Products"))
                            if (prods != null)
                                foreach (var pc in prods.GetSubKeyNames())
                                    using (var ip = prods.OpenSubKey(pc + @"\InstallProperties"))
                                        if (ip != null) AddPkg(used, ip.GetValue("LocalPackage"));
                        using (var pats = ud.OpenSubKey(sid + @"\Patches"))
                            if (pats != null)
                                foreach (var pc in pats.GetSubKeyNames())
                                    using (var pk = pats.OpenSubKey(pc))
                                        if (pk != null) AddPkg(used, pk.GetValue("LocalPackage"));
                    }
                }
            }
            // if nothing registered could be read, we can't tell orphans apart: do nothing
            if (!readOk || used.Count == 0) return;

            long cutoff = DateTime.UtcNow.AddDays(-7).ToFileTimeUtc();
            var t = new Target(inst, CleanMode.FileList) { FileList = new List<string>() };
            foreach (var pat in new[] { "*.msi", "*.msp" })
                foreach (var file in FastFs.Files(inst, pat))
                {
                    if (used.Contains(file)) continue;
                    long b, n;
                    string name = Path.GetFileName(file);
                    FastFs.Pattern(inst, name, cutoff, out b, out n);
                    if (n == 0) continue; // too fresh
                    t.FileList.Add(file);
                    t.Bytes += b; t.Files++;
                }
            if (t.FileList.Count > 0)
            {
                var f = New("Брошенные установщики Windows Installer",
                    "Файлы .msi/.msp в Windows\\Installer, которые не принадлежат ни одной установленной программе или обновлению", true);
                f.Targets.Add(t);
                list.Add(f);
            }

            string patch = Path.Combine(inst, "$PatchCache$");
            if (Directory.Exists(patch))
            {
                var f = New("Кэш базовых файлов обновлений ($PatchCache$)",
                    "Копии файлов для удаления/исправления обновлений Office и др. Удаляемо, но при «Исправлении» программы может понадобиться установщик", false);
                f.Targets.Add(Measured(patch, CleanMode.Contents));
                list.Add(f);
            }
        }

        static void AddPkg(HashSet<string> set, object v)
        {
            var s = v as string;
            if (!string.IsNullOrEmpty(s)) set.Add(s.Trim());
        }

        // ---------- old driver versions in DriverStore ----------

        sealed class DrvPkg
        {
            public string Oem, Id, Original, Provider;
            public long Created;   // driver date
            public long Version;   // packed a.b.c.d

            public string VersionText
            {
                get
                {
                    ulong v = (ulong)Version;
                    return (v >> 48) + "." + ((v >> 32) & 0xFFFF) + "." + ((v >> 16) & 0xFFFF) + "." + (v & 0xFFFF);
                }
            }
        }

        static void OldDrivers(List<Finding> list)
        {
            string repo = Path.Combine(P.Win, @"System32\DriverStore\FileRepository");
            var created = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in FastFs.ListDirs(repo)) created[d.Name] = d.WriteFt;
            if (created.Count == 0) return;

            var inUse = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pkgs = new List<DrvPkg>();
            using (var hk = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            {
                // drivers bound to devices (present or remembered)
                using (var cls = hk.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class"))
                {
                    if (cls == null) return;
                    foreach (var guid in cls.GetSubKeyNames())
                    {
                        try
                        {
                            using (var gk = cls.OpenSubKey(guid))
                            {
                                if (gk == null) continue;
                                foreach (var inst in gk.GetSubKeyNames())
                                {
                                    try
                                    {
                                        using (var ik = gk.OpenSubKey(inst))
                                        {
                                            var inf = ik == null ? null : ik.GetValue("InfPath") as string;
                                            if (!string.IsNullOrEmpty(inf)) inUse.Add(inf);
                                        }
                                    }
                                    catch { }
                                }
                            }
                        }
                        catch { }
                    }
                }
                if (inUse.Count == 0) return; // could not read device bindings: be safe

                using (var infs = hk.OpenSubKey(@"SYSTEM\DriverDatabase\DriverInfFiles"))
                using (var dp = hk.OpenSubKey(@"SYSTEM\DriverDatabase\DriverPackages"))
                {
                    if (infs == null || dp == null) return;
                    foreach (var oem in infs.GetSubKeyNames())
                    {
                        if (!oem.StartsWith("oem", StringComparison.OrdinalIgnoreCase)) continue;
                        using (var k = infs.OpenSubKey(oem))
                        {
                            var ids = k == null ? null : k.GetValue("") as string[];
                            if (ids == null) continue;
                            foreach (var id in ids)
                            {
                                long ft;
                                if (!created.TryGetValue(id, out ft)) continue;
                                int dot = id.IndexOf(".inf", StringComparison.OrdinalIgnoreCase);
                                if (dot <= 0) continue;
                                string prov = null;
                                long date = 0, ver = 0;
                                using (var pk = dp.OpenSubKey(id))
                                {
                                    if (pk != null)
                                    {
                                        prov = pk.GetValue("Provider") as string;
                                        // "Version": header(8) + class GUID(16) + driver date FILETIME(8) + version ULONGLONG(8)
                                        var bin = pk.GetValue("Version") as byte[];
                                        if (bin != null && bin.Length >= 40)
                                        {
                                            date = BitConverter.ToInt64(bin, 24);
                                            ver = BitConverter.ToInt64(bin, 32);
                                        }
                                    }
                                }
                                if (date <= 0) continue; // unknown version: never guess which one is older
                                pkgs.Add(new DrvPkg { Oem = oem, Id = id, Original = id.Substring(0, dot + 4), Provider = prov, Created = date, Version = ver });
                            }
                        }
                    }
                }
            }

            var f = New("Старые версии драйверов",
                "Предыдущие версии драйверов (часто по 1 ГБ на каждое обновление видеодрайвера). Удаляются через pnputil; используемые драйверы Windows удалить не даст", true);
            foreach (var grp in pkgs.GroupBy(p => p.Original, StringComparer.OrdinalIgnoreCase))
            {
                var all = grp.OrderByDescending(p => (ulong)p.Version).ThenByDescending(p => p.Created).ToList();
                if (all.Count < 2) continue;
                var newest = all[0];
                foreach (var p in all.Skip(1)) // newest version always stays
                {
                    if (inUse.Contains(p.Oem)) continue;
                    if ((ulong)p.Version >= (ulong)newest.Version && p.Created >= newest.Created) continue; // not actually older
                    var t = Measured(Path.Combine(repo, p.Id), CleanMode.Custom);
                    string oem = p.Oem;
                    string dir = t.Path;
                    t.Label = p.Original + " " + p.VersionText + " от " + DateTime.FromFileTimeUtc(p.Created).ToString("dd.MM.yyyy") +
                              " (" + oem + ", " + (p.Provider ?? "?") + "; новее: " + newest.VersionText + ")";
                    t.Run = x =>
                    {
                        SysTool.Run(SysTool.Exe("pnputil.exe"), "/delete-driver " + oem, 5 * 60 * 1000);
                        return Directory.Exists(dir) ? 0 : x.Bytes;
                    };
                    f.Targets.Add(t);
                }
            }
            if (f.Targets.Count > 0) list.Add(f);
        }

        // ---------- system restore points ----------

        static void RestorePoints(List<Finding> list, bool elevated)
        {
            if (!elevated)
            {
                var d = New("Старые точки восстановления системы", "Размер виден только администратору", false);
                d.Targets.Add(new Target("System Volume Information", CleanMode.Custom) { Label = "Теневые копии тома", Denied = true });
                list.Add(d);
                return;
            }

            var shadows = new List<KeyValuePair<string, string>>(); // InstallDate, ID
            using (var s = new ManagementObjectSearcher(@"root\cimv2", "SELECT ID, InstallDate FROM Win32_ShadowCopy"))
                foreach (ManagementObject o in s.Get())
                    using (o) shadows.Add(new KeyValuePair<string, string>(Convert.ToString(o["InstallDate"]), Convert.ToString(o["ID"])));
            if (shadows.Count < 2) return;

            long used = 0;
            using (var s = new ManagementObjectSearcher(@"root\cimv2", "SELECT UsedSpace FROM Win32_ShadowStorage"))
                foreach (ManagementObject o in s.Get())
                    using (o) used += Convert.ToInt64(o["UsedSpace"]);

            var old = shadows.OrderBy(x => x.Key, StringComparer.Ordinal).Take(shadows.Count - 1).Select(x => x.Value).ToList();
            var f = New("Старые точки восстановления системы",
                "Удаляются все точки, кроме самой свежей (" + Fmt.Plural(old.Count, "точка", "точки", "точек") + "). Размер — примерный", false);
            var t = new Target("System Volume Information", CleanMode.Custom)
            {
                Label = "Теневые копии: " + shadows.Count + ", удалится " + old.Count,
                Bytes = used * old.Count / shadows.Count,
                Files = old.Count
            };
            t.Run = x =>
            {
                int deleted = 0;
                foreach (var id in old)
                {
                    try
                    {
                        using (var s = new ManagementObjectSearcher(@"root\cimv2", "SELECT * FROM Win32_ShadowCopy WHERE ID='" + id.Replace("'", "") + "'"))
                            foreach (ManagementObject o in s.Get())
                                using (o) { o.Delete(); deleted++; }
                    }
                    catch { }
                }
                return deleted == old.Count ? x.Bytes : x.Bytes * deleted / Math.Max(1, old.Count);
            };
            f.Targets.Add(t);
            list.Add(f);
        }

        // ---------- hibernation ----------

        static void Hibernation(List<Finding> list)
        {
            long size = FastFs.FileSize(Path.Combine(P.SysDrive, "hiberfil.sys"));
            if (size <= 0) return;
            var f = New("Файл гибернации (hiberfil.sys)",
                "Отключает гибернацию и «быстрый запуск». На ноутбуке пропадёт режим «Гибернация»; сон работает как раньше", false);
            var t = new Target(Path.Combine(P.SysDrive, "hiberfil.sys"), CleanMode.Custom)
            {
                Label = "powercfg /hibernate off", Bytes = size, Files = 1
            };
            t.Run = x =>
            {
                SysTool.Run(SysTool.Exe("powercfg.exe"), "/hibernate off", 60 * 1000);
                return FastFs.FileSize(x.Path) == 0 ? x.Bytes : 0;
            };
            f.Targets.Add(t);
            list.Add(f);
        }

        // ---------- Windows Search index ----------

        static void SearchIndex(List<Finding> list)
        {
            string dir = Path.Combine(P.PD, @"Microsoft\Search\Data\Applications\Windows");
            if (!Directory.Exists(dir)) return;
            var t = Measured(dir, CleanMode.Custom);
            if (t.Bytes < 200L * 1024 * 1024 && !t.Denied) return; // a normal-sized index is not junk
            var f = New("Раздутый индекс поиска Windows",
                "База поиска пересоздаётся с нуля; несколько часов поиск в Пуске может находить не всё", false);
            t.Label = dir;
            t.Run = x =>
            {
                long freed = 0;
                try
                {
                    using (var sc = new ServiceController("WSearch"))
                    {
                        if (sc.Status != ServiceControllerStatus.Stopped)
                        {
                            sc.Stop();
                            sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(60));
                        }
                        var a = new DelAcc();
                        FastFs.DeleteContents(dir, 0, a);
                        freed = a.Bytes;
                        sc.Start();
                    }
                }
                catch { }
                return freed;
            };
            f.Targets.Add(t);
            list.Add(f);
        }

        // ---------- WinSxS ----------

        static void ComponentStore(List<Finding> list)
        {
            var f = New("Хранилище компонентов WinSxS",
                "Удаляет заменённые версии системных файлов (DISM /ResetBase). Занимает 5–30 минут; установленные обновления после этого нельзя будет откатить", false);
            f.UnknownSize = true;
            var t = new Target(Path.Combine(P.Win, "WinSxS"), CleanMode.Custom)
            {
                Label = "DISM /Online /Cleanup-Image /StartComponentCleanup /ResetBase"
            };
            t.Run = x =>
            {
                var di = new DriveInfo(P.SysDrive);
                long before = di.AvailableFreeSpace;
                SysTool.Run(SysTool.Exe("Dism.exe"), "/Online /Cleanup-Image /StartComponentCleanup /ResetBase /Quiet /NoRestart", 2 * 60 * 60 * 1000);
                long gain = new DriveInfo(P.SysDrive).AvailableFreeSpace - before;
                return Math.Max(0, gain);
            };
            f.Targets.Add(t);
            list.Add(f);
        }

        // ---------- other users' recycle bins ----------

        static void OtherRecycleBins(List<Finding> list)
        {
            string me;
            using (var id = WindowsIdentity.GetCurrent()) me = id.User == null ? "" : id.User.Value;
            var f = New("Корзины других пользователей и старых установок Windows",
                "Содержимое $Recycle.Bin, принадлежащее не вам (другие учётные записи, прошлые установки Windows)", false);
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                string bin = Path.Combine(drive.RootDirectory.FullName, "$Recycle.Bin");
                foreach (var d in FastFs.ListDirs(bin))
                {
                    if ((d.Attr & Native.ATTR_REPARSE) != 0 || string.Equals(d.Name, me, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!d.Name.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase)) continue;
                    f.Targets.Add(Measured(bin + "\\" + d.Name, CleanMode.Contents));
                }
            }
            if (f.Targets.Count > 0) list.Add(f);
        }

        // ---------- profiles of deleted users ----------

        static void DeletedProfiles(List<Finding> list)
        {
            var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var b = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var pl = b.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList"))
            {
                if (pl == null) return;
                foreach (var sid in pl.GetSubKeyNames())
                    using (var k = pl.OpenSubKey(sid))
                    {
                        var p = k == null ? null : k.GetValue("ProfileImagePath") as string;
                        if (!string.IsNullOrEmpty(p)) known.Add(Environment.ExpandEnvironmentVariables(p).TrimEnd('\\'));
                    }
            }
            if (known.Count == 0 || !known.Contains(P.Home)) return; // registry not readable as expected

            var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Public", "Default", "Default User", "All Users", "defaultuser0" };
            foreach (var d in FastFs.ListDirs(P.Users))
            {
                if ((d.Attr & Native.ATTR_REPARSE) != 0 || skip.Contains(d.Name)) continue;
                string full = P.Users + "\\" + d.Name;
                if (known.Contains(full)) continue;
                var f = New("Профиль удалённого пользователя: " + d.Name,
                    "Папка пользователя, которого больше нет в системе. Проверьте, нет ли там нужных документов и фото!", false);
                var t = Measured(full, CleanMode.ForceDir);
                if (t.Bytes < 1024 * 1024 && !t.Denied) continue;
                f.Targets.Add(t);
                list.Add(f);
            }
        }

        // ---------- installer package cache ----------

        static void PackageCache(List<Finding> list)
        {
            string pc = Path.Combine(P.PD, "Package Cache");
            if (!Directory.Exists(pc)) return;
            var f = New("Кэш установщиков (ProgramData\\Package Cache)",
                "Копии установщиков Visual Studio, .NET, C++ Runtime и др. Без них «Исправить» и иногда «Удалить» этих программ потребует скачать установщик", false);
            f.Targets.Add(Measured(pc, CleanMode.Contents));
            list.Add(f);
        }
    }
}
