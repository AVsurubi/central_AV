using Deskband11Lib.Core;
using Deskband11Lib.Wpf;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace CentralReuniao;

public partial class TaskbarMeterWindow : Window
{
    private readonly AudioMeterService _audio;
    private AudioMeterWindow? _fullMeterWindow;
    private bool _showJwNext = true;

    public TaskbarContentHost TaskbarContentHost { get; }
    public event Action<string>? PresentationSelected;

    public TaskbarMeterWindow(AudioMeterService audio)
    {
        InitializeComponent();
        _audio = audio;
        _audio.ReadingAvailable += OnReadingAvailable;
        _audio.CaptureStatusChanged += OnCaptureStatusChanged;

        TaskbarContentHost = new TaskbarContentHost(this, (FrameworkElement)Content,
            new TaskbarContentHostOptions
            {
                PreferredWidth = 360,
                PreferredHeight = 40,
                Placement = TaskbarContentPlacement.Auto,
                TrackTaskbarButtons = true,
                TrackNotificationArea = true
            });
    }

    public async Task PrepareTaskbarContentAsync() => await TaskbarContentHost.AttachWhenLayoutReadyAsync();

    private void OnReadingAvailable(AudioMeterReading reading) => Dispatcher.InvokeAsync(() =>
    {
        CompactLevelBar.Value = reading.LevelPercent;
        var compactWidth = Math.Max(0, CompactPeakCanvas.ActualWidth - CompactPeakMarker.Width);
        Canvas.SetLeft(CompactPeakMarker, Math.Clamp((reading.PeakHoldDb + 60.0) / 60.0, 0, 1) * compactWidth);
        CompactDbText.Text = $"{reading.RmsDb:0.0} dBFS";
        CompactStatusText.Text = reading.Status;
        var color = StatusColor(reading.Status);
        CompactStatusText.Foreground = new SolidColorBrush(color);
        CompactLevelBar.Foreground = new SolidColorBrush(color);
    });

    private void OnCaptureStatusChanged(string status) => Dispatcher.BeginInvoke(() =>
    {
        CompactStatusText.Text = status;
        CompactStatusText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(174, 181, 193));
    });

    private static System.Windows.Media.Color StatusColor(string status) => status switch
    {
        "IDEAL" => System.Windows.Media.Color.FromRgb(46, 204, 113),
        "BAIXO" or "ALTO" => System.Windows.Media.Color.FromRgb(241, 196, 15),
        _ => System.Windows.Media.Color.FromRgb(239, 83, 80)
    };

    private void OpenMeter_Click(object sender, MouseButtonEventArgs e)
    {
        if (_fullMeterWindow is null || !_fullMeterWindow.IsVisible)
        {
            _fullMeterWindow = new AudioMeterWindow(_audio);
            _fullMeterWindow.Closed += (_, _) => _fullMeterWindow = null;
            _fullMeterWindow.Show();
        }
        _fullMeterWindow.Activate();
    }

    private void TogglePresentation_Click(object sender, RoutedEventArgs e)
    {
        var app = _showJwNext ? "JW" : "Zoom";
        PresentationSelected?.Invoke(app);
        _showJwNext = !_showJwNext;
    }

    private void CloseCentral_Click(object sender, RoutedEventArgs e)
    {
        if (System.Windows.MessageBox.Show(
            "Fechar a Central de Reunião? JW Library e Zoom continuarão abertos.",
            "Central de Reunião", MessageBoxButton.YesNo, MessageBoxImage.Question,
            MessageBoxResult.No) == MessageBoxResult.Yes)
            System.Windows.Application.Current.Shutdown();
    }

    protected override void OnClosed(EventArgs e)
    {
        _audio.ReadingAvailable -= OnReadingAvailable;
        _audio.CaptureStatusChanged -= OnCaptureStatusChanged;
        _fullMeterWindow?.Close();
        TaskbarContentHost.Dispose();
        base.OnClosed(e);
    }
}