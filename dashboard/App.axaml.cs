using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace Phonemic;

public sealed partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        // A popup that cannot create its window (a dropdown or a tooltip) throws out
        // of the input loop and ends the process. That is a rendering failure, not a
        // broken session, so log it and keep the window alive.
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            if (e.Exception is not Win32Exception)
                return;
            Trace.WriteLine("[ui] popup unavailable: " + e.Exception.Message);
            e.Handled = true;
        };

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow();
            // Closing the window hides it to the tray; only Quit ends the process.
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        }

        base.OnFrameworkInitializationCompleted();
    }
}
