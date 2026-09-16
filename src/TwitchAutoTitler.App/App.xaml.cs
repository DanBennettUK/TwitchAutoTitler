using System.IO;
using System.Windows;
using TwitchAutoTitler.Core;

namespace TwitchAutoTitler.App;

public partial class App : System.Windows.Application
{
    private TrayHost? _trayHost;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var composition = new CompositionRoot();
        var runtime = composition.Build();
        _trayHost = new TrayHost(composition, runtime);
        _trayHost.Start();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _trayHost?.Dispose();
        base.OnExit(e);
    }
}
