using System;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime;
using System.Runtime.Versioning;
using System.Threading;
using System.Windows;
using Ampli.Audio;
using Ampli.UI;
using Forms = System.Windows.Forms;

[assembly: AssemblyTitle("Ampli")]
[assembly: AssemblyProduct("Ampli")]
[assembly: AssemblyDescription("Volume booster and mixer for Windows")]
[assembly: AssemblyVersion("1.1.0.0")]
[assembly: AssemblyFileVersion("1.1.0.0")]
[assembly: TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]

namespace Ampli
{
    internal static class Program
    {
        // Same names as version 1.0, so that the two versions can never run at once and fight over the volume.
        public const string MutexName = "Local\\Ampli.Instancia";
        private const string ShowName = "Local\\Ampli.Mostrar";
        private const string QuitName = "Local\\Ampli.Salir";

        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length == 2 && args[0] == "--guardian")
            {
                int pid;
                if (!int.TryParse(args[1], out pid)) return 1;
                Thread t = new Thread(delegate() { AudioService.RunGuardian(pid); });
                t.SetApartmentState(ApartmentState.MTA);
                t.Start();
                t.Join();
                return 0;
            }

            bool created;
            using (Mutex mutex = new Mutex(true, MutexName, out created))
            using (EventWaitHandle show = new EventWaitHandle(false, EventResetMode.AutoReset, ShowName))
            using (EventWaitHandle quit = new EventWaitHandle(false, EventResetMode.AutoReset, QuitName))
            {
                if (!created)
                {
                    // Already running: just ask it to show itself (or to quit).
                    if (Array.IndexOf(args, "--quit") >= 0) quit.Set(); else show.Set();
                    return 0;
                }
                if (Array.IndexOf(args, "--quit") >= 0) return 0;
                Run(show, quit, Array.IndexOf(args, "--tray") >= 0);
            }
            return 0;
        }

        private static void Run(EventWaitHandle show, EventWaitHandle quit, bool startHidden)
        {
            GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
            if (Environment.OSVersion.Version.Build < 19041)
            {
                MessageBox.Show("Ampli needs Windows 10 version 2004 or later, or Windows 11.", "Ampli", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            Settings settings = new Settings();
            AudioService service = new AudioService(settings);
            Application app = new Application();
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            MainWindow window = new MainWindow(service);

            Action open = delegate
            {
                window.Show();
                if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
                window.Activate();
            };
            Action exit = delegate { window.ReallyClose = true; app.Shutdown(); };

            Forms.NotifyIcon tray = new Forms.NotifyIcon();
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("ampli.ico"))
                tray.Icon = new Icon(s, Forms.SystemInformation.SmallIconSize);
            tray.Text = "Ampli";
            Forms.ContextMenuStrip menu = new Forms.ContextMenuStrip();
            menu.Items.Add("Open Ampli", null, delegate { open(); });
            menu.Items.Add("Remove boost", null, delegate { service.ResetBoosts(); });
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("Quit", null, delegate { exit(); });
            tray.ContextMenuStrip = menu;
            tray.MouseClick += delegate(object o, Forms.MouseEventArgs e) { if (e.Button == Forms.MouseButtons.Left) open(); };
            tray.Visible = true;

            window.HiddenToTray += delegate
            {
                if (settings.TrayNoticeShown) return;
                settings.TrayNoticeShown = true;
                tray.ShowBalloonTip(6000, "Ampli is still running", "It stays next to the clock so it can keep boosting. To close it completely, right-click its icon > Quit.", Forms.ToolTipIcon.None);
            };

            // Whatever happens, apps get their volume back on exit.
            AppDomain.CurrentDomain.UnhandledException += delegate { service.Stop(); };
            app.SessionEnding += delegate { service.Stop(); };

            RegisteredWaitHandle w1 = ThreadPool.RegisterWaitForSingleObject(show, delegate { app.Dispatcher.BeginInvoke(open); }, null, -1, false);
            RegisteredWaitHandle w2 = ThreadPool.RegisterWaitForSingleObject(quit, delegate { app.Dispatcher.BeginInvoke(exit); }, null, -1, false);

            service.Start();
#if DIAG
            Thread diag = new Thread(delegate() { while (true) { Thread.Sleep(1000); File.AppendAllText(Path.ChangeExtension(Assembly.GetExecutingAssembly().Location, ".log"), DateTime.Now.ToString("HH:mm:ss.f ") + service.DebugInfo() + " gc " + GC.CollectionCount(0) + "/" + GC.CollectionCount(1) + "/" + GC.CollectionCount(2) + Environment.NewLine); } });
            diag.IsBackground = true;
            diag.Start();
#endif
            if (!startHidden) app.Startup += delegate { open(); };
            try { app.Run(); }
            finally
            {
                w1.Unregister(null);
                w2.Unregister(null);
                tray.Visible = false;
                tray.Dispose();
                service.Stop();
            }
        }
    }
}
