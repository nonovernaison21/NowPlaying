using System;
using System.Linq;
using System.Threading;
using System.Windows;

namespace NowPlaying
{
    public partial class App : Application
    {
        Mutex _mutex;
        EventWaitHandle _showEvent;

        protected override void OnStartup(StartupEventArgs e)
        {
            // --tray : démarre caché (ouverture au démarrage de Windows), la fenêtre s'ouvre quand la musique démarre
            bool tray = e.Args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase));

            _mutex = new Mutex(true, "NowPlaying.SingleInstance.v1", out bool first);
            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "NowPlaying.Show.v1");

            if (!first)
            {
                // Déjà lancée : on demande juste à l'instance existante d'afficher sa fenêtre
                if (!tray) _showEvent.Set();
                Shutdown();
                return;
            }

            base.OnStartup(e);
            var win = new MainWindow(startInTray: tray);
            MainWindow = win;
            if (!tray)
            {
                win.Show();
                // Windows peut demander un démarrage réduit (raccourci, lanceur caché) : on affiche toujours la fenêtre
                if (win.WindowState == WindowState.Minimized) win.WindowState = WindowState.Normal;
                win.Activate();
            }

            // --remote : ouvre directement le panneau télécommande
            if (Array.IndexOf(e.Args, "--remote") >= 0) win.Dispatcher.BeginInvoke(new Action(win.OpenRemotePanel), System.Windows.Threading.DispatcherPriority.Loaded);

            // --snapshot <fichier.png> : capture la fenêtre au bout de 5 s puis quitte (vérification)
            int si = Array.FindIndex(e.Args, a => a == "--snapshot");
            if (si >= 0 && si + 1 < e.Args.Length)
            {
                string path = e.Args[si + 1];
                var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
                timer.Tick += (_, __) => { timer.Stop(); win.SaveSnapshot(path); Environment.Exit(0); };
                timer.Start();
            }

            var t = new Thread(() =>
            {
                while (true)
                {
                    _showEvent.WaitOne();
                    Dispatcher.BeginInvoke(new Action(() => win.ShowWindow(activate: true)));
                }
            }) { IsBackground = true };
            t.Start();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try { _mutex?.ReleaseMutex(); } catch { }
            base.OnExit(e);
        }
    }
}
