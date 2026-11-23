using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ShitCleaner
{
    internal sealed class DNode
    {
        public string Name;
        public DNode Parent;
        public List<DNode> Kids;          // sub-folders (>= MinDir) and big files
        public long Bytes, Files, WriteFt;
        public bool IsFile, Denied, Hidden, IsSystem;
        public int DeniedInside;          // inaccessible folders somewhere below

        public string FullPath
        {
            get
            {
                if (Parent == null) return Name.EndsWith("\\") ? Name : Name + "\\";
                string pp = Parent.FullPath;
                return pp.EndsWith("\\") ? pp + Name : pp + "\\" + Name;
            }
        }
    }

    /// <summary>
    /// Whole-drive size map, including hidden and system folders. Kept compact in memory:
    /// tiny folders and small files are folded into their parent's total.
    /// </summary>
    internal sealed class DiskMap
    {
        const long MinDir = 1L * 1024 * 1024;     // folders below 1 MB are folded into the parent
        const long MinFile = 50L * 1024 * 1024;   // files from 50 MB are listed individually

        public long ScannedBytes, ScannedFiles;   // live progress (read from UI)
        public readonly List<DNode> BigFiles = new List<DNode>();
        readonly object bigLock = new object();

        public DNode Build(string root)
        {
            var node = new DNode { Name = root.TrimEnd('\\') };
            var top = Enumerate(node, root.TrimEnd('\\'));
            // top-level folders in parallel; deeper levels recurse on the same thread
            Parallel.ForEach(top, new ParallelOptions { MaxDegreeOfParallelism = Scanner.Threads }, kid =>
            {
                Walk(kid, kid.FullPath);
            });
            Finish(node);
            return node;
        }

        /// <summary>Reads one folder: files are summed, sub-folders returned for walking.</summary>
        List<DNode> Enumerate(DNode node, string path)
        {
            var dirs = new List<DNode>();
            WIN32_FIND_DATA fd;
            IntPtr h = Native.FindFirstFileExW(FastFs.Lp(path) + "\\*", 1, out fd, 0, IntPtr.Zero, 2);
            if (h == Native.INVALID) { node.Denied = true; return dirs; }
            long bytes = 0, files = 0;
            try
            {
                do
                {
                    string n = fd.cFileName;
                    uint a = fd.dwFileAttributes;
                    long wt = ((long)fd.ftWriteHigh << 32) | fd.ftWriteLow;
                    if ((a & Native.ATTR_DIRECTORY) != 0)
                    {
                        if (n == "." || n == ".." || (a & Native.ATTR_REPARSE) != 0) continue;
                        var d = new DNode
                        {
                            Name = n, Parent = node, WriteFt = wt,
                            Hidden = (a & Native.ATTR_HIDDEN) != 0, IsSystem = (a & Native.ATTR_SYSTEM) != 0
                        };
                        dirs.Add(d);
                        continue;
                    }
                    if ((a & Native.ATTR_REPARSE) != 0) continue;
                    long size = ((long)fd.nFileSizeHigh << 32) | fd.nFileSizeLow;
                    bytes += size; files++;
                    if (wt > node.WriteFt) node.WriteFt = wt;
                    if (size >= MinFile)
                    {
                        var f = new DNode
                        {
                            Name = n, Parent = node, IsFile = true, Bytes = size, Files = 1, WriteFt = wt,
                            Hidden = (a & Native.ATTR_HIDDEN) != 0, IsSystem = (a & Native.ATTR_SYSTEM) != 0
                        };
                        if (node.Kids == null) node.Kids = new List<DNode>();
                        node.Kids.Add(f);
                        lock (bigLock) BigFiles.Add(f);
                    }
                } while (Native.FindNextFileW(h, out fd));
            }
            finally { Native.FindClose(h); }
            node.Bytes += bytes; node.Files += files;
            Interlocked.Add(ref ScannedBytes, bytes);
            Interlocked.Add(ref ScannedFiles, files);
            if (dirs.Count > 0)
            {
                if (node.Kids == null) node.Kids = new List<DNode>(dirs.Count);
                node.Kids.AddRange(dirs);
            }
            return dirs;
        }

        void Walk(DNode node, string path)
        {
            foreach (var d in Enumerate(node, path))
                Walk(d, path + "\\" + d.Name);
            Finish(node);
        }

        /// <summary>Adds children totals and drops tiny folders.</summary>
        static void Finish(DNode node)
        {
            if (node.Kids == null) return;
            node.Kids.RemoveAll(k =>
            {
                if (k.IsFile) return false;
                node.Bytes += k.Bytes;
                node.Files += k.Files;
                node.DeniedInside += k.DeniedInside + (k.Denied ? 1 : 0);
                if (k.WriteFt > node.WriteFt) node.WriteFt = k.WriteFt;
                return k.Bytes < MinDir && !k.Denied;
            });
            node.Kids.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
            if (node.Kids.Count == 0) node.Kids = null;
        }
    }
}
