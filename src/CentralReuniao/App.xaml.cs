using System.Diagnostics;
using System.IO;
using System.Windows;

namespace CentralReuniao;

public partial class App : System.Windows.Application
{
    private TaskbarMeterWindow? _meterWindow;
    private MeetingWindowManager? _windowManager;
    private AudioMeterService? _audioMeter;
    private bool _recreating;

    protected override async void OnStartup(StartupEventArgs e)
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        base.OnStartup(e);

        _windowManager = new MeetingWindowManager();
        _windowManager.Start();

        _audioMeter = new AudioMeterService();
        _audioMeter.Start();

        var meterTask = CreateTaskbarMeterAsync();
        var jwTask = LaunchJwLibraryAsync();
        var zoomTask = Task.Run(() => TryLaunchZoom());
        await Task.WhenAll(meterTask, jwTask, zoomTask);
    }

    private async Task CreateTaskbarMeterAsync()
    {
        if (_recreating || _audioMeter is null) return;
        _recreating = true;
        try
        {
            var meter = new TaskbarMeterWindow(_audioMeter);
            meter.PresentationSelected += OnPresentationSelected;
            meter.TaskbarContentHost.TaskbarWindowRecreationRequired += OnTaskbarWindowRecreationRequired;
            meter.Show();
            await meter.PrepareTaskbarContentAsync();
            _meterWindow = meter;
        }
        catch
        {
            // A inicialização dos aplicativos não depende da integração visual da barra.
        }
        finally { _recreating = false; }
    }

    private void OnPresentationSelected(string app) => _windowManager?.SelectPresentation(app);

    private async void OnTaskbarWindowRecreationRequired(object? sender, EventArgs e)
    {
        var oldWindow = _meterWindow;
        _meterWindow = null;
        oldWindow?.TaskbarContentHost.Dispose();
        await Task.Delay(1000);
        await CreateTaskbarMeterAsync();
        if (oldWindow is not null && oldWindow.IsLoaded) oldWindow.Close();
    }

    private static async Task<bool> LaunchJwLibraryAsync()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -ExecutionPolicy Bypass -Command \"(Get-StartApps | Where-Object { $_.Name -like '*JW Library*' } | Select-Object -First 1 -ExpandProperty AppID)\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var process = Process.Start(psi);
            if (process is null) return false;
            var appId = (await process.StandardOutput.ReadToEndAsync()).Trim();
            await process.WaitForExitAsync();
            if (string.IsNullOrWhiteSpace(appId)) return false;

            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"shell:AppsFolder\\{appId}",
                UseShellExecute = true
            });
            return true;
        }
        catch { return false; }
    }

    private static bool TryLaunchZoom()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Zoom", "bin", "Zoom.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Zoom", "bin", "Zoom.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Zoom", "bin", "Zoom.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Zoom", "bin", "Zoom.exe")
        };

        var path = candidates.FirstOrDefault(File.Exists);
        if (path is null) return false;
        try
        {
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            return true;
        }
        catch { return false; }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _windowManager?.Dispose();
        _audioMeter?.Dispose();
        _meterWindow?.TaskbarContentHost.Dispose();
        _meterWindow?.Close();
        base.OnExit(e);
    }
}
