using System;
using System.Security.Principal;
using System.Windows.Forms;

namespace ShitCleaner
{
    internal static class Program
    {
        [STAThread]
        static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // errors are only shown, never written anywhere
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => ShowError(e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (s, e) => ShowError(e.ExceptionObject as Exception);
            Application.Run(new MainForm());
        }

        static void ShowError(Exception ex)
        {
            try { MessageBox.Show(ex == null ? "Неизвестная ошибка" : ex.Message, "Shit Cleaner", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            catch { }
        }

        public static bool IsElevated()
        {
            try
            {
                using (var id = WindowsIdentity.GetCurrent())
                    return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }
    }
}
