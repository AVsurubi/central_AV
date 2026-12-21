using NAudio.Wave;
using NAudio.CoreAudioApi;
using System.IO;
using System.Text.Json;

namespace CentralReuniao;

public readonly record struct AudioMeterReading(double RmsDb, double PeakDb, double LevelPercent, string Status, double PeakHoldDb, double MaximumPeakDb, int ClippingCount, double LeftPeakDb, double RightPeakDb);

public sealed record AudioInputDevice(string Id, string Name, bool IsDefault)
{
    public string DisplayName => IsDefault ? $"{Name} (Padrão)" : Name;
}

/// <summary>Captura áudio de um dispositivo de entrada selecionado no Windows.</summary>
public sealed class AudioMeterService : IDisposable
{
    private sealed class MeterSettings
    {
        public int ReferenceOffsetDb { get; set; }
        public string? InputDeviceId { get; set; }
        public string SpeedMode { get; set; } = "Médio";
        public string ChannelMode { get; set; } = "Automático";
        public double CalibrationOffsetDb { get; set; }
    }

    private WasapiCapture? _capture;
    private MMDevice? _captureDevice;
    private bool _disposed;
    private bool _started;
    private int _referenceOffsetDb;
    private string _selectedDeviceId = string.Empty;
    private string _speedMode = "Médio";
    private string _channelMode = "Automático";
    private double _calibrationOffsetDb;
    private double _peakHoldDb = -120;
    private double _maximumPeakDb = -120;
    private double _smoothedRmsDb = -120;
    private int _clippingCount;
    private DateTime _holdUntilUtc = DateTime.MinValue;
    private DateTime _lastReadingUtc = DateTime.MinValue;

    public event Action<AudioMeterReading>? ReadingAvailable;
    public event Action<string>? CaptureStatusChanged;
    public event Action<int>? ReferenceOffsetChanged;
    public event Action<string, bool, string>? InputDeviceStatusChanged;

    public int ReferenceOffsetDb => _referenceOffsetDb;
    public string SpeedMode => _speedMode;
    public string ChannelMode => _channelMode;
    public double CalibrationOffsetDb => _calibrationOffsetDb;
    public double PeakHoldDb => _peakHoldDb;
    public double MaximumPeakDb => _maximumPeakDb;
    public int ClippingCount => _clippingCount;
    public string SelectedDeviceId => _selectedDeviceId;
    public string CurrentDeviceName { get; private set; } = "Nenhum dispositivo";
    public bool IsDeviceConnected { get; private set; }
    public string CurrentDeviceStatus { get; private set; } = "Aguardando dispositivo de entrada";

    public AudioMeterService()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var settings = JsonSerializer.Deserialize<MeterSettings>(File.ReadAllText(SettingsPath));
                _referenceOffsetDb = Math.Clamp(settings?.ReferenceOffsetDb ?? 0, -60, 60);
                _selectedDeviceId = settings?.InputDeviceId ?? string.Empty;
                _speedMode = NormalizeSpeed(settings?.SpeedMode ?? "Médio");
                _channelMode = NormalizeChannel(settings?.ChannelMode ?? "Automático");
                _calibrationOffsetDb = Math.Clamp(settings?.CalibrationOffsetDb ?? 0, -24, 24);
            }
        }
        catch
        {
            _referenceOffsetDb = 0;
            _selectedDeviceId = string.Empty;
        }
    }

    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CentralReuniao", "audio-meter.json");

    public IReadOnlyList<AudioInputDevice> GetInputDevices()
    {
        var devices = new List<AudioInputDevice>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string? defaultId = null;
            try
            {
                using var defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
                defaultId = defaultDevice.ID;
            }
            catch { }

            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                try
                {
                    devices.Add(new AudioInputDevice(
                        device.ID,
                        device.FriendlyName,
                        string.Equals(device.ID, defaultId, StringComparison.OrdinalIgnoreCase)));
                }
                finally
                {
                    device.Dispose();
                }
            }
        }
        catch { }

        return devices.OrderByDescending(d => d.IsDefault).ThenBy(d => d.Name).ToArray();
    }

    public void Start()
    {
        if (_disposed || _started) return;
        _started = true;
        StartSelectedDevice();
    }

    public void SelectInputDevice(string deviceId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(deviceId)) return;
        if (string.Equals(_selectedDeviceId, deviceId, StringComparison.OrdinalIgnoreCase)) return;

        _selectedDeviceId = deviceId;
        SaveSettings();

        if (_started)
        {
            StopCapture();
            StartSelectedDevice();
        }
        else
        {
            var device = GetInputDevices().FirstOrDefault(d =>
                string.Equals(d.Id, _selectedDeviceId, StringComparison.OrdinalIgnoreCase));
            SetDeviceStatus(device?.Name ?? "Dispositivo não encontrado", device is not null,
                device is null ? "Dispositivo desconectado" : "Dispositivo selecionado");
        }
    }

    public void RefreshSelectedDevice()
    {
        if (_disposed) return;
        if (_started)
        {
            StopCapture();
            StartSelectedDevice();
        }
    }

    public void AdjustCalibration(double deltaDb)
    {
        if (deltaDb != -0.5 && deltaDb != 0.5) return;
        _calibrationOffsetDb = Math.Clamp(_calibrationOffsetDb + deltaDb, -24, 24);
        SaveSettings();
    }

    public void SetChannelMode(string mode)
    {
        _channelMode = NormalizeChannel(mode);
        SaveSettings();
    }

    private static string NormalizeChannel(string? mode) => mode is "Esquerdo" or "Direito" ? mode : "Automático";

    public void SetSpeedMode(string mode)
    {
        var normalized = NormalizeSpeed(mode);
        if (_speedMode == normalized) return;
        _speedMode = normalized;
        SaveSettings();
    }

    public void ResetStatistics()
    {
        _maximumPeakDb = -120;
        _peakHoldDb = -120;
        _clippingCount = 0;
        _holdUntilUtc = DateTime.MinValue;
        _lastReadingUtc = DateTime.MinValue;
    }

    private static string NormalizeSpeed(string? mode) => mode is "Rápido" or "Lento" ? mode : "Médio";

    public void AdjustReference(int deltaDb)
    {
        if (deltaDb != -5 && deltaDb != 5) return;
        _referenceOffsetDb = Math.Clamp(_referenceOffsetDb + deltaDb, -60, 60);
        SaveSettings();
        ReferenceOffsetChanged?.Invoke(_referenceOffsetDb);
    }

    private void StartSelectedDevice()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var available = GetInputDevices();

            if (available.Count == 0)
            {
                SetDeviceStatus("Nenhum dispositivo de entrada", false, "Nenhuma entrada de áudio disponível");
                CaptureStatusChanged?.Invoke("Conecte um microfone ou dispositivo de áudio USB.");
                return;
            }

            if (string.IsNullOrWhiteSpace(_selectedDeviceId))
            {
                var defaultDevice = available.FirstOrDefault(d => d.IsDefault) ?? available[0];
                _selectedDeviceId = defaultDevice.Id;
            }

            var selected = available.FirstOrDefault(d =>
                string.Equals(d.Id, _selectedDeviceId, StringComparison.OrdinalIgnoreCase));

            if (selected is null)
            {
                SetDeviceStatus("Dispositivo selecionado não encontrado", false, "Desconectado — escolha outra entrada ou reconecte o dispositivo");
                CaptureStatusChanged?.Invoke("A entrada selecionada não está conectada.");
                return;
            }

            var device = enumerator.GetDevice(selected.Id);
            _captureDevice = device;
            var capture = new WasapiCapture(device);
            capture.DataAvailable += OnDataAvailable;
            capture.RecordingStopped += OnRecordingStopped;
            _capture = capture;
            capture.StartRecording();

            SetDeviceStatus(selected.Name, true, "Conectado");
            CaptureStatusChanged?.Invoke("Captando áudio de: " + selected.Name);
        }
        catch (Exception ex)
        {
            StopCapture();
            SetDeviceStatus(CurrentDeviceName, false, "Não foi possível acessar este dispositivo");
            CaptureStatusChanged?.Invoke("Não foi possível iniciar a captura: " + ex.Message);
        }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (sender is not WasapiCapture capture || e.BytesRecorded <= 0) return;
        var format = capture.WaveFormat;
        var bytesPerSample = Math.Max(1, format.BitsPerSample / 8);
        double sumSquares = 0, peak = 0, leftPeak = 0, rightPeak = 0;
        var valid = 0;

        for (var offset = 0; offset + bytesPerSample <= e.BytesRecorded; offset += bytesPerSample)
        {
            double sample;
            if (format.Encoding == WaveFormatEncoding.IeeeFloat && format.BitsPerSample == 32)
                sample = BitConverter.ToSingle(e.Buffer, offset);
            else if (format.Encoding == WaveFormatEncoding.Pcm && format.BitsPerSample == 8)
                sample = (e.Buffer[offset] - 128) / 128.0;
            else if (format.Encoding == WaveFormatEncoding.Pcm && format.BitsPerSample == 16)
                sample = BitConverter.ToInt16(e.Buffer, offset) / 32768.0;
            else if (format.Encoding == WaveFormatEncoding.Pcm && format.BitsPerSample == 24)
            {
                var value = e.Buffer[offset] | (e.Buffer[offset + 1] << 8) | (e.Buffer[offset + 2] << 16);
                if ((value & 0x800000) != 0) value |= unchecked((int)0xFF000000);
                sample = value / 8388608.0;
            }
            else if (format.Encoding == WaveFormatEncoding.Pcm && format.BitsPerSample == 32)
                sample = BitConverter.ToInt32(e.Buffer, offset) / 2147483648.0;
            else continue;

            if (double.IsNaN(sample) || double.IsInfinity(sample)) continue;
            var magnitude = Math.Min(1.0, Math.Abs(sample));
            var channel = (offset / bytesPerSample) % Math.Max(1, format.Channels);
            if (channel == 0) leftPeak = Math.Max(leftPeak, magnitude);
            else if (channel == 1) rightPeak = Math.Max(rightPeak, magnitude);
            var selectedForMeasurement = _channelMode == "Automático" ||
                (_channelMode == "Esquerdo" && channel == 0) ||
                (_channelMode == "Direito" && channel == 1);
            if (selectedForMeasurement)
            {
                sumSquares += magnitude * magnitude;
                peak = Math.Max(peak, magnitude);
                valid++;
            }
        }

        if (valid == 0) return;
        var rawRmsDb = ToDb(Math.Sqrt(sumSquares / valid)) + _calibrationOffsetDb;
        var rawPeakDb = ToDb(peak);
        var peakDb = rawPeakDb + _calibrationOffsetDb;
        var now = DateTime.UtcNow;
        var elapsed = _lastReadingUtc == DateTime.MinValue ? 0.05 : Math.Clamp((now - _lastReadingUtc).TotalSeconds, 0.01, 0.25);
        _lastReadingUtc = now;

        var smoothing = _speedMode == "Rápido" ? 0.82 : _speedMode == "Lento" ? 0.24 : 0.48;
        _smoothedRmsDb = _smoothedRmsDb <= -119 ? rawRmsDb : _smoothedRmsDb + (rawRmsDb - _smoothedRmsDb) * smoothing;

        if (peakDb > _peakHoldDb)
        {
            _peakHoldDb = peakDb;
            _holdUntilUtc = now.AddSeconds(1.5);
        }
        else if (now > _holdUntilUtc)
        {
            var releaseDbPerSecond = _speedMode == "Rápido" ? 18.0 : _speedMode == "Lento" ? 5.0 : 10.0;
            _peakHoldDb = Math.Max(peakDb, _peakHoldDb - releaseDbPerSecond * elapsed);
        }

        _maximumPeakDb = Math.Max(_maximumPeakDb, peakDb);
        if (rawPeakDb >= -0.1) Interlocked.Increment(ref _clippingCount);

        var level = Math.Clamp((_smoothedRmsDb + 60.0) / 60.0 * 100.0, 0, 100);
        ReadingAvailable?.Invoke(new AudioMeterReading(_smoothedRmsDb, peakDb, level,
            Classify(_peakHoldDb), _peakHoldDb, _maximumPeakDb, _clippingCount, ToDb(leftPeak) + _calibrationOffsetDb, ToDb(rightPeak) + _calibrationOffsetDb));
    }

    private string Classify(double db)
    {
        var veryLow = -36 + _referenceOffsetDb;
        var low = -18 + _referenceOffsetDb;
        var high = -6 + _referenceOffsetDb;
        var veryHigh = -3 + _referenceOffsetDb;
        if (db < veryLow) return "MUITO BAIXO";
        if (db < low) return "BAIXO";
        if (db <= high) return "IDEAL";
        if (db <= veryHigh) return "ALTO";
        return "MUITO ALTO";
    }

    private static double ToDb(double value) => value <= 0.000001 ? -120 : 20.0 * Math.Log10(value);

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is not null)
        {
            SetDeviceStatus(CurrentDeviceName, false, "Captura interrompida — verifique a conexão");
            CaptureStatusChanged?.Invoke("Captura interrompida: " + e.Exception.Message);
        }
    }

    private void SetDeviceStatus(string name, bool connected, string status)
    {
        CurrentDeviceName = name;
        IsDeviceConnected = connected;
        CurrentDeviceStatus = status;
        InputDeviceStatusChanged?.Invoke(name, connected, status);
    }

    private void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(new MeterSettings
            {
                ReferenceOffsetDb = _referenceOffsetDb,
                InputDeviceId = _selectedDeviceId,
                SpeedMode = _speedMode,
                ChannelMode = _channelMode,
                CalibrationOffsetDb = _calibrationOffsetDb
            }));
        }
        catch { }
    }

    private void StopCapture()
    {
        var capture = _capture;
        _capture = null;
        if (capture is not null)
        {
            capture.DataAvailable -= OnDataAvailable;
            capture.RecordingStopped -= OnRecordingStopped;
            try { capture.StopRecording(); } catch { }
            capture.Dispose();
        }

        _captureDevice?.Dispose();
        _captureDevice = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _started = false;
        StopCapture();
    }
}