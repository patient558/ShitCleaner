using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace ShitCleaner
{
    /// <summary>
    /// Names of everything that is installed or running: uninstall entries, services, Start menu,
    /// processes, Store packages, games, Program Files. A folder matching none of them is a leftover candidate.
    /// </summary>
    internal sealed class Inventory
    {
        static readonly HashSet<string> Generic = new HashSet<string>
        {
            "programfiles", "programfilesx86", "programdata", "users", "appdata", "local", "roaming", "locallow",
            "programs", "common", "commonfiles", "steamapps", "bin", "bin64", "x64", "x86", "win64", "win32",
            "windows", "system32", "syswow64", "drivers", "driverstore", "filerepository", "systemroot",
            "games", "game", "data", "files", "app", "apps", "application", "software", "tools", "launcher",
            "client", "service", "services", "update", "updater", "setup", "install", "installer", "system",
            "shared", "program", "the", "inc", "ltd", "llc", "corporation", "corp", "company", "gmbh",
            "studio", "studios", "entertainment", "interactive", "technologies", "technology", "limited",
            "digital", "media", "online", "network", "group", "team", "labs", "64bit", "32bit", "version",
            "edition", "free", "pro", "beta", "runtime", "redistributable", "driver", "package", "packages",
            "user", "default", "desktop", "documents", "temp", "tmp", "cache", "config", "settings", "plugin",
            "plugins", "lib", "resources", "runtimes", "engine", "binaries", "current", "latest", "msiexec",
            "rundll32", "svchost", "explorer", "cmd", "powershell", "conhost", "dllhost"
        };

        readonly HashSet<string> set = new HashSet<string>();
        readonly HashSet<string> pfSet = new HashSet<string>();
        readonly List<string> tokens = new List<string>();
        readonly List<string> pfTokens = new List<string>();

        public static string Norm(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
                if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
            return sb.ToString();
        }

        void Add(string raw, bool pf = false)
        {
            if (string.IsNullOrEmpty(raw)) return;
            string n = Norm(raw);
            if (n.Length < 3 || Generic.Contains(n)) return;
            if (pf) { if (pfSet.Add(n)) pfTokens.Add(n); }
            else if (set.Add(n)) tokens.Add(n);
        }

        void AddPath(string p)
        {
            if (string.IsNullOrEmpty(p)) return;
            foreach (var part in p.Split('\\', '/'))
                if (part.IndexOf(':') < 0) Add(part);
        }

        void AddCommand(string cmd)
        {
            if (string.IsNullOrEmpty(cmd)) return;
            string s = cmd.Trim();
            if (s.Length == 0) return;
            string exe;
            if (s[0] == '"')
            {
                int e = s.IndexOf('"', 1);
                exe = e > 1 ? s.Substring(1, e - 1) : s.Substring(1);
            }
            else
            {
                int i = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                int c = s.IndexOf(',');
                exe = i > 0 ? s.Substring(0, i + 4) : c > 0 ? s.Substring(0, c) : s;
            }
            int slash = exe.LastIndexOfAny(new[] { '\\', '/' });
            if (slash > 0) AddPath(exe.Substring(0, slash));
        }

        public bool Matches(string folderNorm, bool usePf)
        {
            return Hit(folderNorm, tokens) || (usePf && Hit(folderNorm, pfTokens));
        }

        static bool Hit(string f, List<string> toks)
        {
            foreach (var t in toks)
            {
                if (t == f) return true;
                if (f.Length >= 4 && t.Contains(f)) return true;
                if (t.Length >= 5 && f.Contains(t)) return true;
            }
            return false;
        }

        public static Inventory Build(SteamInfo steam, EpicInfo epic)
        {
            var inv = new Inventory();
            inv.Add("shitcleaner");

            // installed programs (both registry views, machine and user)
            foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
                foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
                    inv.ReadUninstall(hive, view);

            // services and drivers: name + binary folder (protects OEM/driver folders without uninstall entries)
            try
            {
                using (var svc = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services"))
                {
                    if (svc != null)
                        foreach (var name in svc.GetSubKeyNames())
                        {
                            inv.Add(name);
                            try
                            {
                                using (var k = svc.OpenSubKey(name))
                                    if (k != null) inv.AddCommand(k.GetValue("ImagePath") as string);
                            }
                            catch { }
                        }
                }
            }
            catch { }

            // Start menu entries
            foreach (var sm in new[] { Path.Combine(P.R, @"Microsoft\Windows\Start Menu\Programs"), Path.Combine(P.PD, @"Microsoft\Windows\Start Menu\Programs") })
                inv.WalkStartMenu(sm, 0);

            // running processes
            try
            {
                foreach (var p in Process.GetProcesses())
                {
                    try { inv.Add(p.ProcessName); } catch { }
                    p.Dispose();
                }
            }
            catch { }

            // Microsoft Store packages: "Publisher.AppName_hash"
            foreach (var d in FastFs.ListDirs(Path.Combine(P.L, "Packages")))
            {
                string n = d.Name;
                int u = n.IndexOf('_');
                if (u > 0) n = n.Substring(0, u);
                foreach (var part in n.Split('.')) inv.Add(part);
            }

            foreach (var n in steam.Names) inv.Add(n);
            foreach (var lib in steam.Libs) foreach (var d in lib.InstallDirs) inv.Add(d);
            foreach (var n in epic.Names) inv.Add(n);
            foreach (var p in epic.Installs) inv.Add(Path.GetFileName(p));

            // what sits in Program Files (used only when judging AppData / ProgramData folders)
            foreach (var pf in new[] { P.PF64, P.PF86 })
                foreach (var d in FastFs.ListDirs(pf))
                {
                    inv.Add(d.Name, true);
                    foreach (var s in FastFs.ListDirs(pf + "\\" + d.Name)) inv.Add(s.Name, true);
                }

            return inv;
        }

        void ReadUninstall(RegistryHive hive, RegistryView view)
        {
            try
            {
                using (var b = RegistryKey.OpenBaseKey(hive, view))
                using (var u = b.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"))
                {
                    if (u == null) return;
                    foreach (var name in u.GetSubKeyNames())
                    {
                        try
                        {
                            using (var k = u.OpenSubKey(name))
                            {
                                if (k == null) continue;
                                if (!name.StartsWith("{")) Add(name);
                                Add(k.GetValue("DisplayName") as string);
                                Add(k.GetValue("Publisher") as string);
                                AddPath(k.GetValue("InstallLocation") as string);
                                AddCommand(k.GetValue("DisplayIcon") as string);
                                AddCommand(k.GetValue("UninstallString") as string);
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        void WalkStartMenu(string dir, int depth)
        {
            if (depth > 3) return;
            foreach (var d in FastFs.ListDirs(dir))
            {
                Add(d.Name);
                WalkStartMenu(dir + "\\" + d.Name, depth + 1);
            }
            foreach (var f in FastFs.Files(dir, "*.lnk")) Add(Path.GetFileNameWithoutExtension(f));
        }
    }

    internal static class Leftovers
    {
        const long MinBytes = 1024 * 1024; // ignore crumbs below 1 MB

        sealed class Root
        {
            public string Path, Label;
            public int AgeDays;
            public bool Admin, UsePf;
            public Root(string path, string label, int age, bool admin, bool usePf)
            { Path = path; Label = label; AgeDays = age; Admin = admin; UsePf = usePf; }
        }

        // folders that belong to Windows, drivers, OEM tools or are handled elsewhere (normalized names)
        static readonly HashSet<string> Excluded = new HashSet<string>
        {
            "packages", "temp", "tmp", "programs", "comms", "connecteddevicesplatform", "crashdumps", "d3dscache",
            "placeholdertilelogofolder", "publishers", "virtualstore", "history", "temporaryinternetfiles",
            "applicationdata", "elevateddiagnostics", "diagnostics", "packagecache", "squirreltemp", "fontconfig",
            "cache", "nvidia", "nvidiacorporation", "amd", "ati", "intel", "mozilla", "google", "npmcache", "npm",
            "pip", "nuget", "yarn", "gobuild", "peerdistrepub", "identitynexusintegration", "isolatedstorage", "sun",
            "java", "oracle", "apps", "assembly", "deployment", "lxss", "desktop", "documents", "startmenu",
            "templates", "favorites", "ssh", "usoprivate", "usoshared", "softwaredistribution", "commonfiles",
            "internetexplorer", "referenceassemblies", "msbuild", "dotnet", "uninstallinformation", "msecache",
            "dell", "hp", "hewlettpackard", "lenovo", "asus", "acer", "msi", "realtek", "synaptics", "elan", "dolby",
            "waves", "conexant", "qualcomm", "killer", "rivet", "vmware", "oem", "drivers", "unity", "crashpad",
            "onedrive", "chocolatey", "scoop", "winget", "packagemanagement", "powershell", "wsl", "boot", "recovery",
            "perflogs", "system", "systemvolumeinformation", "configmsi", "msocache",
            "shitcleaner", "nvidiagpucomputing", "ssl"
        };

        static bool IsExcluded(string n)
        {
            return Excluded.Contains(n) || n.StartsWith("microsoft") || n.StartsWith("windows") || n.StartsWith("regid");
        }

        public static void Find(List<Finding> list, Inventory inv, Action<string> status)
        {
            var roots = new List<Root>
            {
                new Root(P.L, @"AppData\Local", 60, false, true),
                new Root(Path.Combine(P.L, "Programs"), @"AppData\Local\Programs", 90, false, true),
                new Root(P.R, @"AppData\Roaming", 60, false, true),
                new Root(P.LL, @"AppData\LocalLow", 60, false, true),
                new Root(P.PD, "ProgramData", 90, true, true),
                new Root(P.PF64, "Program Files", 180, true, false),
            };
            if (!string.Equals(P.PF86, P.PF64, StringComparison.OrdinalIgnoreCase))
                roots.Add(new Root(P.PF86, "Program Files (x86)", 180, true, false));

            var cands = new List<KeyValuePair<Root, string>>();
            foreach (var root in roots)
            {
                long cutoff = DateTime.UtcNow.AddDays(-root.AgeDays).ToFileTimeUtc();
                foreach (var d in FastFs.ListDirs(root.Path))
                {
                    if ((d.Attr & (Native.ATTR_REPARSE | Native.ATTR_SYSTEM | Native.ATTR_HIDDEN)) != 0) continue;
                    if (d.Name.StartsWith(".") || d.Name.StartsWith("{") || d.Name.StartsWith("$")) continue;
                    string n = Inventory.Norm(d.Name);
                    if (n.Length < 2 || IsExcluded(n)) continue;
                    if (d.WriteFt > cutoff) continue;          // the folder itself changed recently: in use
                    if (inv.Matches(n, root.UsePf)) continue;  // belongs to something installed or running
                    cands.Add(new KeyValuePair<Root, string>(root, d.Name));
                }
            }

            status("Проверка остатков программ: " + cands.Count + "…");
            var found = new Finding[cands.Count];
            var opts = new ParallelOptions { MaxDegreeOfParallelism = Scanner.Threads };
            Parallel.For(0, cands.Count, opts, i =>
            {
                var root = cands[i].Key;
                string name = cands[i].Value;
                string full = root.Path + "\\" + name;
                long bytes, files, newest;
                if (FastFs.Tree(full, 0, out bytes, out files, out newest) != FastFs.Ok) return;
                long cutoff = DateTime.UtcNow.AddDays(-root.AgeDays).ToFileTimeUtc();
                if (bytes < MinBytes || newest > cutoff) return;

                var t = new Target(full, CleanMode.Recycle) { Bytes = bytes, Files = files, NewestFt = newest };
                var f = new Finding
                {
                    Group = Groups.Leftovers,
                    Name = root.Label + "\\" + name,
                    Note = "Нет установленной программы с таким именем · не менялось " + Fmt.Age(newest) + " · удаляется в Корзину",
                    AdminToDelete = root.Admin
                };
                f.Targets.Add(t);
                f.Sum();
                found[i] = f;
            });
            foreach (var f in found) if (f != null) list.Add(f);
        }
    }
}
