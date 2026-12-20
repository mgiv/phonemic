using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Phonemic.Server;
using Phonemic.Services;

namespace Phonemic;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Headless mode: run the server alone and log to the console. Useful when
        // checking the HTTP/WebSocket side without the window in the way.
        if (args.Contains("--serve"))
            return RunServerAsync(args).GetAwaiter().GetResult();

        // One dashboard per desktop session: two instances would both try to own
        // the same server port and settings file.
        using var mutex = new Mutex(true, @"Local\Phonemic.Dashboard", out var createdNew);
        if (!createdNew)
            return 0;

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        return 0;
    }

    private static async Task<int> RunServerAsync(string[] args)
    {
        var port = 8765;
        var portIndex = Array.IndexOf(args, "--port");
        if (portIndex >= 0 && portIndex + 1 < args.Length && int.TryParse(args[portIndex + 1], out var parsed))
            port = parsed;

        var http = args.Contains("--http");
        var settings = AppSettings.Load();
        var server = new PhonemicServer(
            new ServerOptions(
                port,
                !http,
                settings.PlayAudio && !args.Contains("--no-audio"),
                string.IsNullOrWhiteSpace(settings.Device) ? null : settings.Device,
                settings.RecordSystemAudio && !args.Contains("--no-system-audio"),
                string.IsNullOrWhiteSpace(settings.SystemAudioDevice) ? null : settings.SystemAudioDevice,
                settings.Camera && !args.Contains("--no-camera")),
            AppSettings.DataFolder);
        server.Log += line => Console.WriteLine(line);

        try
        {
            await server.StartAsync();
            Console.WriteLine($"READY {string.Join(" ", server.Urls)}");
            await Task.Delay(Timeout.Infinite);
        }
        catch (Exception ex)
        {
            Console.WriteLine("FAILED");
            Console.WriteLine(ex);
            return 2;
        }

        return 0;
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
