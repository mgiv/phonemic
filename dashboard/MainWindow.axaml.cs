using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Phonemic.Server;
using Phonemic.Services;

namespace Phonemic;

public sealed class LogRow
{
    public required string Time { get; init; }
    public required string Text { get; init; }
    public required IBrush Brush { get; init; }
    public required IBrush TimeBrush { get; init; }
}

public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly ObservableCollection<LogRow> _log = new();
    private readonly DispatcherTimer _timer;

    private PhonemicServer? _server;
    private Phonemic.Tray.TrayIcon? _tray;
    private string? _activeUrl;
    private string? _qrUrl;
    private bool _busy;
    private bool _clipInMinutes;
    private bool _quitting;
    private bool _hadClients;
    private DateTimeOffset? _phoneGoneAt;
    private bool _phoneGoneNotified;
    private string? _lastTip;
    private byte[]? _lastCameraSnapshot;
    private DateTime _cameraPreviewAt;
    private Bitmap? _cameraBitmap;

    private IBrush _mutedBrush = Brushes.Gray;
    private IBrush _dimBrush = Brushes.Gray;
    private IBrush _accentBrush = Brushes.Green;
    private IBrush _warnBrush = Brushes.Orange;
    private IBrush _dangerBrush = Brushes.Red;

    public MainWindow()
    {
        InitializeComponent();

        _settings = AppSettings.Load();
        _mutedBrush = Brush("MutedBrush");
        _dimBrush = Brush("DimBrush");
        _accentBrush = Brush("AccentBrush");
        _warnBrush = Brush("WarnBrush");
        _dangerBrush = Brush("DangerBrush");

        ClipAmount.Text = ((int)_settings.ClipSeconds).ToString();
        ApplyClipUnit();
        LogList.ItemsSource = _log;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _timer.Tick += (_, _) => Refresh();

        Loaded += OnLoaded;
        Closing += OnClosing;
        KeyDown += OnKeyDown;

        AppendLog("Dashboard ready.");
        SetState("Stopped");
        Refresh();
    }

    private IBrush Brush(string key) =>
        this.TryFindResource(key, out var value) && value is IBrush brush ? brush : Brushes.Gray;

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        try
        {
            _tray = new Phonemic.Tray.TrayIcon("Phonemic");
            _tray.OpenRequested += ShowFromTray;
            _tray.ToggleServerRequested += () => _ = ToggleServerAsync();
            _tray.QuitRequested += Quit;
        }
        catch (Exception ex)
        {
            AppendLog("ERROR: tray icon unavailable: " + ex.Message);
        }

        _timer.Start();
    }

    private void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_quitting)
            return;

        // Hiding with no tray icon would leave the app unreachable, so quit in that case.
        if (_settings.CloseToTray && _tray is not null)
        {
            e.Cancel = true;
            Hide();
            _tray.UpdateTooltip("Phonemic is still running");
            return;
        }

        Quit();
    }

    private void Quit()
    {
        if (_quitting)
            return;
        _quitting = true;

        _timer.Stop();
        _tray?.Dispose();
        _tray = null;

        var server = _server;
        _server = null;
        _ = Task.Run(async () =>
        {
            if (server is not null)
                await server.DisposeAsync();
        });

        DispatcherTimer.RunOnce(() =>
        {
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                desktop.Shutdown();
            else
                Close();
        }, TimeSpan.FromMilliseconds(250));
    }

    // ------------------------------------------------------------------- state

    private void Refresh()
    {
        var server = _server;
        if (server is not { Running: true })
        {
            _hadClients = false;
            _phoneGoneAt = null;
            _phoneGoneNotified = false;
            ShowIdle();
            return;
        }

        var audio = server.Audio;
        ClientsText.Text = server.Clients.ToString();
        RateText.Text = audio is null ? "Audio off" : $"{audio.SampleRate / 1000.0:0.0} kHz";
        DeviceText.Text = audio?.DeviceName ?? "No playback";
        ToolTip.SetTip(DeviceText, DeviceText.Text);
        DroppedText.Text = audio?.Dropped.ToString() ?? "0";
        UptimeText.Text = FormatDuration(server.Uptime);

        var peak = Math.Clamp(audio?.Peak ?? 0, 0, 1);
        Level.Value = peak;
        LevelDb.Text = peak > 0.001 ? $"{20 * Math.Log10(peak):0} dB" : "–∞ dB";
        LevelHint.Text = server.Clients > 0
            ? peak > 0.005 ? "Audio is flowing" : "Connected, waiting for sound"
            : "No phone connected";

        SetState(server.Clients > 0 ? "Live" : "Running");
        ApplyRecording(server.Recorder?.Status());
        ApplyCamera(server);
        var tip = $"Phonemic — {StatusText.Text}";
        if (tip != _lastTip)
        {
            _lastTip = tip;
            _tray?.UpdateTooltip(tip);
        }
        WatchClients(server.Clients);
    }

    // The phone page retries on its own, so one drop stays quiet. Only a phone that
    // is still missing after this long is worth a sound and a notification.
    private void WatchClients(int clients)
    {
        if (clients > 0)
        {
            if (_phoneGoneAt is not null)
                AppendLog("[phone] reconnected.");
            _hadClients = true;
            _phoneGoneAt = null;
            _phoneGoneNotified = false;
            return;
        }

        if (!_hadClients)
            return;

        _phoneGoneAt ??= DateTimeOffset.UtcNow;

        if (_phoneGoneNotified ||
            DateTimeOffset.UtcNow - _phoneGoneAt.Value < TimeSpan.FromSeconds(10))
            return;

        _phoneGoneNotified = true;
        _hadClients = false;
        AppendLog("[phone] did not come back after 10 s.");
        _tray?.Notify("Phone disconnected",
            "The mic stopped sending and has not reconnected for 10 s. Check the phone page.");
        Phonemic.Tray.AlertSound.Play();
    }

    private void ShowIdle()
    {
        ClientsText.Text = "0";
        RateText.Text = "—";
        DeviceText.Text = "—";
        ToolTip.SetTip(DeviceText, null);
        DroppedText.Text = "—";
        UptimeText.Text = "—";
        Level.Value = 0;
        LevelDb.Text = "–∞ dB";
        LevelHint.Text = "No phone connected";
        SetState("Stopped");
        ApplyRecording(null);
        ApplyCamera(null);
    }

    private void SetState(string text)
    {
        var running = _server is { Running: true };
        var brush = text switch
        {
            "Running" or "Live" => _accentBrush,
            "Starting" => _warnBrush,
            "Error" => _dangerBrush,
            _ => _dimBrush,
        };

        StatusText.Text = text;
        StatusText.Foreground = text == "Stopped" ? _mutedBrush : brush;
        StatusDot.Fill = brush;

        ToggleButton.Content = running ? "Stop server" : "Start server";
        ToggleButton.IsEnabled = !_busy;
        QrStartButton.IsEnabled = !running && !_busy;
    }

    private void UpdateButtons()
    {
        var running = _server is { Running: true };
        ToggleButton.IsEnabled = !_busy;
        QrStartButton.IsEnabled = !running && !_busy;
        SettingsButton.IsEnabled = !_busy;
        CopyButton.IsEnabled = running && _activeUrl is not null;
        PreviewButton.IsEnabled = running;
    }

    // ------------------------------------------------------------- connection

    private void ApplyInfo(PhonemicServer server)
    {
        var urls = server.Urls.Length > 0 ? server.Urls : new[] { server.LocalUrl };
        UrlCombo.ItemsSource = urls;
        UrlCombo.SelectedIndex = 0;
        _activeUrl = urls[0];
        ConnectHint.Text = "Scan the code with your phone camera.";
        ConnectNote.Text = server.Https
            ? "Accept the certificate warning once on the phone."
            : "HTTP blocks the microphone on phones. Turn on HTTPS.";
        _ = RefreshQrAsync(_activeUrl);
        UpdateButtons();
    }

    private void ClearConnection()
    {
        _activeUrl = null;
        _qrUrl = null;
        UrlCombo.ItemsSource = null;
        UrlCombo.SelectedIndex = -1;
        QrImage.Source = null;
        QrFrame.IsVisible = false;
        QrEmpty.IsVisible = true;
        ConnectHint.Text = "Start the server, then scan the code.";
        ConnectNote.Text = "Accept the certificate warning once on the phone.";
        UpdateButtons();
    }

    private Task RefreshQrAsync(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            QrImage.Source = null;
            QrFrame.IsVisible = false;
            QrEmpty.IsVisible = true;
            _qrUrl = null;
            return Task.CompletedTask;
        }

        if (url == _qrUrl && QrImage.Source is not null)
            return Task.CompletedTask;

        try
        {
            var png = PhonemicServer.QrPng(url);
            using var stream = new MemoryStream(png);
            QrImage.Source = new Bitmap(stream);
            QrFrame.IsVisible = true;
            QrEmpty.IsVisible = false;
            _qrUrl = url;
        }
        catch (Exception ex)
        {
            AppendLog("ERROR: could not render the pairing code: " + ex.Message);
        }

        return Task.CompletedTask;
    }

    private async void OnUrlChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (UrlCombo.SelectedItem is not string url)
            return;
        _activeUrl = url;
        await RefreshQrAsync(url);
    }

    private async void OnCopyLink(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_activeUrl))
            return;

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
            return;

        await clipboard.SetTextAsync(_activeUrl);
        AppendLog("Copied the phone address.");
    }

    private void OnOpenPreview(object? sender, RoutedEventArgs e)
    {
        if (_server is null)
            return;
        OpenUrl(_server.LocalUrl);
    }

    // ---------------------------------------------------------------- server

    private async void OnToggleServer(object? sender, RoutedEventArgs e) => await ToggleServerAsync();

    private async Task ToggleServerAsync()
    {
        if (_busy)
            return;

        _busy = true;
        UpdateButtons();
        try
        {
            if (_server is { Running: true })
                await StopServerAsync();
            else
                await StartServerAsync();
        }
        finally
        {
            _busy = false;
            UpdateButtons();
            // A failed start leaves the Error state up; Refresh would wipe it to Stopped.
            if (_server is { Running: true })
                Refresh();
        }
    }

    private async Task StartServerAsync()
    {
        if (await IsPortBusyAsync(_settings.Port))
        {
            AppendLog($"ERROR: port {_settings.Port} is already in use.");
            SetState("Error");
            return;
        }

        SetState("Starting");
        AppendLog($"Starting on port {_settings.Port} ({(_settings.Https ? "https" : "http")})");

        var server = new PhonemicServer(
            new ServerOptions(
                _settings.Port,
                _settings.Https,
                _settings.PlayAudio,
                string.IsNullOrWhiteSpace(_settings.Device) ? null : _settings.Device,
                _settings.RecordSystemAudio,
                string.IsNullOrWhiteSpace(_settings.SystemAudioDevice) ? null : _settings.SystemAudioDevice,
                _settings.Camera),
            AppSettings.DataFolder);
        server.Log += line => Dispatcher.UIThread.Post(() => AppendLog(line));

        try
        {
            await server.StartAsync();
            _server = server;
            ApplyInfo(server);
            AppendLog($"Listening on {server.LocalUrl}");
            SetState("Running");
        }
        catch (Exception ex)
        {
            for (var inner = ex; inner is not null; inner = inner.InnerException)
                AppendLog($"ERROR: {inner.GetType().Name}: {inner.Message}");
            await server.DisposeAsync();
            SetState("Error");
        }
    }

    private async Task StopServerAsync()
    {
        var server = _server;
        _server = null;
        if (server is not null)
        {
            await server.StopAsync();
            AppendLog("Server stopped.");
        }
        ClearConnection();
        ShowIdle();
    }

    private static async Task<bool> IsPortBusyAsync(int port)
    {
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port).WaitAsync(TimeSpan.FromMilliseconds(300));
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }

    // -------------------------------------------------------------- recording

    private async void OnToggleRecording(object? sender, RoutedEventArgs e)
    {
        var recorder = _server?.Recorder;
        if (recorder is null)
            return;

        try
        {
            var status = recorder.Status().Running ? recorder.Stop() : recorder.Start();
            if (!string.IsNullOrWhiteSpace(status.Error))
                AppendLog("ERROR: " + status.Error);
            else
                AppendLog(status.Running ? "Recording started." : "Recording stopped.");
            ApplyRecording(status);
        }
        catch (Exception ex)
        {
            AppendLog("ERROR: " + ex.Message);
        }

        await Task.CompletedTask;
    }

    private async void OnSaveClip(object? sender, RoutedEventArgs e)
    {
        var recorder = _server?.Recorder;
        if (recorder is null)
            return;

        if (!TryClipSeconds(out var seconds, out var error))
        {
            AppendLog("ERROR: " + error);
            return;
        }

        try
        {
            var status = recorder.SaveClip(seconds);
            AppendLog(status.Message is { Length: > 0 } message ? message : $"Saved the last {seconds:0.#} s.");
            ApplyRecording(status);
        }
        catch (Exception ex)
        {
            AppendLog("ERROR: " + ex.Message);
        }

        await Task.CompletedTask;
    }

    private async void OnReplay(object? sender, RoutedEventArgs e)
    {
        var recorder = _server?.Recorder;
        if (recorder is null)
            return;

        try
        {
            if (recorder.Status().Playing)
            {
                ApplyRecording(recorder.StopReplay());
                AppendLog("Replay stopped.");
            }
            else
            {
                if (!TryClipSeconds(out var seconds, out var error))
                {
                    AppendLog("ERROR: " + error);
                    return;
                }
                ApplyRecording(recorder.Replay(seconds));
                AppendLog($"Replaying the last {seconds:0.#} s.");
            }
        }
        catch (Exception ex)
        {
            AppendLog("ERROR: " + ex.Message);
        }

        await Task.CompletedTask;
    }

    private void ApplyRecording(RecordingStatus? status)
    {
        var running = _server is { Running: true };

        if (status is null)
        {
            RecElapsed.Text = "00:00";
            RecStateText.Text = running ? "idle" : "server stopped";
            RecDot.Fill = _dimBrush;
            BufferMeter.Value = 0;
            BufferText.Text = "0:00 / 10:00";
            RecordButton.Content = "Start recording";
            RecordButton.IsEnabled = false;
            ReplayButton.Content = "Replay";
            ReplayButton.IsEnabled = false;
            ClipButton.IsEnabled = false;
            LatestButton.IsEnabled = false;
            RecStatus.Text = running ? "No audio captured yet." : "Server is stopped.";
            return;
        }

        RecElapsed.Text = FormatClock(status.Seconds);
        var capacity = status.BufferCapacity > 0 ? status.BufferCapacity : 600;
        BufferMeter.Value = Math.Clamp(status.BufferSeconds / capacity, 0, 1);
        BufferText.Text = $"{FormatShort(status.BufferSeconds)} / {FormatShort(capacity)}";

        RecStateText.Text = status.Running ? "recording" : status.Playing ? "replaying" : "idle";
        RecDot.Fill = status.Running ? _dangerBrush : status.Playing ? _accentBrush : _dimBrush;

        RecordButton.Content = status.Running ? "Stop and save" : "Start recording";
        RecordButton.IsEnabled = true;

        ReplayButton.Content = status.Playing ? "Stop replay" : "Replay";
        ReplayButton.IsEnabled = status.BufferSeconds > 0;
        ClipButton.IsEnabled = status.BufferSeconds > 0;
        LatestButton.IsEnabled = !string.IsNullOrWhiteSpace(status.LastPath);

        RecStatus.Text = !string.IsNullOrWhiteSpace(status.Error)
            ? status.Error
            : !string.IsNullOrWhiteSpace(status.Message)
                ? status.Message
                : status.Running
                    ? $"Saving {status.File}"
                    : status.BufferSeconds > 0
                        ? $"{FormatShort(status.BufferSeconds)} buffered ({(status.SystemAudio ? "mic + system" : "mic only")})"
                        : $"No audio captured yet ({(status.SystemAudio ? "mic + system" : "mic only")}).";
    }

    private void ApplyCamera(PhonemicServer? server)
    {
        var status = server?.Camera?.Status(server.CameraRegistered);
        if (status is null)
        {
            CameraState.Text = "Unavailable";
            CameraInfo.Text = "Enable the virtual camera in Settings and restart the server.";
            CameraPreview.Source = null;
            CameraPreviewEmpty.IsVisible = true;
            return;
        }

        CameraState.Text = status.Enabled ? "Streaming" : status.Registered ? "Ready" : "Not registered";
        CameraInfo.Text = status.Enabled
            ? $"{status.Width}×{status.Height} · {status.Fps:0.#} fps · rear lens"
            : "Off on the phone · rear lens only";

        var snapshot = status.Enabled ? server?.CameraSnapshot : null;
        CameraPreviewEmpty.IsVisible = snapshot is null;
        if (snapshot is null || ReferenceEquals(snapshot, _lastCameraSnapshot) ||
            DateTime.UtcNow - _cameraPreviewAt < TimeSpan.FromMilliseconds(750))
            return;

        try
        {
            using var stream = new MemoryStream(snapshot);
            var bitmap = new Bitmap(stream);
            var ratio = bitmap.PixelSize.Width / (double)bitmap.PixelSize.Height;
            var availableWidth = Math.Max(160, CameraPreviewHost.Bounds.Width);
            var displayHeight = Math.Clamp(availableWidth / ratio, 120, 260);
            var displayWidth = displayHeight * ratio;
            if (displayWidth > availableWidth)
            {
                displayWidth = availableWidth;
                displayHeight = displayWidth / ratio;
            }
            CameraPreviewFrame.Width = displayWidth;
            CameraPreviewFrame.Height = displayHeight;
            _cameraBitmap?.Dispose();
            _cameraBitmap = bitmap;
            CameraPreview.Source = bitmap;
            _lastCameraSnapshot = snapshot;
            _cameraPreviewAt = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            AppendLog("ERROR: camera preview: " + ex.Message);
        }
    }

    private void OnClipUnit(object? sender, RoutedEventArgs e)
    {
        _clipInMinutes = ReferenceEquals(sender, ClipUnitMinutes);
        ApplyClipUnit();
    }

    private void ApplyClipUnit()
    {
        ClipUnitSeconds.Classes.Set("primary", !_clipInMinutes);
        ClipUnitMinutes.Classes.Set("primary", _clipInMinutes);
    }

    private bool TryClipSeconds(out double seconds, out string error)
    {
        seconds = 0;
        error = string.Empty;

        if (!double.TryParse(ClipAmount.Text, out var amount) || amount <= 0)
        {
            error = "Enter how many seconds or minutes.";
            return false;
        }

        seconds = amount * (_clipInMinutes ? 60 : 1);
        _settings.ClipSeconds = seconds;

        if (seconds > 600)
        {
            error = "The buffer holds at most 10 minutes.";
            return false;
        }

        if (_server?.Recorder?.Status().BufferSeconds <= 0)
        {
            error = "No audio captured yet.";
            return false;
        }

        _settings.Save();
        return true;
    }

    private void OnPreset(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag })
            return;

        ClipAmount.Text = tag;
        _clipInMinutes = false;
        ApplyClipUnit();
    }

    private void OnOpenRecordings(object? sender, RoutedEventArgs e) => OpenFolder(AppSettings.RecordingsFolder);

    private void OnOpenClips(object? sender, RoutedEventArgs e) => OpenFolder(AppSettings.ClipsFolder);

    private void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppendLog("ERROR: " + ex.Message);
        }
    }

    private void OnShowLatest(object? sender, RoutedEventArgs e)
    {
        var path = _server?.Recorder?.LastPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return;

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppendLog("ERROR: " + ex.Message);
        }
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.R)
        {
            e.Handled = true;
            OnReplay(sender, new RoutedEventArgs());
        }
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.S)
        {
            e.Handled = true;
            OnSaveClip(sender, new RoutedEventArgs());
        }
        else if (e.Key == Key.Escape && _server?.Recorder?.Status().Playing == true)
        {
            e.Handled = true;
            ApplyRecording(_server.Recorder.StopReplay());
        }
    }

    // ---------------------------------------------------------------- settings

    private async void OnOpenSettings(object? sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new SettingsWindow(_settings);
            await dialog.ShowDialog(this);
            Refresh();
        }
        catch (Exception ex)
        {
            AppendLog("ERROR: settings: " + ex);
        }
    }

    private void OnClearLog(object? sender, RoutedEventArgs e) => _log.Clear();

    // --------------------------------------------------------------------- log

    private void AppendLog(string line)
    {
        var error = line.Contains("ERROR", StringComparison.OrdinalIgnoreCase);
        var warning = !error && (line.Contains("fail", StringComparison.OrdinalIgnoreCase)
                                || line.Contains("warning", StringComparison.OrdinalIgnoreCase)
                                || line.Contains("unavailable", StringComparison.OrdinalIgnoreCase));

        _log.Add(new LogRow
        {
            Time = DateTime.Now.ToString("HH:mm:ss"),
            Text = line.Trim(),
            Brush = error ? _dangerBrush : warning ? _warnBrush : _mutedBrush,
            TimeBrush = _dimBrush,
        });

        while (_log.Count > 500)
            _log.RemoveAt(0);

        if (LogList.ItemCount > 0)
            LogList.ScrollIntoView(LogList.ItemCount - 1);
    }

    // ----------------------------------------------------------------- helpers

    private static string FormatClock(double seconds)
    {
        var total = Math.Max(0, (int)seconds);
        return total >= 3600
            ? $"{total / 3600:00}:{total % 3600 / 60:00}:{total % 60:00}"
            : $"{total / 60:00}:{total % 60:00}";
    }

    private static string FormatShort(double seconds)
    {
        var total = Math.Max(0, (int)seconds);
        return total >= 3600
            ? $"{total / 3600}:{total % 3600 / 60:00}:{total % 60:00}"
            : $"{total / 60}:{total % 60:00}";
    }

    private static string FormatDuration(double seconds)
    {
        var span = TimeSpan.FromSeconds(Math.Max(0, seconds));
        if (span.TotalHours >= 1)
            return $"{(int)span.TotalHours}h {span.Minutes}m";
        if (span.TotalMinutes >= 1)
            return $"{span.Minutes}m {span.Seconds}s";
        return $"{span.Seconds}s";
    }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // Opening a browser is best effort.
        }
    }
}
