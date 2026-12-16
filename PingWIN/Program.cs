using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace PingWIN
{
    internal static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        /// <summary>
        /// Główny punkt wejścia dla aplikacji.
        /// </summary>
        [STAThread]
        static void Main()
        {
            // Ostry interfejs przy skalowaniu ekranu > 100%.
            if (Environment.OSVersion.Version.Major >= 6)
                SetProcessDPIAware();

            // Pingi i zapytania sieciowe kończą się w wątkach z puli. Przy domyślnym minimum
            // (liczba rdzeni) pula dokłada wątki powoli i przy skanowaniu wielu adresów
            // odpowiedzi czekają w kolejce – interfejs wygląda wtedy na zawieszony.
            int workers, io;
            ThreadPool.GetMinThreads(out workers, out io);
            ThreadPool.SetMinThreads(Math.Max(workers, 64), Math.Max(io, 64));

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new Form1());
        }
    }
}
