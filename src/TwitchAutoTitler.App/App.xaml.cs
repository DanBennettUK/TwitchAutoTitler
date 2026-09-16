using System.IO;
using System.Windows;
using TwitchAutoTitler.Core;

namespace TwitchAutoTitler.App;

public partial class App : System.Windows.Application
{
    private TrayHost? _trayHost;
    private Mutex? _singleInstanceMutex;
    private bool _ownsSingleInstanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, @"Local\TwitchAutoTitler", out _ownsSingleInstanceMutex);
        if (!_ownsSingleInstanceMutex)
        {
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            Shutdown();
            return;
        }

        var composition = new CompositionRoot();
        var runtime = composition.Build();
        _trayHost = new TrayHost(composition, runtime);
        _trayHost.Start();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _trayHost?.Dispose();
        if (_ownsSingleInstanceMutex && _singleInstanceMutex is not null)
        {
            try
            {
                _singleInstanceMutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
            }

            _singleInstanceMutex.Dispose();
        }

        base.OnExit(e);
    }
}
