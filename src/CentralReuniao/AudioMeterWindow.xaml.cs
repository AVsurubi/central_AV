using System.Windows;
using System.Windows.Media;
using System.Windows.Controls;

namespace CentralReuniao;

public partial class AudioMeterWindow : Window
{
    private readonly AudioMeterService _audio;
    private bool _initializingDevices;

    public AudioMeterWindow(AudioMeterService audio)
    {
        InitializeComponent();
        _audio = audio;
        _audio.ReadingAvailable += OnReadingAvailable;
        _audio.CaptureStatusChanged += OnCaptureStatusChanged;
        _audio.ReferenceOffsetChanged += OnReferenceOffsetChanged;
        _audio.InputDeviceStatusChanged += OnInputDeviceStatusChanged;
        UpdateReferenceText(_audio.ReferenceOffsetDb);
        RefreshInputDevices(false);
        UpdateDeviceStatus(_audio.CurrentDeviceName, _audio.IsDeviceConnected, _audio.CurrentDeviceStatus);

        Closed += (_, _) =>
        {
            _audio.ReadingAvailable -= OnReadingAvailable;
            _audio.CaptureStatusChanged -= OnCaptureStatusChanged;
            _audio.ReferenceOffsetChanged -= OnReferenceOffsetChanged;
            _audio.InputDeviceStatusChanged -= OnInputDeviceStatusChanged;
        };
    }

    private void OnReadingAvailable(AudioMeterReading reading) => Dispatcher.InvokeAsync(() =>
    {
        LevelBar.Value = reading.LevelPercent;
        DbText.Text = $"{reading.RmsDb:0.0} dBFS";
        PeakText.Text = $"Pico: {reading.PeakDb:0.0} dBFS";
        LevelStatusText.Text = reading.Status;
        LevelStatusText.Foreground = StatusBrush(reading.Status);
    });

    private void OnCaptureStatusChanged(string status) =>
        Dispatcher.BeginInvoke(() => StatusText.Text = status);

    private void OnReferenceOffsetChanged(int offset) =>
        Dispatcher.InvokeAsync(() => UpdateReferenceText(offset));

    private void OnInputDeviceStatusChanged(string name, bool connected, string status) =>
        Dispatcher.InvokeAsync(() => UpdateDeviceStatus(name, connected, status));

    private void UpdateDeviceStatus(string name, bool connected, string status)
    {
        DeviceStatusText.Text = $"{(connected ? "● Conectado" : "● Desconectado")}  •  {name}  •  {status}";
        DeviceStatusText.Foreground = connected
            ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(46, 204, 113))
            : new SolidColorBrush(System.Windows.Media.Color.FromRgb(239, 83, 80));
    }

    private void RefreshInputDevices(bool restartCapture)
    {
        _initializingDevices = true;
        try
        {
            var devices = _audio.GetInputDevices();
            InputDeviceCombo.ItemsSource = devices;
            InputDeviceCombo.SelectedValue = _audio.SelectedDeviceId;

            if (InputDeviceCombo.SelectedItem is null && devices.Count > 0 &&
                string.IsNullOrWhiteSpace(_audio.SelectedDeviceId))
            {
                var defaultDevice = devices.FirstOrDefault(d => d.IsDefault) ?? devices[0];
                InputDeviceCombo.SelectedValue = defaultDevice.Id;
            }
        }
        finally
        {
            _initializingDevices = false;
        }

        if (restartCapture)
            _audio.RefreshSelectedDevice();

        UpdateDeviceStatus(_audio.CurrentDeviceName, _audio.IsDeviceConnected, _audio.CurrentDeviceStatus);
    }

    private void InputDeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializingDevices || InputDeviceCombo.SelectedItem is not AudioInputDevice device)
            return;

        _audio.SelectInputDevice(device.Id);
    }

    private void RefreshDevices_Click(object sender, RoutedEventArgs e) =>
        RefreshInputDevices(true);

    private void UpdateReferenceText(int offset) =>
        ReferenceText.Text = $"Referência: {(offset > 0 ? "+" : "")}{offset} dB";

    // Usa explicitamente o Brush do WPF para evitar conflito com Windows Forms.
    private static System.Windows.Media.Brush StatusBrush(string status) => status switch
    {
        "IDEAL" => new SolidColorBrush(System.Windows.Media.Color.FromRgb(46, 204, 113)),
        "BAIXO" or "ALTO" => new SolidColorBrush(System.Windows.Media.Color.FromRgb(241, 196, 15)),
        _ => new SolidColorBrush(System.Windows.Media.Color.FromRgb(239, 83, 80))
    };

    private void DecreaseReference_Click(object sender, RoutedEventArgs e) => _audio.AdjustReference(-5);
    private void IncreaseReference_Click(object sender, RoutedEventArgs e) => _audio.AdjustReference(5);
    private void CloseWindow_Click(object sender, RoutedEventArgs e) => Close();
}