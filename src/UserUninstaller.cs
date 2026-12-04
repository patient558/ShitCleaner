using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace ShitCleaner
{
    internal static class UserUninstaller
    {
        const int TokenLinkedToken = 19;
        const int TokenElevation = 20;
        const int LogonWithProfile = 1;

        [StructLayout(LayoutKind.Sequential)]
        struct StartupInfo
        {
            public int Size;
            public IntPtr Reserved, Desktop, Title;
            public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
            public short ShowWindow, ReservedSize;
            public IntPtr ReservedBytes, StandardInput, StandardOutput, StandardError;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct ProcessInfo
        {
            public IntPtr Process, Thread;
            public int ProcessId, ThreadId;
        }

        [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
        static extern bool ReadLinkedToken(IntPtr token, int kind, out IntPtr value, int size, out int returned);

        [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
        static extern bool ReadElevation(IntPtr token, int kind, out int value, int size, out int returned);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        static extern bool CreateProcessWithTokenW(IntPtr token, int logonFlags, string application,
            StringBuilder command, int flags, IntPtr environment, string directory, ref StartupInfo startup,
            out ProcessInfo process);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern uint WaitForSingleObject(IntPtr handle, uint timeout);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetExitCodeProcess(IntPtr process, out int code);

        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr handle);

        public static int Run(string exe, string arguments)
        {
            using (var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query))
            {
                IntPtr token;
                int returned;
                if (!ReadLinkedToken(identity.Token, TokenLinkedToken, out token, IntPtr.Size, out returned))
                    throw StartError();
                try
                {
                    int elevated;
                    if (!ReadElevation(token, TokenElevation, out elevated, sizeof(int), out returned))
                        throw StartError();
                    using (var limited = new WindowsIdentity(token))
                    {
                        if (elevated != 0 || !identity.User.Equals(limited.User))
                            throw new InvalidOperationException("Не удалось получить обычные права для этой учётной записи. Откройте Shit Cleaner обычным запуском.");
                    }

                    var startup = new StartupInfo { Size = Marshal.SizeOf(typeof(StartupInfo)) };
                    ProcessInfo process;
                    var command = new StringBuilder("\"" + exe + "\" " + arguments);
                    if (!CreateProcessWithTokenW(token, LogonWithProfile, exe, command, 0,
                        IntPtr.Zero, Path.GetDirectoryName(exe), ref startup, out process))
                        throw StartError();
                    try
                    {
                        int code;
                        if (WaitForSingleObject(process.Process, uint.MaxValue) != 0 ||
                            !GetExitCodeProcess(process.Process, out code))
                            throw new Win32Exception(Marshal.GetLastWin32Error());
                        return code;
                    }
                    finally
                    {
                        CloseHandle(process.Thread);
                        CloseHandle(process.Process);
                    }
                }
                finally { CloseHandle(token); }
            }
        }

        static Win32Exception StartError()
        {
            int error = Marshal.GetLastWin32Error();
            return new Win32Exception(error, "Не удалось запустить деинсталлятор с обычными правами (ошибка Windows " +
                error + "). Откройте Shit Cleaner обычным запуском и повторите удаление.");
        }
    }
}
