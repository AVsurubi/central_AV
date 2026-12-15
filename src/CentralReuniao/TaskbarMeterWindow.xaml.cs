using Deskband11Lib.Core;
using Deskband11Lib.Wpf;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace CentralReuniao;

public partial class TaskbarMeterWindow : Window
{
    private readonly AudioMeterService _audio;
    private AudioMeterWindow? _fullMeterWindow;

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

    private void ShowJw_Click(object sender, RoutedEventArgs e)
    {
        WriteControlDiagnostic("CLICK RECEBIDO: botão JW");
        PresentationSelected?.Invoke("JW");
    }

    private void ShowZoom_Click(object sender, RoutedEventArgs e)
    {
        WriteControlDiagnostic("CLICK RECEBIDO: botão ZOOM");
        PresentationSelected?.Invoke("Zoom");
    }

    private static void WriteControlDiagnostic(string message)
    {
        try
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var file = System.IO.Path.Combine(desktop, "CentralReuniao-window-diagnostics.log");
            System.IO.File.AppendAllText(file, $"{Environment.NewLine}[BOTÃO {DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}");
        }
        catch { }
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