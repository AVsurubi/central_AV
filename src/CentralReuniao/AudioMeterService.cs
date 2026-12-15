using NAudio.Wave;
using NAudio.CoreAudioApi;
using System.IO;
using System.Text.Json;

namespace CentralReuniao;

public readonly record struct AudioMeterReading(double RmsDb, double PeakDb, double LevelPercent, string Status);

/// <summary>Captura o áudio que entra pelo dispositivo de gravação padrão do Windows.</summary>
public sealed class AudioMeterService : IDisposable
{
    private sealed class MeterSettings { public int ReferenceOffsetDb { get; set; } }
    private WasapiCapture? _capture;
    private bool _disposed;
    private int _referenceOffsetDb;

    public event Action<AudioMeterReading>? ReadingAvailable;
    public event Action<string>? CaptureStatusChanged;
    public event Action<int>? ReferenceOffsetChanged;
    public int ReferenceOffsetDb => _referenceOffsetDb;

    public AudioMeterService()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var settings = JsonSerializer.Deserialize<MeterSettings>(File.ReadAllText(SettingsPath));
                _referenceOffsetDb = Math.Clamp(settings?.ReferenceOffsetDb ?? 0, -60, 60);
            }
        }
        catch { _referenceOffsetDb = 0; }
    }

    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CentralReuniao", "audio-meter.json");

    public void AdjustReference(int deltaDb)
    {
        if (deltaDb != -5 && deltaDb != 5) return;
        _referenceOffsetDb = Math.Clamp(_referenceOffsetDb + deltaDb, -60, 60);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(new MeterSettings { ReferenceOffsetDb = _referenceOffsetDb }));
        }
        catch { }
        ReferenceOffsetChanged?.Invoke(_referenceOffsetDb);
    }

    public void Start()
    {
        if (_disposed || _capture is not null) return;
        try
        {
            var capture = new WasapiCapture();
            capture.DataAvailable += OnDataAvailable;
            capture.RecordingStopped += OnRecordingStopped;
            _capture = capture;
            capture.StartRecording();
            CaptureStatusChanged?.Invoke("Capturando a entrada de áudio padrão do Windows");
        }
        catch (Exception ex)
        {
            _capture?.Dispose();
            _capture = null;
            CaptureStatusChanged?.Invoke("Não foi possível iniciar a captura: " + ex.Message);
        }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        var capture = _capture;
        if (capture is null || e.BytesRecorded <= 0) return;
        var format = capture.WaveFormat;
        var bytesPerSample = Math.Max(1, format.BitsPerSample / 8);
        double sumSquares = 0, peak = 0;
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
            sumSquares += magnitude * magnitude;
            peak = Math.Max(peak, magnitude);
            valid++;
        }

        if (valid == 0) return;
        var rmsDb = ToDb(Math.Sqrt(sumSquares / valid));
        var peakDb = ToDb(peak);
        var level = Math.Clamp((rmsDb + 60.0) / 60.0 * 100.0, 0, 100);
        ReadingAvailable?.Invoke(new AudioMeterReading(rmsDb, peakDb, level, Classify(rmsDb)));
    }

    private string Classify(double db)
    {
        var veryLow = -36 + _referenceOffsetDb;
        var low = -24 + _referenceOffsetDb;
        var high = -12 + _referenceOffsetDb;
        var veryHigh = -6 + _referenceOffsetDb;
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
            CaptureStatusChanged?.Invoke("Captura interrompida: " + e.Exception.Message);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_capture is not null)
        {
            _capture.DataAvailable -= OnDataAvailable;
            _capture.RecordingStopped -= OnRecordingStopped;
            try { _capture.StopRecording(); } catch { }
            _capture.Dispose();
            _capture = null;
        }
    }
}