using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Phonemic.Server;
using Phonemic.Services;

namespace Phonemic;

public partial class SettingsWindow : Window
{
    private const string Automatic = "Auto (CABLE Input)";
    private const string DefaultOutput = "System default output";
    private readonly AppSettings _settings;
    private readonly List<RenderEndpoint> _renderEndpoints = new();

    public SettingsWindow() : this(new AppSettings())
    {
    }

    public SettingsWindow(AppSettings settings)
    {
        InitializeComponent();
        _settings = settings;

        PortBox.Text = settings.Port.ToString();
        HttpsBox.IsChecked = settings.Https;
        AudioBox.IsChecked = settings.PlayAudio;
        TrayBox.IsChecked = settings.CloseToTray;

        var options = new List<string> { Automatic };
        try
        {
            options.AddRange(AudioOutput.Devices().Select(d => d.Name));
        }
        catch
        {
            // No devices is a valid state: the auto option still works.
        }

        DeviceCombo.ItemsSource = options;
        var current = options.FirstOrDefault(o => string.Equals(o, settings.Device, StringComparison.OrdinalIgnoreCase));
        DeviceCombo.SelectedItem = current ?? Automatic;

        SystemAudioBox.IsChecked = settings.RecordSystemAudio;
        CameraBox.IsChecked = settings.Camera;
        try
        {
            _renderEndpoints.AddRange(SystemAudioCapture.Devices());
        }
        catch
        {
            // No render endpoints is a valid state: the default option still works.
        }
        var renderOptions = new List<string> { DefaultOutput };
        renderOptions.AddRange(_renderEndpoints.Select(d => d.Name));
        SystemDeviceCombo.ItemsSource = renderOptions;
        SystemDeviceCombo.SelectedItem =
            _renderEndpoints.FirstOrDefault(d => d.Id == settings.SystemAudioDevice)?.Name
            ?? DefaultOutput;

        PathText.Text = AppSettings.DataFolder;
    }

    private void OnOpenRecordings(object? sender, RoutedEventArgs e) => OpenFolder(AppSettings.RecordingsFolder);

    private void OnOpenClips(object? sender, RoutedEventArgs e) => OpenFolder(AppSettings.ClipsFolder);

    private void OnDone(object? sender, RoutedEventArgs e)
    {
        if (int.TryParse(PortBox.Text, out var port) && port is >= 1024 and <= 65535)
            _settings.Port = port;

        _settings.Https = HttpsBox.IsChecked == true;
        _settings.PlayAudio = AudioBox.IsChecked == true;
        _settings.RecordSystemAudio = SystemAudioBox.IsChecked == true;
        _settings.Camera = CameraBox.IsChecked == true;
        _settings.CloseToTray = TrayBox.IsChecked == true;

        _settings.SystemAudioDevice =
            _renderEndpoints.FirstOrDefault(d => d.Name == (SystemDeviceCombo.SelectedItem as string))?.Id
            ?? string.Empty;

        var device = DeviceCombo.SelectedItem as string;
        _settings.Device = string.Equals(device, Automatic, StringComparison.Ordinal)
            ? string.Empty
            : device ?? string.Empty;

        _settings.Save();
        Close();
    }

    private static void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch
        {
            // Opening Explorer is best effort.
        }
    }
}
