using System.Diagnostics;
using System.IO;
using System.Windows;
using Forms = System.Windows.Forms;

namespace CentralReuniao;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        RefreshMonitors();
    }

    private void RefreshMonitors()
    {
        var screens = Forms.Screen.AllScreens;
        var primary = screens.FirstOrDefault(s => s.Primary);
        var secondary = screens.Where(s => !s.Primary).ToArray();

        if (screens.Length < 2)
        {
            MonitorSummary.Text = "Foi detectada apenas uma tela. Conecte a TV/projetor e mantenha o modo Estender.";
            StatusText.Text = "Aguardando a segunda tela. O Windows precisa estar configurado em 'Estender estas telas'.";
            return;
        }

        var secondaryText = string.Join(" | ", secondary.Select((s, i) =>
            $"Tela externa {i + 1}: {s.Bounds.Width} × {s.Bounds.Height}"));
        MonitorSummary.Text = $"Tela principal: {primary?.Bounds.Width} × {primary?.Bounds.Height}   •   {secondaryText}";
    }

    private void RefreshMonitors_Click(object sender, RoutedEventArgs e) => RefreshMonitors();

    private async void StartMeeting_Click(object sender, RoutedEventArgs e)
    {
        await LaunchMeetingAppsAsync();
    }

    private async void OpenJw_Click(object sender, RoutedEventArgs e)
    {
        await LaunchJwLibraryAsync();
    }

    private void OpenZoom_Click(object sender, RoutedEventArgs e)
    {
        if (TryLaunchZoom(out var message))
            StatusText.Text = message;
        else
            StatusText.Text = message;
    }

    private async Task LaunchMeetingAppsAsync()
    {
        StatusText.Text = "Abrindo JW Library e Zoom...";
        var jwOk = await LaunchJwLibraryAsync();
        var zoomOk = TryLaunchZoom(out var zoomMessage);

        if (jwOk && zoomOk)
            StatusText.Text = "JW Library e Zoom foram iniciados. A organização automática lado a lado será concluída na próxima etapa.";
        else
            StatusText.Text = $"JW Library: {(jwOk ? "aberto" : "não localizado")}. {zoomMessage}";
    }

    private async Task<bool> LaunchJwLibraryAsync()
    {
        try
        {
            // Localiza o identificador do aplicativo instalado pela Microsoft Store no menu Iniciar.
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

            if (string.IsNullOrWhiteSpace(appId))
            {
                StatusText.Text = "Não encontrei o JW Library no menu Iniciar. Confirme se está instalado para este usuário.";
                return false;
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"shell:AppsFolder\\{appId}",
                UseShellExecute = true
            });
            return true;
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Não foi possível abrir o JW Library: {ex.Message}";
            return false;
        }
    }

    private bool TryLaunchZoom(out string message)
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Zoom", "bin", "Zoom.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Zoom", "bin", "Zoom.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Zoom", "bin", "Zoom.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Zoom", "bin", "Zoom.exe")
        };

        var zoomPath = candidates.FirstOrDefault(File.Exists);
        if (zoomPath is null)
        {
            message = "Não encontrei o Zoom nos locais habituais. Se estiver instalado pela Microsoft Store ou em outra pasta, precisaremos localizar o executável.";
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo { FileName = zoomPath, UseShellExecute = true });
            message = "Zoom iniciado.";
            return true;
        }
        catch (Exception ex)
        {
            message = $"Não foi possível abrir o Zoom: {ex.Message}";
            return false;
        }
    }

    private void Exit_Click(object sender, RoutedEventArgs e)
    {
        var answer = System.Windows.MessageBox.Show(
            "Deseja realmente sair da Central de Reunião? O medidor da barra de tarefas também será encerrado.",
            "Sair da Central de Reunião",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No);

        if (answer == MessageBoxResult.Yes)
            System.Windows.Application.Current.Shutdown();
    }
}
