using System.Windows;
using System.Windows.Media;

namespace CentralReuniao;

public partial class AudioMeterWindow : Window
{
    private readonly AudioMeterService _audio;

    public AudioMeterWindow(AudioMeterService audio)
    {
        InitializeComponent();
        _audio = audio;
        _audio.ReadingAvailable += OnReadingAvailable;
        _audio.CaptureStatusChanged += OnCaptureStatusChanged;
        _audio.ReferenceOffsetChanged += OnReferenceOffsetChanged;
        UpdateReferenceText(_audio.ReferenceOffsetDb);
        Closed += (_, _) =>
        {
            _audio.ReadingAvailable -= OnReadingAvailable;
            _audio.CaptureStatusChanged -= OnCaptureStatusChanged;
            _audio.ReferenceOffsetChanged -= OnReferenceOffsetChanged;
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

    private void OnCaptureStatusChanged(string status) => Dispatcher.BeginInvoke(() => StatusText.Text = status);
    private void OnReferenceOffsetChanged(int offset) => Dispatcher.InvokeAsync(() => UpdateReferenceText(offset));

    private void UpdateReferenceText(int offset) =>
        ReferenceText.Text = $"Referência: {(offset > 0 ? "+" : "")}{offset} dB";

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