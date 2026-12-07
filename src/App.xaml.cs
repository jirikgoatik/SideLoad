using System.Windows;
using System.Windows.Threading;
using SideLoad.Core;

namespace SideLoad;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Contains("--selftest"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            int failures;
            try { failures = await SelfTest.RunAsync(); }
            catch (Exception ex)
            {
                File.WriteAllText(Path.Combine(AppPaths.Data, "selftest.txt"), "CRASH " + ex);
                failures = 99;
            }
            Shutdown(failures);
            return;
        }

        DispatcherUnhandledException += OnUnhandled;
        var themeArg = Array.IndexOf(e.Args, "--theme");
        if (themeArg >= 0 && themeArg + 1 < e.Args.Length) UI.Theme.Override = e.Args[themeArg + 1];
        UI.Theme.Init();
        UI.MainWindow.ShowSplash = !e.Args.Contains("--snapshot") && !e.Args.Contains("--no-splash");
        var window = new UI.MainWindow();
        window.Show();

        var snap = Array.IndexOf(e.Args, "--snapshot");
        if (snap >= 0 && snap + 1 < e.Args.Length)
        {
            await window.SnapshotPagesAsync(e.Args[snap + 1]);
            Shutdown(0);
        }
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Write("Unexpected error: " + e.Exception);
        MessageBox.Show(e.Exception.Message, "SideLoad – error", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
