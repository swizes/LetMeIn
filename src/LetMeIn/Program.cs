using System;
using System.Threading;
using System.Windows.Forms;

namespace LetMeIn
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            // Only one instance: two copies would fight over the proxy ports.
            bool created;
            using (Mutex mutex = new Mutex(true, "LetMeIn.SingleInstance", out created))
            {
                if (!created) return;
                Application.EnableVisualStyles();
                Application.Run(new MainForm(args));
            }
        }
    }
}
