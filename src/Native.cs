using System;
using System.Runtime.InteropServices;

namespace ShitCleaner
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct WIN32_FIND_DATA
    {
        public uint dwFileAttributes;
        public uint ftCreationLow, ftCreationHigh;
        public uint ftAccessLow, ftAccessHigh;
        public uint ftWriteLow, ftWriteHigh;
        public uint nFileSizeHigh, nFileSizeLow;
        public uint dwReserved0, dwReserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string cFileName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string cAlternateFileName;
    }

    // SHFILEOPSTRUCT has 1-byte packing on 32-bit Windows and natural packing on 64-bit.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 1)]
    internal struct SHFILEOPSTRUCT32
    {
        public IntPtr hwnd;
        public uint wFunc;
        public IntPtr pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string pTo;
        public ushort fFlags;
        public int fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpszProgressTitle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct SHFILEOPSTRUCT64
    {
        public IntPtr hwnd;
        public uint wFunc;
        public IntPtr pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string pTo;
        public ushort fFlags;
        public int fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpszProgressTitle;
    }

    internal static class Native
    {
        public const uint ATTR_READONLY = 0x1;
        public const uint ATTR_HIDDEN = 0x2;
        public const uint ATTR_SYSTEM = 0x4;
        public const uint ATTR_DIRECTORY = 0x10;
        public const uint ATTR_NORMAL = 0x80;
        public const uint ATTR_REPARSE = 0x400;

        public static readonly IntPtr INVALID = new IntPtr(-1);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        public static extern IntPtr FindFirstFileExW(string lpFileName, int fInfoLevelId, out WIN32_FIND_DATA lpFindFileData,
            int fSearchOp, IntPtr lpSearchFilter, int dwAdditionalFlags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool FindNextFileW(IntPtr hFindFile, out WIN32_FIND_DATA lpFindFileData);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool FindClose(IntPtr hFindFile);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DeleteFileW(string lpFileName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool RemoveDirectoryW(string lpPathName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetFileAttributesW(string lpFileName, uint dwFileAttributes);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        public static extern int SHEmptyRecycleBinW(IntPtr hwnd, string pszRootPath, uint dwFlags);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern int SHQueryRecycleBinW(string pszRootPath, IntPtr pSHQueryRBInfo);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW", ExactSpelling = true)]
        static extern int SHFileOperation32(ref SHFILEOPSTRUCT32 op);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW", ExactSpelling = true)]
        static extern int SHFileOperation64(ref SHFILEOPSTRUCT64 op);

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        public static extern int SetWindowTheme(IntPtr hwnd, string pszSubAppName, string pszSubIdList);

        public static bool QueryRecycleBin(out long size, out long count)
        {
            size = 0; count = 0;
            // SHQUERYRBINFO: DWORD cbSize; __int64 i64Size; __int64 i64NumItems (packing differs by bitness)
            int off = IntPtr.Size == 8 ? 8 : 4;
            IntPtr p = Marshal.AllocHGlobal(32);
            try
            {
                Marshal.WriteInt32(p, 0, off + 16);
                if (SHQueryRecycleBinW(null, p) != 0) return false;
                size = Marshal.ReadInt64(p, off);
                count = Marshal.ReadInt64(p, off + 8);
                return true;
            }
            finally { Marshal.FreeHGlobal(p); }
        }

        public static bool EmptyRecycleBin()
        {
            // SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND
            return SHEmptyRecycleBinW(IntPtr.Zero, null, 7) >= 0;
        }

        /// <summary>Moves a file or folder to the Recycle Bin. Asks the user only if it is too big to be recycled.</summary>
        public static bool Recycle(string path)
        {
            int code;
            return Recycle(path, out code);
        }

        public static bool Recycle(string path, out int code)
        {
            const uint FO_DELETE = 3;
            const ushort flags = 0x4 | 0x10 | 0x40 | 0x400 | 0x4000;
            IntPtr from = Marshal.StringToHGlobalUni(path + "\0");
            try
            {
                if (IntPtr.Size == 8)
                {
                    var op = new SHFILEOPSTRUCT64 { wFunc = FO_DELETE, pFrom = from, fFlags = flags };
                    code = SHFileOperation64(ref op);
                    return code == 0 && op.fAnyOperationsAborted == 0;
                }
                var op32 = new SHFILEOPSTRUCT32 { wFunc = FO_DELETE, pFrom = from, fFlags = flags };
                code = SHFileOperation32(ref op32);
                return code == 0 && op32.fAnyOperationsAborted == 0;
            }
            finally { Marshal.FreeHGlobal(from); }
        }
    }
}
