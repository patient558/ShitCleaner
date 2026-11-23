using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ShitCleaner
{
    internal static class Scanner
    {
        public static readonly int Threads = Math.Min(16, Math.Max(4, Environment.ProcessorCount * 2));

        /// <summary>Full scan. Everything stays in memory; nothing is written anywhere.</summary>
        public static List<Finding> Run(bool elevated, Action<string> status)
        {
            var throttle = new Throttle(80);
            status("Поиск известных мест с мусором…");

            var steam = SteamInfo.Load();
            var epic = EpicInfo.Load();

            var known = new List<Finding>();
            Rules.Build(known, steam);

            // deep system checks (registry, WMI, DriverStore) and the software inventory run alongside
            var deepTask = Task.Factory.StartNew(() => { var l = new List<Finding>(); Deep.Build(l, elevated); return l; });
            var invTask = Task.Factory.StartNew(() => Inventory.Build(steam, epic));

            var games = new List<Finding>();
            GameLeftovers.Find(games, steam, epic);

            var targets = known.Concat(games).SelectMany(f => f.Targets).ToList();
            int done = 0;
            Parallel.ForEach(targets, new ParallelOptions { MaxDegreeOfParallelism = Threads }, t =>
            {
                Measure(t);
                int d = Interlocked.Increment(ref done);
                if (throttle.Ok()) status("Анализ: " + d + " из " + targets.Count + "…");
            });

            status("Поиск остатков удалённых программ…");
            var left = new List<Finding>();
            Leftovers.Find(left, invTask.Result, status);

            // a known cache inside a leftover folder must not be counted twice
            var leftPaths = left.Select(f => f.Targets[0].Path + "\\").ToList();
            foreach (var f in known)
                f.Targets.RemoveAll(t => leftPaths.Any(lp => t.Path.StartsWith(lp, StringComparison.OrdinalIgnoreCase)));

            status("Глубокий анализ Windows (драйверы, установщики, точки восстановления)…");
            var deep = deepTask.Result;

            var all = new List<Finding>();
            all.AddRange(known);
            all.AddRange(deep);
            all.AddRange(games);
            all.AddRange(left);
            foreach (var f in all) f.Sum();
            return all.Where(f => f.Targets.Count > 0 && (f.Bytes > 0 || f.Denied || f.UnknownSize)).ToList();
        }

        static void Measure(Target t)
        {
            try
            {
                long b, n, newest;
                int r;
                long cutoff = t.MinAgeHours > 0 ? DateTime.UtcNow.AddHours(-t.MinAgeHours).ToFileTimeUtc() : 0;
                switch (t.Mode)
                {
                    case CleanMode.RecycleBin:
                        Native.QueryRecycleBin(out b, out n);
                        t.Bytes = b; t.Files = n;
                        return;
                    case CleanMode.Pattern:
                        r = FastFs.Pattern(t.Path, t.Pattern, cutoff, out b, out n);
                        t.Bytes = b; t.Files = n; t.Denied = r == FastFs.Denied;
                        return;
                    case CleanMode.Custom:
                    case CleanMode.FileList:
                        return; // measured by whoever created it
                    default:
                        r = FastFs.Tree(t.Path, cutoff, out b, out n, out newest);
                        t.Bytes = b; t.Files = n; t.NewestFt = newest; t.Denied = r == FastFs.Denied;
                        return;
                }
            }
            catch { }
        }
    }

    internal sealed class CleanReport
    {
        public long Freed, Files, Failed;
    }

    internal static class Cleaner
    {
        public static CleanReport Run(List<Finding> selected, Action<int, int, string> progress)
        {
            var rep = new CleanReport();
            var targets = selected.SelectMany(f => f.Targets).Where(Safety.IsAllowed).ToList();
            int total = targets.Count, done = 0;

            // 1. empty the Recycle Bin first, so leftovers moved there below are kept
            foreach (var t in targets.Where(x => x.Mode == CleanMode.RecycleBin))
            {
                progress(done, total, "Очистка Корзины…");
                if (Native.EmptyRecycleBin()) { rep.Freed += t.Bytes; rep.Files += t.Files; }
                done++;
            }

            // 2. caches and files: permanent deletion, in parallel
            var direct = targets.Where(x => x.Mode == CleanMode.Contents || x.Mode == CleanMode.Pattern ||
                                            x.Mode == CleanMode.DeleteDir || x.Mode == CleanMode.FileList).ToList();
            Parallel.ForEach(direct, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(8, Scanner.Threads) }, t =>
            {
                var a = new DelAcc();
                try
                {
                    long cutoff = t.MinAgeHours > 0 ? DateTime.UtcNow.AddHours(-t.MinAgeHours).ToFileTimeUtc() : 0;
                    switch (t.Mode)
                    {
                        case CleanMode.Pattern: FastFs.DeletePattern(t.Path, t.Pattern, cutoff, a); break;
                        case CleanMode.FileList: FastFs.DeleteFiles(t.FileList, a); break;
                        default:
                            FastFs.DeleteContents(t.Path, cutoff, a);
                            if (t.Mode == CleanMode.DeleteDir) FastFs.RemoveDir(t.Path);
                            break;
                    }
                }
                catch { }
                Interlocked.Add(ref rep.Freed, a.Bytes);
                Interlocked.Add(ref rep.Files, a.Files);
                Interlocked.Add(ref rep.Failed, a.Failed);
                int d = Interlocked.Increment(ref done);
                progress(d, total, "Удаление файлов: " + d + " из " + total + "…");
            });

            // 3. protected system folders (Windows.old etc.): take ownership, then delete
            foreach (var t in targets.Where(x => x.Mode == CleanMode.ForceDir))
            {
                progress(done, total, "Удаление " + t.Path + " (может занять несколько минут)…");
                var a = new DelAcc();
                try { ForceDelete(t.Path, a); } catch { }
                rep.Freed += a.Bytes; rep.Files += a.Files; rep.Failed += a.Failed;
                done++;
            }

            // 4. leftovers: to the Recycle Bin, one by one (shell API)
            foreach (var t in targets.Where(x => x.Mode == CleanMode.Recycle))
            {
                progress(done, total, "Перемещение в Корзину: " + Path.GetFileName(t.Path) + "…");
                try
                {
                    Native.Recycle(t.Path);
                    if (!Directory.Exists(t.Path)) { rep.Freed += t.Bytes; rep.Files += t.Files; }
                    else rep.Failed++;
                }
                catch { rep.Failed++; }
                done++;
            }

            // 5. system actions (drivers, restore points, DISM...) last: they are the slowest
            foreach (var t in targets.Where(x => x.Mode == CleanMode.Custom && x.Run != null))
            {
                progress(done, total, "Выполняется: " + t.Display + "…");
                try
                {
                    long freed = t.Run(t);
                    rep.Freed += freed;
                    if (freed > 0) rep.Files += t.Files; else rep.Failed++;
                }
                catch { rep.Failed++; }
                done++;
            }
            progress(total, total, "Готово");
            return rep;
        }

        static void ForceDelete(string path, DelAcc a)
        {
            FastFs.DeleteContents(path, 0, a);
            FastFs.RemoveDir(path);
            if (!Directory.Exists(path)) return;

            // owned by TrustedInstaller: give Administrators ownership and full access, then retry
            string icacls = SysTool.Exe("icacls.exe");
            SysTool.Run(icacls, "\"" + path + "\" /setowner *S-1-5-32-544 /T /C /Q", 60 * 60 * 1000);
            SysTool.Run(icacls, "\"" + path + "\" /grant *S-1-5-32-544:F /T /C /Q", 60 * 60 * 1000);
            var b = new DelAcc();
            FastFs.DeleteContents(path, 0, b);
            FastFs.RemoveDir(path);
            a.Bytes += b.Bytes; a.Files += b.Files; a.Failed = b.Failed;
        }
    }

    /// <summary>Last line of defence: never touch system roots or user folders themselves.</summary>
    internal static class Safety
    {
        static readonly HashSet<string> Critical = BuildCritical();

        // the only folders directly in a drive root that may be removed
        static readonly HashSet<string> RootJunk = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Windows.old", "$Windows.~BT", "$Windows.~WS", "$WINDOWS.~Q", "$Windows.~LS", "$GetCurrent",
            "$SysReset", "ESD", "Windows10Upgrade", "$WinREAgent", "NVIDIA", "AMD"
        };

        static HashSet<string> BuildCritical()
        {
            var s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Action<string> add = p => { if (!string.IsNullOrEmpty(p)) s.Add(p.TrimEnd('\\')); };
            add(P.Win); add(Path.Combine(P.Win, "System32")); add(Path.Combine(P.Win, "SysWOW64"));
            add(Path.Combine(P.Win, "WinSxS")); add(Path.Combine(P.Win, "Installer"));
            add(Path.Combine(P.Win, @"System32\DriverStore")); add(Path.Combine(P.Win, @"System32\DriverStore\FileRepository"));
            add(P.PF64); add(P.PF86); add(P.PD); add(P.Home); add(P.L); add(P.R); add(P.LL); add(P.Users);
            foreach (Environment.SpecialFolder f in Enum.GetValues(typeof(Environment.SpecialFolder)))
            {
                if (f == Environment.SpecialFolder.InternetCache) continue;
                try { add(Environment.GetFolderPath(f)); } catch { }
            }
            return s;
        }

        public static bool IsAllowed(Target t)
        {
            if (t.Mode == CleanMode.RecycleBin || t.Mode == CleanMode.Custom) return true;
            string p = (t.Path ?? "").TrimEnd('\\');
            if (p.Length < 4 || !Path.IsPathRooted(p) || p.StartsWith(@"\\")) return false;   // never a drive root or network
            if (t.Mode == CleanMode.Pattern)
                return !string.IsNullOrEmpty(t.Pattern) && t.Pattern != "*" && t.Pattern != "*.*";
            if (t.Mode == CleanMode.FileList) return t.FileList != null;
            if (Critical.Contains(p)) return false;
            int depth = p.Split('\\').Length;
            if (depth == 2 && !RootJunk.Contains(Path.GetFileName(p))) return false;        // C:\something
            if (t.Mode == CleanMode.Recycle || t.Mode == CleanMode.DeleteDir) return depth >= 3;
            return true;
        }
    }
}
