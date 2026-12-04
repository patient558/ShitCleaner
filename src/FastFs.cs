using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace ShitCleaner
{
    internal struct DirEntry
    {
        public string Name;
        public uint Attr;
        public long WriteFt;
    }

    internal sealed class DelAcc
    {
        public long Bytes, Files, Failed;
    }

    /// <summary>
    /// File system walking and deletion straight through Win32 (FindFirstFileEx + large fetch).
    /// Never follows junctions/symlinks, supports long paths.
    /// </summary>
    internal static class FastFs
    {
        const int InfoBasic = 1;      // FindExInfoBasic: skips 8.3 names, faster
        const int LargeFetch = 2;     // FIND_FIRST_EX_LARGE_FETCH

        public const int Ok = 1, Missing = 0, Denied = -1;

        public static string Lp(string p)
        {
            if (p.StartsWith(@"\\?\")) return p;
            if (p.StartsWith(@"\\")) return @"\\?\UNC\" + p.Substring(2);
            return @"\\?\" + p;
        }

        static IntPtr First(string dir, string pattern, out WIN32_FIND_DATA fd)
        {
            return Native.FindFirstFileExW(Lp(dir) + "\\" + pattern, InfoBasic, out fd, 0, IntPtr.Zero, LargeFetch);
        }

        static bool IsDots(string n) { return n == "." || n == ".."; }
        static long Ft(uint hi, uint lo) { return ((long)hi << 32) | lo; }
        static bool IsDir(uint a) { return (a & Native.ATTR_DIRECTORY) != 0; }
        static bool IsLink(uint a) { return (a & Native.ATTR_REPARSE) != 0; }

        /// <summary>Recursively measures a folder. cutoffFt != 0 counts only files written before it.</summary>
        public static int Tree(string root, long cutoffFt, out long bytes, out long files, out long newestFt)
        {
            bool incomplete;
            return Tree(root, cutoffFt, out bytes, out files, out newestFt, out incomplete, CancellationToken.None);
        }

        public static int Tree(string root, long cutoffFt, out long bytes, out long files, out long newestFt,
            out bool incomplete, CancellationToken token)
        {
            bytes = 0; files = 0; newestFt = 0;
            incomplete = false;
            int result = Ok;
            bool first = true;
            var stack = new Stack<string>();
            stack.Push(root.TrimEnd('\\'));
            WIN32_FIND_DATA fd;
            while (stack.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                string dir = stack.Pop();
                IntPtr h = First(dir, "*", out fd);
                if (h == Native.INVALID)
                {
                    int e = Marshal.GetLastWin32Error();
                    if (e != 2) incomplete = true;
                    if (first)
                    {
                        result = e == 5 ? Denied : (e == 2 || e == 3) ? Missing : Ok;
                    }
                    first = false;
                    continue;
                }
                first = false;
                try
                {
                    do
                    {
                        string n = fd.cFileName;
                        uint a = fd.dwFileAttributes;
                        long wt = Ft(fd.ftWriteHigh, fd.ftWriteLow);
                        if (IsDir(a))
                        {
                            if (IsDots(n)) continue;
                            if (wt > newestFt) newestFt = wt;
                            if (!IsLink(a)) stack.Push(dir + "\\" + n);
                            continue;
                        }
                        if (cutoffFt != 0 && wt > cutoffFt) continue;
                        if (wt > newestFt) newestFt = wt;
                        if (IsLink(a)) continue;
                        bytes += Ft(fd.nFileSizeHigh, fd.nFileSizeLow);
                        files++;
                    } while (Native.FindNextFileW(h, out fd));
                    if (Marshal.GetLastWin32Error() != 18) incomplete = true;
                }
                finally { Native.FindClose(h); }
            }
            return result;
        }

        /// <summary>Measures top-level files in dir matching a wildcard.</summary>
        public static int Pattern(string dir, string pattern, long cutoffFt, out long bytes, out long files)
        {
            bytes = 0; files = 0;
            WIN32_FIND_DATA fd;
            IntPtr h = First(dir.TrimEnd('\\'), pattern, out fd);
            if (h == Native.INVALID) return Marshal.GetLastWin32Error() == 5 ? Denied : Missing;
            try
            {
                do
                {
                    if (IsDir(fd.dwFileAttributes) || IsLink(fd.dwFileAttributes)) continue;
                    if (cutoffFt != 0 && Ft(fd.ftWriteHigh, fd.ftWriteLow) > cutoffFt) continue;
                    bytes += Ft(fd.nFileSizeHigh, fd.nFileSizeLow);
                    files++;
                } while (Native.FindNextFileW(h, out fd));
            }
            finally { Native.FindClose(h); }
            return Ok;
        }

        /// <summary>Lists direct sub-folders (including junctions; check Attr).</summary>
        public static List<DirEntry> ListDirs(string dir)
        {
            var list = new List<DirEntry>();
            if (string.IsNullOrEmpty(dir)) return list;
            WIN32_FIND_DATA fd;
            IntPtr h = First(dir.TrimEnd('\\'), "*", out fd);
            if (h == Native.INVALID) return list;
            try
            {
                do
                {
                    if (!IsDir(fd.dwFileAttributes) || IsDots(fd.cFileName)) continue;
                    list.Add(new DirEntry { Name = fd.cFileName, Attr = fd.dwFileAttributes, WriteFt = Ft(fd.ftWriteHigh, fd.ftWriteLow) });
                } while (Native.FindNextFileW(h, out fd));
            }
            finally { Native.FindClose(h); }
            return list;
        }

        /// <summary>Full paths of real (non-link) sub-folders.</summary>
        public static List<string> SubDirs(string dir)
        {
            var res = new List<string>();
            foreach (var e in ListDirs(dir))
                if (!IsLink(e.Attr)) res.Add(dir.TrimEnd('\\') + "\\" + e.Name);
            return res;
        }

        public static List<string> Files(string dir, string pattern)
        {
            var res = new List<string>();
            WIN32_FIND_DATA fd;
            IntPtr h = First(dir.TrimEnd('\\'), pattern, out fd);
            if (h == Native.INVALID) return res;
            try
            {
                do
                {
                    if (!IsDir(fd.dwFileAttributes)) res.Add(dir.TrimEnd('\\') + "\\" + fd.cFileName);
                } while (Native.FindNextFileW(h, out fd));
            }
            finally { Native.FindClose(h); }
            return res;
        }

        // ---------------- deletion ----------------

        static bool DeleteOneFile(string path, uint attr)
        {
            string lp = Lp(path);
            if ((attr & Native.ATTR_READONLY) != 0) Native.SetFileAttributesW(lp, Native.ATTR_NORMAL);
            return Native.DeleteFileW(lp);
        }

        public static bool RemoveDir(string dir)
        {
            string lp = Lp(dir);
            if (Native.RemoveDirectoryW(lp)) return true;
            Native.SetFileAttributesW(lp, Native.ATTR_NORMAL);
            return Native.RemoveDirectoryW(lp);
        }

        /// <summary>
        /// Deletes everything inside dir (dir itself stays). Files newer than cutoffFt are kept.
        /// Locked files are skipped and counted. Links are removed without touching their target.
        /// </summary>
        public static void DeleteContents(string dir, long cutoffFt, DelAcc a)
        {
            dir = dir.TrimEnd('\\');
            List<string> subs = null, links = null;
            WIN32_FIND_DATA fd;
            IntPtr h = First(dir, "*", out fd);
            if (h == Native.INVALID) return;
            try
            {
                do
                {
                    string n = fd.cFileName;
                    uint at = fd.dwFileAttributes;
                    if (IsDir(at))
                    {
                        if (IsDots(n)) continue;
                        if (IsLink(at)) { if (links == null) links = new List<string>(); links.Add(dir + "\\" + n); }
                        else { if (subs == null) subs = new List<string>(); subs.Add(dir + "\\" + n); }
                        continue;
                    }
                    if (cutoffFt != 0 && Ft(fd.ftWriteHigh, fd.ftWriteLow) > cutoffFt) continue;
                    if (DeleteOneFile(dir + "\\" + n, at))
                    {
                        if (!IsLink(at)) a.Bytes += Ft(fd.nFileSizeHigh, fd.nFileSizeLow);
                        a.Files++;
                    }
                    else a.Failed++;
                } while (Native.FindNextFileW(h, out fd));
            }
            finally { Native.FindClose(h); }

            if (subs != null)
                foreach (var s in subs)
                {
                    DeleteContents(s, cutoffFt, a);
                    RemoveDir(s); // fails quietly if something inside was kept
                }
            if (links != null)
                foreach (var l in links) RemoveDir(l); // removes the link only
        }

        /// <summary>Size of one file (0 if missing).</summary>
        public static long FileSize(string path)
        {
            WIN32_FIND_DATA fd;
            IntPtr h = Native.FindFirstFileExW(Lp(path), InfoBasic, out fd, 0, IntPtr.Zero, 0);
            if (h == Native.INVALID) return 0;
            Native.FindClose(h);
            return IsDir(fd.dwFileAttributes) ? 0 : Ft(fd.nFileSizeHigh, fd.nFileSizeLow);
        }

        public static void DeleteFiles(List<string> files, DelAcc a)
        {
            foreach (var f in files)
            {
                long size = FileSize(f);
                if (DeleteOneFile(f, Native.ATTR_READONLY)) { a.Bytes += size; a.Files++; }
                else a.Failed++;
            }
        }

        public static void DeletePattern(string dir, string pattern, long cutoffFt, DelAcc a)
        {
            dir = dir.TrimEnd('\\');
            var victims = new List<KeyValuePair<string, WIN32_FIND_DATA>>();
            WIN32_FIND_DATA fd;
            IntPtr h = First(dir, pattern, out fd);
            if (h == Native.INVALID) return;
            try
            {
                do
                {
                    if (IsDir(fd.dwFileAttributes)) continue;
                    if (cutoffFt != 0 && Ft(fd.ftWriteHigh, fd.ftWriteLow) > cutoffFt) continue;
                    victims.Add(new KeyValuePair<string, WIN32_FIND_DATA>(dir + "\\" + fd.cFileName, fd));
                } while (Native.FindNextFileW(h, out fd));
            }
            finally { Native.FindClose(h); }

            foreach (var v in victims)
            {
                if (DeleteOneFile(v.Key, v.Value.dwFileAttributes))
                {
                    a.Bytes += Ft(v.Value.nFileSizeHigh, v.Value.nFileSizeLow);
                    a.Files++;
                }
                else a.Failed++;
            }
        }
    }
}
