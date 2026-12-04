using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Xml;

namespace ShitCleaner
{
    internal static class AppMetadata
    {
        static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern uint ExtractIconExW(string file, int index, IntPtr large, out IntPtr small, uint count);

        [DllImport("user32.dll", ExactSpelling = true)]
        static extern bool DestroyIcon(IntPtr icon);

        public static Bitmap LoadIcon(InstalledApp app, int pixels)
        {
            try
            {
                return app.Package != null ? PackageIcon(app.Location, pixels) :
                    Extract(app.IconPath, app.IconIndex) ?? Extract(app.Exe, 0);
            }
            catch (Exception ex)
            {
                if (!AppInventory.IsAccessError(ex) && !(ex is ArgumentException) &&
                    !(ex is XmlException) && !(ex is ExternalException)) throw;
                return null;
            }
        }

        static Bitmap Extract(string path, int index)
        {
            if (!AppResidues.IsLocalPath(path) || !File.Exists(path)) return null;
            if (path.EndsWith(".ico", StringComparison.OrdinalIgnoreCase))
            {
                using (var icon = new Icon(path)) return icon.ToBitmap();
            }

            IntPtr handle;
            uint result = ExtractIconExW(path, index, IntPtr.Zero, out handle, 1);
            if (result == 0 || result == uint.MaxValue || handle == IntPtr.Zero) return null;
            try
            {
                using (var icon = Icon.FromHandle(handle)) return icon.ToBitmap();
            }
            finally { DestroyIcon(handle); }
        }

        static Bitmap PackageIcon(string location, int pixels)
        {
            if (!AppResidues.IsLocalPath(location)) return null;
            string relative = null;
            using (var xml = XmlReader.Create(Path.Combine(location, "AppxManifest.xml"),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
            {
                while (xml.Read())
                {
                    if (xml.NodeType != XmlNodeType.Element || xml.LocalName != "VisualElements") continue;
                    relative = xml.GetAttribute("Square44x44Logo") ?? xml.GetAttribute("Square30x30Logo");
                    if (!string.IsNullOrEmpty(relative)) break;
                }
            }

            if (string.IsNullOrEmpty(relative) || Path.IsPathRooted(relative)) return null;
            string candidate = Path.GetFullPath(Path.Combine(location, relative));
            if (!candidate.StartsWith(location.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) return null;
            string dir = Path.GetDirectoryName(candidate);
            string stem = Path.GetFileNameWithoutExtension(candidate);
            string extension = Path.GetExtension(candidate);
            string file = FastFs.Files(dir, stem + ".targetsize-*" + extension)
                .Select(p => new { Path = p, Size = TargetSize(p, stem) })
                .Where(p => p.Size > 0)
                .OrderBy(p => p.Size < pixels).ThenBy(p => Math.Abs(p.Size - pixels)).Select(p => p.Path).FirstOrDefault();

            if (file == null && File.Exists(candidate)) file = candidate;
            if (file == null) file = FastFs.Files(dir, stem + ".scale-*" + extension).FirstOrDefault();
            using (var source = file == null ? null : Image.FromFile(file))
                return source == null ? null : new Bitmap(source);
        }

        static int TargetSize(string path, string stem)
        {
            string suffix = Path.GetFileNameWithoutExtension(path).Substring(stem.Length + ".targetsize-".Length);
            int size;
            return int.TryParse(suffix.Split('_')[0], out size) ? size : 0;
        }

        public static Dictionary<InstalledApp, string> InstallFolders(IEnumerable<InstalledApp> apps)
        {
            return apps.ToDictionary(app => app, FindFolder);
        }

        static string FindFolder(InstalledApp app)
        {
            try
            {
                string location = Environment.ExpandEnvironmentVariables(app.Location ?? "").Trim().Trim('"').TrimEnd('\\');
                if (UsableFolder(location)) return location;

                foreach (string exe in new[] { app.IconExe, app.Msi ? null : app.Exe })
                {
                    if (!AppResidues.IsLocalPath(exe) || !File.Exists(exe)) continue;
                    string path = Path.GetDirectoryName(exe);
                    if (path == null) continue;
                    string leaf = Path.GetFileName(path);
                    if (new[] { "bin", "bin64", "Current", "Application", "Uninstall", "Uninstaller" }.Contains(leaf, Paths))
                        path = Path.GetDirectoryName(path);
                    if (!UsableFolder(path)) continue;

                    // An inferred directory must identify the product, since uninstallers can live in shared folders.
                    string product = Compact(app.Name);
                    string folder = Compact(Path.GetFileName(path));
                    if (folder.Length >= 3 && product.IndexOf(folder, StringComparison.OrdinalIgnoreCase) >= 0)
                        return path;
                }
            }
            catch (Exception ex)
            {
                if (!AppInventory.IsAccessError(ex) && !(ex is ArgumentException)) throw;
            }
            return null;
        }

        static string Compact(string value) { return new string(value.Where(char.IsLetterOrDigit).ToArray()); }

        static bool UsableFolder(string path)
        {
            if (!AppResidues.IsLocalPath(path) || path.Length <= 3) return false;
            var shared = new[] { P.Win, P.PF64, P.PF86, P.Users, P.Home, P.PD, P.L, P.LL, P.R,
                Path.Combine(P.Home, "AppData"), Path.Combine(P.PF64, "WindowsApps"), Path.GetTempPath().TrimEnd('\\') };
            if (shared.Contains(path, Paths) || path.StartsWith(P.Win + "\\", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(Path.GetTempPath().TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase) ||
                path.Split('\\').Contains("Common Files", Paths)) return false;
            return Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;
        }

        public static string LoadSize(InstalledApp app, string folder, CancellationToken token)
        {
            if (folder != null)
            {
                long bytes, files, newest;
                bool incomplete;
                if (FastFs.Tree(folder, 0, out bytes, out files, out newest, out incomplete, token) == FastFs.Ok)
                {
                    if (!incomplete) return Fmt.Size(bytes);
                    if (bytes > 0 && app.EstimatedBytes <= bytes) return "≥ " + Fmt.Size(bytes);
                }
            }
            return app.EstimatedBytes > 0 ? "≈ " + Fmt.Size(app.EstimatedBytes) : "—";
        }
    }
}
