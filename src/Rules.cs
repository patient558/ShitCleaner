using System;
using System.Collections.Generic;
using System.IO;

namespace ShitCleaner
{
    /// <summary>Known places where Windows, drivers, browsers and apps keep regenerable junk.</summary>
    internal sealed class Rules
    {
        static readonly string[] ChromiumCaches =
        {
            "Cache", "Code Cache", "GPUCache", "DawnCache", "DawnGraphiteCache", "DawnWebGPUCache",
            "GrShaderCache", "GraphiteDawnCache", "ShaderCache"
        };

        const string BrowserNote = "Кэш страниц, скриптов и GPU. Закройте браузер перед очисткой";
        const string AppNote = "Кэш приложения, пересоздаётся автоматически";
        const string GpuNote = "Пересоздаётся видеодрайвером; в первые минуты игр возможны микрофризы";
        const string DevNote = "Скачается заново при следующей сборке";

        readonly List<Finding> list;
        readonly HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        Rules(List<Finding> list) { this.list = list; }

        public static void Build(List<Finding> list, SteamInfo steam)
        {
            var r = new Rules(list);
            r.SystemJunk();
            r.Gpu(steam);
            r.Browsers();
            r.Apps(steam);
            r.Dev();
        }

        // ---------- helpers ----------

        Finding New(string group, string name, string note, bool rec, params string[] procs)
        {
            return new Finding { Group = group, Name = name, Note = note, Safe = rec, Processes = procs };
        }

        void Commit(Finding f) { if (f.Targets.Count > 0) list.Add(f); }

        void Dir(Finding f, string path, int minAgeHours = 0)
        {
            if (string.IsNullOrEmpty(path)) return;
            path = path.TrimEnd('\\');
            if (!seen.Add(path) || !Directory.Exists(path)) return;
            f.Targets.Add(new Target(path, CleanMode.Contents) { MinAgeHours = minAgeHours });
        }

        void Files(Finding f, string dir, params string[] patterns)
        {
            if (!Directory.Exists(dir)) return;
            foreach (var p in patterns)
                if (seen.Add(dir + "\\" + p))
                    f.Targets.Add(new Target(dir, CleanMode.Pattern) { Pattern = p });
        }

        /// <summary>Chromium/Electron caches in root and in each profile folder under it.</summary>
        void Chromium(Finding f, string root)
        {
            if (!Directory.Exists(root)) return;
            Caches(f, root);
            foreach (var sub in FastFs.SubDirs(root))
            {
                string name = Path.GetFileName(sub);
                if (Array.IndexOf(ChromiumCaches, name) >= 0) continue;
                Caches(f, sub);
            }
        }

        void Caches(Finding f, string dir)
        {
            foreach (var c in ChromiumCaches) Dir(f, Path.Combine(dir, c));
        }

        static string Downloads()
        {
            string p = Reg.Str(Microsoft.Win32.RegistryHive.CurrentUser, Microsoft.Win32.RegistryView.Default,
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders", "{374DE290-123F-4565-9164-39C4925E467B}");
            p = string.IsNullOrEmpty(p) ? Path.Combine(P.Home, "Downloads") : Environment.ExpandEnvironmentVariables(p);
            return p.TrimEnd('\\');
        }

        static string L(string rel) { return Path.Combine(P.L, rel); }
        static string R(string rel) { return Path.Combine(P.R, rel); }
        static string LL(string rel) { return Path.Combine(P.LL, rel); }
        static string PD(string rel) { return Path.Combine(P.PD, rel); }
        static string W(string rel) { return Path.Combine(P.Win, rel); }

        // ---------- groups ----------

        void SystemJunk()
        {
            const string G = Groups.Sys;

            var f = New(G, "Временные файлы пользователя", "Папка TEMP, файлы старше суток", true);
            Dir(f, Path.GetTempPath(), 24);
            Dir(f, L("Temp"), 24);
            Commit(f);

            f = New(G, "Временные файлы Windows", @"Windows\Temp, SystemTemp и TEMP системных служб, файлы старше суток", true);
            Dir(f, W("Temp"), 24);
            Dir(f, W("SystemTemp"), 24);
            Dir(f, W(@"ServiceProfiles\LocalService\AppData\Local\Temp"), 24);
            Dir(f, W(@"ServiceProfiles\NetworkService\AppData\Local\Temp"), 24);
            Dir(f, W(@"System32\config\systemprofile\AppData\Local\Temp"), 24);
            Commit(f);

            f = New(G, "Временные файлы приложений Microsoft Store", "TempState и веб-кэш приложений из Store", true);
            foreach (var pkg in FastFs.SubDirs(L("Packages")))
            {
                Dir(f, Path.Combine(pkg, "TempState"));
                Dir(f, Path.Combine(pkg, @"AC\INetCache"));
                Dir(f, Path.Combine(pkg, @"AC\Temp"));
            }
            Commit(f);

            f = New(G, "Старые установщики в «Загрузках»", "Файлы .exe и .msi в папке «Загрузки» старше 30 дней — проверьте, не нужны ли", false);
            string dl = Downloads();
            if (Directory.Exists(dl))
                foreach (var pat in new[] { "*.exe", "*.msi" })
                    if (seen.Add(dl + "\\" + pat))
                        f.Targets.Add(new Target(dl, CleanMode.Pattern) { Pattern = pat, MinAgeHours = 30 * 24 });
            Commit(f);

            f = New(G, "Загрузки Центра обновления", "Уже установленные пакеты обновлений; при необходимости Windows скачает заново", true);
            Dir(f, W(@"SoftwareDistribution\Download"));
            Commit(f);

            f = New(G, "Кэш оптимизации доставки", "Копии обновлений для раздачи другим компьютерам", true);
            Dir(f, W(@"ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization\Cache"));
            Commit(f);

            f = New(G, "Отчёты об ошибках", "Отчёты Windows Error Reporting", true);
            Dir(f, PD(@"Microsoft\Windows\WER\ReportArchive"));
            Dir(f, PD(@"Microsoft\Windows\WER\ReportQueue"));
            Dir(f, PD(@"Microsoft\Windows\WER\Temp"));
            Dir(f, L(@"Microsoft\Windows\WER"));
            Commit(f);

            f = New(G, "Дампы памяти и сбоев", "Снимки памяти после падений программ и системы", true);
            Dir(f, L("CrashDumps"));
            Dir(f, W("Minidump"));
            Dir(f, W("LiveKernelReports"));
            Files(f, P.Win, "MEMORY.DMP");
            Commit(f);

            f = New(G, "Кэш эскизов и значков", "Проводник пересоздаст сам; занятые файлы пропускаются", true);
            Files(f, L(@"Microsoft\Windows\Explorer"), "thumbcache_*.db", "iconcache_*.db");
            Commit(f);

            f = New(G, "Временные файлы Интернета", "INetCache (используется старыми компонентами Windows)", true);
            Dir(f, L(@"Microsoft\Windows\INetCache"));
            Commit(f);

            f = New(G, "Журналы и логи Windows", "Windows\\Logs, журналы установки (Panther), телеметрия, логи OneDrive — старше суток", true);
            Dir(f, W("Logs"), 24);
            Dir(f, W("Panther"), 24);
            Dir(f, W(@"System32\LogFiles\setupcln"), 24);
            Dir(f, PD(@"Microsoft\Diagnosis\ETLLogs"), 24);
            Dir(f, L(@"Microsoft\OneDrive\logs"), 24);
            Dir(f, L(@"Microsoft\OneDrive\setup\logs"), 24);
            Commit(f);

            f = New(G, "Распакованные установщики драйверов", @"C:\NVIDIA, C:\AMD и загрузки драйверов NVIDIA — остаются после установки", true);
            Dir(f, Path.Combine(P.SysDrive, "NVIDIA"));
            Dir(f, Path.Combine(P.SysDrive, "AMD"));
            Dir(f, PD(@"NVIDIA Corporation\Downloader"));
            Commit(f);

            f = New(G, "Корзина", "Файлы, которые вы удалили. Проверьте перед очисткой", false);
            f.Targets.Add(new Target("shell:RecycleBinFolder", CleanMode.RecycleBin));
            list.Add(f);
        }

        void Gpu(SteamInfo steam)
        {
            const string G = Groups.Gpu;

            var f = New(G, "DirectX", GpuNote, true);
            Dir(f, L("D3DSCache"));
            Commit(f);

            f = New(G, "NVIDIA", GpuNote, true);
            Dir(f, L(@"NVIDIA\DXCache"));
            Dir(f, L(@"NVIDIA\GLCache"));
            Dir(f, L(@"NVIDIA\OptixCache"));
            Dir(f, L(@"NVIDIA Corporation\NV_Cache"));
            Dir(f, LL(@"NVIDIA\PerDriverVersion\DXCache"));
            Dir(f, LL(@"NVIDIA\PerDriverVersion\GLCache"));
            Dir(f, PD(@"NVIDIA Corporation\NV_Cache"));
            Commit(f);

            f = New(G, "AMD", GpuNote, true);
            foreach (var root in new[] { P.L, P.LL })
                foreach (var c in new[] { "DxCache", "DxcCache", "Dx9Cache", "GLCache", "OglCache", "VkCache" })
                    Dir(f, Path.Combine(root, "AMD", c));
            Commit(f);

            f = New(G, "Intel", GpuNote, true);
            Dir(f, LL(@"Intel\ShaderCache"));
            Dir(f, L(@"Intel\ShaderCache"));
            Commit(f);

            f = New(G, "Steam — шейдеры игр", "Steam докачает/пересоберёт при запуске игры", true, "steam");
            foreach (var lib in steam.Libs) Dir(f, Path.Combine(lib.Apps, "shadercache"));
            Commit(f);
        }

        void Browsers()
        {
            const string G = Groups.Browsers;
            Chromium(G, "Google Chrome", L(@"Google\Chrome\User Data"), "chrome");
            Chromium(G, "Microsoft Edge", L(@"Microsoft\Edge\User Data"), "msedge");
            Chromium(G, "Brave", L(@"BraveSoftware\Brave-Browser\User Data"), "brave");
            Chromium(G, "Яндекс Браузер", L(@"Yandex\YandexBrowser\User Data"), "browser");
            Chromium(G, "Vivaldi", L(@"Vivaldi\User Data"), "vivaldi");
            Chromium(G, "Chromium", L(@"Chromium\User Data"), "chromium");

            var f = New(G, "Opera / Opera GX", BrowserNote, true, "opera");
            foreach (var v in new[] { "Opera Stable", "Opera GX Stable" })
            {
                Chromium(f, R(Path.Combine("Opera Software", v)));
                Chromium(f, L(Path.Combine("Opera Software", v)));
            }
            Commit(f);

            f = New(G, "Mozilla Firefox", BrowserNote, true, "firefox");
            foreach (var prof in FastFs.SubDirs(L(@"Mozilla\Firefox\Profiles")))
            {
                Dir(f, Path.Combine(prof, "cache2"));
                Dir(f, Path.Combine(prof, "startupCache"));
                Dir(f, Path.Combine(prof, "thumbnails"));
                Dir(f, Path.Combine(prof, "jumpListCache"));
            }
            Commit(f);

            // offline data of websites; can grow to gigabytes
            f = New(G, "Офлайн-кэш сайтов (Service Worker)", "Сайты скачают заново; офлайн-режим веб-приложений сбросится. Закройте браузеры", false,
                "chrome", "msedge", "brave", "browser", "vivaldi", "opera");
            foreach (var ud in new[] { L(@"Google\Chrome\User Data"), L(@"Microsoft\Edge\User Data"), L(@"BraveSoftware\Brave-Browser\User Data"),
                                       L(@"Yandex\YandexBrowser\User Data"), L(@"Vivaldi\User Data"), R(@"Opera Software\Opera Stable"), R(@"Opera Software\Opera GX Stable") })
            {
                Dir(f, Path.Combine(ud, @"Service Worker\CacheStorage"));
                Dir(f, Path.Combine(ud, @"Service Worker\ScriptCache"));
                foreach (var prof in FastFs.SubDirs(ud))
                {
                    Dir(f, Path.Combine(prof, @"Service Worker\CacheStorage"));
                    Dir(f, Path.Combine(prof, @"Service Worker\ScriptCache"));
                }
            }
            Commit(f);
        }

        void Chromium(string group, string name, string userData, string proc)
        {
            var f = New(group, name, BrowserNote, true, proc);
            Chromium(f, userData);
            Commit(f);
        }

        void Apps(SteamInfo steam)
        {
            const string G = Groups.Apps;

            var f = New(G, "Discord", AppNote, true, "Discord", "DiscordPTB", "DiscordCanary");
            Chromium(f, R("discord"));
            Chromium(f, R("discordptb"));
            Chromium(f, R("discordcanary"));
            Commit(f);

            foreach (var code in new[] { new[] { "Code", "Visual Studio Code" }, new[] { "Cursor", "Cursor" } })
            {
                f = New(G, code[1], AppNote, true, code[0]);
                Chromium(f, R(code[0]));
                Dir(f, R(code[0] + @"\CachedData"));
                Dir(f, R(code[0] + @"\CachedExtensionVSIXs"));
                Dir(f, R(code[0] + @"\logs"));
                Commit(f);
            }

            f = New(G, "Slack", AppNote, true, "slack");
            Chromium(f, R("Slack"));
            Commit(f);

            f = New(G, "Microsoft Teams (классический)", AppNote, true, "Teams");
            Chromium(f, R(@"Microsoft\Teams"));
            Commit(f);

            f = New(G, "Notion", AppNote, true, "Notion");
            Chromium(f, R("Notion"));
            Commit(f);

            f = New(G, "Spotify", "Кэш музыки и интерфейса, скачается заново", true, "Spotify");
            Dir(f, L(@"Spotify\Data"));
            Chromium(f, L(@"Spotify\Browser"));
            Commit(f);

            f = New(G, "Steam (клиент)", "Веб-кэш, логи, дампы и временные файлы загрузок", true, "steam", "steamwebhelper");
            if (steam.Root != null)
            {
                Dir(f, Path.Combine(steam.Root, @"appcache\httpcache"));
                Dir(f, Path.Combine(steam.Root, "logs"));
                Dir(f, Path.Combine(steam.Root, "dumps"));
            }
            Chromium(f, L(@"Steam\htmlcache"));
            foreach (var lib in steam.Libs) Dir(f, Path.Combine(lib.Apps, "temp"));
            Commit(f);

            f = New(G, "Epic Games Launcher", "Веб-кэш и логи лаунчера", true, "EpicGamesLauncher", "EpicWebHelper");
            string saved = L(@"EpicGamesLauncher\Saved");
            foreach (var d in FastFs.SubDirs(saved))
                if (Path.GetFileName(d).StartsWith("webcache", StringComparison.OrdinalIgnoreCase)) Dir(f, d);
            Dir(f, Path.Combine(saved, "Logs"));
            Commit(f);

            f = New(G, "Battle.net", "Кэш лаунчера Blizzard", true, "Battle.net");
            Dir(f, L(@"Battle.net\Cache"));
            Dir(f, L(@"Battle.net\BrowserCaches"));
            Commit(f);

            f = New(G, "Telegram — кэш медиа", "Просмотренные фото и видео; при открытии чата скачаются снова", true, "Telegram");
            Dir(f, R(@"Telegram Desktop\tdata\user_data"));
            Dir(f, R(@"Telegram Desktop\tdata\emoji"));
            Commit(f);

            f = New(G, "iTunes — прошивки iPhone/iPad", "Скачанные файлы прошивок .ipsw", true, "iTunes");
            Dir(f, R(@"Apple Computer\iTunes\iPhone Software Updates"));
            Dir(f, R(@"Apple Computer\iTunes\iPad Software Updates"));
            Commit(f);

            f = New(G, "iTunes — резервные копии iPhone", "Бэкапы телефона! Удаляйте, только если они точно не нужны", false, "iTunes");
            Dir(f, R(@"Apple Computer\MobileSync\Backup"));
            Commit(f);

            f = New(G, "Java","Кэш загруженных Java-апплетов", true);
            Dir(f, LL(@"Sun\Java\Deployment\cache"));
            Commit(f);

            f = New(G, "Adobe — медиа-кэш", "Кэш Premiere / After Effects; пересоздаётся, но не мгновенно", false, "Adobe Premiere Pro", "AfterFX");
            Dir(f, R(@"Adobe\Common\Media Cache Files"));
            Dir(f, R(@"Adobe\Common\Media Cache"));
            Commit(f);
        }

        void Dev()
        {
            const string G = Groups.Dev;
            Simple(G, "npm", DevNote, L("npm-cache"));
            Simple(G, "Yarn", DevNote, L(@"Yarn\Cache"));
            Simple(G, "pip", DevNote, L(@"pip\cache"));
            var f = New(G, "NuGet (HTTP-кэш)", DevNote, false);
            Dir(f, L(@"NuGet\v3-cache"));
            Dir(f, L(@"NuGet\plugins-cache"));
            Commit(f);
            Simple(G, "NuGet (пакеты)", "Все скачанные пакеты .NET; проекты восстановят нужные", Path.Combine(P.Home, @".nuget\packages"));
            Simple(G, "Gradle", DevNote, Path.Combine(P.Home, @".gradle\caches"));
            Simple(G, "Go", DevNote, L("go-build"));
            Simple(G, "Cargo (Rust)", DevNote, Path.Combine(P.Home, @".cargo\registry\cache"));
        }

        void Simple(string group, string name, string note, string dir)
        {
            var f = New(group, name, note, false);
            Dir(f, dir);
            Commit(f);
        }
    }
}
