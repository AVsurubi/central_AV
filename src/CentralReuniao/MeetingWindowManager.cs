using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using System.Windows.Automation;

namespace CentralReuniao;

/// <summary>
/// Mantém Zoom à esquerda e JW Library à direita no notebook.
/// As duas janelas secundárias de apresentação ficam sobrepostas na TV.
/// Por padrão, JW Library fica na frente; os botões alternam a ordem.
/// </summary>
public sealed class MeetingWindowManager : IDisposable
{
    private static readonly IntPtr HwndTop = IntPtr.Zero;
    private static readonly IntPtr HwndBottom = new(1);
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private const int SwRestore = 9;
    private const int SwMaximize = 3;
    private const int SwMinimize = 6;
    private static readonly IntPtr HwndTopmost = new(-1);
    private static readonly IntPtr HwndNotTopmost = new(-2);

    private readonly System.Windows.Threading.DispatcherTimer _timer =
        new() { Interval = TimeSpan.FromMilliseconds(700) };
    private bool _disposed;
    private IntPtr _jwPresentation;
    private IntPtr _zoomPresentation;
    private IntPtr _zoomMainWindow;
    private string _frontPresentation = "JW";
    private bool _presentationOrderInitialized;
    private static DateTime _lastZoomDiagnostic = DateTime.MinValue;
    private static readonly object DiagnosticLock = new();

    public MeetingWindowManager() => _timer.Tick += (_, _) => ArrangeAll();

    public void Start()
    {
        // Cada inicialização precisa descobrir novamente qual ConfMultiTab
        // contém o conteúdo compartilhado. Não reutilizar a classificação de
        // uma execução anterior: o Zoom pode inverter/recriar as janelas entre
        // reuniões e deixar um HWND válido apontando para os controles.
        _zoomPresentation = IntPtr.Zero;
        _zoomMainWindow = IntPtr.Zero;
        _presentationOrderInitialized = false;
        WriteControlDiagnostic("INICIALIZAÇÃO: classificação das janelas Zoom reiniciada.");

        _timer.Start();
        ArrangeAll();
    }

    public void SelectPresentation(string app)
    {
        WriteControlDiagnostic($"COMANDO RECEBIDO: [{app}]");
        if (_disposed || app is not ("JW" or "Zoom"))
        {
            WriteControlDiagnostic($"COMANDO IGNORADO: app inválido ou gerenciador encerrado. app=[{app}] disposed={_disposed}");
            return;
        }
        _frontPresentation = app;
        ArrangeAll();
        WriteControlDiagnostic($"APÓS ARRANGE: JW=0x{_jwPresentation.ToInt64():X}; ZOOM=0x{_zoomPresentation.ToInt64():X}; escolhido={_frontPresentation}");
        ApplyPresentationOrder();
    }

    private void ArrangeAll()
    {
        if (_disposed) return;
        var primary = Screen.AllScreens.FirstOrDefault(s => s.Primary);
        var external = Screen.AllScreens.FirstOrDefault(s => !s.Primary);
        if (primary is null) return;

        var work = primary.WorkingArea;
        // Layout do notebook: Zoom ocupa 70% à esquerda e JW Library 30% à direita.
        var leftWidth = (int)Math.Round(work.Width * 0.70);
        var left = new System.Drawing.Rectangle(work.Left, work.Top, leftWidth, work.Height);
        var right = new System.Drawing.Rectangle(work.Left + leftWidth, work.Top,
            work.Width - leftWidth, work.Height);
        var zoomWindows = FindWindows("Zoom");
        var jwWindows = FindWindows("JW");

        // Reavalia a apresentação do Zoom em todos os ciclos. O Zoom recria
        // HWNDs ao entrar/sair de reuniões; um HWND antigo pode continuar válido,
        // mas já não representar a janela secundária. Só aceitamos como apresentação
        // a ConfMultiTab que efetivamente esteja no monitor externo.
        // Preservar a identidade da apresentação enquanto o HWND continuar
        // sendo uma das janelas de reunião atuais. Depois de movê-la para a TV,
        // a posição física deixa de servir como critério de identificação.
        // Só classificar novamente quando o Zoom destruir/substituir esse HWND.
        var detectedZoomPresentation = external is null
            ? IntPtr.Zero
            : (_zoomPresentation != IntPtr.Zero &&
               IsZoomMeetingWindow(_zoomPresentation)
                ? _zoomPresentation
                : FindZoomPresentation(zoomWindows, primary.Bounds, external.Bounds));
        // Nunca conservar um HWND antigo quando a enumeração atual já não
        // confirma que ele é a apresentação. Na entrada de uma nova reunião,
        // o Zoom pode reutilizar/reclassificar janelas; manter o identificador
        // anterior pode fazer FindZoomMainWindow excluir a janela principal.
        // Um candidato confirmado no monitor externo tem prioridade. Quando
        // ainda não existe candidato confirmado, zeramos a referência e
        // aguardamos o próximo ciclo de 700 ms para identificar novamente.
        if (detectedZoomPresentation != _zoomPresentation)
        {
            _zoomPresentation = detectedZoomPresentation;
            _presentationOrderInitialized = false;
        }

        // Reidentificar a apresentação do JW em cada ciclo evita manter
        // um HWND válido, porém antigo, depois que o JW recria a janela.
        var detectedJwPresentation = FindJwPresentation(jwWindows, external?.Bounds);
        if (detectedJwPresentation != IntPtr.Zero)
            _jwPresentation = detectedJwPresentation;
        else if (_jwPresentation != IntPtr.Zero && !IsWindow(_jwPresentation))
            _jwPresentation = IntPtr.Zero;

        WriteZoomDiagnostics(zoomWindows, jwWindows);

        // No Zoom, somente a janela principal da reunião vai para a metade
        // esquerda. Não redimensionar popups (Participantes, Mais controles,
        // SharePreview etc.) nem a tela inicial do Workplace: isso deformava
        // a interface e fazia janelas auxiliares cobrirem o JW.
        // Não conservar a janela principal entre reuniões: o Zoom pode manter
        // um HWND auxiliar válido e criar outro HWND para a reunião seguinte.
        // Recalcular pelo encaixe na área esquerda e sempre excluir a apresentação.
        _zoomMainWindow = FindZoomMainWindow(zoomWindows, _zoomPresentation, left);

        if (_zoomMainWindow != IntPtr.Zero)
            PlaceIfNeeded(_zoomMainWindow, left, bringToFront: false);

        var jwMain = ChooseMainWindow(jwWindows.Where(h => h != _jwPresentation).ToList());
        if (jwMain != IntPtr.Zero)
            PlaceIfNeeded(jwMain, right, bringToFront: true);

        // Não reposicionar a apresentação a cada ciclo: o compartilhamento de
        // tela permanece estável até que o operador escolha outro botão.
        if (external is not null)
        {
            // Ajustar as apresentações exatamente ao retângulo da TV. O teste
            // anterior aceitava janelas com apenas 80% da área e, por isso,
            // deixava apresentações em janela em vez de tela cheia.
            if (_jwPresentation != IntPtr.Zero && IsWindow(_jwPresentation) &&
                !IsWindowOnMonitor(_jwPresentation, external.Bounds))
                MoveToExternal(_jwPresentation, external.Bounds);
            if (_zoomPresentation != IntPtr.Zero && IsWindow(_zoomPresentation) &&
                !IsWindowOnMonitor(_zoomPresentation, external.Bounds))
                MoveToExternal(_zoomPresentation, external.Bounds);

            if (!_presentationOrderInitialized &&
                _jwPresentation != IntPtr.Zero && _zoomPresentation != IntPtr.Zero)
            {
                ApplyPresentationOrder();
                _presentationOrderInitialized = true;
            }
        }
    }

    private static bool IsWindowOnMonitor(IntPtr handle, System.Drawing.Rectangle bounds)
    {
        if (!GetWindowRect(handle, out var r)) return false;
        var iw = Math.Max(0, Math.Min(r.Right, bounds.Right) - Math.Max(r.Left, bounds.Left));
        var ih = Math.Max(0, Math.Min(r.Bottom, bounds.Bottom) - Math.Max(r.Top, bounds.Top));
        return Math.Abs(r.Left - bounds.Left) <= 8 &&
               Math.Abs(r.Top - bounds.Top) <= 8 &&
               Math.Abs(r.Right - bounds.Right) <= 16 &&
               Math.Abs(r.Bottom - bounds.Bottom) <= 16;
    }

    private static IntPtr FindZoomPresentation(
        List<IntPtr> windows,
        System.Drawing.Rectangle primaryBounds,
        System.Drawing.Rectangle externalBounds)
    {
        // As duas janelas ConfMultiTab têm a mesma classe e título.
        // Na configuração observada pelo usuário, elas estão invertidas em
        // relação à regra anterior: a janela que nasce na TV é a apresentação
        // compartilhada; a que nasce no notebook contém os controles.
        // Identificar a apresentação pela janela que intersecta o monitor
        // externo ANTES de movê-la. Depois, preservar seu HWND mesmo após
        // reposicioná-la para a TV.
        var candidates = windows
            .Where(h => string.Equals(GetClassNameString(h),
                "ConfMultiTabContentWndClass", StringComparison.Ordinal))
            .ToList();

        if (candidates.Count != 2)
            return IntPtr.Zero;

        var onExternal = candidates
            .Where(h => GetWindowRect(h, out var r) &&
                r.Left < externalBounds.Right &&
                r.Right > externalBounds.Left &&
                r.Top < externalBounds.Bottom &&
                r.Bottom > externalBounds.Top)
            .OrderByDescending(h => GetIntersectionArea(h, externalBounds))
            .FirstOrDefault();

        if (onExternal != IntPtr.Zero)
            return onExternal;

        // Em algumas inicializações, o Zoom cria as duas ConfMultiTab primeiro
        // no notebook. Nesse estado transitório, a janela maior ocupa toda a
        // área principal do Zoom e a menor é a saída secundária de apresentação.
        // Selecionar a menor somente quando houver exatamente duas candidatas;
        // depois de movida para a TV, a regra acima passa a identificá-la pela
        // interseção com o monitor externo.
        if (candidates.Count == 2)
        {
            var orderedByArea = candidates
                .OrderBy(GetWindowArea)
                .ToList();
            var smaller = orderedByArea[0];
            var larger = orderedByArea[1];

            if (GetWindowArea(smaller) > 0 &&
                GetWindowArea(smaller) < GetWindowArea(larger))
                return smaller;
        }

        // Se não for possível distinguir com segurança, aguardar outro ciclo.
        return IntPtr.Zero;
    }

    private static string GetClassNameString(IntPtr handle)
    {
        var buffer = new StringBuilder(256);
        GetClassName(handle, buffer, buffer.Capacity);
        return buffer.ToString();
    }

    private static bool IsZoomMeetingWindow(IntPtr handle) =>
        handle != IntPtr.Zero && IsWindow(handle) &&
        string.Equals(GetClassNameString(handle), "ConfMultiTabContentWndClass",
            StringComparison.Ordinal);

    private static IntPtr FindJwPresentation(
        List<IntPtr> windows, System.Drawing.Rectangle? externalBounds)
    {
        // O JW Library cria a segunda tela como outra janela top-level
        // ApplicationFrameWindow, independente da janela principal. Ela pode
        // não aparecer na lista normal (por exemplo, durante minimização),
        // portanto enumeramos todas as janelas, inclusive as não visíveis.
        IntPtr exactSecondary = IntPtr.Zero;
        var secondaryTitle = "Second Display \u200E- JW Library";

        EnumWindows((handle, _) =>
        {
            if (!string.Equals(GetClassNameString(handle), "ApplicationFrameWindow",
                    StringComparison.Ordinal))
                return true;

            if (string.Equals(GetTitle(handle), secondaryTitle, StringComparison.Ordinal))
            {
                exactSecondary = handle;
                return false;
            }
            return true;
        }, IntPtr.Zero);

        if (exactSecondary != IntPtr.Zero)
            return exactSecondary;

        // Compatibilidade com versões que usam apenas o título "JW Library":
        // a janela secundária ocupa o monitor externo inteiro e não tem barra
        // de título visível. A janela principal do notebook mantém sua barra.
        if (externalBounds is { } monitor)
        {
            var fallback = windows
                .Where(h => string.Equals(GetClassNameString(h), "ApplicationFrameWindow",
                    StringComparison.Ordinal) &&
                    string.Equals(GetTitle(h), "JW Library", StringComparison.Ordinal) &&
                    GetWindowRect(h, out var r) &&
                    Math.Abs(r.Left - monitor.Left) <= 50 &&
                    Math.Abs(r.Top - monitor.Top) <= 50 &&
                    Math.Abs(r.Right - monitor.Right) <= 50 &&
                    Math.Abs(r.Bottom - monitor.Bottom) <= 50 &&
                    !HasVisibleApplicationFrameTitleBar(h))
                .FirstOrDefault();

            if (fallback != IntPtr.Zero)
                return fallback;
        }

        // Não confundir a CoreWindow filha da janela principal com a saída
        // secundária: ela pertence ao host do JW e não deve ser reposicionada.
        return IntPtr.Zero;
    }

    private static bool HasVisibleApplicationFrameTitleBar(IntPtr parent)
    {
        var child = IntPtr.Zero;
        while (true)
        {
            child = FindWindowEx(parent, child, "ApplicationFrameTitleBarWindow", null);
            if (child == IntPtr.Zero)
                return false;
            if (IsWindowVisible(child))
                return true;
        }
    }

    private void ApplyPresentationOrder()
    {
        var selected = _frontPresentation == "JW" ? _jwPresentation : _zoomPresentation;
        var behind = _frontPresentation == "JW" ? _zoomPresentation : _jwPresentation;
        WriteControlDiagnostic($"APLICAR ORDEM: frente={_frontPresentation}; selecionada=0x{selected.ToInt64():X} válida={selected != IntPtr.Zero && IsWindow(selected)}; atrás=0x{behind.ToInt64():X} válida={behind != IntPtr.Zero && IsWindow(behind)}");

        // Ao escolher JW, minimizar explicitamente apenas a janela secundária
        // do Zoom. Isso evita que a janela de apresentação do Zoom continue
        // cobrindo a saída do JW mesmo depois de sair do grupo TopMost.
        // Ao escolher Zoom, apenas retirar o JW do grupo TopMost: não minimizar
        // a apresentação do JW, preservando sua sessão de segunda tela.
        if (behind != IntPtr.Zero && IsWindow(behind))
        {
            if (_frontPresentation == "JW" && behind == _zoomPresentation)
            {
                var wasVisible = ShowWindow(behind, SwMinimize);
                WriteControlDiagnostic($"MINIMIZAR APRESENTAÇÃO SECUNDÁRIA DO ZOOM: HWND=0x{behind.ToInt64():X}; retorno={wasVisible}");
            }
            else
            {
                SetWindowPosLogged(behind, HwndNotTopmost,
                    SwpNoMove | SwpNoSize | SwpNoActivate | SwpShowWindow, "Enviar apresentação para trás");
            }
        }

        if (selected != IntPtr.Zero && IsWindow(selected))
        {
            // Restaurar a apresentação escolhida antes de colocá-la na frente.
            // É necessário restaurar o Zoom quando o operador alternar de JW
            // para Zoom, pois sua janela secundária terá sido minimizada.
            var restored = ShowWindow(selected, SwRestore);
            WriteControlDiagnostic($"RESTAURAR APRESENTAÇÃO SELECIONADA: HWND=0x{selected.ToInt64():X}; retorno={restored}");
            SetWindowPosLogged(selected, HwndTopmost,
                SwpNoMove | SwpNoSize | SwpNoActivate | SwpShowWindow, "Trazer apresentação selecionada para frente");
        }
        else
            WriteControlDiagnostic($"FALHA: janela escolhida para [{_frontPresentation}] não localizada.");
    }

    private static void WriteControlDiagnostic(string message)
    {
        try
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var file = Path.Combine(desktop, "CentralReuniao-window-diagnostics.log");
            File.AppendAllText(file, $"{Environment.NewLine}[CONTROLE {DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}");
        }
        catch { }
    }

    private static bool IsLargeMeetingWindow(IntPtr candidate, IntPtr main)
    {
        if (main == IntPtr.Zero || !GetWindowRect(candidate, out var c) ||
            !GetWindowRect(main, out var m)) return false;

        var cw = Math.Max(0, c.Right - c.Left);
        var ch = Math.Max(0, c.Bottom - c.Top);
        var mw = Math.Max(1, m.Right - m.Left);
        var mh = Math.Max(1, m.Bottom - m.Top);

        // Reunião ocupa uma área grande; painéis de participantes/chat são menores.
        return cw >= mw * 0.45 && ch >= mh * 0.45 &&
               GetWindowArea(candidate) >= GetWindowArea(main) * 0.30;
    }

    private static void MoveToExternal(IntPtr handle, System.Drawing.Rectangle bounds)
    {
        if (handle == IntPtr.Zero || !IsWindow(handle)) return;
        ShowWindow(handle, SwRestore);
        // SetWindowPos com os limites exatos evita depender do estado Maximized
        // salvo pelo próprio Zoom, que às vezes maximiza no monitor errado.
        SetWindowPos(handle, HwndNotTopmost, bounds.Left, bounds.Top, bounds.Width, bounds.Height,
            SwpNoActivate | SwpShowWindow);
    }

    private static void PlaceIfNeeded(
        IntPtr handle, System.Drawing.Rectangle target, bool bringToFront)
    {
        if (handle == IntPtr.Zero || !IsWindow(handle) || !GetWindowRect(handle, out var r)) return;
        var x = r.Right - r.Left;
        var y = r.Bottom - r.Top;
        if (Math.Abs(r.Left - target.Left) < 8 && Math.Abs(r.Top - target.Top) < 8 &&
            Math.Abs(x - target.Width) < 16 && Math.Abs(y - target.Height) < 16) return;
        ShowWindow(handle, SwRestore);
        // O Zoom não deve ser trazido para frente ao corrigir tamanho/posição.
        // O JW fica acima na ordem normal, evitando que janelas do Zoom cubram sua área.
        SetWindowPos(handle, bringToFront ? HwndTop : HwndNotTopmost,
            target.Left, target.Top, target.Width, target.Height,
            SwpNoActivate | SwpShowWindow);
    }

    private static IntPtr FindZoomMainWindow(
        List<IntPtr> windows, IntPtr presentation, System.Drawing.Rectangle zoomPane)
    {
        // Não escolher simplesmente a menor janela: abas, painéis e janelas
        // auxiliares do Zoom podem surgir/desaparecer e mudar essa ordenação.
        // A janela principal é a que mais ocupa a área destinada ao Zoom no notebook.
        var meetingWindows = windows
            .Where(h => h != presentation &&
                string.Equals(GetClassNameString(h), "ConfMultiTabContentWndClass",
                    StringComparison.Ordinal))
            .ToList();

        if (meetingWindows.Count > 0)
            return meetingWindows
                .OrderByDescending(h => GetIntersectionArea(h, zoomPane))
                .ThenByDescending(GetWindowArea)
                .First();

        return windows
            .Where(h => string.Equals(GetClassNameString(h), "ZPPTMainFrmWndClassEx",
                StringComparison.Ordinal))
            .OrderByDescending(h => GetIntersectionArea(h, zoomPane))
            .ThenByDescending(GetWindowArea)
            .FirstOrDefault();
    }

    private static long GetIntersectionArea(IntPtr handle, System.Drawing.Rectangle bounds)
    {
        if (!GetWindowRect(handle, out var r)) return 0;
        var width = Math.Max(0, Math.Min(r.Right, bounds.Right) - Math.Max(r.Left, bounds.Left));
        var height = Math.Max(0, Math.Min(r.Bottom, bounds.Bottom) - Math.Max(r.Top, bounds.Top));
        return width * (long)height;
    }

    private static List<IntPtr> FindWindows(string app)
    {
        var windows = new List<(IntPtr Handle, long Area)>();
        EnumWindows((handle, _) =>
        {
            if (!IsWindowVisible(handle)) return true;

            var title = GetTitle(handle);
            GetWindowThreadProcessId(handle, out var pid);
            string processName = "";
            try { processName = Process.GetProcessById((int)pid).ProcessName; } catch { }

            var isJw = app == "JW" &&
                (title.Contains("JW Library", StringComparison.OrdinalIgnoreCase) ||
                 processName.Contains("JWLibrary", StringComparison.OrdinalIgnoreCase));
            var isZoom = app == "Zoom" &&
                (processName.Contains("Zoom", StringComparison.OrdinalIgnoreCase) ||
                 title.Contains("Zoom", StringComparison.OrdinalIgnoreCase));

            if ((isJw || isZoom) && GetWindowRect(handle, out var rect))
            {
                var area = Math.Max(0, rect.Right - rect.Left) *
                           (long)Math.Max(0, rect.Bottom - rect.Top);
                if (area > 10_000) windows.Add((handle, area));
            }
            return true;
        }, IntPtr.Zero);

        return windows.OrderByDescending(w => w.Area).Select(w => w.Handle).ToList();
    }


    private void WriteZoomDiagnostics(List<IntPtr> windows, List<IntPtr> jwWindows)
    {
        lock (DiagnosticLock)
        {
            if ((DateTime.UtcNow - _lastZoomDiagnostic).TotalSeconds < 3) return;
            _lastZoomDiagnostic = DateTime.UtcNow;
        }

        try
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var file = Path.Combine(desktop, "CentralReuniao-window-diagnostics.log");
            var primary = Screen.AllScreens.FirstOrDefault(s => s.Primary);
            var external = Screen.AllScreens.FirstOrDefault(s => !s.Primary);
            var lines = new List<string>
            {
                "",
                $"===== {DateTime.Now:yyyy-MM-dd HH:mm:ss} | Monitores: {string.Join(" ; ", Screen.AllScreens.Select(s => $"{s.DeviceName} {s.Bounds} Primary={s.Primary}"))} =====",
                $"SELEÇÃO: ZoomPrincipal=0x{_zoomMainWindow.ToInt64():X}; ZoomApresentação=0x{_zoomPresentation.ToInt64():X}; JWApresentação=0x{_jwPresentation.ToInt64():X}; Frente={_frontPresentation}; DestinoZoom={(primary is null ? "(sem monitor)" : new System.Drawing.Rectangle(primary.WorkingArea.Left, primary.WorkingArea.Top, (int)Math.Round(primary.WorkingArea.Width * 0.70), primary.WorkingArea.Height).ToString())}; DestinoTV={(external is null ? "(sem monitor)" : external.Bounds.ToString())}"
            };

            lines.Add($"--- JANELAS ZOOM ({windows.Count}) ---");
            AddWindowDiagnostics(lines, windows);
            lines.Add($"--- JANELAS JW CANDIDATAS ({jwWindows.Count}) ---");
            AddWindowDiagnostics(lines, jwWindows);
            AddApplicationFrameHostDiagnostics(lines);
            AddExternalMonitorWindowDiagnostics(lines, external?.Bounds);
            AddJwAutomationDiagnostics(lines, external?.Bounds);
            lines.Add($"JW selecionada: 0x{_jwPresentation.ToInt64():X}; Zoom selecionada: 0x{_zoomPresentation.ToInt64():X}");
            File.AppendAllLines(file, lines);
        }
        catch { /* O diagnóstico nunca deve interromper o posicionamento das janelas. */ }
    }


    private static void AddWindowDiagnostics(List<string> lines, List<IntPtr> handles)
    {
        foreach (var handle in handles)
        {
            if (!GetWindowRect(handle, out var r)) continue;
            GetWindowThreadProcessId(handle, out var pid);
            var processName = "desconhecido";
            try { processName = Process.GetProcessById((int)pid).ProcessName; } catch { }
            var owner = GetWindow(handle, 4); // GW_OWNER
            var ownerTitle = owner == IntPtr.Zero ? "(sem proprietária)" : GetTitle(owner);
            var classBuffer = new StringBuilder(256);
            GetClassName(handle, classBuffer, classBuffer.Capacity);
            lines.Add($"HWND=0x{handle.ToInt64():X}; PID={pid}; Processo={processName}; Classe={classBuffer}; Título=[{GetTitle(handle)}]; Owner=0x{owner.ToInt64():X} [{ownerTitle}]; Bounds=({r.Left},{r.Top},{r.Right},{r.Bottom}); Visível={IsWindowVisible(handle)}");
        }
    }

    // O JW Library é um aplicativo UWP hospedado pelo ApplicationFrameHost.
    // EnumWindows pode mostrar apenas a moldura externa; por isso registramos
    // também todas as janelas do host e seus descendentes, sem alterar sua posição.
    private static void AddApplicationFrameHostDiagnostics(List<string> lines)
    {
        var hosts = new List<IntPtr>();
        EnumWindows((handle, _) =>
        {
            if (!IsWindowVisible(handle)) return true;
            GetWindowThreadProcessId(handle, out var pid);
            try
            {
                if (string.Equals(Process.GetProcessById((int)pid).ProcessName,
                    "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
                    hosts.Add(handle);
            }
            catch { }
            return true;
        }, IntPtr.Zero);

        lines.Add($"--- APPLICATIONFRAMEHOST / ÁRVORE DE JANELAS ({hosts.Count}) ---");
        foreach (var host in hosts)
        {
            AddOneWindowDiagnostic(lines, host, "HOST");
            EnumChildWindows(host, (child, _) =>
            {
                AddOneWindowDiagnostic(lines, child, "FILHA");
                return true;
            }, IntPtr.Zero);
        }
    }

    // Registra TODAS as janelas top-level que cruzam a TV, sem filtrar por processo,
    // título ou visibilidade. A apresentação do JW pode usar um HWND diferente do host UWP.
    // Também registra qualquer janela top-level pertencente ao processo JWLibrary.
    private static void AddExternalMonitorWindowDiagnostics(
        List<string> lines, System.Drawing.Rectangle? externalBounds)
    {
        var matches = new List<(IntPtr Handle, string Reason)>();
        EnumWindows((handle, _) =>
        {
            if (!GetWindowRect(handle, out var r)) return true;
            GetWindowThreadProcessId(handle, out var pid);
            var processName = "desconhecido";
            try { processName = Process.GetProcessById((int)pid).ProcessName; } catch { }

            var intersectsExternal = false;
            if (externalBounds is { } bounds)
            {
                var w = Math.Max(0, Math.Min(r.Right, bounds.Right) - Math.Max(r.Left, bounds.Left));
                var h = Math.Max(0, Math.Min(r.Bottom, bounds.Bottom) - Math.Max(r.Top, bounds.Top));
                intersectsExternal = w > 0 && h > 0;
            }

            var isJwProcess = processName.Contains("JWLibrary", StringComparison.OrdinalIgnoreCase);
            if (intersectsExternal || isJwProcess)
                matches.Add((handle, intersectsExternal ? "INTERSECTA_TV" : "PROCESSO_JW"));
            return true;
        }, IntPtr.Zero);

        lines.Add($"--- JANELAS TOP-LEVEL NA TV / PROCESSO JW ({matches.Count}) ---");
        foreach (var item in matches)
        {
            if (!GetWindowRect(item.Handle, out var r)) continue;
            GetWindowThreadProcessId(item.Handle, out var pid);
            var processName = "desconhecido";
            try { processName = Process.GetProcessById((int)pid).ProcessName; } catch { }
            var owner = GetWindow(item.Handle, 4);
            var classBuffer = new StringBuilder(256);
            GetClassName(item.Handle, classBuffer, classBuffer.Capacity);
            lines.Add($"{item.Reason} HWND=0x{item.Handle.ToInt64():X}; PID={pid}; Processo={processName}; Classe={classBuffer}; Título=[{GetTitle(item.Handle)}]; Owner=0x{owner.ToInt64():X} [{(owner == IntPtr.Zero ? "" : GetTitle(owner))}]; Bounds=({r.Left},{r.Top},{r.Right},{r.Bottom}); Visível={IsWindowVisible(item.Handle)}");
        }
    }

    // O JW Library usa uma janela de mídia UWP que nem sempre aparece como HWND
    // top-level na enumeração Win32. A UI Automation consegue expor a árvore lógica
    // dessa janela; este diagnóstico é somente leitura e não altera foco/posição.
    private static void AddJwAutomationDiagnostics(
        List<string> lines, System.Drawing.Rectangle? externalBounds)
    {
        try
        {
            var root = AutomationElement.RootElement;
            var topLevel = root.FindAll(TreeScope.Children, Condition.TrueCondition);
            var matches = new List<AutomationElement>();

            for (var i = 0; i < topLevel.Count; i++)
            {
                var element = topLevel[i];
                string name = "";
                string className = "";
                int hwnd = 0;
                bool enabled = false;
                bool offscreen = false;
                bool topmost = false;
                System.Windows.Rect rect = System.Windows.Rect.Empty;

                try
                {
                    name = element.Current.Name ?? "";
                    className = element.Current.ClassName ?? "";
                    hwnd = element.Current.NativeWindowHandle;
                    enabled = element.Current.IsEnabled;
                    offscreen = element.Current.IsOffscreen;
                    rect = element.Current.BoundingRectangle;
                    if (element.TryGetCurrentPattern(WindowPattern.Pattern, out var pattern) &&
                        pattern is WindowPattern windowPattern)
                        topmost = windowPattern.Current.IsTopmost;
                }
                catch (ElementNotAvailableException) { continue; }

                var nameHasJw = name.Contains("JW Library", StringComparison.OrdinalIgnoreCase);
                var intersectsExternal = false;
                if (externalBounds is { } monitor && !rect.IsEmpty)
                {
                    intersectsExternal = rect.Right > monitor.Left && rect.Left < monitor.Right &&
                                         rect.Bottom > monitor.Top && rect.Top < monitor.Bottom;
                }

                if (!nameHasJw && !intersectsExternal && !className.Contains("CoreWindow", StringComparison.Ordinal))
                    continue;

                matches.Add(element);
                lines.Add($"UIA TOP HWND=0x{hwnd:X}; Nome=[{name}]; Classe=[{className}]; Enabled={enabled}; Offscreen={offscreen}; TopMost={topmost}; Bounds=({rect.Left:0},{rect.Top:0},{rect.Right:0},{rect.Bottom:0})");

                try
                {
                    var children = element.FindAll(TreeScope.Children, Condition.TrueCondition);
                    for (var j = 0; j < children.Count; j++)
                    {
                        var child = children[j];
                        try
                        {
                            var childName = child.Current.Name ?? "";
                            var childClass = child.Current.ClassName ?? "";
                            var childHwnd = child.Current.NativeWindowHandle;
                            var childRect = child.Current.BoundingRectangle;
                            lines.Add($"UIA FILHA HWND=0x{childHwnd:X}; Nome=[{childName}]; Classe=[{childClass}]; Bounds=({childRect.Left:0},{childRect.Top:0},{childRect.Right:0},{childRect.Bottom:0})");
                        }
                        catch (ElementNotAvailableException) { }
                    }
                }
                catch (ElementNotAvailableException) { }
            }

            lines.Add($"--- UI AUTOMATION JW / ELEMENTOS NA TV ({matches.Count}) ---");
        }
        catch (Exception ex)
        {
            lines.Add($"--- UI AUTOMATION ERRO: {ex.GetType().Name}: {ex.Message} ---");
        }
    }

    private static void AddOneWindowDiagnostic(List<string> lines, IntPtr handle, string kind)
    {
        if (!GetWindowRect(handle, out var r)) return;
        GetWindowThreadProcessId(handle, out var pid);
        var processName = "desconhecido";
        try { processName = Process.GetProcessById((int)pid).ProcessName; } catch { }
        var owner = GetWindow(handle, 4);
        var classBuffer = new StringBuilder(256);
        GetClassName(handle, classBuffer, classBuffer.Capacity);
        lines.Add($"{kind} HWND=0x{handle.ToInt64():X}; PID={pid}; Processo={processName}; Classe={classBuffer}; Título=[{GetTitle(handle)}]; Owner=0x{owner.ToInt64():X}; Bounds=({r.Left},{r.Top},{r.Right},{r.Bottom}); Visível={IsWindowVisible(handle)}");
    }

    private void SetWindowPosLogged(IntPtr handle, IntPtr insertAfter, uint flags, string operation)
    {
        Marshal.SetLastPInvokeError(0);
        var ok = SetWindowPos(handle, insertAfter, 0, 0, 0, 0, flags);
        var error = Marshal.GetLastWin32Error();
        try
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var file = Path.Combine(desktop, "CentralReuniao-window-diagnostics.log");
            File.AppendAllText(file,
                $"{Environment.NewLine}[Z-ORDER {DateTime.Now:HH:mm:ss.fff}] {operation}; HWND=0x{handle.ToInt64():X}; InsertAfter=0x{insertAfter.ToInt64():X}; Sucesso={ok}; LastError={error}{Environment.NewLine}");
        }
        catch { }
    }

    private static string GetTitle(IntPtr handle)
    {
        var length = GetWindowTextLength(handle);
        var buffer = new StringBuilder(Math.Max(length + 1, 256));
        GetWindowText(handle, buffer, buffer.Capacity);
        return buffer.ToString();
    }

    private static IntPtr ChooseMainWindow(List<IntPtr> windows) =>
        windows.OrderByDescending(GetWindowArea).FirstOrDefault();

    private static long GetWindowArea(IntPtr handle)
    {
        if (!GetWindowRect(handle, out var r)) return 0;
        return Math.Max(0, r.Right - r.Left) * (long)Math.Max(0, r.Bottom - r.Top);
    }

    private static void Place(IntPtr handle, int x, int y, int width, int height)
    {
        if (handle == IntPtr.Zero) return;
        ShowWindow(handle, SwRestore);
        SetWindowPos(handle, IntPtr.Zero, x, y, width, height,
            SwpNoActivate | SwpShowWindow);
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string className, string? windowName);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint command);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, StringBuilder className, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern int GetWindowTextLength(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int command);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
}
