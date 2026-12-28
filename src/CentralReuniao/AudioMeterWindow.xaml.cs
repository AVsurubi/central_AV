using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Color = System.Windows.Media.Color;
using Brushes = System.Windows.Media.Brushes;
using Rectangle = System.Windows.Shapes.Rectangle;
using Point = System.Windows.Point;

namespace CentralReuniao;

public partial class AudioMeterWindow : Window
{
    private readonly AudioMeterService _audio;
    private readonly Queue<(DateTime Time, double Db)> _history = new();
    private bool _initializingDevices;
    private bool _paused;
    private bool _isFullscreen;
    private WindowStyle _previousWindowStyle;
    private WindowState _previousWindowState;
    private ResizeMode _previousResizeMode;
    private int _lastClippingCount;
    private readonly CultureInfo _ptBr = CultureInfo.GetCultureInfo("pt-BR");

    public AudioMeterWindow(AudioMeterService audio)
    {
        InitializeComponent();
        _audio = audio;
        _audio.ReadingAvailable += OnReadingAvailable;
        _audio.CaptureStatusChanged += OnCaptureStatusChanged;
        _audio.ReferenceOffsetChanged += OnReferenceOffsetChanged;
        _audio.InputDeviceStatusChanged += OnInputDeviceStatusChanged;

        UpdateReferenceText(_audio.ReferenceOffsetDb);
        UpdateCalibrationText(_audio.CalibrationOffsetDb);
        UpdateCalibrationText(_audio.CalibrationOffsetDb);
        SpeedCombo.SelectedIndex = _audio.SpeedMode == "Rápido" ? 0 : _audio.SpeedMode == "Lento" ? 2 : 1;
        ChannelCombo.SelectedIndex = _audio.ChannelMode == "Esquerdo" ? 1 : _audio.ChannelMode == "Direito" ? 2 : 0;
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
        if (_paused) return;
        DbText.Text = reading.RmsDb.ToString("0.0", _ptBr);
        LevelBar.Value = reading.LevelPercent;
        RecentPeakText.Text = reading.PeakDb.ToString("0.0", _ptBr);
        MaximumPeakText.Text = reading.MaximumPeakDb.ToString("0.0", _ptBr);
        ClippingText.Text = reading.ClippingCount.ToString(_ptBr);
        StereoPeakText.Text = $"{reading.LeftPeakDb.ToString("0.0", _ptBr)} / {reading.RightPeakDb.ToString("0.0", _ptBr)}";
        PeakStatusText.Text = reading.PeakHoldDb.ToString("0.0", _ptBr) + " dB";
        LevelStatusText.Text = reading.Status;
        LevelStatusText.Foreground = StatusBrush(reading.Status);
        PeakStatusText.Foreground = StatusBrush(reading.Status);
        ClassificationBadge.Background = StatusBackground(reading.Status);
        GuidanceText.Text = Guidance(reading.Status);

        var trackWidth = Math.Max(0, PeakCanvas.ActualWidth - PeakMarker.Width);
        var markerPosition = Math.Clamp((reading.PeakHoldDb + 60.0) / 60.0, 0, 1) * trackWidth;
        Canvas.SetLeft(PeakMarker, markerPosition);
        Canvas.SetTop(PeakMarker, 6);

        var now = DateTime.UtcNow;
        _history.Enqueue((now, reading.RmsDb));
        while (_history.Count > 0 && (now - _history.Peek().Time).TotalSeconds > 30)
            _history.Dequeue();
        DrawHistory();

        if (FlashOnClipCheck.IsChecked == true && reading.ClippingCount > _lastClippingCount)
        {
            Background = new SolidColorBrush(Color.FromRgb(65, 25, 28));
            CaptureBadge.Text = "● ESTOURO";
            CaptureBadge.Foreground = Brushes.OrangeRed;
        }
        else
        {
            Background = new SolidColorBrush(Color.FromRgb(15, 19, 25));
            CaptureBadge.Text = "● Medindo";
            CaptureBadge.Foreground = new SolidColorBrush(Color.FromRgb(85, 215, 167));
        }
        _lastClippingCount = reading.ClippingCount;
    });

    private void DrawHistory()
    {
        if (HistoryCanvas.ActualWidth < 10 || HistoryCanvas.ActualHeight < 10) return;
        HistoryCanvas.Children.Clear();
        var width = HistoryCanvas.ActualWidth;
        var height = HistoryCanvas.ActualHeight;

        var idealTop = DbToY(-18, height);
        var idealBottom = DbToY(-6, height);
        var idealBand = new Rectangle
        {
            Width = width, Height = Math.Max(1, idealBottom - idealTop),
            Fill = new SolidColorBrush(Color.FromArgb(55, 47, 190, 139))
        };
        Canvas.SetLeft(idealBand, 0);
        Canvas.SetTop(idealBand, idealTop);
        HistoryCanvas.Children.Add(idealBand);

        foreach (var db in new[] { 0, -20, -40, -60 })
        {
            var y = DbToY(db, height);
            var line = new Line
            {
                X1 = 0, X2 = width, Y1 = y, Y2 = y,
                Stroke = new SolidColorBrush(Color.FromRgb(55, 67, 78)),
                StrokeThickness = 1
            };
            HistoryCanvas.Children.Add(line);
        }

        if (_history.Count < 2) return;
        var first = _history.Peek().Time;
        var span = Math.Max(1, (DateTime.UtcNow - first).TotalSeconds);
        var points = new PointCollection();
        foreach (var item in _history)
        {
            var x = Math.Clamp((item.Time - first).TotalSeconds / 30.0 * width, 0, width);
            points.Add(new Point(x, DbToY(item.Db, height)));
        }
        var trace = new Polyline
        {
            Points = points,
            Stroke = new SolidColorBrush(Color.FromRgb(67, 207, 155)),
            StrokeThickness = 3,
            StrokeLineJoin = PenLineJoin.Round
        };
        HistoryCanvas.Children.Add(trace);
    }

    private static double DbToY(double db, double height) =>
        Math.Clamp((-db / 60.0) * height, 0, height);

    private void HistoryCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => DrawHistory();

    private void OnCaptureStatusChanged(string status) => Dispatcher.BeginInvoke(() =>
    {
        StatusText.Text = status;
        if (! _audio.IsDeviceConnected)
        {
            CaptureBadge.Text = "● Sem entrada";
            CaptureBadge.Foreground = Brushes.OrangeRed;
        }
    });

    private void OnReferenceOffsetChanged(int offset) =>
        Dispatcher.InvokeAsync(() => UpdateReferenceText(offset));

    private void OnInputDeviceStatusChanged(string name, bool connected, string status) =>
        Dispatcher.InvokeAsync(() => UpdateDeviceStatus(name, connected, status));

    private void UpdateDeviceStatus(string name, bool connected, string status)
    {
        DeviceStatusTextFallback(name, connected, status);
        StatusText.Text = connected ? $"Processamento mínimo • {name}" : status;
        CaptureBadge.Text = connected ? "● Medindo" : "● Sem entrada";
        CaptureBadge.Foreground = connected ? new SolidColorBrush(Color.FromRgb(85, 215, 167)) : Brushes.OrangeRed;
    }

    private void DeviceStatusTextFallback(string name, bool connected, string status) { }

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
        finally { _initializingDevices = false; }
        if (restartCapture) _audio.RefreshSelectedDevice();
        UpdateDeviceStatus(_audio.CurrentDeviceName, _audio.IsDeviceConnected, _audio.CurrentDeviceStatus);
    }

    private void InputDeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializingDevices || InputDeviceCombo.SelectedItem is not AudioInputDevice device) return;
        _audio.SelectInputDevice(device.Id);
    }

    private void RefreshDevices_Click(object sender, RoutedEventArgs e) => RefreshInputDevices(true);

    private void ChannelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // O XAML pode disparar este evento durante InitializeComponent,
        // antes de o serviço de áudio ser atribuído no construtor.
        if (_audio is null) return;
        if (ChannelCombo.SelectedItem is ComboBoxItem item && item.Content is string mode)
            _audio.SetChannelMode(mode);
    }

    private void SpeedCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Evita acessar o serviço antes da conclusão da inicialização da janela.
        if (_audio is null) return;
        if (SpeedCombo.SelectedItem is ComboBoxItem item && item.Content is string mode)
            _audio.SetSpeedMode(mode);
    }

    private void UpdateReferenceText(int offset) =>
        RangeReferenceText.Text = $"Faixa: {(offset >= 0 ? "+" : "")}{offset} dB";

    private void UpdateCalibrationText(double offset) =>
        ReferenceText.Text = $"{(offset >= 0 ? "+" : "")}{offset:0.0} dB";

    private static System.Windows.Media.Brush StatusBrush(string status) => status switch
    {
        "IDEAL" => new SolidColorBrush(Color.FromRgb(67, 207, 155)),
        "BAIXO" or "ALTO" => new SolidColorBrush(Color.FromRgb(238, 184, 75)),
        _ => new SolidColorBrush(Color.FromRgb(239, 95, 89))
    };

    private static System.Windows.Media.Brush StatusBackground(string status) => status switch
    {
        "IDEAL" => new SolidColorBrush(Color.FromRgb(25, 78, 63)),
        "BAIXO" or "ALTO" => new SolidColorBrush(Color.FromRgb(85, 64, 30)),
        _ => new SolidColorBrush(Color.FromRgb(85, 39, 40))
    };

    private static string Guidance(string status) => status switch
    {
        "MUITO BAIXO" => "Aumente o nível da voz ou da mesa de som.",
        "BAIXO" => "Aproxime-se da faixa ideal.",
        "IDEAL" => "Mantenha o ajuste atual.",
        "ALTO" => "Reduza um pouco o nível de entrada.",
        _ => "Atenção: nível muito alto, reduza o ganho."
    };

    private void DecreaseCalibration_Click(object sender, RoutedEventArgs e)
    {
        _audio.AdjustCalibration(-0.5);
        UpdateCalibrationText(_audio.CalibrationOffsetDb);
    }

    private void IncreaseCalibration_Click(object sender, RoutedEventArgs e)
    {
        _audio.AdjustCalibration(0.5);
        UpdateCalibrationText(_audio.CalibrationOffsetDb);
    }

    private void DecreaseReference_Click(object sender, RoutedEventArgs e) => _audio.AdjustReference(-5);
    private void IncreaseReference_Click(object sender, RoutedEventArgs e) => _audio.AdjustReference(5);

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        _paused = !_paused;
        PauseButton.Content = _paused ? "▶  Continuar" : "Ⅱ  Pausar";
        if (!_paused) DrawHistory();
    }

    private void FullScreen_Click(object sender, RoutedEventArgs e)
    {
        if (!_isFullscreen)
        {
            _previousWindowStyle = WindowStyle;
            _previousWindowState = WindowState;
            _previousResizeMode = ResizeMode;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
            _isFullscreen = true;
        }
        else
        {
            WindowStyle = _previousWindowStyle;
            ResizeMode = _previousResizeMode;
            WindowState = _previousWindowState;
            _isFullscreen = false;
        }
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        _audio.ResetStatistics();
        _history.Clear();
        _lastClippingCount = 0;
        RecentPeakText.Text = "-120,0";
        MaximumPeakText.Text = "-120,0";
        ClippingText.Text = "0";
        StereoPeakText.Text = "-120,0 / -120,0";
        PeakStatusText.Text = "-120,0 dB";
        DrawHistory();
    }

    private void CloseWindow_Click(object sender, RoutedEventArgs e) => Close();
}