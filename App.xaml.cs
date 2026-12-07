using System.Windows;

namespace SonosCtl;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args is ["--selftest"]) { Sonos.SelfTest(); Shutdown(0); return; }
        new MainWindow().Show();
    }
}
