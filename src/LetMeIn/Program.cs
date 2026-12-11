using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace LetMeIn
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            // After an update the old process is still shutting down: wait for it,
            // otherwise its single-instance lock would make this copy quit at once.
            foreach (string a in args)
            {
                int pid;
                if (a.StartsWith("--wait-for=") && int.TryParse(a.Substring("--wait-for=".Length), out pid))
                {
                    try { Process.GetProcessById(pid).WaitForExit(20000); } catch { }
                }
            }

            // Only one instance: two copies would fight over the proxy ports.
            bool created;
            using (Mutex mutex = new Mutex(true, "LetMeIn.SingleInstance", out created))
            {
                if (!created) return;
                try { File.Delete(Application.ExecutablePath + ".old"); } catch { } // left by an update
                Application.EnableVisualStyles();
                Application.Run(new MainForm(args));
            }
        }
    }
}
