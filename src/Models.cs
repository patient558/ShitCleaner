using System;
using System.Collections.Generic;
using System.IO;

namespace ShitCleaner
{
    internal enum CleanMode
    {
        Contents,    // delete everything inside the folder, keep the folder
        Pattern,     // delete top-level files matching a wildcard
        DeleteDir,   // delete the folder permanently
        Recycle,     // move the folder to the Recycle Bin
        RecycleBin,  // empty the Recycle Bin
        FileList,    // delete an explicit list of files
        ForceDir,    // take ownership (admin) and delete the folder permanently
        Custom       // a system action (DISM, powercfg, restore points...)
    }

    internal sealed class Target
    {
        public string Path;
        public CleanMode Mode;
        public string Pattern;
        public int MinAgeHours;

        public long Bytes, Files, NewestFt;
        public bool Denied;

        public List<string> FileList;           // FileList mode
        public string Label;                     // Custom mode: shown instead of a path
        public Func<Target, long> Run;           // Custom mode: performs the action, returns freed bytes

        public Target(string path, CleanMode mode) { Path = path; Mode = mode; }

        public string Display
        {
            get
            {
                if (Mode == CleanMode.RecycleBin) return "Корзина (все диски)";
                if (Mode == CleanMode.Pattern) return Path + "\\" + Pattern;
                if (Mode == CleanMode.Custom) return Label ?? Path;
                if (Mode == CleanMode.FileList) return Path + "  (" + (FileList == null ? 0 : FileList.Count) + " файлов)";
                return Path;
            }
        }
    }

    internal sealed class Finding
    {
        public string Group, Name, Note;
        public bool Safe;            // shown as "Безопасно" / "Проверьте"; nothing is pre-checked
        public bool AdminToDelete;
        public bool UnknownSize;     // size can't be measured quickly (e.g. DISM)
        public string[] Processes = new string[0];
        public readonly List<Target> Targets = new List<Target>();

        public long Bytes, Files;
        public bool Denied;

        public void Sum()
        {
            Bytes = 0; Files = 0; Denied = false;
            foreach (var t in Targets)
            {
                Bytes += t.Bytes;
                Files += t.Files;
                if (t.Denied) Denied = true;
            }
        }
    }

    internal static class Groups
    {
        public const string Sys = "Система Windows";
        public const string Deep = "Глубокая очистка Windows";
        public const string Gpu = "Кэш шейдеров (видеокарта)";
        public const string Browsers = "Браузеры";
        public const string Apps = "Приложения и лаунчеры";
        public const string Games = "Остатки игр";
        public const string Leftovers = "Остатки удалённых программ";
        public const string Dev = "Кэши для разработчиков";

        public static readonly string[] Order = { Sys, Deep, Gpu, Browsers, Apps, Games, Leftovers, Dev };

        public static int Index(string g)
        {
            int i = Array.IndexOf(Order, g);
            return i < 0 ? Order.Length : i;
        }
    }

    internal static class P
    {
        public static readonly string L = F(Environment.SpecialFolder.LocalApplicationData);
        public static readonly string R = F(Environment.SpecialFolder.ApplicationData);
        public static readonly string Home = F(Environment.SpecialFolder.UserProfile);
        public static readonly string LL = Path.Combine(Home, "AppData", "LocalLow");
        public static readonly string PD = F(Environment.SpecialFolder.CommonApplicationData);
        public static readonly string Win = F(Environment.SpecialFolder.Windows);
        public static readonly string SysDrive = Path.GetPathRoot(Win);
        public static readonly string PF64 = Pf64();
        public static readonly string PF86 = F(Environment.SpecialFolder.ProgramFilesX86);
        public static readonly string Users = Path.GetDirectoryName(Home);

        static string F(Environment.SpecialFolder f) { return Environment.GetFolderPath(f).TrimEnd('\\'); }

        static string Pf64()
        {
            // a 32-bit process on 64-bit Windows (e.g. x86 emulation on ARM64) would get the x86 folder otherwise
            string s = Environment.GetEnvironmentVariable("ProgramW6432");
            if (string.IsNullOrEmpty(s)) s = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            return s.TrimEnd('\\');
        }
    }

    internal sealed class Throttle
    {
        readonly int ms;
        int last;
        public Throttle(int ms) { this.ms = ms; last = Environment.TickCount - ms; }
        public bool Ok()
        {
            int now = Environment.TickCount;
            if (unchecked(now - last) < ms) return false;
            last = now;
            return true;
        }
    }

    internal static class Fmt
    {
        static readonly string[] Units = { "Б", "КБ", "МБ", "ГБ", "ТБ" };

        public static string Size(long b)
        {
            if (b < 1024) return b + " Б";
            double v = b; int i = 0;
            while (v >= 1024 && i < Units.Length - 1) { v /= 1024; i++; }
            return v.ToString(v < 10 ? "0.##" : v < 100 ? "0.#" : "0") + " " + Units[i];
        }

        public static string Plural(long n, string one, string few, string many)
        {
            long m100 = n % 100, m10 = n % 10;
            if (m100 >= 11 && m100 <= 14) return n + " " + many;
            if (m10 == 1) return n + " " + one;
            if (m10 >= 2 && m10 <= 4) return n + " " + few;
            return n + " " + many;
        }

        public static string Age(long ft)
        {
            if (ft <= 0) return "давно";
            double days = (DateTime.UtcNow - DateTime.FromFileTimeUtc(ft)).TotalDays;
            if (days < 60) return Plural((long)days, "день", "дня", "дней");
            if (days < 730) return Plural((long)(days / 30.4), "месяц", "месяца", "месяцев");
            return Plural((long)(days / 365.25), "год", "года", "лет");
        }
    }
}
