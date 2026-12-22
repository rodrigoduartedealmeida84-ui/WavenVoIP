using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Threading.Tasks;
using System.Windows.Threading;
using Microsoft.Win32;
using WavenVoIP.Services;
using WavenVoIP.Views;

namespace WavenVoIP;

public partial class App : Application
{
    private static Mutex? _instanceMutex;
    private static EventWaitHandle? _activateEvent;
    private static WavenApiSyncService? _wavenSyncService;
    private static WavenVoIP.Services.DiagnosticTelemetryService? _diagnosticService;

    private static readonly string CrashLogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "WavenVoIP", "crash.log");

    private static readonly string FreshInstallFlagPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WavenVoIP", "fresh_install.flag");

    // v2.3.2 — migracao unica: forca "Iniciar com o Windows" habilitado para todos os
    // usuarios (inclusive quem nunca ativou), uma unica vez. So e criada depois que a
    // entrada oficial no Run key eh confirmada valida; se a gravacao falhar, a flag nao
    // eh criada e a migracao e' tentada de novo no proximo inicio.
    private static readonly string AutoStart232MigrationFlagPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WavenVoIP", "autostart_forcado_2.3.2.flag");

    public static void LogCrash(string tag, string context, Exception? ex)
    {
        try
        {
            var pasta = Path.GetDirectoryName(CrashLogPath);
            if (!string.IsNullOrWhiteSpace(pasta)) Directory.CreateDirectory(pasta);
            var linha = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {tag} | {context}\n{ex}\n---\n";
            File.AppendAllText(CrashLogPath, linha);
        }
        catch { }
        try { LogHelper.Error($"{tag} | {context}", ex); } catch { }
    }

    // v2.4.0 — investigação de travamento real (usuário relatou app travando por completo,
    // precisando encerrar pelo Gerenciador de Tarefas). Watchdog de diagnóstico local: a cada
    // 2s, agenda um callback de prioridade baixa no Dispatcher e mede quanto tempo ele demora
    // pra rodar — se a UI thread estiver ocupada/bloqueada, o callback fica na fila até ela
    // liberar. Atraso >= 1500ms é registrado com contexto (threads, working set, handles,
    // última operação de log conhecida via LogHelper.UltimaOperacao). Não tenta obter stack
    // trace da UI thread (não é seguro fazer isso de fora da própria thread) e nunca deixa mais
    // de um ping pendente por vez, pra não gerar uma rajada de logs repetidos numa UI travada
    // por vários segundos seguidos. Custo: um Timer de 2s + um BeginInvoke de baixa prioridade
    // — desprezível.
    private static System.Threading.Timer? _uiFreezeWatchdog;
    private static volatile bool _uiFreezePingPendente;

    private static void IniciarUiFreezeWatchdog()
    {
        _uiFreezeWatchdog = new System.Threading.Timer(_ =>
        {
            if (_uiFreezePingPendente) return;
            var app = Current;
            if (app?.Dispatcher == null) return;

            _uiFreezePingPendente = true;
            var agendadoEm = DateTime.UtcNow;
            try
            {
                app.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    _uiFreezePingPendente = false;
                    var atrasoMs = (DateTime.UtcNow - agendadoEm).TotalMilliseconds;
                    if (atrasoMs < 1500) return;
                    try
                    {
                        var proc = System.Diagnostics.Process.GetCurrentProcess();
                        LogHelper.Warn(
                            $"UI_FREEZE_DETECTED duracao_ms={atrasoMs:F0} " +
                            $"ultima_operacao={LogHelper.UltimaOperacao} " +
                            $"thread_count={proc.Threads.Count} " +
                            $"working_set_mb={proc.WorkingSet64 / 1024 / 1024} " +
                            $"handle_count={proc.HandleCount}");
                    }
                    catch { }
                }));
            }
            catch { _uiFreezePingPendente = false; }
        }, null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    }

    internal static bool EhEncerramentoNormalDeSocket(Exception? ex)
    {
        if (ex == null) return false;
        if (ex is AggregateException ag)
            return ag.InnerExceptions.Count > 0 && ag.InnerExceptions.All(EhEncerramentoNormalDeSocket);
        if (ex is System.Net.Sockets.SocketException se)
            return se.SocketErrorCode is System.Net.Sockets.SocketError.OperationAborted or System.Net.Sockets.SocketError.Interrupted
                or System.Net.Sockets.SocketError.NotSocket or System.Net.Sockets.SocketError.Shutdown;
        if (ex is ObjectDisposedException or OperationCanceledException) return true;
        return ex.InnerException != null && EhEncerramentoNormalDeSocket(ex.InnerException);
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        // v2.1.1 — Quando iniciado pelo Run key do Windows (autostart), o processo herda
        // o WorkingDirectory do explorer.exe (ex: System32), não a pasta do executável.
        // Isso quebra qualquer caminho relativo (ícone, assets). Corrige sempre na raiz.
        try { Environment.CurrentDirectory = AppDomain.CurrentDomain.BaseDirectory; } catch { }

        try { LogHelper.Info($"APP_WORKING_DIRECTORY | {Environment.CurrentDirectory}"); } catch { }
        try { LogHelper.Info($"APP_EXECUTABLE_PATH | {Environment.ProcessPath ?? AppDomain.CurrentDomain.BaseDirectory}"); } catch { }
        const string mutexName = "WavenVoIP_SingleInstance_v79";
        const string eventName = "WavenVoIP_ActivateEvent_v79";
        const string demoEventName = "WavenVoIP_DemoNaoAtendida_v79";

        _instanceMutex = new Mutex(true, mutexName, out bool createdNew);

        if (!createdNew)
        {
            // Sinaliza instância existente para trazer ao foco
            // "/demo-naoatendida": pede ao app aberto o aviso de demonstração (só visual, local)
            var pedeDemo = e.Args.Any(a => a.Equals("/demo-naoatendida", StringComparison.OrdinalIgnoreCase));
            try
            {
                using var evt = EventWaitHandle.OpenExisting(pedeDemo ? demoEventName : eventName);
                evt.Set();
            }
            catch { }
            _instanceMutex.Dispose();
            _instanceMutex = null;
            Current.Shutdown();
            return;
        }

        // v2.6.6 — só a instância principal confere o autostart. Antes rodava ANTES do mutex:
        // abrir uma cópia antiga (ex.: atalho do Menu Iniciar para outra pasta) com o app já
        // aberto reapontava o Run key para a cópia antiga e só então saía como 2ª instância.
        try { VerificarAutoStart(); } catch (Exception ex) { LogCrash("AUTOSTART_PATH_CHECK_ERROR", "Falha ao verificar entrada de autostart", ex); }

        // Cria evento nomeado e monitora sinais de segunda instância
        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, eventName);
        var activateThread = new Thread(() =>
        {
            try
            {
                while (_activateEvent?.WaitOne() == true)
                    Dispatcher.Invoke(RestaurarJanelaPrincipal);
            }
            catch { }
        })
        { IsBackground = true, Name = "ActivateListener" };
        activateThread.Start();

        var demoEvent = new EventWaitHandle(false, EventResetMode.AutoReset, demoEventName);
        new Thread(() =>
        {
            try
            {
                while (demoEvent.WaitOne())
                    Dispatcher.BeginInvoke(() => (Current.MainWindow as DialerShellWindow)?.MostrarDemonstracaoNaoAtendidas());
            }
            catch { }
        })
        { IsBackground = true, Name = "DemoNaoAtendidaListener" }.Start();

        AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
        DispatcherUnhandledException += App_DispatcherUnhandledException;
        PrecarregarAssembliesDeAcessibilidade();
        // v2.4.0 — investigação de travamento: antes isso engolia TODA exceção de task
        // fire-and-forget (padrão usado em vários pontos do app, ex. "_ = Task.Run(...)") sem
        // nenhum log — se uma dessas tasks falhasse silenciosamente, não sobrava rastro nenhum
        // pra diagnosticar depois. Agora loga antes de marcar como observada; continua nunca
        // derrubando o processo por isso (SetObserved já fazia isso).
        TaskScheduler.UnobservedTaskException += (_, ex) =>
        {
            // v2.5.0 — ao desligar, a biblioteca SIP fecha os sockets de áudio com leituras ainda
            // pendentes; elas terminam com "operação de E/S anulada" numa tarefa que ninguém
            // aguarda. É o encerramento normal do áudio, não um erro: não entra no log de erros
            // nem na contagem de exceções do diagnóstico.
            try
            {
                if (EhEncerramentoNormalDeSocket(ex.Exception)) LogHelper.Info("TASK_SOCKET_ENCERRADO | leitura de audio cancelada no fim da chamada");
                else LogHelper.Error("TASK_UNOBSERVED_EXCEPTION", ex.Exception);
            }
            catch { }
            ex.SetObserved();
        };
        IniciarUiFreezeWatchdog();

        // v2.5.0 — nitidez: o estilo "Window" do App.xaml não vale para as classes derivadas
        // (cada janela do app é uma subclasse), então nenhuma janela herdava o alinhamento a
        // pixels. Em 125%/150% bordas, ícones e textos caíam em meio pixel e ficavam borrados.
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) =>
        {
            try
            {
                if (s is not Window w) return;
                w.UseLayoutRounding = true;
                w.SnapsToDevicePixels = true;
                System.Windows.Media.TextOptions.SetTextFormattingMode(w, System.Windows.Media.TextFormattingMode.Display);
                // janela transparente não tem ClearType: tons de cinza ficam mais limpos que o padrão
                System.Windows.Media.TextOptions.SetTextRenderingMode(w, w.AllowsTransparency
                    ? System.Windows.Media.TextRenderingMode.Grayscale : System.Windows.Media.TextRenderingMode.ClearType);
                System.Windows.Media.RenderOptions.SetBitmapScalingMode(w, System.Windows.Media.BitmapScalingMode.HighQuality);
            }
            catch { }
        }));

        base.OnStartup(e);

        // ── Migrações automáticas (rodam uma vez por máquina, antes de tudo) ────
        Services.MigracaoService.AplicarMigracao142();
        Services.MigracaoService.AplicarMigracao144();

        // ── Fresh install detection ───────────────────────────────────────────
        if (File.Exists(FreshInstallFlagPath))
        {
            LogHelper.Info("FRESH_INSTALL_FLAG_FOUND — instalacao nova detectada pelo flag");
            LogHelper.Info("INSTALL_MODE=FRESH");

            SipConfig.CriarBackup();

            try
            {
                var oldCfg = SipConfig.CarregarSalva();
                if (oldCfg != null)
                {
                    LogHelper.Info($"OLD_USER_CONFIG_IGNORED — config anterior: Ramal={oldCfg.Ramal} Login={oldCfg.Login} Nome={oldCfg.NomeUsuario}");
                    oldCfg.ResetarIdentidadeUsuario();
                    oldCfg.Salvar();
                    LogHelper.Info("USER_IDENTITY_RESET — NomeUsuario/RamalNome/DisplayName/Ramal/Login/Senha limpos | AMI/CDR/servidor preservados");
                }
                else
                {
                    LogHelper.Info("OLD_USER_CONFIG_IGNORED — nenhuma config anterior encontrada");
                }
            }
            catch (Exception ex)
            {
                LogCrash("FRESH_INSTALL_RESET_ERROR", "Falha ao resetar identidade do usuario", ex);
            }

            LogHelper.Info("SETUPWINDOW_FORCED — abrindo tela de configuracao por fresh install");
            var freshSetup = new SetupWindow();
            MainWindow = freshSetup;
            freshSetup.Show();
            return;
        }

        var cmdArgs = Environment.GetCommandLineArgs();
        var autostart = cmdArgs.Any(a => a.Equals("/autostart", StringComparison.OrdinalIgnoreCase));
        LogHelper.Info(autostart ? "STARTUP_MODE=AUTOSTART | iniciado via inicializacao automatica do Windows" : "STARTUP_MODE=MANUAL");

        LogHelper.Info("INSTALL_MODE=UPGRADE — config existente detectada, iniciando normalmente");

        _ = UpdateService.VerificarAtualizacaoAsync();

        // Backup preventivo antes de carregar (protege contra corrupção)
        SipConfig.CriarBackup();

        SipConfig? config = null;
        try
        {
            config = SipConfig.CarregarSalva();
        }
        catch (Exception ex)
        {
            LogCrash("CONFIG_LOAD_ERROR", "SipConfig.CarregarSalva falhou no startup", ex);
            MessageBox.Show(
                "Não foi possível carregar a configuração salva.\nVocê será redirecionado para a tela de configuração.",
                "Waven VoIP", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        bool userDataPresente = config != null &&
            !string.IsNullOrWhiteSpace(config.NomeUsuario) &&
            !string.IsNullOrWhiteSpace(config.Ramal) &&
            !string.IsNullOrWhiteSpace(config.Login) &&
            !string.IsNullOrWhiteSpace(config.Senha);

        if (config?.EstaCompleta == true && userDataPresente)
        {
            // Repair any empty/zero fields and persist — fixes configs saved before RepairDefaults existed
            config.RepairDefaults();
            LogHelper.ConfigurarDeSettings(config);
            try { config.Salvar(); } catch { }

            var sip = new SipService();

            // Allow update service to skip update while a call is in progress
            UpdateService.EmChamadaAtiva = () => sip.IsInCall || sip.IsDialing;

            try { sip.Inicializar(config); } catch { }

            // v2.1.1 — Offline é controlado localmente: se o último estado salvo era
            // Offline, o app inicia bloqueando chamadas, sem tentar voltar Online sozinho.
            if (config.IsOfflinePersistido)
            {
                sip.EntrarOffline();
                LogHelper.Info("APP_INICIADO_OFFLINE_POR_CONFIG_SALVA");
            }

            if (autostart)
            {
                // Quando iniciado com Windows, a rede pode ainda nao estar pronta.
                // v2.6.5 — antes esperava SEMPRE 8 s (o ramal ficava 8 s sem registro mesmo com a
                // rede pronta). Agora registra assim que a rede responde, com teto de 8 s.
                LogHelper.Info("AUTOSTART_REGISTER_DELAYED | aguardando rede (maximo 8s)");
                _ = AguardarRedeERegistrarAsync(sip, config);
            }
            else
            {
                try { sip.Registrar(); } catch { }
            }

            var shell = new DialerShellWindow(sip);
            MainWindow = shell;
            shell.Show();

            // v2.5.0 — reconexão automática ao voltar da suspensão do Windows
            try
            {
                var hostRede = string.Empty;
                if (config.UsarWavenApi && Uri.TryCreate(config.WavenApiUrl, UriKind.Absolute, out var uriApi)) hostRede = uriApi.Host;
                if (string.IsNullOrWhiteSpace(hostRede)) hostRede = config.ServerIp ?? string.Empty;
                ResumeRecoveryService.Iniciar(hostRede, shell.AoVoltarDaSuspensaoAsync);
            }
            catch (Exception ex) { LogHelper.Info($"POWER_RESUME_INIT_ERRO | {ex.Message}"); }
            _ = System.Threading.Tasks.Task.Run(WavenVoIP.Services.ContatoStorageService.MigrarContatosAntigos);

            // Inicia sync com Waven API se estiver habilitado
            if (config.UsarWavenApi && !string.IsNullOrWhiteSpace(config.WavenApiToken))
            {
                _wavenSyncService = new WavenApiSyncService(config.Ramal);
                LogHelper.Info($"WAVEN_API_SYNC_STARTED | ramal={config.Ramal} url={config.WavenApiUrl}");
            }

            // Telemetria de diagnóstico remoto — independente do sync de contatos acima
            // (usa a mesma URL/token da Waven API, mas é um toggle separado: DiagnosticoRemotoAtivado).
            if (config.DiagnosticoRemotoAtivado && !string.IsNullOrWhiteSpace(config.WavenApiToken))
            {
                _diagnosticService = new WavenVoIP.Services.DiagnosticTelemetryService(config.Ramal);
                LogHelper.Info($"DIAGNOSTIC_TELEMETRY_STARTED | installationId={WavenVoIP.Services.DiagnosticTelemetryService.InstallationId} machineId={WavenVoIP.Services.DiagnosticTelemetryService.MachineId}");
            }

            return;
        }

        // Primeira instalação ou config incompleta → SetupWindow
        var setup = new SetupWindow();
        MainWindow = setup;
        setup.Show();
    }

    // v2.6.5 — autostart: espera a rede de verdade (conexão com o servidor da Waven API, que é o
    // mesmo do PABX) em vez de um atraso fixo. Sem Waven API configurada mantém os 8 s de antes.
    private async Task AguardarRedeERegistrarAsync(SipService sip, SipConfig config)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var limite = TimeSpan.FromSeconds(8);
        string? host = null; var porta = 443;
        if (config.UsarWavenApi && Uri.TryCreate(config.WavenApiUrl, UriKind.Absolute, out var u)) { host = u.Host; porta = u.Port; }
        var pronta = false;
        if (host != null)
        {
            while (!pronta && sw.Elapsed < limite)
            {
                pronta = await RedeProntaAsync(host, porta).ConfigureAwait(false);
                if (!pronta) await Task.Delay(500).ConfigureAwait(false);
            }
        }
        else await Task.Delay(limite).ConfigureAwait(false);
        LogHelper.Info($"AUTOSTART_REGISTER_GO | rede_pronta={pronta} espera_ms={sw.ElapsedMilliseconds}");
        try { await Dispatcher.InvokeAsync(() => sip.Registrar()); } catch { }
    }

    internal static async Task<bool> RedeProntaAsync(string host, int porta)
    {
        if (!System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable()) return false;
        try
        {
            using var tcp = new System.Net.Sockets.TcpClient();
            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
            await tcp.ConnectAsync(host, porta, cts.Token).ConfigureAwait(false);
            return true;
        }
        catch { return false; }
    }

    // Confere a entrada "WavenVoIP" no Run key do Windows: se apontar para um executável
    // que não é mais o atual (versão antiga, pasta antiga) ou que não existe mais no disco,
    // corrige silenciosamente para o caminho em execução agora. Também remove nomes de
    // valor legados de versões anteriores, se existirem, evitando duas entradas de
    // autostart concorrentes.
    //
    // v2.3.1 — a v2.3.0 apagava a própria entrada a cada início: o Run key do Windows
    // compara nomes de valor sem diferenciar maiúsculas/minúsculas, então a lista de nomes
    // legados continha "WavenVoip", que é o MESMO valor que "WavenVoIP" para o Windows.
    // A rotina validava/criava a entrada oficial e, no passo seguinte, apagava esse mesmo
    // valor por achar que era uma duplicata antiga — resultado: nunca sobrava entrada
    // nenhuma no registro após o primeiro início, e o autostart nunca mais funcionava.
    private static void VerificarAutoStart()
    {
        LogHelper.Info("AUTOSTART_CHECK_START");
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", true);
            if (key == null)
            {
                LogHelper.Warn("AUTOSTART_ERROR | nao foi possivel abrir HKCU\\...\\Run");
                return;
            }

            var exeAtual = Environment.ProcessPath
                           ?? System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName;

            // v2.3.2 — migracao unica: se ainda nao rodou nesta maquina, forca a entrada
            // oficial mesmo para quem nunca ativou "Iniciar com o Windows". So roda uma vez;
            // depois disso a escolha do usuario (inclusive desativar) volta a ser respeitada.
            LogHelper.Info("AUTOSTART_232_MIGRATION_CHECK");
            var migracao232Pendente = !File.Exists(AutoStart232MigrationFlagPath);
            if (migracao232Pendente)
            {
                LogHelper.Info("AUTOSTART_232_MIGRATION_REQUIRED");
                ForcarHabilitacaoAutoStart232(key, exeAtual);
            }
            else
            {
                LogHelper.Info("AUTOSTART_232_MIGRATION_ALREADY_DONE");
            }

            var registrado = key.GetValue("WavenVoIP") as string;

            if (string.IsNullOrWhiteSpace(registrado))
            {
                // Sem entrada = usuário nunca ativou ou desativou conscientemente em
                // Configurações (ou a migração 2.3.2 acima falhou — nesse caso a flag não
                // foi criada e a próxima execução tenta de novo). Respeita a escolha: não
                // recria sozinho.
                LogHelper.Info("AUTOSTART_DISABLED_BY_USER | nenhuma entrada 'WavenVoIP' no Run key");
                LogHelper.Info("AUTOSTART_FINAL_STATE | ativo=false valor=(nenhum)");
                return;
            }

            LogHelper.Info($"AUTOSTART_REGISTRY_ENTRY_FOUND | nome=WavenVoIP valor={registrado}");

            if (string.IsNullOrWhiteSpace(exeAtual))
            {
                LogHelper.Warn("AUTOSTART_ERROR | nao foi possivel determinar o executavel atual");
                return;
            }

            var caminhoRegistrado = ExtrairCaminhoAutoStart(registrado);
            var apontaParaAtual = string.Equals(caminhoRegistrado, exeAtual, StringComparison.OrdinalIgnoreCase);
            var arquivoRegistradoExiste = !string.IsNullOrWhiteSpace(caminhoRegistrado) && File.Exists(caminhoRegistrado);

            if (apontaParaAtual && arquivoRegistradoExiste)
            {
                LogHelper.Info($"AUTOSTART_REGISTRY_ENTRY_VALID | caminho={caminhoRegistrado}");
            }
            else if (!DeveReapontarAutoStart(caminhoRegistrado, exeAtual, out var motivo))
            {
                // v2.6.6 — outra cópia válida, de versão igual ou mais nova, continua sendo a do autostart.
                LogHelper.Info($"AUTOSTART_REGISTRY_ENTRY_KEPT | registrado={caminhoRegistrado} atual={exeAtual} motivo={motivo}");
            }
            else
            {
                LogHelper.Warn($"AUTOSTART_REGISTRY_ENTRY_INVALID | registrado={caminhoRegistrado} existe={arquivoRegistradoExiste} atual={exeAtual}");
                key.SetValue("WavenVoIP", $"\"{exeAtual}\" /autostart");
                LogHelper.Info($"AUTOSTART_ENTRY_UPDATED | novo={exeAtual}");
            }

            // Nomes de valor usados por builds bem antigas — remove se sobrarem, para não
            // iniciar duas cópias do app junto com o Windows. IMPORTANTE: o Run key do
            // Windows não diferencia maiúsculas/minúsculas em nomes de valor, então qualquer
            // variação de caixa de "WavenVoIP" (ex.: "WavenVoip") É a própria entrada oficial,
            // nunca uma duplicata — por isso não entra nesta lista, e o guard abaixo garante
            // que nunca vamos apagar a entrada que acabamos de validar/criar.
            foreach (var nomeAntigo in new[] { "Waven VoIP", "Waven" })
            {
                if (string.Equals(nomeAntigo, "WavenVoIP", StringComparison.OrdinalIgnoreCase)) continue;
                if (key.GetValue(nomeAntigo) == null) continue;

                LogHelper.Warn($"AUTOSTART_DUPLICATE_FOUND | valor_antigo={nomeAntigo}");
                try
                {
                    key.DeleteValue(nomeAntigo, false);
                    LogHelper.Info($"AUTOSTART_DUPLICATE_REMOVED | valor_antigo={nomeAntigo}");
                }
                catch (Exception ex)
                {
                    LogHelper.Warn($"AUTOSTART_ERROR | falha ao remover valor_antigo={nomeAntigo}: {ex.Message}");
                }
            }

            // Confirma o estado final antes de encerrar — a entrada oficial precisa existir.
            var confirmado = key.GetValue("WavenVoIP") as string;
            var ativo = !string.IsNullOrWhiteSpace(confirmado);
            LogHelper.Info($"AUTOSTART_FINAL_STATE | ativo={ativo} valor={confirmado ?? "(nenhum)"}");

            // Só marca a migração 2.3.2 como concluída depois de confirmar que a entrada
            // oficial ficou presente e válida — se algo falhou acima, tenta de novo depois.
            if (migracao232Pendente && ativo)
            {
                CriarFlagMigracao232();
            }
        }
        catch (Exception ex)
        {
            LogCrash("AUTOSTART_ERROR", "Falha ao verificar/corrigir entrada de autostart", ex);
        }
    }

    // v2.3.2 — resolve o caminho absoluto do executável instalado, valida que ele existe
    // e grava a entrada oficial no Run key, mesmo que não houvesse nenhuma entrada antes
    // (usuário nunca ativou "Iniciar com o Windows"). Não cria a flag de migração — isso
    // só acontece depois que o fluxo normal de validação confirma o estado final.
    private static void ForcarHabilitacaoAutoStart232(RegistryKey key, string? exeAtual)
    {
        LogHelper.Info("AUTOSTART_232_FORCE_ENABLE_START");
        try
        {
            if (string.IsNullOrWhiteSpace(exeAtual) || !File.Exists(exeAtual))
            {
                LogHelper.Warn($"AUTOSTART_232_FORCE_ENABLE_FAILED | motivo=executavel_nao_encontrado caminho={exeAtual ?? "(nulo)"}");
                return;
            }

            key.SetValue("WavenVoIP", $"\"{exeAtual}\" /autostart");
            LogHelper.Info($"AUTOSTART_232_FORCE_ENABLE_SUCCESS | caminho={exeAtual}");
        }
        catch (Exception ex)
        {
            LogHelper.Warn($"AUTOSTART_232_FORCE_ENABLE_FAILED | erro={ex.Message}");
        }
    }

    private static void CriarFlagMigracao232()
    {
        try
        {
            var pasta = Path.GetDirectoryName(AutoStart232MigrationFlagPath);
            if (!string.IsNullOrWhiteSpace(pasta)) Directory.CreateDirectory(pasta);
            File.WriteAllText(AutoStart232MigrationFlagPath, DateTime.Now.ToString("O"));
            LogHelper.Info("AUTOSTART_232_FLAG_CREATED");
        }
        catch (Exception ex)
        {
            LogHelper.Warn($"AUTOSTART_ERROR | falha ao criar flag de migracao 2.3.2: {ex.Message}");
        }
    }

    // Extrai o caminho do executável de um valor gravado no Run key, que pode estar em um
    // dos formatos: "caminho com espaços" /autostart | "caminho sem espacos" | caminho /autostart | caminho.
    // Faz o parse pelo par de aspas em vez de Trim+Split, que corrompia o caminho (deixava
    // uma aspa colada no final) sempre que o valor tinha aspas E o sufixo " /autostart".
    /// <summary>v2.6.6 — o Run key só passa para o executável atual se o registrado não existir
    /// ou for de versão MAIS ANTIGA. Uma cópia igual ou mais nova em outra pasta é mantida,
    /// para que uma instalação antiga nunca tome o lugar da atual (nem haja troca alternada).</summary>
    internal static bool DeveReapontarAutoStart(string? caminhoRegistrado, string exeAtual, out string motivo)
    {
        if (string.IsNullOrWhiteSpace(caminhoRegistrado) || !File.Exists(caminhoRegistrado)) { motivo = "registrado_inexistente"; return true; }
        if (string.Equals(caminhoRegistrado, exeAtual, StringComparison.OrdinalIgnoreCase)) { motivo = "mesmo_caminho"; return true; }
        var vReg = LerVersaoExe(caminhoRegistrado);
        var vAtual = LerVersaoExe(exeAtual);
        if (vReg == null || vAtual == null) { motivo = "versao_desconhecida"; return false; }
        if (vReg < vAtual) { motivo = $"registrado_mais_antigo {vReg}<{vAtual}"; return true; }
        motivo = $"registrado_igual_ou_mais_novo {vReg}>={vAtual}";
        return false;
    }

    private static Version? LerVersaoExe(string caminho)
    {
        try
        {
            var fv = System.Diagnostics.FileVersionInfo.GetVersionInfo(caminho);
            var txt = (fv.ProductVersion ?? fv.FileVersion ?? "").Split('+', ' ')[0];
            return Version.TryParse(txt, out var v) ? v : null;
        }
        catch { return null; }
    }

    private static string ExtrairCaminhoAutoStart(string valorRegistrado)
    {
        var v = valorRegistrado.Trim();
        if (v.Length > 0 && v[0] == '"')
        {
            var fechamento = v.IndexOf('"', 1);
            if (fechamento > 0) return v.Substring(1, fechamento - 1);
        }

        const string sufixo = " /autostart";
        var idx = v.IndexOf(sufixo, StringComparison.OrdinalIgnoreCase);
        return idx >= 0 ? v[..idx] : v;
    }

    private static void RestaurarJanelaPrincipal()
    {
        var w = Current.MainWindow;
        if (w == null) return;
        if (w.WindowState == WindowState.Minimized)
            w.WindowState = WindowState.Normal;
        w.Show();
        w.Activate();
        w.Topmost = true;
        w.Topmost = false;
        w.Focus();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _wavenSyncService?.Dispose();
        _diagnosticService?.Dispose();
        try { _activateEvent?.Set(); } catch { }
        _activateEvent?.Dispose();
        _instanceMutex?.ReleaseMutex();
        _instanceMutex?.Dispose();
        try { LogHelper.Flush(TimeSpan.FromMilliseconds(500)); } catch { }
        base.OnExit(e);
    }

    private void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var ex = e.ExceptionObject as Exception;
        LogCrash("RECORDING_PLAYER_CRASH_PREVENTED", "AppDomain.UnhandledException — thread background", ex);

        try
        {
            Current.Dispatcher.Invoke(() =>
            {
                if (!e.IsTerminating)
                    MessageBox.Show("Ocorreu um erro interno e foi registrado.\nO aplicativo continuará em execução.",
                        "Waven VoIP", MessageBoxButton.OK, MessageBoxImage.Warning);
            });
        }
        catch { }
    }

    private void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try
        {
            LogCrash("RECORDING_PLAYER_CRASH_PREVENTED", "DispatcherUnhandledException", e.Exception);

            // v2.6.2 — runtime .NET trocado pelo Windows Update com o app aberto: a pasta do runtime
            // em uso some e qualquer assembly carregado sob demanda falha (ex.: Accessibility.dll ao
            // abrir um tooltip — 3 "erro inesperado" em 11/11/2026, 8.0.33 → 8.0.34 às 10:30).
            // Não é falha do app: avisa UMA vez para reabrir e não repete o aviso a cada tooltip.
            if (EhRuntimeRemovidoEmExecucao(e.Exception))
            {
                e.Handled = true;
                if (System.Threading.Interlocked.Exchange(ref _avisoRuntimeMostrado, 1) == 0)
                {
                    LogCrash("RUNTIME_UPDATED_WHILE_RUNNING", $"pasta do runtime ausente: {System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory()}", null);
                    try
                    {
                        Dispatcher.BeginInvoke(() => MessageBox.Show(
                            "O Windows atualizou o .NET enquanto o Waven VoIP estava aberto.\n\n" +
                            "As ligações continuam funcionando, mas feche e abra o Waven VoIP quando não estiver em ligação.",
                            "Waven VoIP", MessageBoxButton.OK, MessageBoxImage.Information));
                    }
                    catch { }
                }
                return;
            }

            if (e.Exception is Win32Exception)
            {
                e.Handled = true;
                return;
            }

            if (e.Exception is InvalidOperationException inv &&
                (inv.Message.Contains("DialogResult", StringComparison.OrdinalIgnoreCase) ||
                 inv.Message.Contains("janela", StringComparison.OrdinalIgnoreCase) ||
                 inv.Message.Contains("Window", StringComparison.OrdinalIgnoreCase)))
            {
                e.Handled = true;
                return;
            }

            if (e.Exception is ObjectDisposedException ||
                e.Exception is InvalidOperationException ||
                e.Exception is System.Threading.Tasks.TaskCanceledException)
            {
                e.Handled = true;
                return;
            }

            MessageBox.Show("Ocorreu um erro inesperado.\nO aplicativo tentará continuar em execução.\n\nLog salvo em:\n" + CrashLogPath,
                "Waven VoIP — Erro", MessageBoxButton.OK, MessageBoxImage.Warning);
            e.Handled = true;
        }
        catch { }
    }

    private static int _avisoRuntimeMostrado;

    // Assemblies que o WPF só carrega sob demanda (tooltip/popup com leitor de tela, Teams,
    // gerenciador de senha etc. ouvindo acessibilidade). Carregados no início, sobrevivem à
    // troca do runtime pelo Windows Update.
    private static void PrecarregarAssembliesDeAcessibilidade()
    {
        foreach (var nome in new[] { "Accessibility", "UIAutomationProvider", "UIAutomationTypes", "UIAutomationClient" })
        {
            try { System.Reflection.Assembly.Load(nome); }
            catch (Exception ex) { LogCrash("ASSEMBLY_PRELOAD_FAIL", nome, ex); }
        }
    }

    internal static bool EhRuntimeRemovidoEmExecucao(Exception? ex)
    {
        for (var x = ex; x != null; x = x.InnerException)
        {
            if (x is System.IO.FileNotFoundException or System.IO.FileLoadException)
            {
                try
                {
                    var dir = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
                    var wpf = System.IO.Path.GetDirectoryName(typeof(Window).Assembly.Location) ?? string.Empty;
                    if (!System.IO.Directory.Exists(dir) || (wpf.Length > 0 && !System.IO.Directory.Exists(wpf))) return true;
                }
                catch { }
            }
        }
        return false;
    }
}
