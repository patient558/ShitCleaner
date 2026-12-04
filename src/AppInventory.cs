using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace ShitCleaner
{
    internal sealed class InstalledApp
    {
        public string Name, Publisher, Version, Location, Command, Key, Package, Family, Portable;
        public RegistryHive Hive;
        public RegistryView View;
        public bool Msi;
        public string Exe, Arguments, IconExe;
        public string IconPath;
        public int IconIndex;
        public long EstimatedBytes;
        public string SizeText = "…";
        public int ImageIndex;

        public string Type
        {
            get { return Portable != null ? "Portable" : Package != null ? "Microsoft Store" : Msi ? "MSI" : "Win32"; }
        }

        public bool CanUninstall { get { return Package != null || Exe != null; } }

        public bool RegistrationGone()
        {
            if (Package != null)
            {
                var lines = new List<string>();
                return AppInventory.RunAppx("Get-AppxPackage | Where-Object { $_.PackageFullName -eq '" +
                    Package.Replace("'", "''") + "' } | ForEach-Object { $_.PackageFullName }", lines, 30000) == 0 &&
                    lines.Count == 0;
            }

            foreach (var view in AppInventory.Views)
            {
                using (var root = RegistryKey.OpenBaseKey(Hive, view))
                using (var key = root.OpenSubKey(Key))
                    if (key != null && Name.Equals(key.GetValue("DisplayName") as string, StringComparison.OrdinalIgnoreCase))
                        return false;
            }
            return true;
        }

        public bool WaitForRegistrationRemoval()
        {
            if (Package != null || Msi) return RegistrationGone();
            var elapsed = Stopwatch.StartNew();
            do
            {
                if (RegistrationGone()) return true;
                Thread.Sleep(250);
            } while (elapsed.ElapsedMilliseconds < 8000);
            return RegistrationGone();
        }

        public int Uninstall()
        {
            if (Package != null)
                return AppInventory.RunAppx("Remove-AppxPackage -Package '" + Package.Replace("'", "''") + "'",
                    new List<string>(), 10 * 60 * 1000);

            if (Hive == RegistryHive.CurrentUser && !Msi && Program.IsElevated())
                return UserUninstaller.Run(Exe, Arguments);

            using (var process = Process.Start(new ProcessStartInfo(Exe, Arguments)
            {
                UseShellExecute = true,
                Verb = Hive == RegistryHive.LocalMachine && !Program.IsElevated() ? "runas" : "",
                WorkingDirectory = Path.GetDirectoryName(Exe)
            }))
            {
                if (process == null) throw new InvalidOperationException("Windows не вернула процесс деинсталлятора.");
                process.WaitForExit();
                return process.ExitCode;
            }
        }
    }

    internal static class AppInventory
    {
        const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

        public static RegistryView[] Views
        {
            get
            {
                return Environment.Is64BitOperatingSystem
                    ? new[] { RegistryView.Registry64, RegistryView.Registry32 }
                    : new[] { RegistryView.Default };
            }
        }

        static string Read(RegistryKey key, string name) { return key.GetValue(name) as string; }

        public static List<InstalledApp> List(out bool packagesRead)
        {
            var apps = new List<InstalledApp>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
            foreach (var view in Views)
            {
                try
                {
                    using (var root = RegistryKey.OpenBaseKey(hive, view))
                    using (var list = root.OpenSubKey(UninstallKey))
                    {
                        if (list == null) continue;
                        foreach (var id in list.GetSubKeyNames())
                        {
                            try
                            {
                                using (var entry = list.OpenSubKey(id))
                                {
                                    if (entry == null || object.Equals(entry.GetValue("SystemComponent"), 1)) continue;
                                    string name = Read(entry, "DisplayName");
                                    if (string.IsNullOrWhiteSpace(name)) continue;
                                    var app = new InstalledApp
                                    {
                                        Name = name, Publisher = Read(entry, "Publisher"),
                                        Version = Read(entry, "DisplayVersion"), Location = Read(entry, "InstallLocation"),
                                        Command = Read(entry, "UninstallString") ?? Read(entry, "QuietUninstallString"), Key = UninstallKey + "\\" + id,
                                        Hive = hive, View = view, Msi = object.Equals(entry.GetValue("WindowsInstaller"), 1)
                                    };
                                    Resolve(app, id);
                                    object size = entry.GetValue("EstimatedSize");
                                    if (size is int) app.EstimatedBytes = (long)unchecked((uint)(int)size) * 1024;
                                    else if (size is long && (long)size > 0 && (long)size <= long.MaxValue / 1024)
                                        app.EstimatedBytes = (long)size * 1024;
                                    string icon = Read(entry, "DisplayIcon");
                                    if (!string.IsNullOrWhiteSpace(icon))
                                    {
                                        var match = Regex.Match(Environment.ExpandEnvironmentVariables(icon).Trim(),
                                            @"^""?([^""]+?\.(?:exe|dll|ico|cpl))""?(?:\s*,\s*(-?\d+))?$", RegexOptions.IgnoreCase);
                                        int index;
                                        if (match.Success && AppResidues.IsLocalPath(match.Groups[1].Value))
                                        {
                                            app.IconPath = match.Groups[1].Value;
                                            app.IconIndex = int.TryParse(match.Groups[2].Value, out index) ? index : 0;
                                            if (app.IconPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                                                app.IconExe = app.IconPath;
                                        }
                                    }
                                    string identity = string.Join("|", hive.ToString(), id, app.Name, app.Version, app.Location, app.Command);
                                    if (seen.Add(identity)) apps.Add(app);
                                }
                            }
                            catch (Exception ex) { if (!IsAccessError(ex)) throw; }
                        }
                    }
                }
                catch (Exception ex) { if (!IsAccessError(ex)) throw; }
            }

            var lines = new List<string>();
            packagesRead = RunAppx(
                "Get-AppxPackage | Where-Object { !$_.NonRemovable -and !$_.IsFramework -and !$_.IsResourcePackage } | " +
                "ForEach-Object { ($_.Name,$_.Version,$_.PackageFullName,$_.PackageFamilyName,$_.InstallLocation -join [char]9) }",
                lines, 30000) == 0;
            if (packagesRead)
            {
                foreach (var line in lines)
                {
                    var fields = line.Split('\t');
                    if (fields.Length != 5 || string.IsNullOrEmpty(fields[2])) continue;
                    apps.Add(new InstalledApp
                    {
                        Name = fields[0], Version = fields[1], Package = fields[2], Family = fields[3], Location = fields[4]
                    });
                }
            }
            return apps.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        public static bool IsAccessError(Exception ex)
        {
            return ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException;
        }

        static void Resolve(InstalledApp app, string id)
        {
            Guid product;
            var msiCommand = Regex.Match((app.Command ?? "").Trim(),
                @"^msiexec(?:\.exe)?\s+/[ix]\s*(\{[0-9a-f-]{36}\})\s*$", RegexOptions.IgnoreCase);
            if ((app.Msi && Guid.TryParseExact(id, "B", out product)) ||
                (msiCommand.Success && Guid.TryParseExact(msiCommand.Groups[1].Value, "B", out product)))
            {
                app.Msi = true;
                app.Exe = SysTool.Exe("msiexec.exe");
                app.Arguments = "/x " + product.ToString("B") + " /norestart";
                return;
            }

            string command = Environment.ExpandEnvironmentVariables(app.Command ?? "").Trim();
            var candidates = new List<Tuple<string, int>>();
            if (command.StartsWith("\""))
            {
                int end = command.IndexOf('"', 1);
                if (end > 1) candidates.Add(Tuple.Create(command.Substring(1, end - 1), end + 1));
            }
            else
            {
                foreach (Match match in Regex.Matches(command, @"\.exe(?=\s|$)", RegexOptions.IgnoreCase))
                    candidates.Add(Tuple.Create(command.Substring(0, match.Index + match.Length), match.Index + match.Length));
            }

            foreach (var candidate in candidates)
            {
                string exe = candidate.Item1;
                if (!AppResidues.IsLocalPath(exe) || !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(exe))
                    continue;
                if (app.Exe != null) { app.Exe = null; return; }
                app.Exe = exe;
                app.Arguments = command.Substring(candidate.Item2).TrimStart();
            }
        }

        public static int RunAppx(string script, List<string> lines, int timeout)
        {
            string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(
                "$ErrorActionPreference='Stop'; [Console]::OutputEncoding=[Text.Encoding]::UTF8; " + script));
            try
            {
                using (var p = Process.Start(new ProcessStartInfo(SysTool.Exe(@"WindowsPowerShell\v1.0\powershell.exe"),
                    "-NoLogo -NoProfile -NonInteractive -EncodedCommand " + encoded)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8
                }))
                {
                    if (p == null) return -1;
                    p.OutputDataReceived += (s, e) => { if (e.Data != null) lines.Add(e.Data); };
                    p.ErrorDataReceived += (s, e) => { };
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    if (!p.WaitForExit(timeout))
                    {
                        try { p.Kill(); } catch (InvalidOperationException) { }
                        return -1;
                    }
                    p.WaitForExit();
                    return p.ExitCode;
                }
            }
            catch (System.ComponentModel.Win32Exception) { return -1; }
            catch (InvalidOperationException) { return -1; }
        }
    }
}



