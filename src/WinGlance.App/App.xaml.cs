using Microsoft.UI.Xaml;
using WinGlance.App.Services;

namespace WinGlance.App;

public partial class App : Application
{
    private Window? _window;
    private SingleInstance? _instance;
    public App()
    {
        InitializeComponent();
        DebugSettings.XamlResourceReferenceFailed += (_, e) => Log("resource", e.Message);
        DebugSettings.BindingFailed += (_, e) => Log("binding", e.Message);
        UnhandledException += (_, e) => ErrorLog.Write("xaml-unhandled", $"{e.Message}\n{e.Exception}");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => ErrorLog.Write("domain-unhandled", e.ExceptionObject?.ToString() ?? "Unknown exception");
        TaskScheduler.UnobservedTaskException += (_, e) => ErrorLog.Write("task-unobserved", e.Exception.ToString());
    }
    private static void Log(string category, string message)
    {
        var directory = AppPaths.DataDirectory;
        Directory.CreateDirectory(directory);
        File.AppendAllText(Path.Combine(directory, "xaml-diagnostics.log"), $"{DateTimeOffset.Now:O} {category}: {message}\n");
    }
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _instance = SingleInstance.Acquire();
        if (_instance is null) { Exit(); return; }
        var main = new MainWindow();
        _window = main;
        _instance.Listen(() => main.DispatcherQueue.TryEnqueue(main.ActivateFromAnotherInstance));
        _window.Closed += (_, _) => { _instance?.Dispose(); _instance = null; };
        main.ShowInitial(Environment.GetCommandLineArgs().Skip(1));
    }
}
