using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ShitCleaner
{
    internal sealed class SteamLib
    {
        public string Root, Apps;
        public int Manifests;
        public readonly HashSet<string> InstallDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Steam client location, libraries and installed games (read from its own manifests).</summary>
    internal sealed class SteamInfo
    {
        public string Root;
        public readonly List<SteamLib> Libs = new List<SteamLib>();
        public readonly HashSet<string> AppIds = new HashSet<string>();
        public readonly List<string> Names = new List<string>();

        static readonly Regex PathRx = new Regex("\"path\"\\s*\"([^\"]+)\"", RegexOptions.IgnoreCase);
        static readonly Regex DirRx = new Regex("\"installdir\"\\s*\"([^\"]+)\"", RegexOptions.IgnoreCase);
        static readonly Regex NameRx = new Regex("\"name\"\\s*\"([^\"]+)\"", RegexOptions.IgnoreCase);

        public static SteamInfo Load()
        {
            var s = new SteamInfo();
            try
            {
                string root = Reg.Str(RegistryHive.CurrentUser, RegistryView.Default, @"Software\Valve\Steam", "SteamPath")
                              ?? Reg.Str(RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\Valve\Steam", "InstallPath")
                              ?? Reg.Str(RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Valve\Steam", "InstallPath");
                if (root == null) return s;
                root = root.Replace('/', '\\').TrimEnd('\\');
                if (!Directory.Exists(root)) return s;
                s.Root = root;

                var libs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { root };
                foreach (var vdf in new[] { Path.Combine(root, @"steamapps\libraryfolders.vdf"), Path.Combine(root, @"config\libraryfolders.vdf") })
                {
                    if (!File.Exists(vdf)) continue;
                    foreach (Match m in PathRx.Matches(File.ReadAllText(vdf)))
                        libs.Add(m.Groups[1].Value.Replace("\\\\", "\\").TrimEnd('\\'));
                }

                foreach (var lib in libs)
                {
                    string apps = Path.Combine(lib, "steamapps");
                    if (!Directory.Exists(apps)) continue;
                    var sl = new SteamLib { Root = lib, Apps = apps };
                    foreach (var acf in FastFs.Files(apps, "appmanifest_*.acf"))
                    {
                        try
                        {
                            string fn = Path.GetFileNameWithoutExtension(acf);
                            s.AppIds.Add(fn.Substring("appmanifest_".Length));
                            string text = File.ReadAllText(acf);
                            var d = DirRx.Match(text);
                            if (d.Success) sl.InstallDirs.Add(d.Groups[1].Value);
                            var n = NameRx.Match(text);
                            if (n.Success) s.Names.Add(n.Groups[1].Value);
                            sl.Manifests++;
                        }
                        catch { }
                    }
                    s.Libs.Add(sl);
                }
            }
            catch { }
            return s;
        }
    }

    /// <summary>Epic Games Launcher installs (from its manifests).</summary>
    internal sealed class EpicInfo
    {
        public readonly List<string> Installs = new List<string>();
        public readonly List<string> Names = new List<string>();

        static readonly Regex LocRx = new Regex("\"InstallLocation\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
        static readonly Regex NameRx = new Regex("\"DisplayName\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");

        public static EpicInfo Load()
        {
            var e = new EpicInfo();
            try
            {
                var files = new List<string>();
                string man = Path.Combine(P.PD, @"Epic\EpicGamesLauncher\Data\Manifests");
                if (Directory.Exists(man)) files.AddRange(FastFs.Files(man, "*.item"));
                string dat = Path.Combine(P.PD, @"Epic\UnrealEngineLauncher\LauncherInstalled.dat");
                if (File.Exists(dat)) files.Add(dat);

                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var f in files)
                {
                    try
                    {
                        string text = File.ReadAllText(f);
                        foreach (Match m in LocRx.Matches(text))
                        {
                            string p = Unescape(m.Groups[1].Value).Replace('/', '\\').TrimEnd('\\');
                            if (p.Length > 3 && seen.Add(p)) e.Installs.Add(p);
                        }
                        foreach (Match m in NameRx.Matches(text)) e.Names.Add(Unescape(m.Groups[1].Value));
                    }
                    catch { }
                }
            }
            catch { }
            return e;
        }

        static string Unescape(string s) { return s.Replace("\\\\", "\\").Replace("\\/", "/").Replace("\\\"", "\""); }
    }

    internal static class Reg
    {
        public static string Str(RegistryHive hive, RegistryView view, string key, string name)
        {
            try
            {
                using (var b = RegistryKey.OpenBaseKey(hive, view))
                using (var k = b.OpenSubKey(key))
                {
                    if (k == null) return null;
                    var v = k.GetValue(name) as string;
                    return string.IsNullOrEmpty(v) ? null : v;
                }
            }
            catch { return null; }
        }
    }

    /// <summary>Game folders and downloads that no launcher knows about any more.</summary>
    internal static class GameLeftovers
    {
        public static void Find(List<Finding> list, SteamInfo steam, EpicInfo epic)
        {
            foreach (var lib in steam.Libs)
            {
                // steamapps\common\<game> without an appmanifest = game removed from Steam, files stayed
                string common = Path.Combine(lib.Apps, "common");
                if (lib.Manifests > 0 && Directory.Exists(common))
                {
                    foreach (var d in FastFs.ListDirs(common))
                    {
                        if ((d.Attr & Native.ATTR_REPARSE) != 0 || lib.InstallDirs.Contains(d.Name)) continue;
                        var f = New("Steam: " + d.Name, "Игра удалена из Steam, а папка осталась · " + common, false);
                        f.Targets.Add(new Target(common + "\\" + d.Name, CleanMode.Recycle));
                        list.Add(f);
                    }
                }

                // unfinished downloads of games that are not installed
                string dl = Path.Combine(lib.Apps, "downloading");
                foreach (var d in FastFs.ListDirs(dl))
                {
                    if ((d.Attr & Native.ATTR_REPARSE) != 0 || !IsNumber(d.Name) || steam.AppIds.Contains(d.Name)) continue;
                    var f = New("Steam: брошенная загрузка #" + d.Name, "Недокачанная игра, которой больше нет в библиотеке", true);
                    f.Targets.Add(new Target(dl + "\\" + d.Name, CleanMode.DeleteDir));
                    list.Add(f);
                }

                // Workshop mods of games that are not installed
                string ws = Path.Combine(lib.Apps, @"workshop\content");
                foreach (var d in FastFs.ListDirs(ws))
                {
                    if ((d.Attr & Native.ATTR_REPARSE) != 0 || !IsNumber(d.Name) || steam.AppIds.Contains(d.Name)) continue;
                    var f = New("Steam Workshop: моды удалённой игры #" + d.Name, "Моды игры, которая больше не установлена", false);
                    f.Targets.Add(new Target(ws + "\\" + d.Name, CleanMode.DeleteDir));
                    list.Add(f);
                }
            }

            // Epic: folders next to installed Epic games (only inside a folder named "...Epic...")
            var installed = new HashSet<string>(epic.Installs, StringComparer.OrdinalIgnoreCase);
            var parents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var inst in epic.Installs)
            {
                string parent = Path.GetDirectoryName(inst);
                if (parent != null && Path.GetFileName(parent).IndexOf("epic", StringComparison.OrdinalIgnoreCase) >= 0)
                    parents.Add(parent);
            }
            foreach (var parent in parents)
            {
                foreach (var d in FastFs.ListDirs(parent))
                {
                    string full = parent + "\\" + d.Name;
                    if ((d.Attr & Native.ATTR_REPARSE) != 0 || installed.Contains(full)) continue;
                    string n = d.Name.ToLowerInvariant();
                    if (n.Contains("epic") || n.Contains("launcher") || n.Contains("directx")) continue;
                    var f = New("Epic Games: " + d.Name, "Игры нет в Epic Games Launcher, а папка осталась · " + parent, false);
                    f.Targets.Add(new Target(full, CleanMode.Recycle));
                    f.AdminToDelete = full.StartsWith(P.PF64, StringComparison.OrdinalIgnoreCase) || full.StartsWith(P.PF86, StringComparison.OrdinalIgnoreCase);
                    list.Add(f);
                }
            }
        }

        static Finding New(string name, string note, bool rec)
        {
            return new Finding { Group = Groups.Games, Name = name, Note = note, Safe = rec };
        }

        static bool IsNumber(string s)
        {
            if (s.Length == 0) return false;
            foreach (char c in s) if (c < '0' || c > '9') return false;
            return true;
        }
    }
}
