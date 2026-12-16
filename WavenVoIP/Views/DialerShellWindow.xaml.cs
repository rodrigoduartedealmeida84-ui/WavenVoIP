using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using WF = System.Windows.Forms;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using WavenVoIP.Models;
using WavenVoIP.Services;

namespace WavenVoIP.Views
{
    public partial class DialerShellWindow : Window
    {
        private readonly SipService _sipService;
        private bool _dndAtivo; // usado como Offline/Online visual
        private IncomingCallWindow? _incomingPopup;
        private CallWindow? _activeCallWindow;
        // v2.3.6 — trava de UI contra clique duplo/triplo no botão Ligar (Discador/Contatos/
        // Favoritos/Histórico passam TODOS por IniciarLigacaoAsync — um único ponto de guarda
        // protege todo mundo). Complementa (não substitui) a trava equivalente dentro de
        // SipService.Ligar() — ver comentário lá.
        private bool _ligacaoEmAndamento;
        private ConferenceControlWindow? _conferenceControlWindow;
        private TaskCompletionSource<SaidaChamada?>? _routeSelectorTcs;
        private WF.NotifyIcon? _trayIcon;
        private bool _fechamentoReal;
        // CTS para cancelar tasks de CDR agendadas após hangup caso a janela feche antes
        private CancellationTokenSource _callEndCts = new();

        // P/Invoke para recuperar ícone da bandeja quando Explorer reinicia
        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern uint RegisterWindowMessage(string lpString);
        private static readonly uint _wmTaskbarCreated = RegisterWindowMessage("TaskbarCreated");
        private readonly DispatcherTimer _reconnectTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        private readonly DispatcherTimer _amiSyncTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(10) };
        private readonly DispatcherTimer _googleSyncTimer = new DispatcherTimer();
        private readonly DispatcherTimer _cdrSyncTimer = new DispatcherTimer();
        // Refresh incremental de CDR sempre ativo — 2s com a aba Histórico aberta, 5s em segundo
        // plano — evita depender só do botão "Atualizar CDR" ou do intervalo configurado em
        // Configurações (que continua rodando em paralelo, sem conflito).
        private readonly DispatcherTimer _historicoFastRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        private bool _cdrSyncEmAndamento = false;
        // v2.4.0 — investigação de desempenho: diferente do CDR (guard acima), AMI e Google não
        // tinham nenhuma proteção contra sobreposição. O timer de AMI/Google dispara a cada N
        // segundos independente da sincronização anterior ainda estar rodando (uma sync AMI pode
        // levar até ~30s somando os timeouts internos de conexão/login/comandos; Google pode
        // demorar em rede lenta ou com muitas páginas de contatos) — sem guard, uma sync lenta
        // podia empilhar várias tentativas concorrentes (múltiplas conexões TCP ao AMI ao mesmo
        // tempo, ou várias chamadas simultâneas à Google People API, plausivelmente contribuindo
        // pros 429 já vistos). Mesmo padrão do CDR: ignora silenciosamente a chamada extra, nunca
        // bloqueia a UI.
        private bool _amiSyncEmAndamento = false;
        private bool _googleSyncEmAndamento = false;
        private readonly DispatcherTimer _companyConfigTimer  = new DispatcherTimer { Interval = TimeSpan.FromMinutes(30) };
        private readonly DispatcherTimer _contactsSyncTimer   = new DispatcherTimer { Interval = TimeSpan.FromMinutes(5) };
        // Debounce: evita refiltragem a cada tecla — executa só 300ms após parar de digitar
        private readonly DispatcherTimer _debounceContatos  = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        private readonly DispatcherTimer _debounceHistorico = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        private string _historicoChamadaAtivaId = string.Empty;
        private DateTime _inicioHistoricoChamadaAtiva = DateTime.MinValue;
        private string _ultimaOrigemEntradaPendente = string.Empty;
        private bool _autoJoinFired;
        private RingtoneService? _testRingtoneService;

        // Favorites
        private readonly ObservableCollection<Models.FavoriteItem> _favoritos = new();

        // Dashboard / missed call state
        private int _badgePendentes = 0;
        private readonly System.Collections.Generic.HashSet<string> _perdidasJaMostradas = new(StringComparer.OrdinalIgnoreCase);
        // UIDs já vistos pelo usuário (abriu o Histórico) — não contam mais no badge, mesmo
        // que ainda estejam marcados como notificados em _perdidasJaMostradas.
        private readonly System.Collections.Generic.HashSet<string> _perdidasVistas = new(StringComparer.OrdinalIgnoreCase);
        // Candidatos a "Perdida" aguardando confirmação antes de notificar (uid -> horário da
        // primeira detecção). O critério de "pode notificar" é o ESTADO real checado em
        // PodeNotificarChamadaPerdida (popup, SIP local, ramal AMI ativo) — este pequeno atraso
        // é só para deixar o próximo snapshot AMI/CDR propagar antes de confirmar em definitivo.
        private readonly System.Collections.Generic.Dictionary<string, DateTime> _perdidasPendentesConfirmacao =
            new(StringComparer.OrdinalIgnoreCase);
        private static readonly TimeSpan _janelaConfirmacaoPerdida = TimeSpan.FromSeconds(6);
        // Só chamadas Perdida dentro desta janela contam como candidatas "ao vivo" a notificar.
        // Mais antigas que isso (ex.: histórico de dias atrás, recarregado a cada sync) só são
        // marcadas como vistas — sem isso, todo restart do app renotificaria o histórico inteiro.
        private static readonly TimeSpan _janelaDeteccaoPerdidaRecente = TimeSpan.FromMinutes(15);
        // true desde que um INVITE de entrada começa a tocar até essa perna terminar (atendida,
        // recusada, ignorada ou cancelada pelo Issabel).
        private bool _chamadaEntradaAtivaOuTocando = false;
        // Horário em que a última perna de entrada terminou. Usado SÓ como proteção residual
        // contra race condition (ex.: o snapshot AMI ainda não atualizou no milissegundo exato
        // em que o ring terminou) — NUNCA é o critério principal de decisão; o estado real
        // (popup, SIP pendente, ramal AMI ativo) é checado primeiro em PodeNotificarChamadaPerdida.
        private DateTime _ultimoFimChamadaEntrada = DateTime.MinValue;
        private static readonly TimeSpan _janelaResfriamentoPosRing = TimeSpan.FromSeconds(6);
        // v2.5.0 — avisos de chamada não atendida abertos (um por número, empilhados no canto).
        private readonly System.Collections.Generic.List<MissedCallPopup> _missedCallPopups = new();
        private const int MaxAvisosNaoAtendidas = 4;
        private OutboundDeclinedToast? _outboundDeclinedToast;
        private OutboundNotAnsweredToast? _outboundNotAnsweredToast;

        // ── System log panel ─────────────────────────────────────────────────────
        private readonly List<LogEntry>                     _allLogs  = new(2001);
        private readonly ObservableCollection<LogViewModel> _logItems = new();
        private string                                       _activeFilter = "ALL";

        private sealed class LogViewModel
        {
            public string Text   { get; init; } = "";
            public Brush  Color  { get; init; } = null!;
            public LogEntry Source { get; init; } = null!;
        }

        private void RegistrarUiDiagnostico(string mensagem)
        {
            try { Services.LogHelper.Info(mensagem); }
            catch { }
        }

        public DialerShellWindow(SipService sipService)
        {
            _sipService = sipService ?? throw new ArgumentNullException(nameof(sipService));
            InitializeComponent();

            // v2.1.1 — carrega o ícone via disco/fallback robusto, evitando o ícone
            // "sem logo" que ocorria ao iniciar automaticamente com o Windows.
            try
            {
                var icone = IconHelper.CarregarIconeJanela();
                if (icone != null) Icon = icone;
            }
            catch { }

            // v2.6.0 — interface responsiva: compacta no notebook, ampliada em monitor grande
            // (pela área útil da janela e pelo DPI). Só apresentação.
            LayoutResponsivo.Ativar(this, new LayoutResponsivo.Opcoes { LembrarComo = "shell", AoAplicar = AjustarLayoutPorLargura });

            Loaded += DialerShellWindow_Loaded;
            StateChanged += DialerShellWindow_StateChanged;
            ConfigurarBandeja();
            Closing += DialerShellWindow_Closing;
            ConfigurarReconexaoAutomatica();

            _sipService.StatusChanged += status =>
            {
                NaUi(() => txtStatus.Text = status);
                if (status != null && status.StartsWith("Registrado com sucesso", StringComparison.OrdinalIgnoreCase))
                    _ = SincronizarConfigEmpresaAsync(silencioso: true);
            };

            // v2.5.1 — o PABX não confirmou o fim da ligação desligada aqui (nem após a recuperação)
            _sipService.EncerramentoNaoConfirmado += numero => NaUi(() =>
            {
                RegistrarUiDiagnostico($"CALL_END_NAO_CONFIRMADO_AVISO numero={MascararNumero(numero)}");
                MostrarAvisoDiscreto("Ligação pode continuar ativa", $"O PABX não confirmou o fim da ligação com {PhoneNumberNormalizer.NormalizeForDisplay(numero)}. Se o cliente ainda estiver na linha, use Puxar Ligação ou encerre pelo Issabel.");
            });

            // v2.5.1 — destino tocando (180/183): a tela da chamada mostra "Chamando..."
            _sipService.OutboundRinging += () => NaUi(() =>
            {
                try { if (_ligacaoEmAndamento && _activeCallWindow != null && _sipService.IsDialing && !_sipService.IsInCall) _activeCallWindow.DefinirStatus("Chamando..."); } catch { }
            });

            // v2.6.1 — aviso de microfone durante a chamada (tela da chamada + aviso flutuante no 1º grave)
            _sipService.AlertaMicrofoneMudou += alerta => NaUi(() =>
            {
                try
                {
                    _activeCallWindow?.MostrarAlertaMicrofone(alerta);
                    if (alerta != null)
                    {
                        RegistrarUiDiagnostico($"MIC_ALERTA_UI codigo={alerta.Codigo} grave={alerta.Grave}");
                        if (alerta.Grave && _activeCallWindow == null) MostrarAvisoDiscreto(alerta.Titulo, alerta.Texto);
                    }
                }
                catch { }
            });

            _sipService.IncomingCallReceived += caller =>
                Dispatcher.BeginInvoke(new Action(() => AbrirPopupChamadaRecebida(caller, ehNovoCiclo: false)));

            // Issabel reoferecendo a MESMA chamada num novo ciclo de ring group/fila (Call-ID
            // reusado, transação nova) — nunca trata como chamada perdida; reabre/atualiza o popup
            // e mantém o ramal apto a atender.
            _sipService.IncomingCallCycleRenewed += caller =>
                Dispatcher.BeginInvoke(new Action(() => AbrirPopupChamadaRecebida(caller, ehNovoCiclo: true)));

            _sipService.IncomingCallEnded += () =>
            {
                NaUi(() =>
                {
                    try
                    {
                        _chamadaEntradaAtivaOuTocando = false;
                        _ultimoFimChamadaEntrada = DateTime.Now;
                        if (_incomingPopup != null)
                        {
                            _incomingPopup.FecharPorSistema();
                            _incomingPopup = null;
                        }
                    }
                    catch { }
                });
            };

            _sipService.CallEnded += () =>
            {
                NaUi(() =>
                {
                    try
                    {
                        _chamadaEntradaAtivaOuTocando = false;
                        _ultimoFimChamadaEntrada = DateTime.Now;
                        AtualizarDuracaoHistoricoChamadaAtiva();
                        if (_activeCallWindow != null)
                        {
                            _activeCallWindow.DefinirStatus("Chamada encerrada");
                            _activeCallWindow.FecharPorSistema();
                            _activeCallWindow = null;
                        }
                        if (_conferenceControlWindow != null && _conferenceControlWindow.IsVisible)
                        {
                            RegistrarUiDiagnostico("CONF AUTO_CLOSE chamada encerrada");
                            _conferenceControlWindow.Close();
                            _conferenceControlWindow = null;
                        }
                        _autoJoinFired = false;
                        txtStatus.Text = "Chamada encerrada pelo Issabel/cliente.";
                    }
                    catch { }
                });

                // Sync CDR at 5 s, 15 s and 30 s after hangup — Asterisk/recording may take time to close
                // Cancela o ciclo anterior caso um novo hangup chegue antes do fim
                var oldCts = _callEndCts;
                _callEndCts = new CancellationTokenSource();
                oldCts.Cancel();
                oldCts.Dispose();
                var cdrCt = _callEndCts.Token;
                foreach (var delay in new[] { 5000, 15000, 30000 })
                {
                    var d = delay;
                    _ = Task.Delay(d, cdrCt).ContinueWith(t =>
                    {
                        if (t.IsCanceled) return;
                        try { Dispatcher.BeginInvoke(new Action(async () => await ExecutarSyncCdrAsync(silencioso: true, diasOverride: 1))); }
                        catch { }
                    }, TaskContinuationOptions.None);
                }
            };
        }

        // v2.5.0 — travamentos: os eventos do SipService chegam em threads de sinalização/áudio.
        // Dispatcher.Invoke prendia essas threads até a interface ficar livre (e podia formar
        // deadlock com um comando síncrono da interface para o SIP). Agora só enfileira.
        private void NaUi(Action acao)
        {
            try
            {
                if (Dispatcher.CheckAccess()) acao();
                else Dispatcher.BeginInvoke(acao);
            }
            catch { }
        }

        // Abre o popup de chamada recebida. Chamado tanto para uma chamada nova quanto para um
        // novo ciclo de ring group/fila reofertando a MESMA chamada (ehNovoCiclo=true) — nesse
        // caso, se o popup do ciclo anterior ainda estiver aberto (ex.: CANCEL ainda não chegou
        // limpo), fecha-o como "encerrado pelo sistema" (sem acionar IgnorarChamadaLocal) antes
        // de abrir o novo, para nunca bloquear o atendimento por causa do estado do ciclo anterior.
        private void AbrirPopupChamadaRecebida(string caller, bool ehNovoCiclo)
        {
            try
            {
                if (_incomingPopup != null)
                {
                    if (!ehNovoCiclo)
                    {
                        RegistrarUiDiagnostico($"INCOMING_CALL_HANDLER_ERROR | popup ja aberto caller={caller} — ignorando INVITE duplicado");
                        return;
                    }

                    try { _incomingPopup.FecharPorSistema(); } catch { }
                    _incomingPopup = null;
                }

                if (!_sipService.PossuiChamadaRecebidaPendente)
                {
                    RegistrarUiDiagnostico($"INCOMING_CALL_HANDLER_ERROR | PossuiChamadaRecebidaPendente=false caller={caller} — popup nao aberto");
                    return;
                }

                _ultimaOrigemEntradaPendente = _sipService.LastIncomingOrigin;
                SuprimirAvisoDaChamadaTocando(caller);
                var displayCaller = ResolverDisplayChamada(caller);
                var tela = new IncomingCallWindow(displayCaller);
                _incomingPopup = tela;
                bool acaoExecutada = false;

                // Marca a chamada como ativa/tocando — bloqueia qualquer notificação de
                // "perdida" enquanto isso for true (ver ExisteChamadaAtivaRelacionada).
                _chamadaEntradaAtivaOuTocando = true;

                RegistrarUiDiagnostico($"INCOMING_CALL_WINDOW_OPEN | caller={caller} display={displayCaller}");
                Services.LogHelper.Sip($"INCOMING_CALL_WINDOW_OPEN | caller={caller} display={displayCaller}");

                tela.AtenderSolicitado += async () =>
                {
                    if (acaoExecutada) return;
                    acaoExecutada = true;

                    if (_sipService.PossuiChamadaRecebidaPendente)
                    {
                        bool atendeu = await _sipService.AtenderChamada();
                        if (atendeu)
                        {
                            RegistrarUiDiagnostico($"INCOMING_CALL_ANSWERED caller={caller}");
                            var call = CriarTelaDeChamada(displayCaller, "Em chamada", caller);
                            _activeCallWindow = call;
                            call.Closed += (_, __) => { if (ReferenceEquals(_activeCallWindow, call)) _activeCallWindow = null; };
                            call.IniciarContador();
                            call.Show();
                            IniciarControleHistoricoChamada(RegistrarHistorico(caller, TipoHistoricoLigacao.Recebida, "Em andamento", OrigemEntradaAtual(caller)));
                        }
                    }
                };

                tela.RecusarSolicitado += () =>
                {
                    if (acaoExecutada) return;
                    acaoExecutada = true;

                    if (_sipService.PossuiChamadaRecebidaPendente)
                    {
                        _sipService.RecusarChamada();
                        // Não notifica aqui: recusar localmente não é o resultado final da
                        // chamada — a fila pode seguir tocando outro ramal. A notificação de
                        // chamada perdida só dispara depois da sincronização CDR confirmar que
                        // ninguém atendeu (ver DetectarChamadasPerdidasNovas).
                        RegistrarHistorico(caller, TipoHistoricoLigacao.Perdida, "00:00", OrigemEntradaAtual(caller));
                    }
                };

                tela.Closed += (_, __) =>
                {
                    if (ReferenceEquals(_incomingPopup, tela))
                        _incomingPopup = null;

                    // A janela fechou por qualquer motivo (recusada, ignorada, sistema) —
                    // nosso lado da chamada não está mais tocando. Se ninguém atendeu em
                    // nenhum ramal, o CDR/AMI vai confirmar isso depois; só então notifica.
                    // O cooldown em _ultimoFimChamadaEntrada cobre o intervalo até o
                    // Issabel reenviar um novo INVITE para o próximo ramal da fila/ring group.
                    _chamadaEntradaAtivaOuTocando = false;
                    _ultimoFimChamadaEntrada = DateTime.Now;

                    if (!acaoExecutada && !tela.EncerradaPeloSistema && _sipService.PossuiChamadaRecebidaPendente)
                    {
                        _sipService.IgnorarChamadaLocal();
                    }
                };

                tela.Show();
                RegistrarUiDiagnostico($"EXTENSION_RING_POPUP_SHOWN caller={caller}");
            }
            catch (Exception exIncoming)
            {
                RegistrarUiDiagnostico($"INCOMING_CALL_HANDLER_ERROR | excecao no handler: {exIncoming.Message}");
                Services.LogHelper.Sip($"INCOMING_CALL_HANDLER_ERROR | {exIncoming.Message}", Services.LogLevel.ERROR);
                _incomingPopup = null;
            }
        }

        private void DialerShellWindow_Loaded(object sender, RoutedEventArgs e)
        {
            try
            {
                AtualizarNavSelecionada();
                AtualizarPlaceholderNumero();
                txtNumero.TextChanged += (_, __) => AtualizarPlaceholderNumero();

                try
                {
                    var cfg = SipConfig.CarregarSalva();
                    _dndAtivo = cfg?.IsOfflinePersistido ?? false;
                    if (_dndAtivo)
                    {
                        txtStatus.Text = "Offline — chamadas não serão tocadas neste dispositivo.";
                        LogHelper.Info("UI_INICIADO_OFFLINE_POR_CONFIG_SALVA");
                    }
                    try { AtualizarBotaoStatus(); } catch { }
                }
                catch { }

                CarregarPreferenciasNaTela();
                CarregarDispositivosAudioNaTela();
                try { IniciarVigiaMicrofone(); } catch { }
                // AplicarRetencaoHistorico() removido daqui — fazia a mesma leitura/filtro/
                // regravacao sincrona do historico.json na UI thread que CarregarComRetencao()
                // ja faz em background dentro de AtualizarHistoricoShell() (chamado abaixo).
                CarregarDadosDasAbas();
                _ = ImportarContatosEmpresaECarregarFavoritosAsync();
                _ = SincronizarContatosRemotosAsync();
                _contactsSyncTimer.Tick += (_, __) => _ = SincronizarContatosRemotosAsync();
                _contactsSyncTimer.Start();
                _historicoFastRefreshTimer.Tick += (_, __) => _ = ExecutarSyncCdrAsync(silencioso: true);
                AtualizarTimerFastRefreshHistorico();
                _debounceContatos.Tick  += (_, __) => { _debounceContatos.Stop();  AtualizarContatosShell(); };
                _debounceHistorico.Tick += (_, __) => { _debounceHistorico.Stop(); AtualizarHistoricoShell(); };
                _ = SincronizarConfigEmpresaAsync(silencioso: true);
                _companyConfigTimer.Tick += (_, __) => _ = SincronizarConfigEmpresaAsync(silencioso: true);
                _companyConfigTimer.Start();
                AtualizarUiCompanyConfig();
                ConfigurarSincronizacaoAmi();
                ConfigurarSincronizacaoGoogle();
                ConfigurarSincronizacaoCdr();
                _ = SincronizarRamaisAmiAsync(false);
                _ = CarregarContatosGoogleCacheAsync();
                // Fix concatenated numbers on startup (fast, no HTTP validation)
                _ = ExecutarReprocessarAsync(silencioso: true, validarUrls: false);
                InicializarPainelLogs();
                IniciarAmiMonitor();
                ConfigurarRastreamentoFilaAoVivo();
                IniciarAvisoClienteAguardando();
                IntegrationAutoReconnectService.ReconectarAgora += OnIntegracaoReconectarAgora;
                Closed += (_, _) => IntegrationAutoReconnectService.ReconectarAgora -= OnIntegracaoReconectarAgora;

                // Favoritos: qualquer alteração persistida (edição de contato, sync com a API,
                // add/remove) atualiza a lista exibida automaticamente, sem precisar reabrir a janela.
                Services.FavoritesStorageService.FavoritosAlterados += OnFavoritosAlterados;
                Closed += (_, _) => Services.FavoritesStorageService.FavoritosAlterados -= OnFavoritosAlterados;

                // Hook WndProc para detectar reinicialização do Explorer e recuperar ícone da bandeja
                try
                {
                    var src = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
                    src?.AddHook(WndProc);
                }
                catch (Exception exHook)
                {
                    App.LogCrash("WNDPROC_HOOK_FAILED", "Falha ao registrar WndProc hook", exHook);
                }
            }
            catch (Exception ex)
            {
                try { txtStatus.Text = $"Falha ao carregar dados da tela: {ex.Message}"; } catch { }
            }
        }

        private void AtualizarPlaceholderNumero()
        {
            if (txtNumeroPH == null || txtNumero == null) return;
            txtNumeroPH.Visibility = string.IsNullOrEmpty(txtNumero.Text) ? Visibility.Visible : Visibility.Collapsed;
        }



        // v2.5.0 — chamado pelo ResumeRecoveryService quando o computador volta da suspensão e a
        // rede já responde: registra o ramal e sincroniza tudo de uma vez, sem esperar os
        // temporizadores de cada serviço.
        public System.Threading.Tasks.Task AoVoltarDaSuspensaoAsync()
        {
            return Dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    try { _sipService.RenovarRegistroAgora("volta_da_suspensao"); } catch (Exception ex) { RegistrarUiDiagnostico($"RESUME_SIP_ERRO {ex.Message}"); }
                    Services.AmiMonitorService.ForcarLeituraAtual();
                    if (GoogleContactsService.EstaConectado())
                    {
                        await TentarSincronizarGoogleSilenciosoAsync();
                        // o temporizador do Google pode ter sido parado por uma falha de rede anterior
                        AplicarTimerGoogleSync(SipConfig.CarregarSalva()?.GoogleSyncIntervalSeconds ?? 0);
                    }
                    await ExecutarSyncCdrAsync(silencioso: true);
                    RegistrarUiDiagnostico("RESUME_RECONEXAO_CONCLUIDA");
                }
                catch (Exception ex) { RegistrarUiDiagnostico($"RESUME_RECONEXAO_ERRO {ex.Message}"); }
            }).Task.Unwrap();
        }

        private void ConfigurarReconexaoAutomatica()
        {
            _reconnectTimer.Tick += (_, __) =>
            {
                try
                {
                    if (!_sipService.IsRegistered)
                    {
                        txtStatus.Text = "Reconectando ao Issabel...";
                        _sipService.Registrar();
                    }
                }
                catch { }
            };
            _reconnectTimer.Start();
        }

        private void ConfigurarSincronizacaoAmi()
        {
            try
            {
                var config = SipConfig.CarregarSalva() ?? new SipConfig();
                _amiSyncTimer.Tick -= AmiSyncTimer_Tick;
                _amiSyncTimer.Tick += AmiSyncTimer_Tick;

                var segundos = config.AmiSyncIntervalSeconds;
                if (config.AmiAtivo && segundos > 0)
                {
                    _amiSyncTimer.Interval = TimeSpan.FromSeconds(segundos);
                    _amiSyncTimer.Start();
                }
                else
                {
                    _amiSyncTimer.Stop();
                }
            }
            catch { }
        }

        private void AmiSyncTimer_Tick(object? sender, EventArgs e)
        {
            _ = SincronizarRamaisAmiAsync(false);
        }

        private void AtualizarStatusAmiContatos(string texto, string corHex)
        {
            try
            {
                if (txtAmiStatusContatos != null)
                    txtAmiStatusContatos.Text = texto;

                if (bolinhaAmiContatos != null)
                    bolinhaAmiContatos.Background = (SolidColorBrush)new BrushConverter().ConvertFromString(corHex)!;
            }
            catch { }
        }

        private SipConfig MontarConfigAmiAtual()
        {
            var config = SipConfig.CarregarSalva() ?? new SipConfig();

            try
            {
                if (chkAmiAtivo != null)
                    config.AmiAtivo = chkAmiAtivo.IsChecked == true;

                if (txtAmiHost != null)
                    config.AmiHost = txtAmiHost.Text?.Trim() ?? string.Empty;

                if (txtAmiPorta != null && int.TryParse(txtAmiPorta.Text?.Trim(), out var porta) && porta > 0)
                    config.AmiPorta = porta;

                if (txtAmiUsuario != null)
                    config.AmiUsuario = txtAmiUsuario.Text?.Trim() ?? string.Empty;

                if (txtAmiSenha != null)
                    config.AmiSenha = txtAmiSenha.Password?.Trim() ?? string.Empty;

                if (cmbAmiIntervalo?.SelectedItem is ComboBoxItem cmbItem && cmbItem.Tag is string cmbTag && int.TryParse(cmbTag, out var min))
                    config.AmiIntervaloMinutos = min;

                if (string.IsNullOrWhiteSpace(config.AmiHost))
                    config.AmiHost = config.ServerIp;

                if (config.AmiPorta <= 0)
                    config.AmiPorta = 5038;

                config.Salvar();
            }
            catch { }

            return config;
        }

        private async Task SincronizarRamaisAmiAsync(bool mostrarMensagem)
        {
            // v2.4.0 — guard de reentrância (mesmo padrão de _cdrSyncEmAndamento): evita que o
            // timer periódico dispare uma nova sync AMI por cima de uma anterior ainda em
            // andamento (a sync pode legitimamente levar até ~30s). Nunca bloqueia a UI, só
            // ignora a chamada extra.
            if (_amiSyncEmAndamento)
            {
                RegistrarUiDiagnostico("AMI_SYNC_SKIPPED_BUSY");
                if (mostrarMensagem)
                    MessageBox.Show("Já existe uma sincronização AMI em andamento. Aguarde terminar.", "Waven VoIP");
                return;
            }
            _amiSyncEmAndamento = true;
            try
            {
                var config = MontarConfigAmiAtual();
                var usandoApi = config.UsarWavenApi &&
                                !string.IsNullOrWhiteSpace(config.WavenApiUrl) &&
                                !string.IsNullOrWhiteSpace(config.WavenApiToken);

                if (!config.AmiAtivo)
                {
                    AtualizarStatusAmiContatos("AMI: marque 'Ativar' nas Configurações", "#94A3B8");
                    if (mostrarMensagem)
                        MessageBox.Show("Marque 'Ativar sincronização AMI' nas Configurações.", "Waven VoIP");
                    return;
                }

                // Conexão direta exige host/usuário/senha; modo API não precisa dessas credenciais
                if (!usandoApi && (string.IsNullOrWhiteSpace(config.AmiHost) || string.IsNullOrWhiteSpace(config.AmiUsuario) || string.IsNullOrWhiteSpace(config.AmiSenha)))
                {
                    AtualizarStatusAmiContatos("AMI: configure host, usuário, senha e marque Ativar", "#94A3B8");
                    if (mostrarMensagem)
                        MessageBox.Show("Marque 'Ativar sincronização AMI' e preencha Host, Porta, Usuário e Senha.\n\nDepois clique em Testar AMI ou Sincronizar ramais AMI.", "Waven VoIP");
                    return;
                }

                var modoLabel = usandoApi ? "via API" : $"em {config.AmiHost}:{config.AmiPorta}";
                txtStatus.Text = $"Sincronizando ramais do Issabel {modoLabel}...";
                AtualizarStatusAmiContatos($"AMI: conectando {modoLabel}...", "#F59E0B");
                var ramais = await AmiRamalSyncService.BuscarRamaisAsync(config);
                var alterados = ContatoStorageService.SincronizarRamaisIssabel(ramais);
                AtualizarContatosShell();
                txtStatus.Text = $"AMI sincronizado: {ramais.Count} ramais encontrados, {alterados} contatos atualizados.";
                AtualizarStatusAmiContatos($"AMI: online • {ramais.Count} ramais encontrados • {alterados} contatos atualizados", "#22C55E");
                IntegrationStatusService.Atualizar(IntegracaoNome.Ami, IntegracaoStatus.Conectado);
                if (txtAmiSyncStatus != null)
                    txtAmiSyncStatus.Text = $"AMI atualizado • {ramais.Count} ramais • {alterados} contatos";

                if (mostrarMensagem)
                    MessageBox.Show($"AMI funcionando!\n\nRamais encontrados: {ramais.Count}\nContatos atualizados: {alterados}", "Waven VoIP");
            }
            catch (Exception ex)
            {
                var falha = IntegrationFailureClassifier.Classificar(ex);
                txtStatus.Text = "Falha ao sincronizar ramais via AMI.";
                Services.LogHelper.Info($"[AMI_DISCONNECTED] falha={falha} {ex.Message}");

                if (falha == FalhaTipo.Temporaria)
                {
                    Services.LogHelper.Info($"[INTEGRATION_TEMPORARY_FAILURE] Ami — {ex.Message}");
                    IntegrationStatusService.Atualizar(IntegracaoNome.Ami, IntegracaoStatus.Reconectando);
                    AtualizarStatusAmiContatos("AMI: reconectando automaticamente…", "#F59E0B");
                    if (txtAmiSyncStatus != null) txtAmiSyncStatus.Text = "AMI: reconectando…";
                    if (!mostrarMensagem)
                    {
                        Services.LogHelper.Info($"[INTEGRATION_MODAL_SUPPRESSED_TEMPORARY] Ami");
                        IntegrationAutoReconnectService.AgendarReconexao(IntegracaoNome.Ami);
                    }
                    else
                        MessageBox.Show("Falha temporária ao conectar AMI:\n\n" + ex.Message +
                            "\n\nO sistema tentará reconectar automaticamente.",
                            "Waven VoIP - AMI", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                else
                {
                    Services.LogHelper.Info($"[INTEGRATION_ACTION_REQUIRED] Ami — {ex.Message}");
                    Services.LogHelper.Info($"[INTEGRATION_MODAL_SHOWN_AUTH_FAILURE] Ami");
                    IntegrationStatusService.Atualizar(IntegracaoNome.Ami, IntegracaoStatus.Erro);
                    AtualizarStatusAmiContatos("AMI: ação necessária", "#EF4444");
                    if (txtAmiSyncStatus != null) txtAmiSyncStatus.Text = "AMI: ação necessária";
                    if (!mostrarMensagem)
                        MostrarModalIntegracao(IntegracaoNome.Ami, "AMI — Asterisk Manager",
                            "Ação necessária: verifique usuário, senha ou permissões do AMI.",
                            onReconectar: null);
                    else
                        MessageBox.Show("Falha de autenticação AMI:\n\n" + ex.Message +
                            "\n\nConfira usuário, senha e permissões (system, command, reporting).",
                            "Waven VoIP - AMI", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            finally
            {
                _amiSyncEmAndamento = false;
            }
        }

        private async void BtnTestarAmiContatos_Click(object sender, RoutedEventArgs e)
        {
            await SincronizarRamaisAmiAsync(true);
        }

        private async void BtnSincronizarRamaisAmi_Click(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            object? orig = null;
            if (btn != null) { orig = btn.Content; btn.IsEnabled = false; btn.Content = "Sincronizando..."; }
            if (txtAmiSyncStatus != null) txtAmiSyncStatus.Text = "Sincronizando...";
            try
            {
                await SincronizarRamaisAmiAsync(false);
            }
            finally
            {
                if (btn != null) { btn.IsEnabled = true; btn.Content = orig; }
            }
        }

        public Task ReconectarAmiPublicoAsync() => SincronizarRamaisAmiAsync(false);
        public Task ReconectarCdrPublicoAsync() => ExecutarSyncCdrAsync(silencioso: false);

        private async void BtnAtualizarContatos_Click(object sender, RoutedEventArgs e)
        {
            if (btnAtualizarContatos != null) { btnAtualizarContatos.IsEnabled = false; }
            if (txtBtnAtualizarLabel != null) txtBtnAtualizarLabel.Text = "Atualizando...";
            if (txtStatusAtualizacao != null) txtStatusAtualizacao.Text = string.Empty;
            RegistrarUiDiagnostico("CONTATOS_REFRESH_START");

            var amiRamais = 0;
            var googleImportados = 0;

            try
            {
                // AMI
                try
                {
                    var cfg = MontarConfigAmiAtual();
                    if (cfg.AmiAtivo && !string.IsNullOrWhiteSpace(cfg.AmiHost) &&
                        !string.IsNullOrWhiteSpace(cfg.AmiUsuario) && !string.IsNullOrWhiteSpace(cfg.AmiSenha))
                    {
                        var ramais = await AmiRamalSyncService.BuscarRamaisAsync(cfg);
                        ContatoStorageService.SincronizarRamaisIssabel(ramais);
                        amiRamais = ramais.Count;
                        RegistrarUiDiagnostico($"CONTATOS_REFRESH_AMI_OK quantidade={amiRamais}");
                        AtualizarStatusAmiContatos($"AMI: online • {amiRamais} ramais", "#22C55E");
                    }
                }
                catch (Exception ex) { RegistrarUiDiagnostico($"CONTATOS_REFRESH_AMI_FAIL erro={ex.Message}"); }

                // Google
                if (GoogleContactsService.EstaConectado())
                {
                    try
                    {
                        var (contatos, _) = await Task.Run(() => GoogleContactsService.SincronizarContatosAsync());
                        googleImportados = await Task.Run(() => ContatoStorageService.SincronizarContatosGoogle(contatos));
                        AtualizarStatusGoogle();
                        RegistrarUiDiagnostico($"CONTATOS_REFRESH_GOOGLE_OK quantidade={googleImportados}");
                    }
                    catch (Exception ex) { RegistrarUiDiagnostico($"CONTATOS_REFRESH_GOOGLE_FAIL erro={ex.Message}"); }
                }

                AtualizarContatosShell();
                RegistrarUiDiagnostico("CONTATOS_REFRESH_DONE");

                var partes = new System.Collections.Generic.List<string> { "Atualizado agora" };
                if (amiRamais > 0) partes.Add($"AMI: {amiRamais} ramais");
                if (GoogleContactsService.EstaConectado()) partes.Add($"Google: {googleImportados} contatos");
                if (txtStatusAtualizacao != null) txtStatusAtualizacao.Text = string.Join(" • ", partes);
            }
            catch (Exception ex)
            {
                RegistrarUiDiagnostico($"CONTATOS_REFRESH_FAIL erro={ex.Message}");
                if (txtStatusAtualizacao != null) txtStatusAtualizacao.Text = "Falha ao atualizar contatos";
            }
            finally
            {
                if (txtBtnAtualizarLabel != null) txtBtnAtualizarLabel.Text = "Atualizar";
                if (btnAtualizarContatos != null) btnAtualizarContatos.IsEnabled = true;
            }
        }

        private void CmbGoogleSyncInterval_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            try
            {
                var minutos = 0;
                if (cmbGoogleSyncInterval?.SelectedItem is ComboBoxItem item && item.Tag is string tag)
                    int.TryParse(tag, out minutos);
                AplicarTimerGoogleSync(minutos);
            }
            catch { }
        }

        private void ConfigurarSincronizacaoGoogle()
        {
            try
            {
                var config = SipConfig.CarregarSalva() ?? new SipConfig();
                AplicarTimerGoogleSync(config.GoogleSyncIntervalSeconds);
            }
            catch { }
        }

        private void AplicarTimerGoogleSync(int segundos)
        {
            _googleSyncTimer.Stop();
            _googleSyncTimer.Tick -= GoogleSyncTimer_Tick;
            if (segundos > 0 && GoogleContactsService.EstaConectado())
            {
                // v2.5.0 — travamentos: configurações antigas pediam 3 s (baixar e regravar todos os
                // contatos do Google a cada 3 s). Piso de 60 s; o valor configurado maior é respeitado.
                _googleSyncTimer.Interval = TimeSpan.FromSeconds(Math.Max(segundos, 60));
                _googleSyncTimer.Tick += GoogleSyncTimer_Tick;
                _googleSyncTimer.Start();
            }
        }

        // v2.4.4 — catalogado como PARCIALMENTE PROTEGIDO: o corpo principal de
        // TentarSincronizarGoogleSilenciosoAsync tem catch(Exception), mas os
        // Dispatcher.Invoke(...) chamados de DENTRO desses próprios catch (ex.: linhas
        // 772-781, 796, 803-812) não têm proteção interna — se algum deles falhar (ex.:
        // controle nulo/janela fechada), a exceção escapa do catch e fica sem tratamento.
        // FireAndForget aqui é só rede de segurança de instrumentação — não corrige/altera
        // esse comportamento (aguardando evidência real antes de mexer, conforme pedido).
        private void GoogleSyncTimer_Tick(object? sender, EventArgs e)
        {
            // durante uma ligação a sincronização de contatos espera (volta no próximo ciclo)
            if (_sipService.IsInCall || _incomingPopup != null) return;
            Task.Run(TentarSincronizarGoogleSilenciosoAsync).FireAndForget("GoogleSyncTimer_Tick");
        }

        // v2.4.0 — investigação de desempenho/429: guard de reentrância (evita sync sobreposta se
        // uma anterior ainda estiver rodando) + a falha "Temporaria" (ex.: 429 TooManyRequests)
        // agora TAMBÉM para o timer periódico de 3s enquanto o backoff de
        // IntegrationAutoReconnectService está tentando reconectar (antes só a falha de auth
        // parava o timer — a falha temporária deixava o timer de 3s martelando a API EM PARALELO
        // com o próprio backoff, na prática anulando o propósito do backoff). Ao reconectar com
        // sucesso (aqui ou via retry do backoff), o timer periódico normal é restaurado e o
        // contador de tentativas do backoff é zerado.
        private async Task TentarSincronizarGoogleSilenciosoAsync()
        {
            if (_googleSyncEmAndamento)
            {
                Services.LogHelper.Info("[GOOGLE_SYNC_SKIPPED_BUSY]");
                return;
            }
            // voltando da suspensão sem rede ainda: o ResumeRecoveryService sincroniza quando ela responder
            if (Services.ResumeRecoveryService.AguardandoRede) return;
            _googleSyncEmAndamento = true;
            // v2.4.2 — marcador só de log para a telemetria de diagnóstico (LastOperation).
            Services.LogHelper.Info("[GOOGLE_SYNC_START]");
            try
            {
                var (contatos, _) = await GoogleContactsService.SincronizarSemBrowserAsync();
                // fora da thread da interface (ver CarregarContatosGoogleCacheAsync)
                await Task.Run(() => ContatoStorageService.SincronizarContatosGoogle(contatos));
                // nomes editados aqui que o Google ainda não tem (só envia se houver permissão de escrita)
                await ContatoSyncCoordinator.EnviarPendentesGoogleAsync();
                IntegrationStatusService.Atualizar(IntegracaoNome.Google, IntegracaoStatus.Conectado);
                IntegrationAutoReconnectService.CancelarReconexao(IntegracaoNome.Google);
                Services.LogHelper.Info("[INTEGRATION_AUTO_RECONNECT_SUCCESS] Google");
                Dispatcher.Invoke(() =>
                {
                    AplicarTimerGoogleSync(SipConfig.CarregarSalva()?.GoogleSyncIntervalSeconds ?? 0);
                    AtualizarContatosShell();
                    AtualizarStatusGoogle();
                });
            }
            catch (UnauthorizedAccessException)
            {
                Services.LogHelper.Info("[INTEGRATION_ACTION_REQUIRED] Google — Token invalido/ausente");
                Services.LogHelper.Info("[INTEGRATION_MODAL_SHOWN_AUTH_FAILURE] Google");
                IntegrationStatusService.Atualizar(IntegracaoNome.Google, IntegracaoStatus.Erro);
                Dispatcher.Invoke(() =>
                {
                    _googleSyncTimer.Stop();
                    AtualizarStatusGoogle();
                    MostrarModalIntegracao(
                        IntegracaoNome.Google,
                        "Google Contacts",
                        "Ação necessária: o acesso ao Google Contacts foi revogado. Clique em Reconectar para reautenticar.",
                        () => _ = BtnConectarGoogleAsync());
                });
            }
            catch (Exception ex)
            {
                var falha = IntegrationFailureClassifier.Classificar(ex);
                Services.LogHelper.Info($"[GOOGLE_SYNC_FAIL] falha={falha} {ex.Message}");
                if (falha == FalhaTipo.Temporaria)
                {
                    Services.LogHelper.Info($"[INTEGRATION_TEMPORARY_FAILURE] Google — {ex.Message}");
                    Services.LogHelper.Info($"[INTEGRATION_MODAL_SUPPRESSED_TEMPORARY] Google");
                    IntegrationStatusService.Atualizar(IntegracaoNome.Google, IntegracaoStatus.Reconectando);
                    IntegrationAutoReconnectService.AgendarReconexao(IntegracaoNome.Google);
                    // v2.4.0 — para o timer periódico de 3s enquanto o backoff cuida do retry;
                    // sem isso o timer continuava martelando a API em paralelo ao backoff (ex.:
                    // 429), na pratica anulando o proposito do backoff. Retomado no sucesso acima.
                    Dispatcher.Invoke(() => { _googleSyncTimer.Stop(); AtualizarStatusGoogle(); });
                }
                else
                {
                    Services.LogHelper.Info($"[INTEGRATION_ACTION_REQUIRED] Google — {ex.Message}");
                    Services.LogHelper.Info($"[INTEGRATION_MODAL_SHOWN_AUTH_FAILURE] Google");
                    IntegrationStatusService.Atualizar(IntegracaoNome.Google, IntegracaoStatus.Erro);
                    Dispatcher.Invoke(() =>
                    {
                        _googleSyncTimer.Stop();
                        AtualizarStatusGoogle();
                        MostrarModalIntegracao(
                            IntegracaoNome.Google,
                            "Google Contacts",
                            "Ação necessária: falha de autenticação com o Google. Clique em Reconectar para reautenticar.",
                            () => _ = BtnConectarGoogleAsync());
                    });
                }
            }
            finally
            {
                _googleSyncEmAndamento = false;
            }
        }

        private async Task BtnConectarGoogleAsync()
        {
            try
            {
                if (btnConectarGoogle != null) btnConectarGoogle.IsEnabled = false;
                if (txtGoogleStatus != null) txtGoogleStatus.Text = "Google: autenticando...";

                var (contatos, total) = await Task.Run(() => GoogleContactsService.SincronizarContatosAsync());
                var importados = await Task.Run(() => ContatoStorageService.SincronizarContatosGoogle(contatos));
                IntegrationStatusService.Atualizar(IntegracaoNome.Google, IntegracaoStatus.Conectado);
                AplicarTimerGoogleSync(SipConfig.CarregarSalva()?.GoogleSyncIntervalSeconds ?? 0);
                AtualizarContatosShell();
                AtualizarStatusGoogle();
                txtStatus.Text = $"Google conectado: {total} contatos encontrados, {importados} importados.";
            }
            catch (Exception ex)
            {
                IntegrationStatusService.Atualizar(IntegracaoNome.Google, IntegracaoStatus.Erro);
                AtualizarStatusGoogle();
                if (txtGoogleStatus != null) txtGoogleStatus.Text = "Google: falha na autenticação";
                TratarErroSemTravamento(ex, $"Falha ao conectar Google:\n{ex.Message}");
            }
            finally
            {
                if (btnConectarGoogle != null) btnConectarGoogle.IsEnabled = true;
            }
        }

        private void MostrarModalIntegracao(IntegracaoNome integracao, string nomeVisual, string mensagem, Action? onReconectar)
        {
            if (IntegrationStatusService.ModalJaMostrado(integracao)) return;
            IntegrationStatusService.MarcarModalMostrado(integracao);
            var overlay = new IntegrationDisconnectedOverlay(integracao, nomeVisual, mensagem, this, onReconectar);
            overlay.Show();
        }

        private void OnIntegracaoReconectarAgora(IntegracaoNome nome)
        {
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                switch (nome)
                {
                    case IntegracaoNome.Ami:
                        await SincronizarRamaisAmiAsync(false);
                        break;
                    case IntegracaoNome.Cdr:
                        await ExecutarSyncCdrAsync(silencioso: true);
                        break;
                    case IntegracaoNome.Google:
                        await TentarSincronizarGoogleSilenciosoAsync();
                        break;
                }
            }));
        }

        private void CarregarDadosDasAbas()
        {
            AtualizarContatosShell();
            AtualizarHistoricoShell();
        }

        private int _assinaturaContatosShell;
        private int _assinaturaHistoricoCdr;
        private DateTime _ultimoRefreshUiCdr = DateTime.MinValue;
        private DateTime _ultimoSyncCdrAutomatico = DateTime.MinValue;

        private async void AtualizarContatosShell()
        {
            try
            {
                if (gridContatosShell == null) return;
                var busca = txtBuscaContatosShell?.Text?.Trim() ?? string.Empty;

                // LINQ e I/O pesados em background — UI thread fica livre
                var (contatos, assinatura) = await System.Threading.Tasks.Task.Run(() =>
                {
                    var (list, removidos) = ContatoStorageService.ComArquivoTravado(() =>
                        ContatoStorageService.Deduplicar(ContatoStorageService.Carregar(), salvarSeAlterou: true));
                    if (removidos > 0)
                        Services.LogHelper.Info($"CONTACTS_DEDUP_UI | removidos={removidos}");

                    if (!string.IsNullOrWhiteSpace(busca))
                        list = list.Where(c =>
                            (c.Nome ?? string.Empty).Contains(busca, StringComparison.OrdinalIgnoreCase) ||
                            (c.Numero ?? string.Empty).Contains(busca, StringComparison.OrdinalIgnoreCase) ||
                            (c.Observacao ?? string.Empty).Contains(busca, StringComparison.OrdinalIgnoreCase)).ToList();

                    var favNums = new HashSet<string>(
                        Services.FavoritesStorageService.CarregarParaExibir()
                            .Select(f => Services.PhoneNumberNormalizer.NormalizeBrazilPhone(
                                new string((f.Numero ?? "").Where(char.IsDigit).ToArray()))),
                        StringComparer.OrdinalIgnoreCase);

                    // Normaliza o número de cada contato uma única vez para evitar triple-pass
                    var normPorContato = list.ToDictionary(
                        c => c,
                        c => Services.PhoneNumberNormalizer.NormalizeBrazilPhone(
                            new string((c.Numero ?? "").Where(char.IsDigit).ToArray())));

                    list = list
                        .OrderByDescending(c => favNums.Contains(normPorContato[c]))
                        .ThenBy(c => c.Nome ?? string.Empty)
                        .ToList();

                    var h = new HashCode();
                    h.Add(busca);
                    foreach (var c in list)
                    {
                        c.EhFavorito = favNums.Contains(normPorContato[c]);
                        h.Add(c.Nome); h.Add(c.Numero); h.Add(c.Observacao); h.Add(c.EhFavorito);
                        h.Add(c.SincronizacaoPendente); h.Add(c.WavenApiId); h.Add(c.GoogleContactId);
                    }

                    return (list, h.ToHashCode());
                });

                // v2.5.0 — travamentos: recriar as linhas da grade (milhares de contatos) a cada
                // sincronização segurava a interface por 1,5–3 s. Só troca quando algo mudou.
                if (assinatura == _assinaturaContatosShell && gridContatosShell.ItemsSource != null) return;
                _assinaturaContatosShell = assinatura;

                // Atualiza grid diretamente — sem null intermediário (evita double-refresh)
                gridContatosShell.ItemsSource = contatos;
            }
            catch { }
        }

        private async void AtualizarHistoricoShell()
        {
            var swTotal = Stopwatch.StartNew();
            try
            {
                if (gridHistoricoShell == null) return;
                // Lê valores da UI antes de entrar no background
                var busca      = txtBuscaHistoricoShell?.Text?.Trim() ?? string.Empty;
                var canalFiltro = (cmbFiltroCanalHistorico?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Todos os canais";
                var tipoFiltro  = (cmbFiltroTipoHistorico?.SelectedItem  as ComboBoxItem)?.Content?.ToString() ?? "Todos os tipos";
                var diasRetencao = ObterDiasRetencaoHistorico();
                // v2.5.0 — subfiltro da área "Não atendidas" (Nenhum = as três classificações)
                var motivoNa = rbNaPerdida?.IsChecked == true ? NaoAtendidaMotivo.Perdida
                             : rbNaDesistiu?.IsChecked == true ? NaoAtendidaMotivo.ClienteDesistiu
                             : rbNaAbandono?.IsChecked == true ? NaoAtendidaMotivo.AbandonoFila
                             : NaoAtendidaMotivo.Nenhum;
                // v2.5.0 — área "Não atendidas" aberta e à vista = o usuário está vendo as chamadas:
                // marca como visualizadas (contador zera, nada é apagado). Atualização em segundo
                // plano com outra aba ou janela minimizada não marca nada.
                var marcarVistas = FiltroNaoAtendidasAtivo() && MainTabs?.SelectedIndex == 2 &&
                                   IsVisible && WindowState != WindowState.Minimized;

                // I/O e LINQ em background — UI thread fica livre
                var (itens, contNa, naoVistas) = await System.Threading.Tasks.Task.Run(() =>
                {
                    var lista = HistoricoStorageService.CarregarComRetencao(diasRetencao);
                    // contador "não lidas": todas as não atendidas guardadas, sem depender de busca/filtros
                    if (marcarVistas) NaoAtendidasVistasService.MarcarVistas(lista);
                    var naoVistasBg = NaoAtendidasVistasService.ContarNaoVistas(lista);

                    if (!string.Equals(canalFiltro, "Todos os canais", StringComparison.OrdinalIgnoreCase))
                        lista = lista.Where(i => string.Equals(i.OrigemSaidaVisual, canalFiltro, StringComparison.OrdinalIgnoreCase)).ToList();

                    if (!string.IsNullOrWhiteSpace(busca))
                        lista = lista.Where(i =>
                            (i.NomeExibido      ?? string.Empty).Contains(busca, StringComparison.OrdinalIgnoreCase) ||
                            (i.Nome             ?? string.Empty).Contains(busca, StringComparison.OrdinalIgnoreCase) ||
                            (i.Numero           ?? string.Empty).Contains(busca, StringComparison.OrdinalIgnoreCase) ||
                            (i.NumeroLimpoVisual ?? string.Empty).Contains(busca, StringComparison.OrdinalIgnoreCase) ||
                            (i.OrigemSaidaVisual ?? string.Empty).Contains(busca, StringComparison.OrdinalIgnoreCase) ||
                            (i.RamalExibido     ?? string.Empty).Contains(busca, StringComparison.OrdinalIgnoreCase) ||
                            i.TipoTexto.Contains(busca, StringComparison.OrdinalIgnoreCase)).ToList();

                    // Totais das não atendidas respeitam canal e busca, mas não o filtro de tipo:
                    // o seletor mostra quantas há mesmo com outro tipo selecionado.
                    var cont = NaoAtendidasPolicy.Contar(lista);

                    if (!string.Equals(tipoFiltro, "Todos os tipos", StringComparison.OrdinalIgnoreCase))
                    {
                        lista = tipoFiltro switch
                        {
                            // v2.5.0 — fora do horário tem filtro próprio e sai de "Recebidas";
                            // URA sem atendente continua em "Recebidas" (com o rótulo próprio).
                            "Recebidas"               => lista.Where(i => i.Tipo == Models.TipoHistoricoLigacao.Recebida && !i.EhForaDoHorario && !i.EhEventoTecnico).ToList(),
                            "Fora do Horário"         => lista.Where(i => i.EhForaDoHorario).ToList(),
                            "Realizadas"              => lista.Where(i => i.Tipo == Models.TipoHistoricoLigacao.Realizada).ToList(),
                            // v2.5.0 — "Não atendidas" = recebidas sem atendimento (Perdida + Cliente
                            // desistiu + Abandono na fila). A realizada sem resposta tem filtro próprio.
                            "Não atendidas"           => lista.Where(i => motivoNa == NaoAtendidaMotivo.Nenhum
                                                                            ? NaoAtendidasPolicy.EhNaoAtendida(i)
                                                                            : NaoAtendidasPolicy.Motivo(i) == motivoNa).ToList(),
                            "Recusadas"               => lista.Where(i => i.Tipo == Models.TipoHistoricoLigacao.Recusada).ToList(),
                            "Sem resposta (realizadas)" => lista.Where(i => i.Tipo == Models.TipoHistoricoLigacao.NaoAtendida).ToList(),
                            "Canceladas"              => lista.Where(i => i.Tipo == Models.TipoHistoricoLigacao.Cancelada).ToList(),
                            "Atendida em outro ramal" => lista.Where(i => i.Tipo == Models.TipoHistoricoLigacao.NaoAtendidaNesseRamal).ToList(),
                            _ => lista
                        };
                    }

                    return (lista, cont, naoVistasBg);
                });

                var msBackground = swTotal.ElapsedMilliseconds;
                var swUi = Stopwatch.StartNew();
                gridHistoricoShell.ItemsSource = itens; // atribuição roda na UI thread — vale medir à parte
                AtualizarAreaNaoAtendidas(contNa, naoVistas);
                var msUi = swUi.ElapsedMilliseconds;

                // Só loga quando algum estágio passa de um limiar pequeno — refresh normal (poucos
                // ms) não precisa poluir o log a cada 2-5s que o Histórico fica aberto.
                if (msBackground + msUi >= 30)
                    RegistrarUiDiagnostico($"ATUALIZAR_HISTORICO_SHELL_TIMING background_ms={msBackground} ui_ms={msUi} itens={itens.Count}");
            }
            catch (Exception ex)
            {
                RegistrarUiDiagnostico($"ATUALIZAR_HISTORICO_SHELL_EXCEPTION {ex}");
            }
        }

        // v2.5.0 — o seletor vermelho "Não atendidas" e o item de mesmo nome na lista de tipos são
        // o mesmo filtro: mexer num atualiza o outro (a trava evita atualizar a lista duas vezes).
        private bool _sincronizandoFiltroNaoAtendidas;

        private bool FiltroNaoAtendidasAtivo() =>
            string.Equals((cmbFiltroTipoHistorico?.SelectedItem as ComboBoxItem)?.Content?.ToString(), "Não atendidas", StringComparison.Ordinal);

        private void CmbFiltroTipoHistorico_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_sincronizandoFiltroNaoAtendidas) return;
            _sincronizandoFiltroNaoAtendidas = true;
            try
            {
                var ativo = FiltroNaoAtendidasAtivo();
                if (btnFiltroNaoAtendidas != null) btnFiltroNaoAtendidas.IsChecked = ativo;
                if (!ativo && rbNaTodas != null) rbNaTodas.IsChecked = true;
            }
            finally { _sincronizandoFiltroNaoAtendidas = false; }
            if (gridHistoricoShell != null) AtualizarHistoricoShell();
        }

        private void BtnFiltroNaoAtendidas_Click(object sender, RoutedEventArgs e) =>
            DefinirFiltroNaoAtendidas(btnFiltroNaoAtendidas?.IsChecked == true);

        private void DefinirFiltroNaoAtendidas(bool ativo)
        {
            if (cmbFiltroTipoHistorico == null) return;
            _sincronizandoFiltroNaoAtendidas = true;
            try
            {
                var alvo = ativo ? "Não atendidas" : "Todos os tipos";
                foreach (var obj in cmbFiltroTipoHistorico.Items)
                    if (obj is ComboBoxItem ci && string.Equals(ci.Content?.ToString(), alvo, StringComparison.Ordinal))
                    { cmbFiltroTipoHistorico.SelectedItem = ci; break; }
                if (btnFiltroNaoAtendidas != null) btnFiltroNaoAtendidas.IsChecked = ativo;
                if (rbNaTodas != null) rbNaTodas.IsChecked = true;
            }
            finally { _sincronizandoFiltroNaoAtendidas = false; }
            if (gridHistoricoShell != null) AtualizarHistoricoShell();
        }

        private void RbNaoAtendidas_Checked(object sender, RoutedEventArgs e)
        {
            if (_sincronizandoFiltroNaoAtendidas || gridHistoricoShell == null) return;
            AtualizarHistoricoShell();
        }

        // naoVistas = contador do botão (como mensagens não lidas); c = totais da lista, usados no resumo
        // e nos subfiltros da área aberta.
        private void AtualizarAreaNaoAtendidas((int total, int perdidas, int desistiu, int abandono) c, int naoVistas)
        {
            try
            {
                var ativo = FiltroNaoAtendidasAtivo();
                if (txtContNaoAtendidas != null) txtContNaoAtendidas.Text = naoVistas > 99 ? "99+" : naoVistas.ToString();
                if (bdContNaoAtendidas != null)
                {
                    // contador em vermelho sobre o seletor claro; invertido quando o seletor está ativo
                    bdContNaoAtendidas.Background = ativo ? Brushes.White : (Brush)new BrushConverter().ConvertFromString("#DC2626")!;
                    txtContNaoAtendidas!.Foreground = ativo ? (Brush)new BrushConverter().ConvertFromString("#B91C1C")! : Brushes.White;
                    bdContNaoAtendidas.Visibility = naoVistas > 0 ? Visibility.Visible : Visibility.Collapsed;
                }
                if (painelNaoAtendidas != null) painelNaoAtendidas.Visibility = ativo ? Visibility.Visible : Visibility.Collapsed;
                if (!ativo) return;
                txtResumoNaoAtendidas.Text = c.total == 1 ? "1 chamada não atendida" : $"{c.total} chamadas não atendidas";
                rbNaTodas.Tag = c.total.ToString();
                rbNaPerdida.Tag = c.perdidas.ToString();
                rbNaDesistiu.Tag = c.desistiu.ToString();
                rbNaAbandono.Tag = c.abandono.ToString();
            }
            catch { }
        }

        private void BtnAdicionarContato_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Views.SalvarContatoDialog("") { Owner = this };
            if (dlg.ShowDialog() == true)
            {
                AtualizarContatosShell();
                if (dlg.AdicionadoAosFavoritos) _ = CarregarFavoritosAsync();
                AtualizarExportContatos();
            }
        }

        private void BtnEditarContatoShell_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement fe || fe.Tag is not Contato contato) return;

            var cfg = SipConfig.CarregarSalva();
            var ehCompartilhado = cfg?.UsarWavenApi == true &&
                                  !contato.EhRamalIssabel && !contato.FonteGoogle;

            if (ehCompartilhado)
            {
                var warn = new Views.SharedContactWarningDialog(Views.SharedContactWarningModo.Editar)
                    { Owner = this };
                warn.ShowDialog();

                if (!warn.Confirmado)
                {
                    Services.LogHelper.Info($"CONTACT_SHARED_EDIT_WARNING_CANCELLED | nome={contato.Nome}");
                    return;
                }
                Services.LogHelper.Info($"CONTACT_SHARED_EDIT_WARNING_ACCEPTED | nome={contato.Nome}");
            }

            var dlg = new Views.SalvarContatoDialog(contato) { Owner = this };
            if (dlg.ShowDialog() == true)
            {
                AtualizarContatosShell();
                if (dlg.AdicionadoAosFavoritos) _ = CarregarFavoritosAsync();
                AtualizarExportContatos();
            }
        }

        private async void BtnLigarContatoShell_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.Tag is string numero)
            {
                var numeroNorm = PhoneNumberNormalizer.NormalizeForDial(numero);
                RegistrarUiDiagnostico($"CLICK CONTATO numero={numero} norm={numeroNorm}");
                try
                {
                    MainTabs.SelectedIndex = 0;
                    AtualizarNavSelecionada();
                    txtNumero.Text = DialPlanService.RemoverDuplicacaoSequencial(numeroNorm);
                    txtNumero.CaretIndex = txtNumero.Text.Length;
                }
                catch { }

                await Dispatcher.Yield(DispatcherPriority.Background);
                RegistrarUiDiagnostico($"CONTATO iniciando fluxo de discagem numeroNorm={numeroNorm}");
                await IniciarLigacaoAsync(numeroNorm);
            }
        }

        private void BtnWhatsAppContatoShell_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.Tag is string numero)
                AbrirTelaWhatsApp(numero, "contato");
        }

        private async void BtnExcluirContatoShell_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement fe || fe.Tag is not Contato contato) return;

            // v2.6.4 — favorito global: só o administrador exclui (a API também recusa).
            if (Services.FavoritesStorageService.BloqueadoPorSerGlobal(contato))
            {
                MessageBox.Show(Services.FavoritesStorageService.MsgSomenteAdmin, "Waven VoIP", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var cfg = SipConfig.CarregarSalva();
            var ehCompartilhado = cfg?.UsarWavenApi == true &&
                                  !contato.EhRamalIssabel && !contato.FonteGoogle;

            if (ehCompartilhado)
            {
                var origemGoogle = !string.IsNullOrWhiteSpace(contato.GoogleContactId);
                var warn = new Views.SharedContactWarningDialog(Views.SharedContactWarningModo.Excluir, origemGoogle)
                    { Owner = this };
                warn.ShowDialog();

                if (!warn.Confirmado)
                {
                    Services.LogHelper.Info($"CONTACT_SHARED_DELETE_WARNING_CANCELLED | nome={contato.Nome}");
                    return;
                }
                Services.LogHelper.Info($"CONTACT_SHARED_DELETE_WARNING_ACCEPTED | nome={contato.Nome}");
            }
            else
            {
                if (MessageBox.Show($"Excluir {contato.Nome}?", "Waven VoIP",
                        MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                    return;
            }

            // Push exclusão para a API se for contato compartilhado
            if (ehCompartilhado && !string.IsNullOrWhiteSpace(contato.WavenApiId))
            {
                var ok = await Services.WavenApiService.ExcluirContatoAsync(contato.WavenApiId, cfg!.Ramal);
                if (!ok)
                {
                    Services.WavenApiSyncService.EnfileirarOffline(new Models.WavenApiOfflineOp
                    {
                        Op        = "DELETE",
                        ContactId = contato.WavenApiId,
                        Ramal     = cfg.Ramal
                    });
                    Services.LogHelper.Info($"API_CONTACT_OFFLINE_QUEUE_SAVED | op=DELETE id={contato.WavenApiId}");
                }
                else
                {
                    Services.LogHelper.Info($"API_CONTACT_DELETED | id={contato.WavenApiId} nome={contato.Nome}");
                }
            }

            var contatos = ContatoStorageService.Carregar();
            contatos.RemoveAll(c => c.Nome == contato.Nome && c.Numero == contato.Numero && c.Observacao == contato.Observacao);
            ContatoStorageService.Salvar(contatos);
            // v2.4.4 — catalogado como NÃO PROTEGIDO (sem try/catch nenhum).
            Task.Run(() => Services.CompanyContactsService.MarcarExcluidoNoExport(contato.Numero))
                .FireAndForget("BtnExcluirContatoShell.MarcarExcluidoNoExport");
            AtualizarContatosShell();
        }

        private void TxtBuscaContatosShell_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (btnLimparBuscaContatos != null)
                btnLimparBuscaContatos.Visibility = !string.IsNullOrEmpty(txtBuscaContatosShell?.Text)
                    ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
            if (gridContatosShell == null) return;
            // Debounce: reinicia o timer a cada tecla — executa apenas após 300ms sem nova digitação
            _debounceContatos.Stop();
            _debounceContatos.Start();
        }

        private void BtnLimparBuscaContatos_Click(object sender, RoutedEventArgs e)
        {
            if (txtBuscaContatosShell != null) txtBuscaContatosShell.Text = string.Empty;
            txtBuscaContatosShell?.Focus();
        }

        // ── Favorites ────────────────────────────────────────────────────────────

        private async Task ImportarContatosEmpresaECarregarFavoritosAsync()
        {
            try
            {
                var (imp, atu, fav) = await Task.Run(() => Services.CompanyContactsService.ImportarSeExistir());
                if (imp > 0 || atu > 0)
                {
                    await Task.Run(() =>
                    {
                        var lista = ContatoStorageService.Carregar();
                        ContatoStorageService.Deduplicar(lista, salvarSeAlterou: true);
                    });
                    Dispatcher.Invoke(AtualizarContatosShell);
                }
            }
            catch { }
            await CarregarFavoritosAsync();
        }

        private async Task CarregarFavoritosAsync()
        {
            try
            {
                var lista = await Task.Run(() =>
                {
                    // Resolve/atualiza o nome exibido a partir do contato atual antes de exibir
                    // (cobre edição local e migra favoritos antigos sem ContactId).
                    var contatos = ContatoStorageService.Carregar();
                    Services.FavoritesStorageService.AtualizarNomesPorContatos(contatos);
                    // v2.6.4 — globais (ordem do administrador) + pessoais, sem repetir
                    return Services.FavoritesStorageService.CarregarParaExibir();
                });
                Dispatcher.Invoke(() =>
                {
                    _favoritos.Clear();
                    foreach (var f in lista) _favoritos.Add(f);
                    if (listFavoritos != null) listFavoritos.ItemsSource = _favoritos;
                    AtualizarVisibilidadeFavoritosVazio();
                    Services.LogHelper.Info($"FAVORITES_LOADED | count={_favoritos.Count}");
                    Services.LogHelper.Info($"FAVORITES_UI_REFRESHED | count={_favoritos.Count}");
                });
            }
            catch { }
        }

        // Disparado quando FavoritesStorageService persiste qualquer alteração
        // (edição de contato, sync periódico com a API, add/remove manual).
        private void OnFavoritosAlterados()
        {
            try { Dispatcher.BeginInvoke(new Action(() => { _ = CarregarFavoritosAsync(); })); }
            catch { }
        }

        private void AtualizarVisibilidadeFavoritosVazio()
        {
            if (txtFavoritosVazio == null) return;
            txtFavoritosVazio.Visibility = _favoritos.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private async void BtnLigarFavorito_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var numero = (sender as FrameworkElement)?.Tag?.ToString();
                if (string.IsNullOrWhiteSpace(numero)) return;
                var item = _favoritos.FirstOrDefault(f => f.Numero == numero);
                Services.LogHelper.Info($"FAVORITE_CALL_STARTED | nome={item?.Nome ?? "?"} numero={numero}");
                var numeroNorm = Services.PhoneNumberNormalizer.NormalizeForDial(numero);
                try
                {
                    MainTabs.SelectedIndex = 0;
                    AtualizarNavSelecionada();
                    txtNumero.Text = DialPlanService.RemoverDuplicacaoSequencial(numeroNorm);
                    txtNumero.CaretIndex = txtNumero.Text.Length;
                }
                catch { }
                await Dispatcher.Yield(DispatcherPriority.Background);
                await IniciarLigacaoAsync(numeroNorm);
            }
            catch { }
        }

        private void BtnRemoverFavorito_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var numero = (sender as FrameworkElement)?.Tag?.ToString();
                if (string.IsNullOrWhiteSpace(numero)) return;
                var item = _favoritos.FirstOrDefault(f => f.Numero == numero);
                if (item != null && item.Global)
                {
                    // v2.6.4 — global: só o administrador remove, e direto na API (vale para todos)
                    if (!Services.FavoritesStorageService.SouAdministrador())
                    {
                        MessageBox.Show(Services.FavoritesStorageService.MsgSomenteAdmin, "Waven VoIP", MessageBoxButton.OK, MessageBoxImage.Information);
                        return;
                    }
                    if (MessageBox.Show($"Remover \"{item.Nome}\" dos favoritos de TODOS os ramais?", "Favorito global",
                            MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                    AlterarFavoritoGlobal(item.ContactId, adicionar: false, item.Nome);
                    return;
                }
                if (item != null)
                {
                    _favoritos.Remove(item);
                    Services.FavoritesStorageService.Remover(numero, item.ContactId);
                    AtualizarVisibilidadeFavoritosVazio();

                    // Push para API (pessoal, sem alerta — favorito é ação individual)
                    EnviarFavoritoApiAsync(contactId: item.ContactId, numero: numero, adicionar: false);
                }
            }
            catch { }
        }

        private void BtnFavoritarContatoShell_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var contato = (sender as FrameworkElement)?.Tag as Models.Contato;
                if (contato == null) return;

                // v2.6.4 — administrador: favoritar/desfavoritar vale para TODOS (favorito global).
                if (Services.FavoritesStorageService.SouAdministrador() && !contato.EhRamalIssabel)
                {
                    var ehGlobal = Services.FavoritesStorageService.EhGlobal(contato.Numero, contato.WavenApiId);
                    var ehPessoal = Services.FavoritesStorageService.EhFavorito(contato.Numero);
                    if (ehPessoal && !ehGlobal)
                    {
                        // favorito pessoal antigo do administrador: continua sendo só dele
                        Services.FavoritesStorageService.Remover(contato.Numero, contato.WavenApiId);
                        EnviarFavoritoApiAsync(contato.WavenApiId, contato.Numero, adicionar: false);
                        AtualizarContatosShell();
                        _ = CarregarFavoritosAsync();
                        return;
                    }
                    if (string.IsNullOrWhiteSpace(contato.WavenApiId))
                    {
                        MessageBox.Show("Este contato ainda não está na Waven API. Aguarde a sincronização e tente de novo.",
                            "Favorito global", MessageBoxButton.OK, MessageBoxImage.Information);
                        return;
                    }
                    if (ehGlobal && MessageBox.Show($"Remover \"{contato.Nome}\" dos favoritos de TODOS os ramais?", "Favorito global",
                            MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                    AlterarFavoritoGlobal(contato.WavenApiId, adicionar: !ehGlobal, contato.Nome);
                    return;
                }

                // Demais ramais: global não é removido por aqui (só o administrador).
                if (contato.EhFavorito && !Services.FavoritesStorageService.EhFavorito(contato.Numero) &&
                    Services.FavoritesStorageService.EhGlobal(contato.Numero, contato.WavenApiId))
                {
                    MessageBox.Show("Este é um favorito global da empresa (definido pelo ramal administrador).",
                        "Waven VoIP", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                if (contato.EhFavorito)
                {
                    Services.FavoritesStorageService.Remover(contato.Numero, contato.WavenApiId);
                    EnviarFavoritoApiAsync(contato.WavenApiId, contato.Numero, adicionar: false);
                }
                else
                {
                    Services.FavoritesStorageService.Adicionar(new Models.FavoriteItem
                    {
                        Nome      = contato.Nome,
                        Numero    = contato.Numero,
                        Favorito  = true,
                        ContactId = contato.WavenApiId
                    });
                    EnviarFavoritoApiAsync(contato.WavenApiId, contato.Numero, adicionar: true);
                }

                AtualizarContatosShell();
                _ = CarregarFavoritosAsync();
            }
            catch { }
        }

        // ── v2.6.4 — Favoritos globais (somente administrador) ──────────────────

        private void AlterarFavoritoGlobal(string? contactId, bool adicionar, string nome)
        {
            if (string.IsNullOrWhiteSpace(contactId)) return;
            var ramal = SipConfig.CarregarSalva()?.Ramal ?? string.Empty;
            Task.Run(async () =>
            {
                var st = await Services.WavenApiService.AlterarFavoritoGlobalAsync(contactId, adicionar, ramal).ConfigureAwait(false);
                Services.LogHelper.Info($"FAVORITO_GLOBAL_{(adicionar ? "ADD" : "REMOVE")} | id={contactId} status={st}");
                await Dispatcher.InvokeAsync(() => ResultadoAlteracaoGlobal(st, adicionar ? $"\"{nome}\" adicionado" : $"\"{nome}\" removido"));
            }).FireAndForget("AlterarFavoritoGlobal");
        }

        private void ResultadoAlteracaoGlobal(int status, string descricao)
        {
            Services.WavenApiSyncService.SolicitarSyncImediato();
            if (status is >= 200 and < 300 || status == 404) return;
            var msg = status switch
            {
                0   => "Sem conexão com a Waven API. Os favoritos globais só mudam com a API online — nada foi alterado.",
                403 => "A Waven API recusou: este computador não tem a chave de administrador dos favoritos globais.",
                409 => "A lista de favoritos globais mudou em outro lugar. Ela foi atualizada; confira e tente de novo.",
                _   => $"A Waven API não aceitou a alteração (HTTP {status}). Nada foi alterado."
            };
            MessageBox.Show($"{descricao}: não concluído.\n\n{msg}", "Favorito global", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        private void BtnSubirFavorito_Click(object sender, RoutedEventArgs e) => MoverFavoritoGlobal(sender, -1);
        private void BtnDescerFavorito_Click(object sender, RoutedEventArgs e) => MoverFavoritoGlobal(sender, +1);

        private void MoverFavoritoGlobal(object sender, int delta)
        {
            try
            {
                if (!Services.FavoritesStorageService.SouAdministrador()) return;
                var numero = (sender as FrameworkElement)?.Tag?.ToString();
                var globais = Services.FavoritesStorageService.CarregarGlobais().ToList();
                var idx = globais.FindIndex(g => g.Numero == numero);
                var novo = idx + delta;
                if (idx < 0 || novo < 0 || novo >= globais.Count) return;
                (globais[idx], globais[novo]) = (globais[novo], globais[idx]);
                var ids = globais.Select(g => g.ContactId ?? "").ToList();
                if (ids.Any(string.IsNullOrWhiteSpace)) return;
                var ramal = SipConfig.CarregarSalva()?.Ramal ?? string.Empty;
                Task.Run(async () =>
                {
                    var st = await Services.WavenApiService.ReordenarFavoritosGlobaisAsync(ids, ramal).ConfigureAwait(false);
                    Services.LogHelper.Info($"FAVORITO_GLOBAL_REORDER | status={st} count={ids.Count}");
                    await Dispatcher.InvokeAsync(() => ResultadoAlteracaoGlobal(st, "Nova ordem"));
                }).FireAndForget("MoverFavoritoGlobal");
            }
            catch { }
        }

        private void EnviarFavoritoApiAsync(string? contactId, string numero, bool adicionar)
        {
            var cfg = SipConfig.CarregarSalva();
            if (cfg?.UsarWavenApi != true || string.IsNullOrWhiteSpace(cfg.WavenApiToken)) return;
            if (string.IsNullOrWhiteSpace(contactId)) return; // contato não sincronizado com API ainda

            var ramal = cfg.Ramal;
            // v2.4.4 — catalogado como NÃO PROTEGIDO (sem try/catch nenhum no corpo).
            Task.Run(async () =>
            {
                bool ok;
                if (adicionar)
                    ok = await Services.WavenApiService.AdicionarFavoritoAsync(contactId, ramal).ConfigureAwait(false);
                else
                    ok = await Services.WavenApiService.RemoverFavoritoAsync(contactId, ramal).ConfigureAwait(false);

                if (!ok)
                {
                    Services.WavenApiSyncService.EnfileirarOffline(new Models.WavenApiOfflineOp
                    {
                        Op        = adicionar ? "FAVORITE_ADD" : "FAVORITE_REMOVE",
                        ContactId = contactId,
                        Payload   = System.Text.Json.JsonSerializer.Serialize(
                            new { TipoFavorito = "usuario", CriadoPor = ramal }),
                        Ramal     = ramal
                    });
                    Services.LogHelper.Info($"API_CONTACT_OFFLINE_QUEUE_SAVED | op={(adicionar ? "FAVORITE_ADD" : "FAVORITE_REMOVE")} id={contactId}");
                }
                else
                {
                    Services.LogHelper.Info($"API_CONTACT_FAVORITE_UPDATED | id={contactId} ramal={ramal} favorito={adicionar}");
                }
            }).FireAndForget("EnviarFavoritoApiAsync");
        }

        private void BtnExportarContatosEmpresa_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var dlg = new Microsoft.Win32.SaveFileDialog
                {
                    Title = "Exportar contatos da empresa",
                    FileName = "company-contacts.json",
                    DefaultExt = ".json",
                    Filter = "JSON|*.json"
                };
                if (dlg.ShowDialog(this) != true) return;

                var contatos = ContatoStorageService.Carregar();
                var favoritos = Services.FavoritesStorageService.Carregar();
                Services.CompanyContactsService.Exportar(dlg.FileName, contatos, favoritos);

                var total = contatos.Count(c => !c.EhRamalIssabel && !c.FonteGoogle);
                MessageBox.Show(
                    $"Exportado com sucesso!\n\n{total} contatos exportados.\n\nArquivo salvo em:\n{dlg.FileName}\n\nPublique este arquivo em:\nservidor_hostinger/company-contacts.json\n(GitHub) para que outros ramais recebam automaticamente.",
                    "Exportar empresa", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Erro ao exportar: {ex.Message}", "Exportar empresa", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        // ── Company Config Sync ──────────────────────────────────────────────────

        private async Task SincronizarConfigEmpresaAsync(bool silencioso)
        {
            try
            {
                if (!silencioso)
                    Dispatcher.Invoke(() => { if (txtCompanyConfigStatus != null) txtCompanyConfigStatus.Text = "Sincronizando..."; });

                var (aplicou, status) = await Services.CompanyConfigService.SincronizarAsync();

                Dispatcher.Invoke(() =>
                {
                    AtualizarUiCompanyConfig();
                    if (txtCompanyConfigStatus != null)
                        txtCompanyConfigStatus.Text = status;

                    if (aplicou)
                    {
                        // Refresh WhatsApp fields in settings UI
                        var wpp = Services.WhatsAppConfigService.Carregar();
                        try { if (txtWhatsApiUrl != null) txtWhatsApiUrl.Text = wpp.ApiUrl; } catch { }
                        try { if (txtWhatsBearerToken != null) txtWhatsBearerToken.Password = wpp.BearerToken; } catch { }

                        // Refresh CDR fields in settings UI
                        var cfg = SipConfig.CarregarSalva() ?? new SipConfig();
                        try { CarregarPreferenciasNaTela(); } catch { }
                    }
                });
            }
            catch { }
        }

        private void BtnSincronizarConfigEmpresa_Click(object sender, RoutedEventArgs e)
        {
            _ = SincronizarConfigEmpresaAsync(silencioso: false);
        }

        private void AtualizarUiCompanyConfig()
        {
            try
            {
                var cfg = SipConfig.CarregarSalva();
                if (txtCompanyConfigVersion != null)
                    txtCompanyConfigVersion.Text = string.IsNullOrWhiteSpace(cfg?.CompanyConfigVersion) ? "—" : $"v{cfg.CompanyConfigVersion}";
                if (txtCompanyConfigLastSync != null)
                    txtCompanyConfigLastSync.Text = cfg?.CompanyConfigLastSync.HasValue == true
                        ? cfg.CompanyConfigLastSync.Value.ToString("dd/MM/yyyy HH:mm")
                        : "—";
            }
            catch { }
        }

        // ── Contacts remote sync ─────────────────────────────────────────────────

        private async Task SincronizarContatosRemotosAsync()
        {
            try
            {
                var (sinc, atu, _) = await Services.CompanyContactsService.SincronizarRemotoAsync();
                if (sinc > 0 || atu > 0)
                {
                    // Deduplicate after remote sync then refresh UI
                    await Task.Run(() =>
                    {
                        var lista = ContatoStorageService.Carregar();
                        ContatoStorageService.Deduplicar(lista, salvarSeAlterou: true);
                    });
                    Dispatcher.Invoke(AtualizarContatosShell);
                }
            }
            catch { }
        }

        private void AtualizarExportContatos()
        {
            _ = Task.Run(() =>
            {
                try
                {
                    var contatos  = ContatoStorageService.Carregar();
                    var favoritos = Services.FavoritesStorageService.Carregar();
                    Services.CompanyContactsService.AtualizarArquivoLocal(contatos, favoritos);
                }
                catch { }
            });
        }

        // ── Google Contacts ──────────────────────────────────────────────────────

        private async Task CarregarContatosGoogleCacheAsync()
        {
            try
            {
                if (!GoogleContactsService.EstaConectado()) { AtualizarStatusGoogle(); return; }
                var cache = await GoogleContactsService.CarregarCacheAsync();
                if (cache.Count > 0)
                {
                    // v2.5.0 — a importação (milhares de contatos, ~1 MB de arquivo) rodava na thread
                    // da interface: ~4 s de tela travada na abertura do app. Agora em segundo plano.
                    await Task.Run(() => ContatoStorageService.SincronizarContatosGoogle(cache));
                    Dispatcher.Invoke(AtualizarContatosShell);
                }
                Dispatcher.Invoke(AtualizarStatusGoogle);
            }
            catch { Dispatcher.Invoke(AtualizarStatusGoogle); }
        }

        private void AtualizarStatusGoogle()
        {
            try
            {
                var statusInt = IntegrationStatusService.ObterStatus(IntegracaoNome.Google);
                var conectado = GoogleContactsService.EstaConectado();

                System.Windows.Media.Color cor = statusInt switch
                {
                    IntegracaoStatus.Conectado    => System.Windows.Media.Color.FromRgb(34, 197, 94),
                    IntegracaoStatus.Reconectando => System.Windows.Media.Color.FromRgb(245, 158, 11),
                    IntegracaoStatus.Erro         => System.Windows.Media.Color.FromRgb(239, 68, 68),
                    _                             => System.Windows.Media.Color.FromRgb(148, 163, 184)
                };
                if (bolinhaGoogle != null)
                    bolinhaGoogle.Background = new System.Windows.Media.SolidColorBrush(cor);

                var cache = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "WavenVoIP", "google_contacts_cache.json");
                var total = 0;
                if (System.IO.File.Exists(cache))
                {
                    try
                    {
                        var json  = System.IO.File.ReadAllText(cache);
                        var lista = System.Text.Json.JsonSerializer.Deserialize<System.Collections.Generic.List<Models.Contato>>(json);
                        total = lista?.Count ?? 0;
                    }
                    catch { }
                }

                if (txtGoogleStatus != null)
                    txtGoogleStatus.Text = statusInt switch
                    {
                        IntegracaoStatus.Conectado    => $"Google: conectado • {total} contatos importados",
                        IntegracaoStatus.Reconectando => "Google: reconectando automaticamente…",
                        IntegracaoStatus.Erro         => "Google: ação necessária",
                        _                             => "Google: desconectado"
                    };

                if (btnConectarGoogle    != null) btnConectarGoogle.IsEnabled    = !conectado;
                if (btnSincronizarGoogle != null) btnSincronizarGoogle.IsEnabled = conectado;
                if (btnDesconectarGoogle != null) btnDesconectarGoogle.IsEnabled = conectado;
            }
            catch { }
        }

        private async void BtnConectarGoogle_Click(object sender, RoutedEventArgs e)
            => await BtnConectarGoogleAsync();

        private async void BtnSincronizarGoogle_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (btnSincronizarGoogle != null) btnSincronizarGoogle.IsEnabled = false;
                if (txtGoogleStatus != null) txtGoogleStatus.Text = "Google: sincronizando...";

                var (contatos, total) = await Task.Run(() =>
                    GoogleContactsService.SincronizarContatosAsync());

                var importados = await Task.Run(() => ContatoStorageService.SincronizarContatosGoogle(contatos));
                AtualizarContatosShell();
                AtualizarStatusGoogle();
                txtStatus.Text = $"Google sincronizado: {total} contatos, {importados} importados.";
            }
            catch (Exception ex)
            {
                AtualizarStatusGoogle();
                TratarErroSemTravamento(ex, $"Falha ao sincronizar Google:\n{ex.Message}");
            }
        }

        private async void BtnDesconectarGoogle_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await GoogleContactsService.LimparTokenAsync();
                // Remove Google contacts from local storage
                var todos = ContatoStorageService.Carregar();
                todos.RemoveAll(c => c.FonteGoogle);
                ContatoStorageService.Salvar(todos);
                AtualizarContatosShell();
                AtualizarStatusGoogle();
                txtStatus.Text = "Google desconectado. Contatos Google removidos.";
            }
            catch (Exception ex)
            {
                TratarErroSemTravamento(ex, $"Falha ao desconectar Google:\n{ex.Message}");
            }
        }

        private void TxtBuscaHistoricoShell_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (btnLimparBuscaHistorico != null)
                btnLimparBuscaHistorico.Visibility = !string.IsNullOrEmpty(txtBuscaHistoricoShell?.Text)
                    ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
            if (gridHistoricoShell == null) return;
            _debounceHistorico.Stop();
            _debounceHistorico.Start();
        }

        private void BtnLimparBuscaHistorico_Click(object sender, RoutedEventArgs e)
        {
            if (txtBuscaHistoricoShell != null) txtBuscaHistoricoShell.Text = string.Empty;
            txtBuscaHistoricoShell?.Focus();
        }

        private void CmbFiltroCanalHistorico_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_sincronizandoFiltroNaoAtendidas) return;
            if (gridHistoricoShell != null) AtualizarHistoricoShell();
        }

        // v2.5.0 — voltar ao Histórico pela aba mostra sempre todas as ligações: limpa busca, tipo,
        // canal e a área "Não atendidas". Só a tela muda; registros, pendências e as não atendidas
        // já visualizadas ficam como estão. Quem chama atualiza a lista uma vez em seguida.
        private void LimparFiltrosHistorico()
        {
            _sincronizandoFiltroNaoAtendidas = true;
            try
            {
                if (txtBuscaHistoricoShell != null) txtBuscaHistoricoShell.Text = string.Empty;
                if (cmbFiltroTipoHistorico != null) cmbFiltroTipoHistorico.SelectedIndex = 0;
                if (cmbFiltroCanalHistorico != null) cmbFiltroCanalHistorico.SelectedIndex = 0;
                if (btnFiltroNaoAtendidas != null) btnFiltroNaoAtendidas.IsChecked = false;
                if (rbNaTodas != null) rbNaTodas.IsChecked = true;
            }
            finally { _sincronizandoFiltroNaoAtendidas = false; }
            _debounceHistorico.Stop();
        }

        // ── CDR / Histórico Issabel ───────────────────────────────────────────────

        private void ConfigurarSincronizacaoCdr()
        {
            try
            {
                var config = SipConfig.CarregarSalva() ?? new SipConfig();
                _cdrSyncTimer.Stop();
                _cdrSyncTimer.Tick -= CdrSyncTimer_Tick;

                var seconds = config.HistoricoSyncIntervalSeconds;
                // Migration: old configs stored minutes — apply only when new field wasn't set yet
                if (seconds <= 0 && config.HistoricoSyncIntervalMinutes > 0)
                    seconds = config.HistoricoSyncIntervalMinutes * 60;
                // 0 = Manual — do not start timer automatically

                if (config.CdrAtivo && seconds > 0)
                {
                    _cdrSyncTimer.Interval = TimeSpan.FromSeconds(seconds);
                    _cdrSyncTimer.Tick += CdrSyncTimer_Tick;
                    _cdrSyncTimer.Start();
                    RegistrarUiDiagnostico($"CDR_TIMER_INTERVAL_SET seconds={seconds}");
                    var label = seconds < 60 ? $"{seconds}s" : $"{seconds / 60}m";
                    if (txtStatusCdrConfig != null)
                        txtStatusCdrConfig.Text = $"Atualização CDR: a cada {label}";
                }
                else if (config.CdrAtivo && txtStatusCdrConfig != null)
                {
                    txtStatusCdrConfig.Text = "Atualização CDR: manual";
                }
            }
            catch { }
        }

        private void CdrSyncTimer_Tick(object? sender, EventArgs e)
        {
            _ = ExecutarSyncCdrAsync(silencioso: true);
        }

        private async Task ExecutarSyncCdrAsync(bool silencioso, int? diasOverride = null)
        {
            // Evita sobrepor sincronizações (ex.: timer rápido da tela de Histórico disparando
            // antes da sincronização anterior terminar) — não trava a UI, só ignora a chamada extra.
            if (_cdrSyncEmAndamento)
            {
                if (!silencioso) RegistrarUiDiagnostico("CDR_SYNC_SKIPPED_BUSY");
                return;
            }
            // v2.5.0 — desempenho: dois timers automáticos se somavam (um ciclo a cada ~1,5 s).
            // Ciclos automáticos agora respeitam um intervalo mínimo — maior durante uma ligação,
            // quando o histórico só muda ao desligar (e aí os ciclos pós-chamada cuidam disso).
            if (silencioso && diasOverride == null)
            {
                var minimo = _sipService.IsInCall ? TimeSpan.FromSeconds(10) : TimeSpan.FromSeconds(2.8);
                if (DateTime.UtcNow - _ultimoSyncCdrAutomatico < minimo) return;
                _ultimoSyncCdrAutomatico = DateTime.UtcNow;
            }
            _cdrSyncEmAndamento = true;
            if (!silencioso) RegistrarUiDiagnostico("CDR_SYNC_START");
            try
            {
                var config = SipConfig.CarregarSalva() ?? new SipConfig();
                var usandoApi = config.UsarWavenApi &&
                                !string.IsNullOrWhiteSpace(config.WavenApiUrl) &&
                                !string.IsNullOrWhiteSpace(config.WavenApiToken);

                if (!config.CdrAtivo)
                {
                    if (!silencioso)
                        MessageBox.Show(
                            usandoApi
                                ? "Ative o CDR nas Configurações para buscar o histórico via API."
                                : "CDR não configurado. Preencha Host, Usuário e Senha nas Configurações → CDR.",
                            "Waven VoIP");
                    return;
                }

                // Conexão direta exige host e usuário; modo API não precisa dessas credenciais
                if (!usandoApi && (string.IsNullOrWhiteSpace(config.CdrHost) || string.IsNullOrWhiteSpace(config.CdrUsuario)))
                {
                    if (!silencioso)
                        MessageBox.Show("CDR não configurado. Preencha Host, Usuário e Senha nas Configurações → CDR.", "Waven VoIP");
                    return;
                }

                // Sync manual (não silencioso = botão "Atualizar CDR"/reconexão) sempre baixa a
                // janela inteira; os ciclos automáticos usam o incremental.
                var itens = await Task.Run(() => IssabelCdrService.SincronizarAsync(
                    config, diasOverride ?? config.HistoricoRetencaoDias, forcarCompleto: !silencioso));
                // linhas de CDR idênticas às do ciclo anterior: nada a mesclar nem a redesenhar
                if (silencioso && IssabelCdrService.UltimoSyncSemMudanca)
                {
                    IntegrationStatusService.Atualizar(IntegracaoNome.Cdr, IntegracaoStatus.Conectado);
                    return;
                }

                // v2.5.0 — travamentos: mescla, limpeza e releitura do histórico rodavam na thread da
                // interface a cada ciclo automático (2–3 s), inclusive durante chamadas. Agora tudo
                // isso roda em segundo plano e a interface só é redesenhada quando algo mudou.
                var (novos, itensAtualizados, assinaturaCdr) = await Task.Run(async () =>
                {
                    var n = HistoricoStorageService.MesclarCdr(itens);
                    HistoricoStorageService.RemoverEventosTecnicos(IssabelCdrService.UltimosEventosTecnicos);
                    // Aplica a MESMA limpeza local (unificação/deduplicação/supressão de Perdida) em
                    // todo refresh, manual ou automático, sem validar URLs de gravação (sem HTTP).
                    await IssabelCdrService.ReprocessarHistoricoCdrLocalAsync(false);
                    // Recarrega o estado local já unificado.
                    var at = HistoricoStorageService.CarregarComRetencao(config.HistoricoRetencaoDias);
                    var h = new HashCode();
                    foreach (var i in at)
                    {
                        h.Add(i.Id); h.Add((int)i.Tipo); h.Add(i.Duracao); h.Add(i.Nome);
                        h.Add(i.GravacaoUrl); h.Add(i.RamalAtendeu); h.Add(i.DataHora);
                    }
                    return (n, at, h.ToHashCode());
                });
                var gravacoes = itens.Count(i => !string.IsNullOrWhiteSpace(i.GravacaoUrl));
                if (novos > 0 || !silencioso)
                    RegistrarUiDiagnostico($"CDR_SYNC_DONE chamadas={itens.Count} novas={novos} gravacoes={gravacoes}");

                // Ciclo automático sem nenhuma mudança: não refaz grade, badges nem dashboard
                // (no máximo a cada 10 s, por causa das regras que dependem do relógio).
                var semMudanca = silencioso && assinaturaCdr == _assinaturaHistoricoCdr
                                 && DateTime.UtcNow - _ultimoRefreshUiCdr < TimeSpan.FromSeconds(10);
                if (semMudanca)
                {
                    IntegrationStatusService.Atualizar(IntegracaoNome.Cdr, IntegracaoStatus.Conectado);
                    return;
                }
                _assinaturaHistoricoCdr = assinaturaCdr;
                _ultimoRefreshUiCdr = DateTime.UtcNow;

                Dispatcher.Invoke(() =>
                {
                    AtualizarHistoricoShell();
                    if (txtStatusHistorico != null)
                        txtStatusHistorico.Text = $"CDR atualizado • {itens.Count} chamadas • {novos} novas • {gravacoes} gravações";
                    if (txtStatusCdrConfig != null)
                        txtStatusCdrConfig.Text = $"Sincronizado • {itens.Count} chamadas • {novos} novas • {gravacoes} gravações";
                    // Roda sempre (não só quando novos>0): a limpeza acima pode ter removido
                    // duplicatas mesmo sem nenhum item novo, e o badge precisa recalcular também.
                    DetectarChamadasPerdidasNovas(itensAtualizados);
                    AtualizarPendentesFilaAposSync(itensAtualizados);
                    dashboardControl?.AtualizarDados();
                });

                IntegrationStatusService.Atualizar(IntegracaoNome.Cdr, IntegracaoStatus.Conectado);
                if (!silencioso)
                    Dispatcher.Invoke(() => txtStatus.Text = $"CDR sincronizado: {itens.Count} chamadas, {novos} novas, {gravacoes} gravações.");
            }
            catch (Exception ex)
            {
                var falha = IntegrationFailureClassifier.Classificar(ex);
                RegistrarUiDiagnostico($"CDR_SYNC_FAIL falha={falha} erro={ex.Message}");
                Services.LogHelper.Info($"[CDR_DISCONNECTED] falha={falha} {ex.Message}");

                if (falha == FalhaTipo.Temporaria)
                {
                    Services.LogHelper.Info($"[INTEGRATION_TEMPORARY_FAILURE] Cdr — {ex.Message}");
                    IntegrationStatusService.Atualizar(IntegracaoNome.Cdr, IntegracaoStatus.Reconectando);
                    if (!silencioso)
                        Dispatcher.Invoke(() => MessageBox.Show("Falha temporária ao conectar CDR:\n\n" + ex.Message +
                            "\n\nO sistema tentará reconectar automaticamente.",
                            "Waven VoIP - CDR", MessageBoxButton.OK, MessageBoxImage.Warning));
                    else
                    {
                        Dispatcher.Invoke(() =>
                        {
                            if (txtStatusHistorico != null) txtStatusHistorico.Text = "CDR: reconectando…";
                            if (txtStatusCdrConfig  != null) txtStatusCdrConfig.Text  = "CDR: reconectando automaticamente…";
                            Services.LogHelper.Info($"[INTEGRATION_MODAL_SUPPRESSED_TEMPORARY] Cdr");
                            IntegrationAutoReconnectService.AgendarReconexao(IntegracaoNome.Cdr);
                        });
                    }
                }
                else
                {
                    Services.LogHelper.Info($"[INTEGRATION_ACTION_REQUIRED] Cdr — {ex.Message}");
                    Services.LogHelper.Info($"[INTEGRATION_MODAL_SHOWN_AUTH_FAILURE] Cdr");
                    IntegrationStatusService.Atualizar(IntegracaoNome.Cdr, IntegracaoStatus.Erro);
                    if (!silencioso)
                        Dispatcher.Invoke(() => MessageBox.Show("Falha de autenticação CDR:\n\n" + ex.Message +
                            "\n\nVerifique usuário e senha MySQL.",
                            "Waven VoIP - CDR", MessageBoxButton.OK, MessageBoxImage.Warning));
                    else
                    {
                        Dispatcher.Invoke(() =>
                        {
                            if (txtStatusHistorico != null) txtStatusHistorico.Text = "CDR: ação necessária";
                            if (txtStatusCdrConfig  != null) txtStatusCdrConfig.Text  = "CDR: ação necessária";
                            MostrarModalIntegracao(IntegracaoNome.Cdr, "CDR — Histórico MySQL",
                                "Ação necessária: verifique usuário, senha ou banco de dados MySQL.",
                                onReconectar: null);
                        });
                    }
                }
            }
            finally
            {
                _cdrSyncEmAndamento = false;
            }
        }

        private async void BtnAtualizarHistoricoCdr_Click(object sender, RoutedEventArgs e)
        {
            if (btnAtualizarHistoricoCdr != null) btnAtualizarHistoricoCdr.IsEnabled = false;
            if (txtBtnHistoricoLabel != null) txtBtnHistoricoLabel.Text = "Sincronizando...";
            if (txtStatusHistorico != null) txtStatusHistorico.Text = string.Empty;
            try
            {
                // Reprocess local history first (fixes concatenated numbers, validates URLs)
                await ExecutarReprocessarAsync(silencioso: true, validarUrls: true);
                await ExecutarSyncCdrAsync(silencioso: false);
            }
            finally
            {
                if (txtBtnHistoricoLabel != null) txtBtnHistoricoLabel.Text = "Atualizar CDR";
                if (btnAtualizarHistoricoCdr != null) btnAtualizarHistoricoCdr.IsEnabled = true;
            }
        }

        private async void BtnReprocessarHistorico_Click(object sender, RoutedEventArgs e)
        {
            if (btnReprocessarHistorico != null) btnReprocessarHistorico.IsEnabled = false;
            if (txtBtnReprocessarLabel != null) txtBtnReprocessarLabel.Text = "Processando...";
            if (txtStatusHistorico != null) txtStatusHistorico.Text = string.Empty;
            try { await ExecutarReprocessarAsync(silencioso: false); }
            finally
            {
                if (txtBtnReprocessarLabel != null) txtBtnReprocessarLabel.Text = "Reprocessar";
                if (btnReprocessarHistorico != null) btnReprocessarHistorico.IsEnabled = true;
            }
        }

        private async Task ExecutarReprocessarAsync(bool silencioso, bool validarUrls = true)
        {
            // v2.3.6 — "Reprocessar" e a sincronização de CDR (timer automático/botão "Atualizar
            // CDR") escrevem no MESMO historico.json. Sem esta trava, um clique manual em
            // "Reprocessar" durante um ciclo automático do timer (a cada poucos segundos) podia
            // rodar as duas operações ao mesmo tempo — cada uma lendo/escrevendo o arquivo por
            // conta própria (o lock em HistoricoStorageService.Salvar só protege a escrita em si,
            // não o ciclo leitura→processamento→escrita inteiro). Reaproveita a MESMA trava do
            // sync de CDR — nunca roda simultaneamente com ele.
            if (_cdrSyncEmAndamento)
            {
                RegistrarUiDiagnostico("REPROCESS_CDR_SKIPPED_BUSY");
                if (!silencioso && txtStatusHistorico != null)
                    txtStatusHistorico.Text = "Aguarde a sincronização atual terminar...";
                return;
            }
            _cdrSyncEmAndamento = true;
            try
            {
                RegistrarUiDiagnostico("REPROCESS_CDR_START");
                var (total, corrigidos, urlsRemovidas) = await Task.Run(
                    () => IssabelCdrService.ReprocessarHistoricoCdrLocalAsync(validarUrls));
                RegistrarUiDiagnostico($"REPROCESS_CDR_DONE total={total} corrigidos={corrigidos} urls404={urlsRemovidas}");

                Dispatcher.Invoke(() =>
                {
                    AtualizarHistoricoShell();
                    if (!silencioso && txtStatusHistorico != null)
                        txtStatusHistorico.Text =
                            $"Reprocessado: {total} registros • {corrigidos} números corrigidos • {urlsRemovidas} URLs 404 removidas";
                    else if (silencioso && (corrigidos > 0 || urlsRemovidas > 0) && txtStatusHistorico != null)
                        txtStatusHistorico.Text =
                            $"Auto-reprocessamento: {corrigidos} números corrigidos, {urlsRemovidas} URLs removidas";
                    dashboardControl?.AtualizarDados();
                });
            }
            catch (Exception ex)
            {
                RegistrarUiDiagnostico($"REPROCESS_CDR_FAIL erro={ex.Message}");
                if (!silencioso)
                    Dispatcher.Invoke(() => MessageBox.Show(
                        "Falha ao reprocessar histórico:\n\n" + ex.Message,
                        "Waven VoIP", MessageBoxButton.OK, MessageBoxImage.Warning));
            }
            finally
            {
                _cdrSyncEmAndamento = false;
            }
        }

        private async void BtnTestarConexaoCdr_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var config = SipConfig.CarregarSalva() ?? new SipConfig();

                if (config.UsarWavenApi && !string.IsNullOrWhiteSpace(config.WavenApiUrl) && !string.IsNullOrWhiteSpace(config.WavenApiToken))
                {
                    if (txtStatusCdrConfig != null) txtStatusCdrConfig.Text = "Testando CDR via API...";
                    RegistrarUiDiagnostico("CDR_TEST_VIA_API");
                    var (ok, msg) = await Services.WavenApiService.TestarCdrAsync();
                    if (txtStatusCdrConfig != null) txtStatusCdrConfig.Text = ok ? "CDR via API OK" : $"Falha: {msg}";
                    txtStatus.Text = ok ? $"CDR via API: {msg}" : $"Falha CDR API: {msg}";
                    if (!ok)
                        MessageBox.Show($"Falha ao testar CDR via Waven API:\n\n{msg}", "Waven VoIP - CDR", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                if (txtStatusCdrConfig != null) txtStatusCdrConfig.Text = "Testando...";
                var configCdr = MontarConfigCdrAtual();
                await Task.Run(() => IssabelCdrService.TestarConexaoAsync(configCdr));
                if (txtStatusCdrConfig != null) txtStatusCdrConfig.Text = "Conexão OK";
                txtStatus.Text = "Conexão CDR estabelecida com sucesso.";
                RegistrarUiDiagnostico("CDR_CONNECTION_OK");
            }
            catch (Exception ex)
            {
                if (txtStatusCdrConfig != null) txtStatusCdrConfig.Text = "Falha";
                RegistrarUiDiagnostico($"CDR_CONNECTION_FAIL erro={ex.Message}");
                MessageBox.Show("Falha ao conectar ao CDR:\n\n" + ex.Message +
                    "\n\nVerifique host, porta, banco, usuário e senha.", "Waven VoIP - CDR", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private async void BtnSincronizarCdrAgora_Click(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            object? originalContent = null;
            if (btn != null) { originalContent = btn.Content; btn.IsEnabled = false; btn.Content = "Sincronizando..."; }
            if (txtStatusCdrConfig != null) txtStatusCdrConfig.Text = "Sincronizando...";
            try { await ExecutarSyncCdrAsync(silencioso: false); }
            finally { if (btn != null) { btn.IsEnabled = true; btn.Content = originalContent; } }
        }

        private static readonly System.Net.Http.HttpClient _recordingHttpClient = new() { Timeout = TimeSpan.FromSeconds(60) };

        // Resolves final playback URL: uses stored GravacaoUrl or rebuilds from recording filename + config + date
        private string ResolverUrlGravacaoParaPlay(Models.HistoricoLigacaoItem item)
        {
            if (!string.IsNullOrWhiteSpace(item.GravacaoUrl))
                return item.GravacaoUrl;

            if (string.IsNullOrWhiteSpace(item.GravacaoArquivo))
                return string.Empty;

            var config = SipConfig.CarregarSalva() ?? new SipConfig();
            if (config.GravacaoTipoAcesso == "URL" && !string.IsNullOrWhiteSpace(config.GravacaoUrlBase))
            {
                var base_ = config.GravacaoUrlBase.TrimEnd('/');
                var datePath = $"{item.DataHora:yyyy}/{item.DataHora:MM}/{item.DataHora:dd}";
                var url = (item.GravacaoArquivo.Contains('/') || item.GravacaoArquivo.Contains('\\'))
                    ? $"{base_}/{item.GravacaoArquivo.Replace('\\', '/')}"
                    : $"{base_}/{datePath}/{item.GravacaoArquivo}";
                RegistrarUiDiagnostico($"RECORDING_URL_RESOLVED url={url}");
                return url;
            }

            if (config.GravacaoTipoAcesso == "Local" && !string.IsNullOrWhiteSpace(config.GravacaoCaminhoLocal))
                return Path.Combine(config.GravacaoCaminhoLocal, item.GravacaoArquivo);

            return string.Empty;
        }

        private async Task<string> BaixarParaCacheAsync(string url, Button? btn)
        {
            var cacheDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WavenVoIP", "cache", "recordings");
            Directory.CreateDirectory(cacheDir);

            var urlSemQuery = url.Split('?')[0];
            var fileName = Path.GetFileName(urlSemQuery);
            if (string.IsNullOrWhiteSpace(fileName)) fileName = "gravacao.wav";
            var cacheFile = Path.Combine(cacheDir, fileName);

            if (File.Exists(cacheFile))
            {
                RegistrarUiDiagnostico($"RECORDING_CACHE_HIT local={cacheFile}");
                return cacheFile;
            }

            RegistrarUiDiagnostico($"RECORDING_DOWNLOAD_STARTED url={url}");
            if (btn != null) { btn.IsEnabled = false; btn.ToolTip = "Baixando..."; }
            var (urlDownload, negado, motivo) = await ResolverLinkSeguroGravacaoAsync(url);
            if (negado) throw new UnauthorizedAccessException(motivo);
            var data = await _recordingHttpClient.GetByteArrayAsync(urlDownload);
            File.WriteAllBytes(cacheFile, data);
            RegistrarUiDiagnostico($"RECORDING_DOWNLOAD_DONE local={cacheFile} bytes={data.Length}");
            return cacheFile;
        }

        // v2.5.3 — gravação pela Waven API com link temporário assinado (o PABX deixa de servir
        // /gravacoes para fora quando todos os PCs estiverem nesta versão). Enquanto a API ainda não
        // tem a função, cai no endereço direto de antes; depois que ela respondeu uma vez
        // (GravacaoSomenteViaApi), nunca mais usa o endereço público.
        private async Task<(string url, bool negado, string motivo)> ResolverLinkSeguroGravacaoAsync(string alvo)
        {
            if (!ExtrairArquivoEDataDaUrlGravacao(alvo, out var arquivo, out var dia)) return (alvo, false, "");
            var config = SipConfig.CarregarSalva() ?? new SipConfig();
            var ramal = (string.IsNullOrWhiteSpace(config.Ramal) ? config.Login : config.Ramal)?.Trim() ?? "";

            var (status, url, erro) = (0, "", "Waven API desativada nas configurações");
            if (config.UsarWavenApi && ramal.Length > 0)
                (status, url, erro) = await WavenApiService.GetLinkGravacaoAsync(arquivo, dia, ramal);

            var decisao = DecidirLinkGravacao(status, erro, config.GravacaoSomenteViaApi);
            if (decisao.marcarSomenteApi && !config.GravacaoSomenteViaApi)
            {
                try { config.GravacaoSomenteViaApi = true; config.Salvar(); RegistrarUiDiagnostico("RECORDING_LINK_API_ATIVA (endereco publico desativado)"); }
                catch (Exception ex) { RegistrarUiDiagnostico($"RECORDING_LINK_FLAG_SAVE_FAIL {ex.Message}"); }
            }
            switch (decisao.acao)
            {
                case AcaoLinkGravacao.UsarLink:
                    RegistrarUiDiagnostico($"RECORDING_LINK_OK arquivo={arquivo}");
                    return (url, false, "");
                case AcaoLinkGravacao.UsarEnderecoAntigo:
                    RegistrarUiDiagnostico($"RECORDING_LINK_FALLBACK arquivo={arquivo} status={status} erro={erro}");
                    return (alvo, false, "");
                default:
                    RegistrarUiDiagnostico($"RECORDING_LINK_BLOCKED arquivo={arquivo} status={status} erro={erro}");
                    return ("", true, decisao.mensagem);
            }
        }

        internal enum AcaoLinkGravacao { UsarLink, UsarEnderecoAntigo, Recusar }

        // Regra pura (testada no V250Tests). A API nova responde 404 "Gravacao nao encontrada" para
        // arquivo ausente; a API antiga responde 404 "Recurso nao encontrado" (rota inexistente).
        internal static (AcaoLinkGravacao acao, bool marcarSomenteApi, string mensagem) DecidirLinkGravacao(int status, string erro, bool somenteViaApi)
        {
            erro ??= "";
            var apiNovaRespondeu = status == 200 || status == 403 || status == 410 ||
                                   (status == 404 && erro.StartsWith("Gravacao nao encontrada", StringComparison.OrdinalIgnoreCase));
            if (status == 200) return (AcaoLinkGravacao.UsarLink, true, "");
            if (status == 403)
                return (AcaoLinkGravacao.Recusar, true, string.IsNullOrWhiteSpace(erro) ? "Seu ramal não tem permissão para esta gravação." : erro);
            if (apiNovaRespondeu)
                return (AcaoLinkGravacao.Recusar, true, "Gravação não encontrada no PABX.");
            if (somenteViaApi)
                return (AcaoLinkGravacao.Recusar, false, "Não foi possível obter a gravação pela Waven API agora. Tente novamente em instantes.");
            return (AcaoLinkGravacao.UsarEnderecoAntigo, false, "");
        }

        // ".../AAAA/MM/DD/arquivo.wav" → arquivo + dia; só o nome quando a URL não tem a pasta do dia.
        internal static bool ExtrairArquivoEDataDaUrlGravacao(string url, out string arquivo, out DateTime? dia)
        {
            arquivo = ""; dia = null;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) return false;
            var seg = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
            if (seg.Length == 0) return false;
            arquivo = seg[^1];
            if (arquivo.Length == 0 || !arquivo.Contains('.')) return false;
            if (seg.Length >= 4 &&
                DateTime.TryParseExact($"{seg[^4]}-{seg[^3]}-{seg[^2]}", "yyyy-MM-dd",
                    System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d))
                dia = d;
            return true;
        }

        private async void BtnOuvirGravacao_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is FrameworkElement fe && fe.Tag is Models.HistoricoLigacaoItem item)) return;

            var alvo = ResolverUrlGravacaoParaPlay(item);
            if (string.IsNullOrWhiteSpace(alvo)) return;

            var btn = sender as Button;

            // v2.5.0 — ligação com mais de um arquivo de gravação (um atendente foi removido da
            // conferência e a gravação continuou em outro arquivo): o botão oferece as partes.
            try
            {
                if (btn != null && !string.IsNullOrWhiteSpace(item.LinkedId))
                {
                    var partes = await WavenApiService.GetPartesGravacaoAsync(item.LinkedId, item.DataHora);
                    if (partes.Count > 0)
                    {
                        RegistrarUiDiagnostico($"RECORDING_PARTS linkedid={item.LinkedId} partes={partes.Count + 1}");
                        var menu = new ContextMenu { PlacementTarget = btn, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
                        var p1 = new MenuItem { Header = "Parte 1 — início da ligação" };
                        p1.Click += async (_, _) => await AbrirGravacaoAsync(alvo, btn);
                        menu.Items.Add(p1);
                        for (int i = 0; i < partes.Count; i++)
                        {
                            var (arquivo, data) = partes[i];
                            var urlParte = UrlDaParteDaGravacao(alvo, arquivo, item.DataHora, data);
                            var mi = new MenuItem { Header = $"Parte {i + 2} — depois de remover o atendente" };
                            mi.Click += async (_, _) => await AbrirGravacaoAsync(urlParte, btn);
                            menu.Items.Add(mi);
                        }
                        menu.IsOpen = true;
                        return;
                    }
                }
            }
            catch { }

            await AbrirGravacaoAsync(alvo, btn);
        }

        // Mesmo endereço da gravação principal, trocando o arquivo (e a pasta do dia, se a parte
        // começou no dia seguinte).
        internal static string UrlDaParteDaGravacao(string alvoPrincipal, string arquivoParte, DateTime diaPrincipal, string dataParte)
        {
            var sep = alvoPrincipal.Contains('/') ? '/' : System.IO.Path.DirectorySeparatorChar;
            var i = alvoPrincipal.LastIndexOf(sep);
            var pasta = i >= 0 ? alvoPrincipal.Substring(0, i) : string.Empty;
            if (DateTime.TryParse(dataParte, out var dp) && dp.Date != diaPrincipal.Date)
            {
                var de = $"{diaPrincipal:yyyy}{sep}{diaPrincipal:MM}{sep}{diaPrincipal:dd}";
                var para = $"{dp:yyyy}{sep}{dp:MM}{sep}{dp:dd}";
                if (pasta.EndsWith(de, StringComparison.Ordinal)) pasta = pasta.Substring(0, pasta.Length - de.Length) + para;
            }
            return pasta.Length > 0 ? pasta + sep + arquivoParte : arquivoParte;
        }

        private async Task AbrirGravacaoAsync(string alvo, Button? btn)
        {
            RegistrarUiDiagnostico($"RECORDING_PLAY_STARTED arquivo={Path.GetFileName(alvo)}");
            try
            {
                string localFile;
                if (alvo.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    alvo.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    localFile = await BaixarParaCacheAsync(alvo, btn);
                }
                else
                {
                    localFile = alvo;
                }

                if (!File.Exists(localFile))
                {
                    MessageBox.Show($"Arquivo não encontrado:\n{localFile}", "Waven VoIP",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                var player = new AudioPlayerWindow(localFile) { Owner = this };
                player.Show();
            }
            catch (Exception ex)
            {
                TratarErroSemTravamento(ex, $"Não foi possível abrir a gravação:\n{Path.GetFileName(alvo)}\n\n{ex.Message}");
            }
            finally
            {
                if (btn != null) { btn.IsEnabled = true; btn.ToolTip = "Ouvir gravação"; }
            }
        }

        private async void BtnBaixarGravacao_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is FrameworkElement fe && fe.Tag is Models.HistoricoLigacaoItem item)) return;

            await BaixarGravacaoNoNavegadorAsync(item);
        }

        // Botão Baixar e item "Baixar gravação" do menu do Histórico: sempre pelo link seguro.
        private async Task BaixarGravacaoNoNavegadorAsync(Models.HistoricoLigacaoItem item)
        {
            var alvo = ResolverUrlGravacaoParaPlay(item);
            if (string.IsNullOrWhiteSpace(alvo)) return;

            RegistrarUiDiagnostico($"RECORDING_DOWNLOAD_STARTED arquivo={Path.GetFileName(alvo)}");
            try
            {
                var (url, negado, motivo) = await ResolverLinkSeguroGravacaoAsync(alvo);
                if (negado)
                {
                    MessageBox.Show(motivo, "Waven VoIP", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                alvo = url;
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(alvo) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                TratarErroSemTravamento(ex, $"Não foi possível abrir para download:\n{ex.Message}");
            }
        }

        private void BtnTestarAcessoGravacao_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var config = MontarConfigCdrAtual();
                var base_ = config.GravacaoUrlBase?.Trim();
                if (string.IsNullOrWhiteSpace(base_))
                {
                    MessageBox.Show("Configure a URL base ou caminho das gravações.", "Waven VoIP");
                    return;
                }
                if (config.GravacaoTipoAcesso == "Local")
                {
                    if (Directory.Exists(base_))
                        MessageBox.Show($"Pasta acessível:\n{base_}", "Waven VoIP");
                    else
                        MessageBox.Show($"Pasta não encontrada:\n{base_}", "Waven VoIP", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                else
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(base_) { UseShellExecute = true });
                }
            }
            catch (Exception ex)
            {
                TratarErroSemTravamento(ex, "Falha ao testar acesso às gravações.");
            }
        }

        private SipConfig MontarConfigCdrAtual()
        {
            var config = SipConfig.CarregarSalva() ?? new SipConfig();
            try
            {
                config.CdrAtivo = chkCdrAtivo?.IsChecked == true;
                config.CdrHost = string.IsNullOrWhiteSpace(txtCdrHost?.Text) ? config.ServerIp : txtCdrHost.Text.Trim();
                if (int.TryParse(txtCdrPorta?.Text?.Trim(), out var p) && p > 0) config.CdrPorta = p;
                config.CdrBanco = string.IsNullOrWhiteSpace(txtCdrBanco?.Text) ? "asteriskcdrdb" : txtCdrBanco.Text.Trim();
                config.CdrTabela = string.IsNullOrWhiteSpace(txtCdrTabela?.Text) ? "cdr" : txtCdrTabela.Text.Trim();
                config.CdrUsuario = txtCdrUsuario?.Text?.Trim() ?? string.Empty;
                config.CdrSenha = txtCdrSenha?.Password?.Trim() ?? string.Empty;

                var modoItem = cmbHistoricoModo?.SelectedItem as ComboBoxItem;
                config.HistoricoModoExibicao = modoItem?.Tag as string ?? "MeuRamal";

                var syncItem = cmbHistoricoSyncInterval?.SelectedItem as ComboBoxItem;
                if (syncItem?.Tag is string st && int.TryParse(st, out var sm)) config.HistoricoSyncIntervalSeconds = sm;

                config.GravacaoAtiva = chkGravacaoAtiva?.IsChecked == true;
                var tipoGrav = cmbGravacaoTipo?.SelectedItem as ComboBoxItem;
                config.GravacaoTipoAcesso = tipoGrav?.Tag as string ?? "URL";
                config.GravacaoUrlBase = txtGravacaoUrlBase?.Text?.Trim() ?? string.Empty;
                config.GravacaoCaminhoLocal = config.GravacaoTipoAcesso == "Local" ? config.GravacaoUrlBase : string.Empty;
            }
            catch { }
            return config;
        }

        private async void BtnLigarHistoricoShell_Click(object sender, RoutedEventArgs e)
        {
            // v2.3.6 — investigação de "o botão Ligar às vezes não responde": todo o corpo agora
            // fica dentro de um try/catch que LOGA (stack trace completo), nunca engole em
            // silêncio. O "if" abaixo tinha um caminho silencioso real — se fe.Tag não fosse um
            // HistoricoLigacaoItem por qualquer motivo, o clique simplesmente não fazia nada, sem
            // nenhum rastro. Agora isso vira um log explícito em vez de nada acontecer.
            try
            {
                if (!(sender is FrameworkElement fe && fe.Tag is HistoricoLigacaoItem item))
                {
                    RegistrarUiDiagnostico(
                        $"HISTORICO_LIGAR_TAG_INESPERADA senderTipo={sender?.GetType().FullName ?? "null"} " +
                        $"tagTipo={(sender as FrameworkElement)?.Tag?.GetType().FullName ?? "null"}");
                    return;
                }

                RegistrarUiDiagnostico(
                    $"HISTORICO_LIGAR_ITEM_RECEBIDO id={item.Id} numero={item.Numero} tipo={item.Tipo} " +
                    $"canalEntrada={item.CanalEntrada} origemSaida={item.OrigemSaida}");

                var numero = item.NumeroLimpoVisual;
                var numeroNorm = PhoneNumberNormalizer.NormalizeForDial(numero);
                RegistrarUiDiagnostico($"CLICK HISTORICO numero={numero} norm={numeroNorm}");
                try
                {
                    MainTabs.SelectedIndex = 0;
                    AtualizarNavSelecionada();
                    txtNumero.Text = DialPlanService.RemoverDuplicacaoSequencial(numeroNorm);
                    txtNumero.CaretIndex = txtNumero.Text.Length;
                }
                catch (Exception exUi)
                {
                    RegistrarUiDiagnostico($"HISTORICO_LIGAR_UI_FOCUS_ERRO {exUi}");
                }

                await Dispatcher.Yield(DispatcherPriority.Background);
                RegistrarUiDiagnostico($"HISTORICO iniciando fluxo de discagem numeroNorm={numeroNorm}");
                await IniciarLigacaoDoHistoricoAsync(numeroNorm, item);
            }
            catch (Exception ex)
            {
                RegistrarUiDiagnostico($"HISTORICO_LIGAR_EXCEPTION {ex}");
                TratarErroSemTravamento(ex, "Não foi possível iniciar o retorno da chamada.");
            }
        }

        private void BtnWhatsAppHistoricoShell_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.Tag is string numero)
                AbrirTelaWhatsApp(numero, "historico");
        }

        private void BtnSalvarContatoHistoricoShell_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.Tag is string numero && !string.IsNullOrWhiteSpace(numero))
                AbrirDialogSalvarContato(numero);
        }

        private void BtnMenuHistorico_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is Button btn && btn.Tag is Models.HistoricoLigacaoItem item)) return;

            var menuStyle = TryFindResource("ModernContextMenuStyle") as Style;
            var itemStyle = TryFindResource("ModernMenuItemStyle")     as Style;
            var sepStyle  = TryFindResource("ModernSeparatorStyle")    as Style;

            var menu = new System.Windows.Controls.ContextMenu { PlacementTarget = btn };
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            if (menuStyle != null) menu.Style = menuStyle;

            void Add(string header, bool visible, System.Action acao)
            {
                var mi = new MenuItem { Header = header, Visibility = visible ? Visibility.Visible : Visibility.Collapsed };
                if (itemStyle != null) mi.Style = itemStyle;
                mi.Click += (_, _) => acao();
                menu.Items.Add(mi);
            }

            void AddSep()
            {
                var sep = new Separator();
                if (sepStyle != null) sep.Style = sepStyle;
                menu.Items.Add(sep);
            }

            Add("📞  Ligar", true, () => { _ = IniciarLigacaoDoHistoricoAsync(item.NumeroLimpoVisual, item); });
            Add("💬  Enviar WhatsApp", true, () => AbrirTelaWhatsApp(item.NumeroLimpoVisual, "historico"));
            AddSep();
            Add("✏️  Salvar contato", true, () => AbrirDialogSalvarContato(item.NumeroLimpoVisual));
            Add("▶  Reproduzir gravação", item.TemGravacao, () =>
            {
                _ = Task.Run(async () =>
                {
                    var alvo = ResolverUrlGravacaoParaPlay(item);
                    if (string.IsNullOrWhiteSpace(alvo)) return;
                    try
                    {
                        string localFile;
                        if (alvo.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || alvo.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                            localFile = await BaixarParaCacheAsync(alvo, null);
                        else localFile = alvo;
                        Dispatcher.Invoke(() =>
                        {
                            if (!File.Exists(localFile)) { MessageBox.Show($"Arquivo não encontrado:\n{localFile}", "Waven VoIP"); return; }
                            new AudioPlayerWindow(localFile) { Owner = this }.Show();
                        });
                    }
                    catch (Exception ex) { Dispatcher.Invoke(() => TratarErroSemTravamento(ex, "Não foi possível abrir a gravação.")); }
                });
            });
            Add("⬇  Baixar gravação", item.TemGravacao, () => { _ = BaixarGravacaoNoNavegadorAsync(item); });
            AddSep();
            Add("📋  Copiar número", true, () =>
            {
                try
                {
                    var raw = !string.IsNullOrWhiteSpace(item.NumeroLimpoVisual) ? item.NumeroLimpoVisual : item.Numero;
                    var soDigitos = new string((raw ?? string.Empty).Where(char.IsDigit).ToArray());
                    // Remove leading country code 55 when result has 12-13 digits (55 + DDD + number)
                    if (soDigitos.Length >= 12 && soDigitos.StartsWith("55"))
                        soDigitos = soDigitos.Substring(2);
                    RegistrarUiDiagnostico($"HISTORY_COPY_NUMBER_VALUE numero={soDigitos} raw={raw}");
                    if (!string.IsNullOrWhiteSpace(soDigitos)) Clipboard.SetDataObject(soDigitos, true);
                }
                catch { }
            });
            Add("ℹ  Ver detalhes da chamada", true, () => MostrarDetalhesHistorico(item));
            AddSep();
            Add("🗑  Excluir do histórico", true, () =>
            {
                var todos = HistoricoStorageService.Carregar();
                todos.RemoveAll(i => string.Equals(i.Id, item.Id, StringComparison.OrdinalIgnoreCase));
                HistoricoStorageService.Salvar(todos);
                AtualizarHistoricoShell();
            });

            menu.IsOpen = true;
        }

        private void MostrarDetalhesHistorico(Models.HistoricoLigacaoItem item)
        {
            var ramal = string.IsNullOrWhiteSpace(item.RamalExibido) ? "—" : item.RamalExibido;
            var detalhes = $"Número:     {item.NumeroLimpoVisual}\n" +
                           $"Nome:       {(string.IsNullOrWhiteSpace(item.Nome) ? "—" : item.Nome)}\n" +
                           $"Tipo:       {item.TipoTextoDetalhado}\n" +
                           $"Data/hora:  {item.DataHora:dd/MM/yyyy HH:mm:ss}\n" +
                           $"Duração:    {(string.IsNullOrWhiteSpace(item.Duracao) ? "—" : item.Duracao)}\n" +
                           $"Ramal:      {ramal}\n" +
                           $"Gravação:   {(item.TemGravacao ? "Sim" : "Não")}";
            MessageBox.Show(detalhes, "Detalhes da chamada", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void AbrirDialogSalvarContato(string numero)
        {
            var numLimpo = new string((numero ?? "").Where(char.IsDigit).ToArray());
            var dlg = new Views.SalvarContatoDialog(numLimpo) { Owner = this };
            if (dlg.ShowDialog() == true)
            {
                AtualizarContatosShell();
                AtualizarHistoricoShell();
                if (dlg.AdicionadoAosFavoritos) _ = CarregarFavoritosAsync();
                AtualizarExportContatos();
            }
        }

        private void RestaurarJanelas()
        {
            try
            {
                Show();
                // v2.6.0 — só desfaz o minimizar: janela que o usuário deixou maximizada volta maximizada
                if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                Activate();

                if (_activeCallWindow != null)
                {
                    try
                    {
                        _activeCallWindow.Show();
                        _activeCallWindow.WindowState = WindowState.Normal;
                        _activeCallWindow.Activate();
                    }
                    catch { }
                }
            }
            catch { }
        }

        // v2.6.0 — reorganiza o que não cabe pela largura lógica (já descontada a escala):
        // marca em texto e rótulos das abas somem antes de qualquer corte; favoritos e filtros
        // do histórico acompanham o espaço disponível.
        private int _faixaLayout = -1;
        private void AjustarLayoutPorLargura(double escala, System.Windows.Size areaLogica)
        {
            var largura = areaLogica.Width;

            // aba Discagem: acima de 1320 lógicos o conjunto teclado + favoritos não cresce mais
            // (centralizado); o resto das abas continua usando a largura toda
            const double larguraMaxDiscagem = 1320;
            var larguraDiscagem = Math.Min(largura, larguraMaxDiscagem);
            if (largura > larguraMaxDiscagem) { gridDiscagem.MaxWidth = larguraMaxDiscagem; gridDiscagem.HorizontalAlignment = HorizontalAlignment.Center; }
            else { gridDiscagem.MaxWidth = double.PositiveInfinity; gridDiscagem.HorizontalAlignment = HorizontalAlignment.Stretch; }

            // favoritos ocupam ~1/3 da largura: menos vazio entre teclado e lista em telas largas
            var favoritos = Math.Round(Math.Clamp(larguraDiscagem * 0.34, 280, 520));
            if (Math.Abs(colFavoritos.Width.Value - favoritos) >= 4) colFavoritos.Width = new GridLength(favoritos);

            var faixa = largura < 900 ? 0 : largura < 930 ? 1 : largura < 1010 ? 2 : 3;
            if (faixa == _faixaLayout) return;
            _faixaLayout = faixa;

            Resources["NavLabelVisibility"] = faixa <= 1 ? Visibility.Collapsed : Visibility.Visible;
            Resources["NavIconMargin"] = faixa <= 1 ? new Thickness(0) : new Thickness(0, 0, 8, 0);
            pnlMarcaTexto.Visibility = faixa <= 2 ? Visibility.Collapsed : Visibility.Visible;
            cmbFiltroTipoHistorico.Width = faixa == 0 ? 150 : 178;
            cmbFiltroCanalHistorico.Width = faixa == 0 ? 140 : 168;
            colBuscaHistorico.MinWidth = faixa == 0 ? 150 : 200;
            RegistrarUiDiagnostico($"LAYOUT_FAIXA | faixa={faixa} escala={escala:0.00} area={areaLogica.Width:0}x{areaLogica.Height:0}");
        }

        // v2.6.0 — janela baixa (notebook a 150%, janela reduzida): o cartão do discador encolhe
        // até 72% para o botão de ligar e o "Puxar Ligação" continuarem à vista sem rolar.
        private double _escalaDiscador = 1.0;
        private void ScrollDiscador_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            try
            {
                var disponivel = scrollDiscador.ActualHeight;
                if (disponivel < 1) return;
                cartaoDiscador.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
                var margem = cartaoDiscador.Margin.Top + cartaoDiscador.Margin.Bottom;
                var natural = (cartaoDiscador.DesiredSize.Height - margem) / _escalaDiscador;
                if (natural < 1) return;
                var s = Math.Floor(Math.Clamp((disponivel - margem - 4) / natural, 0.72, 1.0) * 100) / 100;   // folga de arredondamento
                if (Math.Abs(s - _escalaDiscador) < 0.01) return;
                _escalaDiscador = s;
                cartaoDiscador.LayoutTransform = s >= 1.0 ? Transform.Identity : new ScaleTransform(s, s);
            }
            catch { }
        }

        private void DialerShellWindow_StateChanged(object? sender, EventArgs e)
        {
            try
            {
                // Quando houver chamada ativa, minimizar o discador não deve deixar o usuário sem caminho de volta.
                // Mantemos o ícone na bandeja e restauramos também a CallWindow pelo menu/duplo clique.
                if (WindowState == WindowState.Minimized && _sipService.IsInCall)
                {
                    Hide();
                    _trayIcon?.ShowBalloonTip(1800, "Waven VoIP", "Chamada ativa. Dê duplo clique no ícone para voltar.", WF.ToolTipIcon.Info);
                }
            }
            catch { }
        }

        private void ConfigurarBandeja()
        {
            try
            {
                _trayIcon = new WF.NotifyIcon { Text = "Waven VoIP" };
                _trayIcon.Icon = CarregarIconeBandeja();
                _trayIcon.Visible = true;

                var menu = new WF.ContextMenuStrip();
                menu.Items.Add("Abrir", null, (_, __) => RestaurarJanelas());
                menu.Items.Add("Sair", null, (_, __) => { _fechamentoReal = true; _trayIcon?.Dispose(); Close(); });
                _trayIcon.ContextMenuStrip = menu;
                _trayIcon.DoubleClick += (_, __) => RestaurarJanelas();

                Services.LogHelper.Info($"TRAY_ICON_CREATED | icon={((_trayIcon.Icon != null) ? "ok" : "null")}");
            }
            catch (Exception ex)
            {
                App.LogCrash("TRAY_ICON_INIT_FAILED", "ConfigurarBandeja falhou", ex);
            }
        }

        private static System.Drawing.Icon CarregarIconeBandeja()
        {
            // 1ª tentativa: arquivo Assets\wavenvoip.ico no diretório do app (copiado pelo publish).
            // NUNCA usar "new System.Drawing.Icon(caminho)" (GDI+) aqui — wavenvoip.ico comprime
            // TODOS os tamanhos (16 a 256px) como PNG, e o decoder legado do GDI+ não suporta
            // corretamente quadros PNG em tamanhos pequenos: ele retorna um Icon "válido" (sem
            // lançar exceção, Width/Height corretos) mas com os pixels corrompidos — ruído colorido
            // em vez do logo. Isso passava despercebido porque TRAY_ICON_CREATED logava "icon=ok"
            // mesmo com a bandeja mostrando o ícone errado. WIC (BitmapDecoder/BitmapFrame, usado
            // pela janela principal via IconHelper) decodifica PNG corretamente em qualquer tamanho.
            try
            {
                var assetsIco = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "wavenvoip.ico");
                if (File.Exists(assetsIco))
                {
                    var decoder = System.Windows.Media.Imaging.BitmapDecoder.Create(
                        new Uri(assetsIco, UriKind.Absolute),
                        System.Windows.Media.Imaging.BitmapCreateOptions.None,
                        System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
                    var frame = decoder.Frames.FirstOrDefault(f => f.PixelWidth == 32)
                             ?? decoder.Frames.OrderByDescending(f => f.PixelWidth).FirstOrDefault();
                    if (frame != null)
                    {
                        var icone = ConverterBitmapSourceParaIcon(frame);
                        if (icone != null) return icone;
                    }
                }
            }
            catch { }

            // 2ª tentativa: extrair do exe em execução (funciona quando ApplicationIcon está embutido)
            try
            {
                var exePath = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
                {
                    var icon = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
                    if (icon != null) return icon;
                }
            }
            catch { }

            // 3ª tentativa: recurso embarcado no assembly (mesmo cuidado: decodifica via WIC, não GDI+)
            try
            {
                var asm = System.Reflection.Assembly.GetExecutingAssembly();
                var icoResource = asm.GetManifestResourceNames()
                    .FirstOrDefault(n => n.EndsWith(".ico", StringComparison.OrdinalIgnoreCase));
                if (icoResource != null)
                {
                    using var stream = asm.GetManifestResourceStream(icoResource);
                    if (stream != null)
                    {
                        var decoder = System.Windows.Media.Imaging.BitmapDecoder.Create(
                            stream, System.Windows.Media.Imaging.BitmapCreateOptions.None,
                            System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
                        var frame = decoder.Frames.FirstOrDefault(f => f.PixelWidth == 32)
                                 ?? decoder.Frames.OrderByDescending(f => f.PixelWidth).FirstOrDefault();
                        var icone = frame != null ? ConverterBitmapSourceParaIcon(frame) : null;
                        if (icone != null) return icone;
                    }
                }
            }
            catch { }

            // Fallback: ícone padrão do sistema
            return System.Drawing.SystemIcons.Application;
        }

        // Converte um BitmapSource (decodificado via WIC) para System.Drawing.Icon utilizável pelo
        // WF.NotifyIcon, sem passar pelo decoder de ICO do GDI+ (ver comentário em CarregarIconeBandeja).
        private static System.Drawing.Icon? ConverterBitmapSourceParaIcon(System.Windows.Media.Imaging.BitmapSource bitmap)
        {
            try
            {
                using var ms = new MemoryStream();
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                encoder.Save(ms);
                ms.Position = 0;

                using var bmp = new System.Drawing.Bitmap(ms);
                var hIcon = bmp.GetHicon();
                try
                {
                    using var iconTemp = System.Drawing.Icon.FromHandle(hIcon);
                    return (System.Drawing.Icon)iconTemp.Clone();
                }
                finally
                {
                    DestroyIcon(hIcon);
                }
            }
            catch { return null; }
        }

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr handle);

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (_wmTaskbarCreated != 0 && (uint)msg == _wmTaskbarCreated)
                Dispatcher.BeginInvoke(new Action(RecuperarIconeBandeja));
            return IntPtr.Zero;
        }

        private void RecuperarIconeBandeja()
        {
            try
            {
                if (_trayIcon != null)
                {
                    // Re-seta Visible para forçar re-registro da bandeja
                    _trayIcon.Visible = false;
                    _trayIcon.Visible = true;
                    Services.LogHelper.Info("TRAY_ICON_RECOVERED | Explorer reiniciado — icone da bandeja restaurado");
                }
                else
                {
                    ConfigurarBandeja();
                    Services.LogHelper.Info("TRAY_ICON_RECREATED | Explorer reiniciado — icone da bandeja recriado");
                }
            }
            catch (Exception ex)
            {
                App.LogCrash("TRAY_ICON_RECOVERY_FAILED", "RecuperarIconeBandeja falhou", ex);
            }
        }

        private void IniciarAmiMonitor()
        {
            try
            {
                var cfg = SipConfig.CarregarSalva();
                if (cfg == null || !cfg.AmiAtivo) return;

                bool modoApi = cfg.UsarWavenApi &&
                               !string.IsNullOrWhiteSpace(cfg.WavenApiUrl) &&
                               !string.IsNullOrWhiteSpace(cfg.WavenApiToken);

                bool modoTcp = !string.IsNullOrWhiteSpace(cfg.AmiHost ?? cfg.ServerIp) &&
                               !string.IsNullOrWhiteSpace(cfg.AmiUsuario) &&
                               !string.IsNullOrWhiteSpace(cfg.AmiSenha);

                if (modoApi || modoTcp)
                {
                    Services.AmiMonitorService.Iniciar(cfg);
                    LogHelper.Info($"AMI_MONITOR_STARTED modo={(modoApi ? "API" : "TCP")}");
                }
                else
                {
                    LogHelper.Info("AMI_MONITOR_SKIP | nao ha modo API nem TCP configurado");
                }
            }
            catch (Exception ex) { LogHelper.Info($"AMI_MONITOR_START_FAILED err={ex.Message}"); }
        }

        private void DialerShellWindow_Closing(object? sender, CancelEventArgs e)
        {
            if (_fechamentoReal)
            {
                try
                {
                    _reconnectTimer.Stop();
                    _amiSyncTimer.Stop();
                    _cdrSyncTimer.Stop();
                    _historicoFastRefreshTimer.Stop();
                    _googleSyncTimer.Stop();
                    _companyConfigTimer.Stop();
                    _contactsSyncTimer.Stop();
                    _debounceContatos.Stop();
                    _debounceHistorico.Stop();
                    _callEndCts.Cancel();
                    _callEndCts.Dispose();
                    Services.AmiMonitorService.PararCurrent();
                }
                catch { }
                return;
            }
            e.Cancel = true;
            Hide();
            try { _trayIcon?.ShowBalloonTip(1800, "Waven VoIP", "Continuo em segundo plano para receber chamadas.", WF.ToolTipIcon.Info); } catch { }
        }

private void Tecla_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button botao)
            {
                var valor = botao.Tag?.ToString() ?? botao.Content?.ToString();
                if (!string.IsNullOrEmpty(valor))
                {
                    txtNumero.Text += valor;
                    txtNumero.CaretIndex = txtNumero.Text.Length;
                    txtNumero.ScrollToEnd();
                    txtNumero.Focus();
                }
            }
        }

        private async Task IniciarLigacaoAsync(string numeroDigitado) => await IniciarLigacaoAsync(numeroDigitado, false);
        private async Task IniciarLigacaoDoHistoricoAsync(string numeroHistorico, HistoricoLigacaoItem? itemHistorico = null, bool retornoAutomatico = false)
            => await IniciarLigacaoAsync(numeroHistorico, true, itemHistorico, retornoAutomatico);

        // retornoAutomatico (v2.5.0): "Retornar" do aviso de não atendida — usa direto o canal por
        // onde o cliente entrou, sem perguntar. Só o seletor aparece, e só quando o canal é desconhecido.
        private async Task IniciarLigacaoAsync(string numeroDigitado, bool veioDoHistorico, HistoricoLigacaoItem? itemHistorico = null, bool retornoAutomatico = false)
        {
            // v2.3.6 — investigação real: usuário precisou clicar ~3x pra chamada iniciar. Causa
            // raiz — nenhuma trava contra clique duplo/triplo: cada clique reentrante disparava uma
            // NOVA chamada a SipService.Ligar() usando os MESMOS campos de estado compartilhados
            // (LastOutboundResultado, _ultimoRingingRecebidoEm), corrompendo a classificação de
            // qual tentativa era qual. Ignora silenciosamente (com log) qualquer clique que chegue
            // enquanto uma tentativa anterior ainda está em andamento — nunca cria um segundo
            // SIPUserAgent/tentativa concorrente.
            if (_ligacaoEmAndamento)
            {
                RegistrarUiDiagnostico($"OUTBOUND_UI_CLICK_IGNORED numero={numeroDigitado} motivo=ligacao_ja_em_andamento");
                return;
            }
            _ligacaoEmAndamento = true;
            RegistrarUiDiagnostico($"OUTBOUND_UI_CLICK numero={numeroDigitado} veioDoHistorico={veioDoHistorico}");
            try
            {
                RegistrarUiDiagnostico($"INICIAR_LIGACAO entrada={numeroDigitado} veioDoHistorico={veioDoHistorico}");
                numeroDigitado = DialPlanService.RemoverDuplicacaoSequencial(numeroDigitado?.Trim() ?? string.Empty);
                if (string.IsNullOrWhiteSpace(numeroDigitado)) throw new InvalidOperationException("Digite um número.");
                if (veioDoHistorico) numeroDigitado = DialPlanService.RemoverPrefixoDeRota(numeroDigitado);

                string numeroFinal;
                string origemSaida = "Ramal interno";
                if (DialPlanService.EhRamalInterno(numeroDigitado))
                {
                    numeroFinal = DialPlanService.NormalizarNumero(numeroDigitado);
                }
                else
                {
                    RegistrarUiDiagnostico($"ABRINDO SELETOR numero={numeroDigitado}");
                    var saida = veioDoHistorico
                        ? await ResolverSaidaHistoricoAsync(numeroDigitado, itemHistorico, retornoAutomatico)
                        : await AbrirSeletorSaidaAsync(numeroDigitado);
                    RegistrarUiDiagnostico($"RETORNO SELETOR numero={numeroDigitado} saida={(saida.HasValue ? saida.Value.ToString() : "null")}");
                    if (saida == null) return;
                    origemSaida = DialPlanService.NomeSaida(saida.Value);
                    numeroFinal = DialPlanService.AplicarRegraDeDiscagem(numeroDigitado, saida.Value);
                    RegistrarUiDiagnostico($"NUMERO FINAL numeroDigitado={numeroDigitado} numeroFinal={numeroFinal} saida={origemSaida}");

                    // DDD inexistente quase sempre é dígito faltando/trocado na digitação: não disca
                    // sem o operador confirmar (vale para seletor, retorno do Histórico e Contatos).
                    // numeroFinal de chamada externa é sempre <dígito da rota> + <número nacional>.
                    var nacional = numeroFinal.Substring(1);
                    if (PhoneNumberNormalizer.TemDddInexistente(nacional))
                    {
                        RegistrarUiDiagnostico($"DDD_INEXISTENTE numeroDigitado={numeroDigitado} numeroFinal={numeroFinal} ddd={PhoneNumberNormalizer.ExtrairDdd(nacional)}");
                        var resposta = MessageBox.Show(
                            $"O DDD {PhoneNumberNormalizer.ExtrairDdd(nacional)} não existe.\n\n" +
                            $"Número: {PhoneNumberNormalizer.FormatarNacional(nacional)}\n\n" +
                            "Confira se falta ou sobra algum dígito. Deseja discar mesmo assim?",
                            "Waven VoIP", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                        if (resposta != MessageBoxResult.Yes)
                        {
                            RegistrarUiDiagnostico($"DDD_INEXISTENTE_CANCELADO numeroFinal={numeroFinal}");
                            return;
                        }
                    }
                }

                RegistrarUiDiagnostico($"ABRINDO CALLWINDOW numeroFinal={numeroFinal} origem={origemSaida}");
                // v2.3.6 — feedback IMEDIATO e bem visível do primeiro clique: Show()+Activate() logo
                // de cara, antes de qualquer chamada SIP — investigação real mostrou a janela de
                // chamada podendo abrir sem tomar foco, dando a impressão de que o clique não fez nada.
                var call = CriarTelaDeChamada(ResolverDisplayChamada(numeroFinal), $"Iniciando chamada via {origemSaida}...", numeroFinal);
                _activeCallWindow = call;
                call.Closed += (_, __) => { if (ReferenceEquals(_activeCallWindow, call)) _activeCallWindow = null; };
                call.Show();
                try { call.Activate(); } catch { }
                RegistrarUiDiagnostico($"OUTBOUND_UI_FEEDBACK numeroFinal={numeroFinal}");

                var ramalAtual = SipConfig.CarregarSalva()?.Ramal?.Trim() ?? string.Empty;

                RegistrarUiDiagnostico($"CHAMANDO SIP Ligar numeroFinal={numeroFinal}");
                bool ok = await _sipService.Ligar(numeroFinal);
                RegistrarUiDiagnostico(
                    $"RETORNO SIP Ligar numeroFinal={numeroFinal} ok={ok} erro={_sipService.LastCallError} " +
                    $"canceladoLocalmente={_sipService.LastOutboundWasCancelledLocally}");
                if (ok)
                {
                    call.DefinirStatus($"Em chamada via {origemSaida}");
                    call.IniciarContador();
                    IniciarControleHistoricoChamada(RegistrarHistorico(numeroFinal, TipoHistoricoLigacao.Realizada, "Em andamento", origemSaida, ramalAtual));
                }
                else if (_sipService.LastOutboundWasCancelledLocally)
                {
                    // v2.3.6 — o PRÓPRIO OPERADOR desistiu/desligou enquanto ainda tocava. Nunca é
                    // Recusada (ação do cliente) nem NaoAtendida (timeout do lado do cliente) — ver
                    // TipoHistoricoLigacao.Cancelada. Sem toast chamativo, sem popup de "não atendeu".
                    call.DefinirStatus("Chamada cancelada.");
                    RegistrarHistorico(numeroFinal, TipoHistoricoLigacao.Cancelada, "00:00", origemSaida, ramalAtual,
                        canceladaPeloOperador: true);
                    RegistrarUiDiagnostico(
                        $"OUTBOUND_NOTIFICATION_SUPPRESSED_LOCAL_CANCEL numeroFinal={numeroFinal} " +
                        $"ringDurationSeg={_sipService.LastOutboundRingDurationSeconds:F1}");
                }
                else
                {
                    // Mantém a tela aberta para o usuário ver que a tentativa foi feita.
                    // Antes ela fechava imediatamente quando o SIP/Issabel recusava ou falhava,
                    // dando a impressão de que a tela de chamada nem abriu.
                    //
                    // Resultado classificado ao vivo pelo SipService (via evento SIP ClientCallFailed
                    // — não espera a sincronização de CDR, que só chega minutos depois). Nunca usa o
                    // popup de "Chamada perdida", que é exclusivo de chamadas RECEBIDAS não atendidas.
                    var resultado = _sipService.LastOutboundResultado;
                    var mensagemToast = resultado == TipoHistoricoLigacao.Recusada
                        ? "Chamada recusada"
                        : "Chamada não atendida";
                    call.DefinirStatus(mensagemToast);
                    // Sem IniciarControleHistoricoChamada aqui: a chamada nunca conectou (sem duração
                    // a rastrear) e não dispara CallEnded (nenhuma sessão ativa para o Asterisk
                    // encerrar) — chamar isso deixaria _historicoChamadaAtivaId "preso" apontando
                    // para este registro até a PRÓXIMA chamada terminar, corrompendo a duração dela.
                    RegistrarHistorico(numeroFinal, resultado, "00:00", origemSaida, ramalAtual);

                    // Toast dedicado — no máximo UM por tentativa: Recusada mostra "Chamada
                    // recusada", NaoAtendida mostra "Cliente não atendeu" (v2.3.6), nunca os dois.
                    // Disparados a partir do resultado AO VIVO desta própria tentativa (branch só
                    // alcançado quando ok=false e LastOutboundWasCancelledLocally=false — ou seja,
                    // nunca para Cancelada, nunca para Realizada, nunca para chamada recebida/
                    // Perdida, e nunca antes de existir uma tentativa SIP válida, já que uma
                    // exceção antes disso cai no catch de fora e nunca chega aqui). O sync de CDR
                    // que roda minutos depois nunca reexecuta este código — só reconcilia o
                    // Histórico — então não há risco de disparo duplicado pela sincronização.
                    if (resultado == TipoHistoricoLigacao.Recusada)
                        MostrarChamadaRecusadaToast(numeroFinal);
                    else if (resultado == TipoHistoricoLigacao.NaoAtendida)
                        MostrarChamadaNaoAtendidaToast(numeroFinal);

                    var erro = string.IsNullOrWhiteSpace(_sipService.LastCallError) ? "Issabel/SIP não completou a chamada." : _sipService.LastCallError;
                    RegistrarUiDiagnostico($"OUTBOUND_RESULT_UI resultado={resultado} status_sip={_sipService.LastOutboundFailureStatus} " +
                        $"ringDurationSeg={_sipService.LastOutboundRingDurationSeconds:F1}");
                    try { Clipboard.SetText($"Número enviado: {numeroFinal}\nSaída: {origemSaida}\nDestino SIP: {_sipService.LastDialedDestination}\nResultado: {mensagemToast}\nErro: {erro}"); } catch { }
                }
            }
            catch (Exception ex)
            {
                TratarErroSemTravamento(ex, "Não foi possível iniciar a chamada.");
            }
            finally
            {
                _ligacaoEmAndamento = false;
                RegistrarUiDiagnostico($"OUTBOUND_ATTEMPT_FINALIZED numero={numeroDigitado}");
            }
        }



        private void NavDiscagem_Click(object sender, RoutedEventArgs e) { MainTabs.SelectedIndex = 0; AtualizarNavSelecionada(); AnimarAbaAtual(); }
        private void NavContatos_Click(object sender, RoutedEventArgs e) { MainTabs.SelectedIndex = 1; AtualizarContatosShell(); AtualizarNavSelecionada(); AnimarAbaAtual(); }
        private void NavHistorico_Click(object sender, RoutedEventArgs e) { if (MainTabs.SelectedIndex != 2) LimparFiltrosHistorico(); MainTabs.SelectedIndex = 2; AtualizarHistoricoShell(); AtualizarNavSelecionada(); AnimarAbaAtual(); ResetarBadgePerdidas(); AtualizarTimerFastRefreshHistorico(); }
        private void NavConfiguracoes_Click(object sender, RoutedEventArgs e)
        {
            // Highlight Configurações nav while popup is open
            foreach (var b in new[] { btnNavDiscagem, btnNavContatos, btnNavHistorico, btnNavDashboard })
                if (b != null) b.Tag = null;
            if (btnNavConfiguracoes != null) btnNavConfiguracoes.Tag = "active";

            var win = new SettingsWindow { Owner = this };
            win.ShowDialog();

            // Reapply timers with values the user may have just changed
            try { ConfigurarSincronizacaoAmi(); }    catch { }
            try { ConfigurarSincronizacaoCdr(); }    catch { }
            try { ConfigurarSincronizacaoGoogle(); }  catch { }
            _ = SincronizarConfigEmpresaAsync(silencioso: false);

            AtualizarNavSelecionada();
            try { AtualizarBotaoStatus(); } catch { }
            _ = VerificarMicrofoneOciosoAsync("apos_configuracoes");   // v2.6.1
            _ = VerificarToqueOciosoAsync("apos_configuracoes");       // v2.6.2
        }
        private void NavDashboard_Click(object sender, RoutedEventArgs e) { MainTabs.SelectedIndex = 4; AtualizarNavSelecionada(); AnimarAbaAtual(); dashboardControl?.AtualizarDados(); RegistrarUiDiagnostico("DASHBOARD_REFRESH"); }


        private void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (e.Source != MainTabs) return;
            AtualizarNavSelecionada();
            AnimarAbaAtual();
            AtualizarTimerFastRefreshHistorico();
        }

        // Mantém um refresh incremental de CDR sempre ativo: 2s enquanto a aba Histórico está
        // aberta (resposta rápida), 5s em segundo plano nos demais casos — nunca depende só do
        // botão "Atualizar CDR" nem do intervalo configurável em Configurações (que continua
        // rodando em paralelo; _cdrSyncEmAndamento evita sobreposição entre os dois timers).
        private void AtualizarTimerFastRefreshHistorico()
        {
            try
            {
                var config = SipConfig.CarregarSalva() ?? new SipConfig();
                if (!config.CdrAtivo)
                {
                    if (_historicoFastRefreshTimer.IsEnabled)
                    {
                        _historicoFastRefreshTimer.Stop();
                        RegistrarUiDiagnostico("HISTORY_FAST_REFRESH_STOP");
                    }
                    return;
                }

                var abaHistoricoAberta = MainTabs.SelectedIndex == 2;
                var novoIntervalo = TimeSpan.FromSeconds(abaHistoricoAberta ? 2 : 5);

                if (_historicoFastRefreshTimer.Interval != novoIntervalo)
                    _historicoFastRefreshTimer.Interval = novoIntervalo;

                if (!_historicoFastRefreshTimer.IsEnabled)
                {
                    _historicoFastRefreshTimer.Start();
                    RegistrarUiDiagnostico($"HISTORY_FAST_REFRESH_START intervaloSeg={novoIntervalo.TotalSeconds:F0}");
                }
            }
            catch { }
        }

        private void AtualizarBadgePerdidas(int count)
        {
            try
            {
                if (badgePerdidas == null || txtBadgePerdidas == null) return;
                _badgePendentes = count;
                badgePerdidas.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
                txtBadgePerdidas.Text = count > 9 ? "9+" : count.ToString();
            }
            catch { }
        }

        // Marca as perdidas atualmente contadas como "vistas" — o badge some, mas o histórico
        // de notificação (_perdidasJaMostradas) continua intacto para não renotificar depois.
        private void ResetarBadgePerdidas()
        {
            foreach (var uid in _perdidasJaMostradas) _perdidasVistas.Add(uid);
            AtualizarBadgePerdidas(0);
        }

        // Mascara um número para log: mantém só os 2 primeiros e 2 últimos dígitos.
        private static string MascararNumero(string numero)
        {
            var n = new string((numero ?? string.Empty).Where(char.IsDigit).ToArray());
            if (n.Length <= 4) return new string('*', n.Length);
            return n.Substring(0, 2) + new string('*', n.Length - 4) + n.Substring(n.Length - 2);
        }

        // Consulta o snapshot AMI ao vivo (o mesmo usado por "Ramais ao Vivo") para saber se
        // ALGUM ramal ainda está tocando/chamando/em ligação com o mesmo número externo do
        // candidato a perdida. Isso é ESTADO real do Issabel, não um temporizador: se o Issabel
        // ainda está oferecendo a chamada em outro ramal, ela não pode ser considerada perdida.
        private bool ExisteRamalAmiAtivoParaNumero(string numeroExterno, out string ramalAtivo)
        {
            ramalAtivo = string.Empty;
            try
            {
                var svc = AmiMonitorService.Current;
                if (svc == null) return false;

                var numAlvo = PhoneNumberNormalizer.NormalizeBrazilPhone(
                    new string((numeroExterno ?? string.Empty).Where(char.IsDigit).ToArray()));
                if (numAlvo.Length < 7) return false;

                foreach (var r in svc.Ramais)
                {
                    if (!r.EstaEmLigacao) continue;
                    var numR = PhoneNumberNormalizer.NormalizeBrazilPhone(
                        new string((r.NumeroRemoto ?? string.Empty).Where(char.IsDigit).ToArray()));
                    if (string.Equals(numAlvo, numR, StringComparison.OrdinalIgnoreCase))
                    {
                        ramalAtivo = r.Ramal;
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        // Consulta o mesmo snapshot de "Filas em Tempo Real" (/api/ami/queues-live via
        // AmiMonitorService — nenhum endpoint novo) para saber se o cliente ainda está esperando
        // em alguma fila (QueueEntry). Fim de uma tentativa de toque num agente NÃO é fim da
        // chamada na fila — enquanto o número aparecer esperando, não é perdida/abandonada.
        private bool ExisteClienteNaFilaAoVivo(string numeroExterno, out string filaEncontrada)
        {
            filaEncontrada = string.Empty;
            try
            {
                var svc = AmiMonitorService.Current;
                if (svc == null) return false;

                var numAlvo = PhoneNumberNormalizer.NormalizeBrazilPhone(
                    new string((numeroExterno ?? string.Empty).Where(char.IsDigit).ToArray()));
                if (numAlvo.Length < 7) return false;

                foreach (var fila in svc.Filas)
                {
                    foreach (var cliente in fila.Clientes)
                    {
                        var numCliente = PhoneNumberNormalizer.NormalizeBrazilPhone(
                            new string((cliente.Numero ?? string.Empty).Where(char.IsDigit).ToArray()));
                        if (numCliente.Length >= 7 && string.Equals(numAlvo, numCliente, StringComparison.OrdinalIgnoreCase))
                        {
                            filaEncontrada = fila.Fila;
                            return true;
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        // Sinais de ESTADO (não temporizador) de que a chamada de entrada ainda está tocando,
        // em andamento, ou sendo oferecida a outro ramal agora mesmo (Tarefa 1/2).
        private bool ExisteChamadaAtivaRelacionada(string numeroExterno, out string motivo)
        {
            if (_incomingPopup != null) { motivo = "popup_open"; return true; }
            if (_chamadaEntradaAtivaOuTocando) { motivo = "sip_ringing_local"; return true; }
            if (_activeCallWindow != null) { motivo = "call_window_open"; return true; }

            bool sipPendente;
            try { sipPendente = _sipService.PossuiChamadaRecebidaPendente; } catch { sipPendente = false; }
            if (sipPendente) { motivo = "sip_pending_local"; return true; }

            if (ExisteRamalAmiAtivoParaNumero(numeroExterno, out var ramalAtivo))
            {
                motivo = $"ami_ramal_ativo_{ramalAtivo}";
                return true;
            }

            motivo = string.Empty;
            return false;
        }

        // Ponto único de decisão antes de qualquer notificação de chamada perdida (Tarefa 2).
        // O critério principal é ESTADO real (popup local, SIP pendente, ramal AMI ainda
        // tocando/em ligação com o mesmo número) — o cooldown pós-ring só protege contra a
        // janela de race condition entre o fim do toque local e o próximo snapshot AMI/CDR
        // ainda não ter propagado; nunca é usado sozinho como critério.
        private bool PodeNotificarChamadaPerdida(Models.HistoricoLigacaoItem item)
        {
            if (_incomingPopup != null) return false;

            if (ExisteChamadaAtivaRelacionada(item.Numero, out _)) return false;

            // Fim de uma tentativa de toque num agente não é fim da chamada na fila — só o
            // estado real da fila (QueueEntry) decide isso.
            if (ExisteClienteNaFilaAoVivo(item.Numero, out var filaEncontrada))
            {
                RegistrarUiDiagnostico($"MISSED_QUEUE_NOTIFICATION_SUPPRESSED numero={MascararNumero(item.Numero)} linkedid={item.LinkedId} fila={filaEncontrada}");
                return false;
            }

            // Proteção residual contra race condition — não é o critério principal.
            if ((DateTime.Now - _ultimoFimChamadaEntrada) < _janelaResfriamentoPosRing) return false;

            return item.Tipo == Models.TipoHistoricoLigacao.Perdida;
        }

        // Toast de "Chamada recusada" para chamadas REALIZADAS (nós ligamos) — nunca reutiliza
        // MostrarMissedCallPopup, que é exclusivo de chamadas RECEBIDAS não atendidas (Perdida).
        // Chamado só quando o resultado final já foi classificado como Recusada (ver
        // IniciarLigacaoAsync) — nunca para Não atendida, timeout ou falha técnica.
        private void MostrarChamadaRecusadaToast(string numeroDiscado)
        {
            try
            {
                var semRota    = DialPlanService.RemoverPrefixoDeRota(DialPlanService.RemoverDuplicacaoSequencial(numeroDiscado ?? string.Empty));
                var numDisplay = PhoneNumberNormalizer.NormalizeForDisplay(semRota);
                var nomeContato = ContatoStorageService.ResolverNomePorNumero(numDisplay);
                var nome = string.Equals(nomeContato, numDisplay, StringComparison.OrdinalIgnoreCase) ? string.Empty : nomeContato;

                RegistrarUiDiagnostico($"OUTBOUND_DECLINED_TOAST_SHOW numero={MascararNumero(numDisplay)}");

                _outboundDeclinedToast?.Close();
                var toast = new OutboundDeclinedToast(nome, numDisplay);
                _outboundDeclinedToast = toast;
                toast.Closed += (_, __) => { if (ReferenceEquals(_outboundDeclinedToast, toast)) _outboundDeclinedToast = null; };
                toast.Show();
            }
            catch { }
        }

        // Toast de "Cliente não atendeu" para chamadas REALIZADAS (nós ligamos) — v2.3.6.
        // Chamado só quando o resultado final já foi classificado ao vivo como NaoAtendida E o
        // operador não cancelou (ver o branch que chama este método em IniciarLigacaoAsync,
        // alcançado apenas quando LastOutboundWasCancelledLocally=false) — nunca para Cancelada,
        // Recusada, Realizada, chamada recebida ou Perdida.
        private void MostrarChamadaNaoAtendidaToast(string numeroDiscado)
        {
            try
            {
                var semRota    = DialPlanService.RemoverPrefixoDeRota(DialPlanService.RemoverDuplicacaoSequencial(numeroDiscado ?? string.Empty));
                var numDisplay = PhoneNumberNormalizer.NormalizeForDisplay(semRota);
                var nomeContato = ContatoStorageService.ResolverNomePorNumero(numDisplay);
                var nome = string.Equals(nomeContato, numDisplay, StringComparison.OrdinalIgnoreCase) ? string.Empty : nomeContato;

                RegistrarUiDiagnostico($"OUTBOUND_NOT_ANSWERED_TOAST_SHOW numero={MascararNumero(numDisplay)}");

                _outboundNotAnsweredToast?.Close();
                var toast = new OutboundNotAnsweredToast(nome, numDisplay);
                _outboundNotAnsweredToast = toast;
                toast.Closed += (_, __) => { if (ReferenceEquals(_outboundNotAnsweredToast, toast)) _outboundNotAnsweredToast = null; };
                toast.Show();
            }
            catch { }
        }

        // Demonstração do aviso (WavenVoIP.exe /demo-naoatendida): só visual e só neste computador.
        // Os itens existem apenas na memória — nada vai para o Histórico, indicadores, PABX ou API,
        // e os botões do aviso não ligam nem abrem conversa (ver MissedCallPopup.Demonstracao).
        public void MostrarDemonstracaoNaoAtendidas()
        {
            foreach (var p in _missedCallPopups.Where(p => p.Demonstracao).ToList()) p.Close();
            RegistrarUiDiagnostico("MISSED_CALL_POPUP_DEMO");
            var agora = DateTime.Now;
            foreach (var (nome, numero, canal, motivo, min) in new[]
            {
                ("Cliente Exemplo TIM", "66999990001", "WhatsApp TIM", "ClienteDesistiu", 9),
                ("Cliente Exemplo Vivo", "66999990002", "WhatsApp Vivo", "AbandonoFila", 6),
                ("Cliente Exemplo Operadora", "6635210003", "Operadora", "", 4),
                ("", "6635210004", "0800", "AbandonoFila", 2),
            })
            {
                MostrarMissedCallPopup(new Models.HistoricoLigacaoItem
                {
                    Tipo = Models.TipoHistoricoLigacao.Perdida, Nome = nome, Numero = numero,
                    CanalEntrada = canal, MotivoPerdida = motivo, DataHora = agora.AddMinutes(-min)
                }, demonstracao: true);
            }
        }

        private void MostrarMissedCallPopup(Models.HistoricoLigacaoItem item, bool demonstracao = false)
        {
            try
            {
                // v2.5.0 — sem duplicidade: aviso do mesmo número ainda aberto é atualizado
                // (horário da última e quantidade), não abre outra janela.
                var chave = MissedCallPolicy.NumeroChave(item.Numero);
                var aberto = chave.Length >= 8
                    ? _missedCallPopups.FirstOrDefault(p => string.Equals(p.ChaveNumero, chave, StringComparison.OrdinalIgnoreCase))
                    : null;
                if (aberto != null)
                {
                    aberto.RegistrarNovaChamada(item);
                    RegistrarUiDiagnostico($"MISSED_CALL_POPUP_UPDATED numero={MascararNumero(item.Numero)} linkedid={item.LinkedId} quantidade={aberto.Quantidade}");
                    return;
                }

                RegistrarUiDiagnostico(
                    $"MISSED_CALL_POPUP_OPENED numero={MascararNumero(item.Numero)} linkedid={item.LinkedId} " +
                    $"motivo={NaoAtendidasPolicy.Motivo(item)} canal=\"{item.CanalEntrada}\" abertos={_missedCallPopups.Count + 1}");
                while (_missedCallPopups.Count >= MaxAvisosNaoAtendidas)
                    _missedCallPopups[0].Close(); // o mais antigo sai; a pendência dele continua no Histórico

                var popup = new MissedCallPopup(item) { Demonstracao = demonstracao };
                _missedCallPopups.Add(popup);

                popup.RetornarSolicitado += async numero =>
                {
                    var itemAtual = popup.Item ?? item;
                    var numeroNorm = PhoneNumberNormalizer.NormalizeForDial(numero);
                    RegistrarUiDiagnostico($"MISSED_CALL_CALLBACK_STARTED numero={MascararNumero(numero)} norm={MascararNumero(numeroNorm)} canal=\"{itemAtual.CanalEntrada}\"");
                    RestaurarJanelas();
                    MainTabs.SelectedIndex = 0;
                    AtualizarNavSelecionada();
                    await IniciarLigacaoDoHistoricoAsync(numeroNorm, itemAtual, retornoAutomatico: true);
                };

                // Só abre a conversa: o aviso fica na tela e a pendência continua contando.
                popup.WhatsAppSolicitado += numero =>
                {
                    RegistrarUiDiagnostico($"MISSED_CALL_WHATSAPP numero={MascararNumero(numero)}");
                    AbrirTelaWhatsApp(numero, "historico");
                };

                popup.VerHistoricoSolicitado += () =>
                {
                    RestaurarJanelas();
                    MainTabs.SelectedIndex = 2;
                    AtualizarHistoricoShell();
                    AtualizarNavSelecionada();
                    ResetarBadgePerdidas();
                    try
                    {
                        if (txtBuscaHistoricoShell != null && !string.IsNullOrWhiteSpace(item.Numero))
                            txtBuscaHistoricoShell.Text = PhoneNumberNormalizer.NormalizeForDial(item.Numero);
                    }
                    catch { }
                };

                popup.Closed += (_, _) => { _missedCallPopups.Remove(popup); ReposicionarAvisosNaoAtendidas(); };
                popup.Loaded += (_, _) => ReposicionarAvisosNaoAtendidas();
                popup.Show();
            }
            catch (Exception ex) { RegistrarUiDiagnostico($"MISSED_CALL_POPUP_ERRO {ex.Message}"); }
        }

        // Empilha os avisos a partir do canto inferior direito (o mais antigo embaixo), acima do
        // aviso de fila quando ele está na tela.
        private void ReposicionarAvisosNaoAtendidas()
        {
            try
            {
                double ocupado = 0;
                try { if (_popupAguardando != null && _popupAguardando.IsVisible) ocupado = _popupAguardando.ActualHeight + 4; } catch { }
                var alturaTela = SystemParameters.WorkArea.Height;
                int coluna = 0; bool colunaVazia = true;
                foreach (var p in _missedCallPopups)
                {
                    var altura = p.ActualHeight > 0 ? p.ActualHeight : 250;
                    // não cabe mais um nesta pilha: começa outra à esquerda, em vez de sobrepor
                    if (!colunaVazia && ocupado + altura + 10 > alturaTela) { coluna++; ocupado = 0; colunaVazia = true; }
                    p.PosicionarBottomRight(ocupado, coluna);
                    ocupado += altura - 12; // 12 = margem da sombra
                    colunaVazia = false;
                }
            }
            catch { }
        }

        // Fecha o aviso quando a pendência deixou de existir: o mesmo número foi atendido depois
        // (o cliente ligou de novo e alguém atendeu, ou um operador retornou e a chamada completou).
        private void FecharAvisosNaoAtendidasResolvidos(System.Collections.Generic.List<Models.HistoricoLigacaoItem> itensCdr)
        {
            foreach (var p in _missedCallPopups.ToList())
            {
                if (p.Demonstracao || p.Item == null || !MissedCallPolicy.FoiAtendidaDepois(p.Item, itensCdr)) continue;
                RegistrarUiDiagnostico($"MISSED_CALL_POPUP_CLOSED numero={MascararNumero(p.Item.Numero)} motivo=atendida_depois");
                p.Close();
            }
        }

        // v2.5.0 — hora do último popup de perdida por número (ver MissedCallPolicy).
        private readonly System.Collections.Generic.Dictionary<string, DateTime> _ultimoPopupPerdidaPorNumero =
            new(StringComparer.OrdinalIgnoreCase);

        private void DetectarChamadasPerdidasNovas(System.Collections.Generic.List<Models.HistoricoLigacaoItem> itensCdr)
        {
            try
            {
                // NaoAtendidaNesseRamal = tocou aqui, mas outro ramal atendeu a mesma chamada.
                // Não é uma chamada perdida para este usuário — não notifica, só marca como visto,
                // e cancela qualquer confirmação atrasada pendente para o mesmo uid.
                foreach (var naoAtendida in itensCdr.Where(i =>
                             i.Tipo == Models.TipoHistoricoLigacao.NaoAtendidaNesseRamal &&
                             !string.IsNullOrWhiteSpace(i.UniqueId)))
                {
                    if (_perdidasPendentesConfirmacao.Remove(naoAtendida.UniqueId))
                        RegistrarUiDiagnostico($"MISSED_NOTIFY_SUPPRESSED_ANSWERED numero={MascararNumero(naoAtendida.Numero)} linkedid={naoAtendida.LinkedId}");

                    if (!_perdidasJaMostradas.Contains(naoAtendida.UniqueId))
                    {
                        _perdidasJaMostradas.Add(naoAtendida.UniqueId);
                        RegistrarUiDiagnostico($"MISSED_NOTIFY_SUPPRESSED_ANSWERED numero={MascararNumero(naoAtendida.Numero)} linkedid={naoAtendida.LinkedId} motivo=answered_by_other_extension");
                    }
                }

                // Entradas Perdida antigas (fora da janela de detecção "ao vivo") não viram
                // candidatas — só marca como vistas, sem notificar. Sem isso, todo restart do app
                // reprocessaria o histórico inteiro (agora que este método recebe a lista completa,
                // não só o lote novo do CDR) e disparia popups de chamadas perdidas de dias atrás.
                foreach (var antiga in itensCdr.Where(i =>
                             i.Tipo == Models.TipoHistoricoLigacao.Perdida &&
                             !string.IsNullOrWhiteSpace(i.UniqueId) &&
                             !_perdidasJaMostradas.Contains(i.UniqueId) &&
                             i.DataHora < DateTime.Now - _janelaDeteccaoPerdidaRecente))
                {
                    _perdidasJaMostradas.Add(antiga.UniqueId);
                    _perdidasVistas.Add(antiga.UniqueId);
                }

                // Candidatos a "Perdida" — ninguém atendeu, segundo o CDR atual. Nunca notifica
                // de primeira: exige uma janela de confirmação atrasada (Tarefa 3), e nunca avança
                // enquanto houver qualquer chamada de entrada ativa/tocando (Tarefa 2) — uma linha
                // de CDR de uma perna que já encerrou pode aparecer antes do resultado final da
                // chamada completa.
                var candidatos = itensCdr
                    .Where(i => i.Tipo == Models.TipoHistoricoLigacao.Perdida
                             && !string.IsNullOrWhiteSpace(i.UniqueId)
                             && !_perdidasJaMostradas.Contains(i.UniqueId)
                             && i.DataHora >= DateTime.Now - _janelaDeteccaoPerdidaRecente)
                    .OrderByDescending(i => i.DataHora)
                    .ToList();

                var candidatosUids = new System.Collections.Generic.HashSet<string>(
                    candidatos.Select(c => c.UniqueId), StringComparer.OrdinalIgnoreCase);

                // Uid pendente que sumiu da lista de candidatos (foi suprimido/atualizado por outra
                // sincronização antes de completar a janela de confirmação) — outro ramal atendeu.
                foreach (var uidPendente in _perdidasPendentesConfirmacao.Keys.ToList())
                {
                    if (!candidatosUids.Contains(uidPendente))
                    {
                        _perdidasPendentesConfirmacao.Remove(uidPendente);
                        RegistrarUiDiagnostico($"MISSED_NOTIFY_SUPPRESSED_ANSWERED linkedid={uidPendente} motivo=answered_by_extension");
                    }
                }

                var agora = DateTime.Now;
                var confirmadas = new System.Collections.Generic.List<Models.HistoricoLigacaoItem>();

                foreach (var cand in candidatos)
                {
                    // v2.5.0 — a perdida fica no Histórico, mas se o mesmo número já foi atendido
                    // depois (cliente retornou ou operador ligou de volta) não há o que avisar.
                    if (MissedCallPolicy.FoiAtendidaDepois(cand, itensCdr))
                    {
                        _perdidasPendentesConfirmacao.Remove(cand.UniqueId);
                        _perdidasJaMostradas.Add(cand.UniqueId);
                        _perdidasVistas.Add(cand.UniqueId);
                        RegistrarUiDiagnostico($"MISSED_NOTIFY_SUPPRESSED_ANSWERED numero={MascararNumero(cand.Numero)} linkedid={cand.LinkedId} motivo=retorno_atendido_depois");
                        continue;
                    }

                    if (!PodeNotificarChamadaPerdida(cand))
                    {
                        // PodeNotificarChamadaPerdida já logou o motivo específico do bloqueio.
                        // Não inicia nem avança a confirmação enquanto o bloqueio persistir.
                        continue;
                    }

                    if (!_perdidasPendentesConfirmacao.TryGetValue(cand.UniqueId, out var primeiraDeteccao))
                    {
                        _perdidasPendentesConfirmacao[cand.UniqueId] = agora;
                        continue;
                    }

                    if (agora - primeiraDeteccao < _janelaConfirmacaoPerdida)
                        continue; // ainda dentro da janela de confirmação

                    _perdidasPendentesConfirmacao.Remove(cand.UniqueId);
                    confirmadas.Add(cand);
                }

                if (confirmadas.Count > 0)
                {
                    // Checagem final imediatamente antes de notificar (reusa o mesmo portão
                    // central) — proteção extra caso uma nova chamada tenha começado a tocar
                    // entre a detecção e a confirmação. Também descarta duplicatas: duas
                    // "confirmadas" para o mesmo número na mesma leva só notificam uma vez.
                    var aNotificar = new System.Collections.Generic.List<Models.HistoricoLigacaoItem>();
                    var numerosNotificados = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach (var c in confirmadas)
                    {
                        if (!PodeNotificarChamadaPerdida(c))
                        {
                            _perdidasPendentesConfirmacao[c.UniqueId] = agora;
                            RegistrarUiDiagnostico($"MISSED_SUPPRESSED numero={MascararNumero(c.Numero)} linkedid={c.LinkedId} motivo=bloqueio_final");
                            continue;
                        }

                        var numNorm = PhoneNumberNormalizer.NormalizeBrazilPhone(
                            new string((c.Numero ?? string.Empty).Where(char.IsDigit).ToArray()));
                        if (!numerosNotificados.Add(numNorm))
                        {
                            _perdidasJaMostradas.Add(c.UniqueId);
                            RegistrarUiDiagnostico($"MISSED_SUPPRESSED numero={MascararNumero(c.Numero)} linkedid={c.LinkedId} motivo=duplicada");
                            continue;
                        }

                        // v2.5.0 — outra perdida do mesmo número logo depois de um popup já exibido:
                        // conta no indicador (fica como "mostrada e não vista"), sem abrir outra janela.
                        if (MissedCallPolicy.PopupRecenteParaNumero(c.Numero, _ultimoPopupPerdidaPorNumero, agora))
                        {
                            _perdidasJaMostradas.Add(c.UniqueId);
                            RegistrarUiDiagnostico($"MISSED_SUPPRESSED numero={MascararNumero(c.Numero)} linkedid={c.LinkedId} motivo=popup_recente_mesmo_numero");
                            continue;
                        }

                        aNotificar.Add(c);
                    }

                    foreach (var p in aNotificar)
                    {
                        _perdidasJaMostradas.Add(p.UniqueId);
                        var chavePopup = MissedCallPolicy.NumeroChave(p.Numero);
                        if (chavePopup.Length >= 8) _ultimoPopupPerdidaPorNumero[chavePopup] = agora;
                        RegistrarUiDiagnostico($"MISSED_NOTIFICATION_SENT numero={MascararNumero(p.Numero)} linkedid={p.LinkedId}");

                        var numNormFila = PhoneNumberNormalizer.NormalizeBrazilPhone(
                            new string((p.Numero ?? string.Empty).Where(char.IsDigit).ToArray()));
                        if (QueueAbandonoTrackerService.ObterPendente(numNormFila) != null)
                            RegistrarUiDiagnostico($"MISSED_QUEUE_NOTIFICATION_SENT numero={MascararNumero(p.Numero)} linkedid={p.LinkedId}");
                    }

                    if (aNotificar.Count > 0)
                    {
                        RegistrarUiDiagnostico($"MISSED_CALL_DETECTED count={aNotificar.Count}");
                        // v2.5.0 — um aviso por número (antes só o primeiro da leva aparecia)
                        foreach (var p in aNotificar.OrderBy(x => x.DataHora))
                            MostrarMissedCallPopup(p);
                    }
                }

                FecharAvisosNaoAtendidasResolvidos(itensCdr);
                RecalcularBadgePerdidas(itensCdr);
            }
            catch { }
        }

        // Fecha o estado pendente de fila (QueueAbandonoTrackerService) assim que o CDR confirma
        // o desfecho real de uma chamada que tinha saído da fila: atendida em algum ramal, ou
        // perdida/abandonada (que já foi importada no Histórico pelo pipeline normal de CDR acima
        // — isto só encerra o rastreamento local e evita reprocessar o mesmo número repetidamente).
        private void AtualizarPendentesFilaAposSync(System.Collections.Generic.List<Models.HistoricoLigacaoItem> itensCdr)
        {
            try
            {
                foreach (var item in itensCdr)
                {
                    var numNorm = PhoneNumberNormalizer.NormalizeBrazilPhone(
                        new string((item.Numero ?? string.Empty).Where(char.IsDigit).ToArray()));
                    if (numNorm.Length < 7) continue;

                    var pendente = QueueAbandonoTrackerService.ObterPendente(numNorm);
                    if (pendente == null || pendente.Status != QueuePendingStatus.AguardandoCdrFinal) continue;

                    // Só casa com um CDR dentro da janela plausível desta espera na fila — evita
                    // confundir com uma chamada antiga não relacionada ao mesmo número.
                    var janelaInicio = pendente.HorarioEntrada.AddSeconds(-60);
                    var janelaFim    = (pendente.HorarioSaida ?? DateTime.Now).AddMinutes(5);
                    if (item.DataHora < janelaInicio || item.DataHora > janelaFim) continue;

                    if (item.Tipo == Models.TipoHistoricoLigacao.Recebida || item.Tipo == Models.TipoHistoricoLigacao.Realizada)
                    {
                        QueueAbandonoTrackerService.MarcarFinalizada(numNorm, abandonada: false);
                        RegistrarUiDiagnostico($"QUEUE_FINAL_ANSWERED numero={MascararNumero(numNorm)} fila={pendente.Fila}");
                    }
                    else if (item.Tipo == Models.TipoHistoricoLigacao.Perdida || item.Tipo == Models.TipoHistoricoLigacao.NaoAtendidaNesseRamal)
                    {
                        QueueAbandonoTrackerService.MarcarFinalizada(numNorm, abandonada: true);
                        RegistrarUiDiagnostico($"QUEUE_FINAL_ABANDONED numero={MascararNumero(numNorm)} fila={pendente.Fila}");
                        RegistrarUiDiagnostico($"HISTORY_QUEUE_ABANDON_IMPORTED numero={MascararNumero(numNorm)} linkedid={item.LinkedId}");
                    }
                }
            }
            catch { }
        }

        // Chamado quando QueueAbandonoTrackerService detecta que um número antes esperando numa
        // fila deixou de aparecer no snapshot ao vivo (atendido ou abandonado). Em vez de esperar
        // o próximo tick do timer normal (2s/5s), dispara uma recheck acelerada do CDR em 3s, mais
        // 3s (6s) e mais 4s (10s) — pára assim que o desfecho for confirmado.
        private void OnClienteSaiuDaFila(QueuePendingCall call)
        {
            RegistrarUiDiagnostico($"QUEUE_FINAL_CHECK_START numero={MascararNumero(call.NumeroNormalizado)} fila={call.Fila}");
            _ = ExecutarRecheckAceleradoFilaAsync(call.NumeroNormalizado);
        }

        private async Task ExecutarRecheckAceleradoFilaAsync(string numeroNormalizado)
        {
            int[] atrasosMs = { 3000, 3000, 4000 }; // 3s, +3s (=6s), +4s (=10s)
            foreach (var atraso in atrasosMs)
            {
                try { await Task.Delay(atraso); } catch { return; }
                if (!IsLoaded) return;

                try { await ExecutarSyncCdrAsync(silencioso: true); } catch { }

                if (QueueAbandonoTrackerService.EstaResolvida(numeroNormalizado))
                    return;
            }

            RegistrarUiDiagnostico($"QUEUE_FINAL_CDR_NOT_READY numero={MascararNumero(numeroNormalizado)} motivo=sem_confirmacao_apos_recheck_acelerado");
            // Segue o polling normal (timer de 2s/5s do Histórico) até a válvula de segurança de
            // 10 min do IssabelCdrService — que é só o último recurso, não o fluxo normal.
        }

        // Recebe os snapshots de "Filas em Tempo Real" (mesmo dado usado por ExisteClienteNaFilaAoVivo)
        // e repassa ao rastreador de estado pendente de fila, que detecta o momento exato em que
        // cada número deixa de aparecer esperando (Tarefa: registrar abandono real assim que ocorre).
        private void OnFilasChangedAtualizaTrackerFila()
        {
            try
            {
                var svc = AmiMonitorService.Current;
                if (svc == null) return;

                var snapshot = svc.Filas
                    .SelectMany(f => f.Clientes.Select(c => (Numero: c.Numero, Fila: f.Fila)))
                    .ToList();
                QueueAbandonoTrackerService.ProcessarSnapshot(snapshot);
            }
            catch { }
        }

        private void ConfigurarRastreamentoFilaAoVivo()
        {
            try
            {
                var svc = AmiMonitorService.Current;
                if (svc == null) return;
                svc.FilasChanged -= OnFilasChangedAtualizaTrackerFila;
                svc.FilasChanged += OnFilasChangedAtualizaTrackerFila;

                QueueAbandonoTrackerService.SaiuDaFila -= OnClienteSaiuDaFilaDispatch;
                QueueAbandonoTrackerService.SaiuDaFila += OnClienteSaiuDaFilaDispatch;
            }
            catch { }
        }

        private void OnClienteSaiuDaFilaDispatch(QueuePendingCall call)
        {
            Dispatcher.BeginInvoke(new Action(() => OnClienteSaiuDaFila(call)));
        }

        // Badge = quantas chamadas perdidas já notificadas ainda existem como Perdida no CDR
        // atual e ainda não foram vistas pelo usuário. Recalculado (não incrementado) a cada
        // sincronização, para acompanhar automaticamente qualquer duplicata removida/unificada
        // pelo refresh automático (Tarefa 8).
        private void RecalcularBadgePerdidas(System.Collections.Generic.List<Models.HistoricoLigacaoItem> itensCdr)
        {
            var count = itensCdr.Count(i =>
                i.Tipo == Models.TipoHistoricoLigacao.Perdida &&
                !string.IsNullOrWhiteSpace(i.UniqueId) &&
                _perdidasJaMostradas.Contains(i.UniqueId) &&
                !_perdidasVistas.Contains(i.UniqueId) &&
                // v2.5.0 — a perdida continua no Histórico, mas deixa de ser pendência quando o
                // mesmo número foi atendido depois (antes ela sumia da lista e do contador).
                !MissedCallPolicy.FoiAtendidaDepois(i, itensCdr));

            if (count != _badgePendentes)
            {
                AtualizarBadgePerdidas(count);
                RegistrarUiDiagnostico($"HISTORY_BADGE_RECALCULATED total={count}");
            }
        }

        private void AtualizarNavSelecionada()
        {
            if (btnNavDiscagem == null || MainTabs == null) return;
            var botoes = new[] { btnNavDiscagem, btnNavContatos, btnNavHistorico, btnNavConfiguracoes, btnNavDashboard };

            // v2.5.0: a cor da aba ativa (pílula em degradê, texto branco) vem do estilo TopNavButton
            // pelo Tag="active"; nada de cor local aqui, senão ela encobre o estilo.
            for (int i = 0; i < botoes.Length; i++)
            {
                if (botoes[i] == null) continue;
                botoes[i].Tag = MainTabs.SelectedIndex == i ? "active" : null;
                botoes[i].ClearValue(Button.BackgroundProperty);
                botoes[i].ClearValue(Button.ForegroundProperty);
                botoes[i].ClearValue(Button.BorderBrushProperty);
                botoes[i].ClearValue(Button.BorderThicknessProperty);
                botoes[i].ClearValue(Button.FontWeightProperty);
            }
        }

        private void AnimarAbaAtual()
        {
            if (MainTabs?.SelectedContent is not FrameworkElement conteudo) return;
            conteudo.Opacity = 0;
            conteudo.RenderTransform = new TranslateTransform(0, 10);
            conteudo.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
            conteudo.RenderTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(180)));
        }

        private async void GridHistoricoShell_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (gridHistoricoShell != null && gridHistoricoShell.SelectedItem is HistoricoLigacaoItem item && !string.IsNullOrWhiteSpace(item.Numero))
                await IniciarLigacaoDoHistoricoAsync(item.Numero, item);
        }

        private async void BtnLigar_Click(object sender, RoutedEventArgs e) => await IniciarLigacaoAsync(txtNumero.Text);

        // ═══ v2.6.1 — vigia do microfone fora da chamada ═══════════════════════════════════════
        // Verifica ao abrir, a cada 60 s e sempre que um dispositivo de áudio entra/sai: headset
        // desconectado, desativado, mudo no Windows, bloqueado pela privacidade, volume baixo ou
        // microfone diferente do fone. Mostra o aviso ANTES da próxima ligação.
        private System.Windows.Threading.DispatcherTimer? _timerSaudeMic;
        private string _assinaturaProblemaMic = string.Empty;
        private string _assinaturaBannerFechado = string.Empty;
        private bool _verificandoMic;

        private void IniciarVigiaMicrofone()
        {
            MicrofoneService.IniciarMonitoramento();
            MicrofoneService.DispositivosMudaram += () => NaUi(() => { _ = VerificarMicrofoneOciosoAsync("dispositivos_mudaram"); _ = VerificarToqueOciosoAsync("dispositivos_mudaram"); });
            _timerSaudeMic = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
            _timerSaudeMic.Tick += (_, __) => { _ = VerificarMicrofoneOciosoAsync("periodico"); _ = VerificarToqueOciosoAsync("periodico"); };
            _timerSaudeMic.Start();
            var inicial = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
            inicial.Tick += (_, __) => { inicial.Stop(); _ = VerificarMicrofoneOciosoAsync("inicio"); _ = VerificarToqueOciosoAsync("inicio"); };
            inicial.Start();
        }

        private async System.Threading.Tasks.Task VerificarMicrofoneOciosoAsync(string motivo)
        {
            if (_verificandoMic || _sipService.IsInCall) return;   // durante a chamada quem avisa é a tela da chamada
            _verificandoMic = true;
            try
            {
                var cfg = SipConfig.CarregarSalva();
                if (cfg == null) return;
                var saude = await MicrofoneService.ComLimiteDeTempo<SaudeMicrofone>(() => MicrofoneService.VerificarMicrofone(
                    cfg.AudioInputDevice, cfg.AudioInputDeviceId, cfg.CallOutputDevice, cfg.CallOutputDeviceId));
                if (saude == null) return;

                // mesmo headset em outra porta USB: grava o nome/ID novos sem incomodar o operador
                if (saude.Resolucao.Situacao == SituacaoDispositivo.Renomeado && saude.Resolucao.Escolhido is { } novo)
                {
                    var antigo = cfg.AudioInputDevice;
                    RegistrarUiDiagnostico($"MIC_RENOMEADO_OCIOSO de=\"{antigo}\" para=\"{novo.Nome}\"");
                    _ = System.Threading.Tasks.Task.Run(() => SipConfig.AtualizarDispositivoRenomeado(false, antigo, novo.Nome, novo.Id));
                }

                if (saude.Ok)
                {
                    if (_assinaturaProblemaMic.Length > 0)
                    {
                        RegistrarUiDiagnostico($"MIC_OK_NOVAMENTE motivo={motivo} microfone=\"{saude.Resolucao.NomeEmUso}\"");
                        LogHelper.Sip($"MIC_OK_NOVAMENTE | motivo={motivo} {saude.Resumo()}");
                        txtStatus.Text = $"Microfone OK: {saude.Resolucao.NomeEmUso}";
                    }
                    _assinaturaProblemaMic = string.Empty;
                    _assinaturaBannerFechado = string.Empty;
                    bannerMicrofone.Visibility = Visibility.Collapsed;
                    MostrarBannerToqueSeNecessario();   // v2.6.2 — microfone ok: o banner fica livre para o toque
                    return;
                }

                var assinatura = string.Join(",", saude.Problemas) + "|" + saude.Resolucao.NomeEmUso;
                var grave = saude.Grave;
                var titulo = grave ? "Problema no microfone — o cliente pode não te ouvir" : "Atenção ao microfone";
                var texto = saude.TextoParaOperador();
                bannerMicrofone.Background = new SolidColorBrush(grave ? Color.FromRgb(0xFE, 0xF2, 0xF2) : Color.FromRgb(0xFF, 0xFB, 0xEB));
                bannerMicrofone.BorderBrush = new SolidColorBrush(grave ? Color.FromRgb(0xFC, 0xA5, 0xA5) : Color.FromRgb(0xFC, 0xD3, 0x4D));
                txtBannerMicIcone.Foreground = new SolidColorBrush(grave ? Color.FromRgb(0xDC, 0x26, 0x26) : Color.FromRgb(0xD9, 0x77, 0x06));
                txtBannerMicTitulo.Foreground = new SolidColorBrush(grave ? Color.FromRgb(0x99, 0x1B, 0x1B) : Color.FromRgb(0x92, 0x40, 0x0E));
                txtBannerMicTexto.Foreground = new SolidColorBrush(grave ? Color.FromRgb(0x7F, 0x1D, 0x1D) : Color.FromRgb(0x78, 0x35, 0x0F));
                txtBannerMicTitulo.Text = titulo;
                txtBannerMicTexto.Text = texto;
                bannerMicrofone.Visibility = assinatura == _assinaturaBannerFechado ? Visibility.Collapsed : Visibility.Visible;
                _bannerMostraToque = false;   // v2.6.2 — o banner agora é do microfone

                if (assinatura != _assinaturaProblemaMic)
                {
                    _assinaturaProblemaMic = assinatura;
                    LogHelper.Warn($"MIC_PROBLEMA_OCIOSO | motivo={motivo} {saude.Resumo()}");
                    RegistrarUiDiagnostico($"MIC_PROBLEMA_OCIOSO motivo={motivo} problemas={string.Join(",", saude.Problemas)}");
                    if (grave) MostrarAvisoDiscreto(titulo, texto);
                }
            }
            catch { }
            finally { _verificandoMic = false; }
        }

        private void BtnBannerMicConfigurar_Click(object sender, RoutedEventArgs e)
        {
            NavConfiguracoes_Click(sender, e);
        }

        private void BtnBannerMicFechar_Click(object sender, RoutedEventArgs e)
        {
            if (_bannerMostraToque) _assinaturaToqueFechado = _assinaturaProblemaToque;
            else _assinaturaBannerFechado = _assinaturaProblemaMic;
            bannerMicrofone.Visibility = Visibility.Collapsed;
        }

        // ── v2.6.2 — toque sem som (saída do toque no mudo/volume 0 no Windows ou no Mixer) ─────
        // Caso real: ramal 100, 11/11/2026 — o "Alto-falantes (Realtek)" estava no mudo do Windows; o
        // toque saía no dispositivo certo e ninguém ouvia. Avisa ANTES da próxima chamada, no mesmo
        // banner do microfone (o microfone tem prioridade: é ele que o cliente precisa ouvir).
        private string _assinaturaProblemaToque = string.Empty;
        private string _assinaturaToqueFechado = string.Empty;
        private string? _avisoToque;
        private bool _bannerMostraToque;
        private bool _verificandoToque;

        private async System.Threading.Tasks.Task VerificarToqueOciosoAsync(string motivo)
        {
            if (_verificandoToque || _sipService.IsInCall) return;
            _verificandoToque = true;
            try
            {
                var cfg = SipConfig.CarregarSalva();
                var (nome, id) = AudioDeviceService.ConfiguracaoToque(cfg, ConfiguracaoAudioService.Carregar());
                var volumeApp = cfg != null && cfg.RingVolume > 0 ? cfg.RingVolume / 100f : 0.8f;
                var estado = await MicrofoneService.ComLimiteDeTempo<EstadoSaidaToque>(() => EstadoSaidaToque.LerSaidaDoToque(nome, id));
                if (estado == null) return;
                var aviso = estado.Aviso(volumeApp);
                if (aviso == null)
                {
                    if (_avisoToque != null)
                    {
                        LogHelper.Sip($"RING_OUTPUT_OK_NOVAMENTE | motivo={motivo} {estado.Resumo()}");
                        txtStatus.Text = $"Toque OK: {estado.Dispositivo}";
                    }
                    _avisoToque = null; _assinaturaProblemaToque = string.Empty; _assinaturaToqueFechado = string.Empty;
                    if (_bannerMostraToque) { _bannerMostraToque = false; bannerMicrofone.Visibility = Visibility.Collapsed; }
                    return;
                }
                _avisoToque = aviso;
                var assinatura = estado.Resumo();
                if (assinatura != _assinaturaProblemaToque)
                {
                    _assinaturaProblemaToque = assinatura;
                    LogHelper.Warn($"RING_OUTPUT_SILENT_OCIOSO | motivo={motivo} {estado.Resumo()} volume_toque={volumeApp:F2}");
                    RegistrarUiDiagnostico($"RING_OUTPUT_SILENT_OCIOSO motivo={motivo} dispositivo=\"{estado.Dispositivo}\"");
                    MostrarAvisoDiscreto("Chamadas sem toque", aviso);
                }
                MostrarBannerToqueSeNecessario();
            }
            catch { }
            finally { _verificandoToque = false; }
        }

        private void MostrarBannerToqueSeNecessario()
        {
            try
            {
                if (_avisoToque == null || _assinaturaProblemaMic.Length > 0) return;   // microfone com problema tem prioridade
                if (_assinaturaProblemaToque == _assinaturaToqueFechado) { if (_bannerMostraToque) bannerMicrofone.Visibility = Visibility.Collapsed; return; }
                bannerMicrofone.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xFB, 0xEB));
                bannerMicrofone.BorderBrush = new SolidColorBrush(Color.FromRgb(0xFC, 0xD3, 0x4D));
                txtBannerMicIcone.Foreground = new SolidColorBrush(Color.FromRgb(0xD9, 0x77, 0x06));
                txtBannerMicTitulo.Foreground = new SolidColorBrush(Color.FromRgb(0x92, 0x40, 0x0E));
                txtBannerMicTexto.Foreground = new SolidColorBrush(Color.FromRgb(0x78, 0x35, 0x0F));
                txtBannerMicTitulo.Text = "Chamadas recebidas sem toque";
                txtBannerMicTexto.Text = _avisoToque + " Corrija no ícone de som do Windows.";
                bannerMicrofone.Visibility = Visibility.Visible;
                _bannerMostraToque = true;
            }
            catch { }
        }

        private CallWindow CriarTelaDeChamada(string numero, string status, string numeroTelefone = "")
        {
            var call = new CallWindow(numero, status) { NumeroTelefone = numeroTelefone ?? string.Empty };
            call.OnHangupRequested += () => _sipService.Desligar();
            call.OnBlindTransferRequested += BlindTransferRequested;
            call.OnAttendedTransferRequested += AttendedTransferRequested;
            call.OnAddParticipantRequested += AddParticipantRequested;
            call.OnRecordingToggleRequested += RecordingToggleRequested;
            call.OnDtmfKeyboardRequested += DtmfKeyboardRequested;
            call.OnHoldToggleRequested += HoldToggleRequested;
            call.OnMuteToggleRequested += mudo => _sipService.MutarMicrofone(mudo);
            call.OnAudioRouteRequested += AudioRouteRequested;
            call.OnOpenConferenceParticipantsRequested += OpenConferenceParticipantsRequested;
            call.OnWhatsAppRequested += numero => AbrirTelaWhatsApp(numero, "chamada");
            call.OnRemoverAtendenteRequested += async ramal => await RemoverAtendenteDaLigacaoAsync(call, ramal);

            // v2.6.1 — aviso de microfone e medidor de nível na tela da chamada
            call.OnUsarMicrofoneAlternativoRequested += () => _sipService.UsarMicrofoneAlternativo();
            call.MostrarAlertaMicrofone(_sipService.AlertaMicrofoneAtual);
            var medidor = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            string micMostrado = string.Empty;
            medidor.Tick += (_, __) =>
            {
                try
                {
                    var emChamada = _sipService.IsInCall;
                    call.AtualizarNivelMicrofone(emChamada ? _sipService.NivelMicrofoneDb : -120.0, !emChamada);
                    var mic = _sipService.MicrofoneEmUso;
                    if (mic != micMostrado) { micMostrado = mic; call.DefinirMicrofoneEmUso(mic); }
                }
                catch { }
            };
            medidor.Start();
            call.Closed += (_, __) => { try { medidor.Stop(); } catch { } };
            return call;
        }

        // ── v2.5.0: privacidade após "Puxar ligação" em conferência ──────────────────
        private bool? _podeRemoverAtendente;       // consultado na API uma vez por abertura do app
        private bool _removendoAtendente;

        private string NomeDoRamal(string ramal)
        {
            try
            {
                var r = AmiMonitorService.Current?.Ramais.FirstOrDefault(x => x.Ramal == ramal);
                if (r != null && !string.IsNullOrWhiteSpace(r.Nome)) return r.Nome;
                return ContatoStorageService.ResolverNomePorNumero(ramal);
            }
            catch { return ramal; }
        }

        // v2.5.0 — fim de conversa que o softphone não percebe sozinho.
        //  • Conferência sem cliente: o cliente desligou e este ramal ficou na sala do PABX (a sala
        //    não termina sozinha). Depois de 2 leituras seguidas sem cliente/convidado, a chamada é
        //    encerrada aqui. Só vale se já houve cliente nesta conferência — o operador que entra
        //    primeiro e espera os demais não é desligado.
        //  • Sessão órfã: o app acha que está em ligação, mas o PABX não tem mais nenhum canal
        //    deste ramal (o aviso de desligar se perdeu). Depois de 3 leituras seguidas, encerra.
        private bool _confTeveCliente;
        private int _confLeiturasSemCliente, _leiturasSemCanalNoPabx;
        private DateTime _inicioChamadaVista = DateTime.MinValue;
        private bool _lendoEstadoDaChamada;

        internal static bool DeveEncerrarConferenciaSemCliente(bool emConferencia, bool haClienteOuConvidado, ref bool teveCliente, ref int leiturasSemCliente)
        {
            if (!emConferencia) { teveCliente = false; leiturasSemCliente = 0; return false; }
            if (haClienteOuConvidado) { teveCliente = true; leiturasSemCliente = 0; return false; }
            if (!teveCliente) return false;
            return ++leiturasSemCliente >= 2;
        }

        private void ZerarVigiaDaChamada()
        {
            _confTeveCliente = false; _confLeiturasSemCliente = 0; _leiturasSemCanalNoPabx = 0; _inicioChamadaVista = DateTime.MinValue;
        }

        private async Task AtualizarParticipantesDaLigacaoAsync(bool lerChamadas)
        {
            if (_lendoEstadoDaChamada) return;
            _lendoEstadoDaChamada = true;
            try
            {
                var call = _activeCallWindow as CallWindow;
                if (call == null || !_sipService.IsInCall) { ZerarVigiaDaChamada(); return; }
                if (_inicioChamadaVista == DateTime.MinValue) _inicioChamadaVista = DateTime.Now;
                if (lerChamadas) { try { await _sipService.ListarChamadasAtivasAsync(); } catch { return; } }
                if (!ReferenceEquals(call, _activeCallWindow) || !_sipService.IsInCall) return;
                if (_sipService.FonteChamadasAtivas != "Waven API") return;   // sem leitura confiável dos canais: não decide nada

                var haCliente = _sipService.ParticipantesDaMinhaLigacao.Any(p => p.Tipo != "atendente");
                if (DeveEncerrarConferenciaSemCliente(_sipService.EmConferenciaAgora, haCliente, ref _confTeveCliente, ref _confLeiturasSemCliente))
                {
                    RegistrarUiDiagnostico("CONF_ENCERRADA_SEM_CLIENTE | cliente desligou; encerrando a chamada deste ramal");
                    ZerarVigiaDaChamada();
                    try { call.DefinirStatus("Cliente desligou"); } catch { }
                    _sipService.Desligar();
                    return;
                }
                if (_sipService.MeuRamalTemCanalNoPabx == false && (DateTime.Now - _inicioChamadaVista) > TimeSpan.FromSeconds(15))
                {
                    if (++_leiturasSemCanalNoPabx >= 3)
                    {
                        RegistrarUiDiagnostico("CALL_SESSAO_ORFA_ENCERRADA | o PABX nao tem mais canal deste ramal; encerrando a sessao local");
                        ZerarVigiaDaChamada();
                        try { call.DefinirStatus("Chamada encerrada"); } catch { }
                        _sipService.Desligar();
                        return;
                    }
                }
                else _leiturasSemCanalNoPabx = 0;

                var participantes = _sipService.ParticipantesDaMinhaLigacao;
                if (participantes.Count > 0 && _podeRemoverAtendente == null)
                {
                    var cfg = SipConfig.CarregarSalva();
                    var meu = (string.IsNullOrWhiteSpace(cfg?.Ramal) ? cfg?.Login : cfg?.Ramal) ?? string.Empty;
                    _podeRemoverAtendente = await WavenApiService.PodeRemoverAtendenteAsync(meu);
                    RegistrarUiDiagnostico($"CONF_REMOVER_PERMISSAO ramal={meu} pode={_podeRemoverAtendente}");
                }
                call.AtualizarParticipantes(participantes, _podeRemoverAtendente == true, NomeDoRamal);
            }
            catch { }
            finally { _lendoEstadoDaChamada = false; }
        }

        private async Task RemoverAtendenteDaLigacaoAsync(CallWindow call, string ramalAlvo)
        {
            if (_removendoAtendente) return;
            _removendoAtendente = true;
            try
            {
                var nome = NomeDoRamal(ramalAlvo);
                var quem = string.IsNullOrWhiteSpace(nome) || nome == ramalAlvo ? $"o ramal {ramalAlvo}" : $"{nome} (ramal {ramalAlvo})";
                var resp = MessageBox.Show(call,
                    $"Remover {quem} desta ligação?\n\nEle será desconectado e deixará de ouvir a conversa. Você e o cliente continuam falando normalmente.",
                    "Remover atendente", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
                if (resp != MessageBoxResult.Yes) return;

                var cfg = SipConfig.CarregarSalva();
                var meu = (string.IsNullOrWhiteSpace(cfg?.Ramal) ? cfg?.Login : cfg?.Ramal) ?? string.Empty;
                call.MostrarAvisoParticipantes("Removendo o atendente e conferindo no PABX…");
                var (ok, mensagem) = await WavenApiService.RemoverAtendenteAsync(meu, ramalAlvo);
                RegistrarUiDiagnostico($"CONF_REMOVER_ATENDENTE alvo={ramalAlvo} ok={ok} msg={mensagem}");
                call.MostrarAvisoParticipantes(mensagem);
                await AtualizarParticipantesDaLigacaoAsync(lerChamadas: true);
            }
            catch (Exception ex) { try { call.MostrarAvisoParticipantes("Não foi possível remover: " + ex.Message); } catch { } }
            finally { _removendoAtendente = false; }
        }

        private async void BlindTransferRequested()
        {
            if (!_sipService.IsInCall) { MessageBox.Show("Não há chamada ativa para transferir.", "Waven VoIP"); return; }
            // v2.5.0 — ramais online direto na tela: escolher + "Transferir" = 2 cliques.
            var (escolhido, ramalDaLista) = await EscolherDestinoAsync("Transferência cega", "A ligação vai direto para o destino, sem você falar antes", "Transferir", "\uE8AB");
            if (string.IsNullOrWhiteSpace(escolhido) || !_sipService.IsInCall) return;

            var destinoFinal = await PrepararDestinoTransferenciaAsync(escolhido, "transferência cega");
            if (string.IsNullOrWhiteSpace(destinoFinal)) return;

            // Ramal escolhido e confirmado na própria lista não pede uma segunda confirmação;
            // número digitado/externo continua passando pela confirmação de sempre.
            if (!ramalDaLista)
            {
                var displayDestino = ResolverDisplayChamada(destinoFinal);
                var confirm = new BlindTransferWindow(displayDestino) { Owner = (_activeCallWindow as Window) ?? this };
                confirm.ShowDialog();
                if (!confirm.Confirmado) return;
            }
            RegistrarUiDiagnostico($"TRANSFER_CEGA destino_ramal_da_lista={ramalDaLista}");

            // v2.4.0 — investigação de travamento: TransferenciaCega envia DTMF passo a passo com
            // Thread.Sleep(220/900ms) entre dígitos (protocolo Issabel: ##+ramal) — chamado direto
            // daqui (sem Task.Run) travava a UI por ~1,5-2,5s a cada transferência cega. A lógica
            // de envio de DTMF em si não muda; só passa a rodar fora da UI thread.
            bool ok = await Task.Run(() => _sipService.TransferenciaCega(destinoFinal));
            if (!ok) MessageBox.Show("Não foi possível completar a transferência cega.", "Waven VoIP");
        }

        private async void AttendedTransferRequested()
        {
            if (!_sipService.IsInCall) { MessageBox.Show("Não há chamada ativa para transferir.", "Waven VoIP"); return; }
            var (escolhido, _) = await EscolherDestinoAsync("Transferência assistida", "Você fala com o destino antes de passar a ligação", "Chamar", "\uE8AB");
            if (string.IsNullOrWhiteSpace(escolhido) || !_sipService.IsInCall) return;

            var destinoFinal = await PrepararDestinoTransferenciaAsync(escolhido, "transferência assistida");
            if (string.IsNullOrWhiteSpace(destinoFinal)) return;

            // v2.4.0 — mesma correção de UI blocking da transferência cega (ver comentário lá):
            // TransferenciaAssistida também envia DTMF com Thread.Sleep entre dígitos.
            bool ok = await Task.Run(() => _sipService.TransferenciaAssistida(destinoFinal));
            if (!ok) { MessageBox.Show("Não foi possível iniciar a transferência assistida.", "Waven VoIP"); return; }
            AbrirControleTransferenciaAssistida(destinoFinal);
        }

        // v2.5.0 — tela única de escolha de destino (ramais online + buscar contato + digitar).
        // Não é mais modal: a janela fica sobre a chamada, mas o resto do sistema (Discagem,
        // Histórico, Contatos, Dashboard) continua navegável enquanto ela está aberta.
        private EscolherDestinoWindow? _escolhaDestinoAberta;

        private async Task<(string? destino, bool ramalDaLista)> EscolherDestinoAsync(string titulo, string subtitulo, string textoConfirmar, string glifo)
        {
            try
            {
                if (_escolhaDestinoAberta != null)
                {
                    try { _escolhaDestinoAberta.Activate(); } catch { }
                    return (null, false);
                }
                var cfg = SipConfig.CarregarSalva();
                var meuRamal = string.IsNullOrWhiteSpace(cfg?.Ramal) ? cfg?.Login : cfg?.Ramal;
                var janela = new EscolherDestinoWindow(titulo, subtitulo, meuRamal ?? string.Empty, textoConfirmar, glifo) { Owner = (_activeCallWindow as Window) ?? this };
                _escolhaDestinoAberta = janela;
                bool ok;
                try { ok = await janela.MostrarAsync(); }
                finally { _escolhaDestinoAberta = null; }
                if (!ok || string.IsNullOrWhiteSpace(janela.ValorDigitado)) return (null, false);
                return (janela.ValorDigitado, janela.EscolheuRamalDaLista);
            }
            catch (Exception ex)
            {
                TratarErroSemTravamento(ex, "Não foi possível abrir a tela de escolha do destino.");
                return (null, false);
            }
        }

        private async Task<string?> PrepararDestinoTransferenciaAsync(string destinoDigitado, string tipoTransferencia)
        {
            var destinoBruto = DialPlanService.NormalizarNumero(destinoDigitado);
            var destino = PhoneNumberNormalizer.NormalizeBrazilPhone(destinoBruto);
            if (!string.Equals(destino, destinoBruto, StringComparison.Ordinal))
                RegistrarUiDiagnostico($"TRANSFER_NUMBER_NORMALIZED tipo={tipoTransferencia} entrada={destinoBruto} saida={destino}");
            if (string.IsNullOrWhiteSpace(destino)) return null;

            if (DialPlanService.EhRamalInterno(destino))
                return destino;

            var config = SipConfig.CarregarSalva() ?? new SipConfig();
            config.AplicarPadroes();

            if (!config.PermitirTransferenciaExterna)
            {
                MessageBox.Show("A transferência para número externo está desativada nas configurações.\n\nUse apenas ramais internos ou ative a opção em Configurações.", "Waven VoIP", MessageBoxButton.OK, MessageBoxImage.Warning);
                return null;
            }

            var saida = await AbrirSeletorSaidaAsync(destino);
            if (saida == null) return null;

            return DialPlanService.AplicarRegraDeDiscagem(destino, saida.Value);
        }

        private void AddParticipantRequested()
        {
            try
            {
                var config = SipConfig.CarregarSalva() ?? new SipConfig();
                var salaPadrao = string.IsNullOrWhiteSpace(config.SalaConferenciaIssabel) ? "800" : config.SalaConferenciaIssabel;

                if (_conferenceControlWindow != null && _conferenceControlWindow.IsVisible)
                {
                    _conferenceControlWindow.Activate();
                    return;
                }

                _conferenceControlWindow = new ConferenceControlWindow(salaPadrao)
                {
                    Owner = (_activeCallWindow as Window) ?? this
                };

                _conferenceControlWindow.OnAddParticipantAsync += async (numero, sala) =>
                {
                    var cfg = SipConfig.CarregarSalva() ?? new SipConfig();
                    var salaSistema = string.IsNullOrWhiteSpace(cfg.SalaConferenciaIssabel) ? "800" : cfg.SalaConferenciaIssabel.Trim();
                    RegistrarUiDiagnostico($"CONF UI ADD solicitado numero={numero} salaPadraoSistema={salaSistema}");
                    // sempreAbrirSeletor=true: garante que o usuário escolha a rota manualmente
                    // para cada participante externo, evitando uso automático de rota incorreta.
                    return await AdicionarParticipanteNaChamadaAsync(numero, false, sempreAbrirSeletor: true);
                };

                _conferenceControlWindow.OnRefreshRequested += () => RegistrarUiDiagnostico("CONF UI REFRESH solicitado");
                _conferenceControlWindow.OnListarPresencaAsync = async () =>
                {
                    await _sipService.ListarChamadasAtivasAsync();
                    return _sipService.ParticipantesNaSala;
                };
                _conferenceControlWindow.OnMuteRequested += async numero =>
                {
                    RegistrarUiDiagnostico($"CONF UI MUTE_REQUEST numero={numero}");
                    var config = SipConfig.CarregarSalva() ?? new SipConfig();
                    var sala = string.IsNullOrWhiteSpace(config.SalaConferenciaIssabel) ? "800" : config.SalaConferenciaIssabel.Trim();
                    bool ok = await _sipService.MutarParticipanteConferenciaAsync(numero, true, sala);
                    RegistrarUiDiagnostico($"CONF UI MUTE_OK={ok} numero={numero} erro={_sipService.LastConferenceError}");
                };
                _conferenceControlWindow.OnRemoveRequested += async numero =>
                {
                    RegistrarUiDiagnostico($"CONF UI REMOVE_REQUEST numero={numero}");
                    bool ok = await _sipService.DesligarParticipanteConferenciaAsync(numero);
                    RegistrarUiDiagnostico($"CONF UI REMOVE_{(ok ? "OK" : "FAIL")} numero={numero} erro={_sipService.LastConferenceError}");
                    if (ok)
                        Dispatcher.Invoke(() => _conferenceControlWindow?.MarcarParticipanteRemovido(numero));
                };
                _conferenceControlWindow.OnJoinCurrentCallAsync += async sala =>
                {
                    RegistrarUiDiagnostico($"CONF UI JOIN chamada atual sala={sala}");
                    return await _sipService.MoverChamadaAtualParaConferenciaIssabelAsync(sala);
                };
                _conferenceControlWindow.OnMuteHostRequested += isMuted =>
                {
                    try
                    {
                        using var enumerator = new MMDeviceEnumerator();
                        using var mic = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
                        mic.AudioEndpointVolume.Mute = isMuted;
                        RegistrarUiDiagnostico($"CONF HOST MUTE isMuted={isMuted}");
                    }
                    catch (Exception ex)
                    {
                        RegistrarUiDiagnostico($"CONF HOST MUTE ERRO {ex.Message}");
                    }
                };
                _autoJoinFired = false;
                _conferenceControlWindow.Closed += (_, __) => { _conferenceControlWindow = null; _autoJoinFired = false; };
                _conferenceControlWindow.Show();
            }
            catch (Exception ex)
            {
                RegistrarUiDiagnostico("CONF UI ERRO abrir janela=" + ex.Message);
                MessageBox.Show("Não foi possível abrir a janela de conferência:\n\n" + ex.Message, "Waven VoIP");
            }
        }

        private void AbrirControleTransferenciaAssistida(string destino)
        {
            var displayDestino = ResolverDisplayChamada(destino);
            var controle = new TransferControlWindow(displayDestino, _activeCallWindow?.NomeNumeroAtual) { Owner = this };
            // os comandos de transferência enviam teclas com pausas — rodam fora da interface
            controle.OnReturnRequested += async () =>
            {
                try
                {
                    bool voltou = await Task.Run(() => _sipService.VoltarTransferenciaAssistida());
                    MessageBox.Show(voltou ? "Comando para voltar à chamada original enviado." : "Não foi possível enviar o retorno. Tente * no teclado.", "Waven VoIP");
                }
                catch { }
            };
            controle.OnCompleteRequested += () => Task.Run(() => { try { _sipService.ConcluirTransferenciaAssistida(); } catch { } });
            controle.OnStarRequested += () => Task.Run(() => { try { _sipService.EnviarSequenciaDtmf("*"); } catch { } });
            controle.Show();
        }

        private async Task<bool> AdicionarParticipanteNumeroFinalConferenciaAsync(string numeroFinal, string sala)
        {
            if (!_sipService.IsInCall) return false;
            numeroFinal = numeroFinal?.Trim() ?? string.Empty;
            sala = string.IsNullOrWhiteSpace(sala) ? "800" : sala.Trim();
            if (string.IsNullOrWhiteSpace(numeroFinal)) return false;

            RegistrarUiDiagnostico($"CONF ADD INICIO numeroFinal={numeroFinal} sala={sala}");
            bool ok = await _sipService.AdicionarParticipanteConferenciaIssabelAsync(numeroFinal, sala);
            RegistrarUiDiagnostico($"CONF ADD FIM numeroFinal={numeroFinal} sala={sala} ok={ok} erro={_sipService.LastConferenceError}");
            return ok;
        }

        private async Task<bool> AdicionarParticipanteNaChamadaAsync(string numero, bool mostrarMensagem = true, bool sempreAbrirSeletor = false)
        {
            if (!_sipService.IsInCall) { if (mostrarMensagem) MessageBox.Show("Não há chamada ativa para adicionar participante.", "Waven VoIP"); return false; }

            numero = numero?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(numero)) return false;

            // Strip country code 55 and add 9th digit for old mobiles before route selection
            var numeroBrasil = PhoneNumberNormalizer.NormalizeBrazilPhone(numero);
            if (!string.Equals(numeroBrasil, numero, StringComparison.Ordinal))
                RegistrarUiDiagnostico($"CONFERENCE_NUMBER_NORMALIZED origem=adicionar_participante entrada={numero} saida={numeroBrasil}");
            numero = numeroBrasil;

            string numeroFinal = numero;

            if (!DialPlanService.EhRamalInterno(numero))
            {
                // Para conferência (sempreAbrirSeletor=true), sempre abre o seletor mesmo se o número
                // tiver um prefixo de rota aparente. Isso evita que área codes começando com 1/2/3
                // sejam erroneamente detectados como prefixo de tronco, além de garantir que o
                // usuário SEMPRE escolha a rota manualmente para cada participante.
                var numSemPrefixo = sempreAbrirSeletor
                    ? DialPlanService.RemoverPrefixoDeRota(numero)
                    : numero;
                var jaTemPrefixo = !sempreAbrirSeletor &&
                                   DialPlanService.ObterSaidaPeloPrefixo(numero) != null &&
                                   numero.Length > 5;

                if (!jaTemPrefixo)
                {
                    RegistrarUiDiagnostico($"CONF ADD SELETOR_ABERTURA numOriginal={numero} numSemPrefixo={numSemPrefixo} sempreAbrirSeletor={sempreAbrirSeletor}");
                    var seletor = await AbrirSeletorSaidaAsync(numSemPrefixo);
                    if (seletor == null)
                    {
                        RegistrarUiDiagnostico($"CONF ADD CANCELADO numOriginal={numero} motivo=seletor_cancelado_pelo_usuario");
                        return false;
                    }
                    var tronco = DialPlanService.NomeSaida(seletor.Value);
                    numeroFinal = DialPlanService.AplicarRegraDeDiscagem(numSemPrefixo, seletor.Value);
                    RegistrarUiDiagnostico($"CONF ADD ROTA_ESCOLHIDA numOriginal={numero} tronco={tronco} numeroFinal={numeroFinal}");
                }
            }

            var config = SipConfig.CarregarSalva() ?? new SipConfig();
            var sala = string.IsNullOrWhiteSpace(config.SalaConferenciaIssabel) ? "800" : config.SalaConferenciaIssabel.Trim();

            RegistrarUiDiagnostico($"CONF ADD INICIO numOriginal={numero} numeroFinal={numeroFinal} sala={sala}");
            bool ok = await _sipService.AdicionarParticipanteConferenciaIssabelAsync(numeroFinal, sala);
            RegistrarUiDiagnostico($"CONF ADD FIM numeroFinal={numeroFinal} sala={sala} ok={ok} erro={_sipService.LastConferenceError}");

            if (ok && !_autoJoinFired)
            {
                _autoJoinFired = true;
                var salaAutoJoin = sala;
                var confWin = _conferenceControlWindow;
                // v2.4.4 — catalogado como NÃO PROTEGIDO (sem try/catch no corpo).
                Task.Run(async () =>
                {
                    await Task.Delay(2500);
                    RegistrarUiDiagnostico($"CONF AUTO_JOIN INICIO sala={salaAutoJoin}");
                    bool joinOk = await _sipService.MoverChamadaAtualParaConferenciaIssabelAsync(salaAutoJoin);
                    RegistrarUiDiagnostico($"CONF AUTO_JOIN FIM ok={joinOk} erro={_sipService.LastConferenceError}");
                    Dispatcher.Invoke(() => confWin?.AtualizarStatus(joinOk
                        ? $"Host unido à sala {salaAutoJoin} automaticamente."
                        : $"Auto-join falhou: {_sipService.LastConferenceError}"));
                }).FireAndForget("ConferenciaAutoJoin");
            }

            if (mostrarMensagem)
            {
                MessageBox.Show(ok
                    ? $"Conferência enviada para a sala {sala}. Participante: {numeroFinal}."
                    : "Não foi possível montar a conferência no Issabel. Detalhe: " + _sipService.LastConferenceError,
                    "Waven VoIP");
            }
            return ok;
        }

        private async void RecordingToggleRequested()
        {
            bool ok = await Task.Run(() => _sipService.EnviarSequenciaDtmf("*1"));
            MessageBox.Show(ok ? "Código *1 enviado para gravação em chamada." : "Não foi possível enviar o código *1.", "Waven VoIP");
        }

        private void DtmfKeyboardRequested()
        {
            if (!_sipService.IsInCall) { MessageBox.Show("Não há chamada ativa.", "Waven VoIP"); return; }
            // cada tecla esperava 220 ms na thread da interface; agora vai para uma fila em
            // segundo plano, na ordem em que foi digitada
            var fila = Task.CompletedTask;
            var teclado = new DtmfPadWindow(digito =>
            {
                if (!_sipService.IsInCall) return false;
                fila = fila.ContinueWith(_ => { try { _sipService.EnviarSequenciaDtmf(digito); } catch { } }, TaskScheduler.Default);
                return true;
            }) { Owner = this };
            teclado.Show();
        }

        private bool HoldToggleRequested() => _sipService.TentarSegurarAlternar();
        private void AudioRouteRequested() { var win = new SettingsWindow { Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner }; win.Show(); }

        private void OpenConferenceParticipantsRequested()
        {
            MessageBox.Show("Use o botão Adicionar para chamar ramais ou números externos para a conferência.", "Waven VoIP");
        }

        // Resolves a raw SIP/dialed number to a clean human-readable display string.
        // Strips route prefix (1/2/3), country code 55, resolves contact name.
        // Returns "Chamada do sistema" for non-numeric callers (SIP labels, PJSIP, etc.).
        private string ResolverDisplayChamada(string numero)
        {
            try
            {
                var semRota = DialPlanService.RemoverPrefixoDeRota(
                    DialPlanService.RemoverDuplicacaoSequencial(numero ?? string.Empty));
                var numDisplay = PhoneNumberNormalizer.NormalizeForDisplay(semRota);

                if (string.IsNullOrWhiteSpace(numDisplay))
                    return "Chamada do sistema";

                var nomeContato = ContatoStorageService.ResolverNomePorNumero(numDisplay);
                var display = string.Equals(nomeContato, numDisplay, StringComparison.OrdinalIgnoreCase)
                    ? numDisplay
                    : $"{nomeContato} ({numDisplay})";

                if (!string.Equals(numero, display, StringComparison.OrdinalIgnoreCase))
                    RegistrarUiDiagnostico($"PHONE_NORMALIZED entrada={numero} display={display}");

                return display;
            }
            catch { return numero ?? string.Empty; }
        }

        // ramalOrigem: só relevante para chamadas REALIZADAS/Recusada/NaoAtendida (registro local
        // criado ao vivo pelo SipService) — usado pela reconciliação SIP↔CDR em IssabelCdrService
        // como critério extra de desambiguação quando há múltiplas discagens recentes pro mesmo
        // número (ver item 5/9 da investigação v2.3.5).
        private string RegistrarHistorico(string numero, TipoHistoricoLigacao tipo, string duracao,
            string origemSaida = "", string ramalOrigem = "", bool canceladaPeloOperador = false)
        {
            var numeroTratado = DialPlanService.RemoverDuplicacaoSequencial(numero);
            var numLimpo = DialPlanService.RemoverPrefixoDeRota(numeroTratado);
            var numBrasil = PhoneNumberNormalizer.NormalizeBrazilPhone(numLimpo);
            var nomeResolvido = ContatoStorageService.ResolverNomePorNumero(numBrasil);
            var nome = string.Equals(nomeResolvido, numBrasil, StringComparison.OrdinalIgnoreCase)
                ? numeroTratado
                : nomeResolvido;

            var item = new HistoricoLigacaoItem
            {
                Numero = numeroTratado,
                Nome = nome,
                Tipo = tipo,
                Duracao = duracao,
                OrigemSaida = origemSaida,
                RamalOrigem = ramalOrigem ?? string.Empty,
                CanceladaPeloOperador = canceladaPeloOperador
            };
            // v2.3.6 — grava via ExecutarAtomico (Carregar+Insert+Salvar numa única seção crítica,
            // mesmo lock usado por HistoricoStorageService.MesclarCdr) para nunca perder este registro
            // pra um sync de CDR concorrente (timer automático de poucos segundos) que estivesse no
            // meio do seu próprio ciclo leitura→processamento→escrita bem nesse instante.
            HistoricoStorageService.ExecutarAtomico(itens =>
            {
                itens.Insert(0, item);
                return (itens, 0);
            });
            if (canceladaPeloOperador)
                RegistrarUiDiagnostico($"OUTBOUND_LOCAL_CANCEL_HISTORY_CREATED stubId={item.Id} numero={numeroTratado} tipo={tipo}");
            HistoricoStorageService.LimparAntigas(ObterDiasRetencaoHistorico());
            AtualizarHistoricoShell();
            return item.Id;
        }

        private void IniciarControleHistoricoChamada(string historicoId)
        {
            _historicoChamadaAtivaId = historicoId ?? string.Empty;
            _inicioHistoricoChamadaAtiva = DateTime.Now;
        }

        private void AtualizarDuracaoHistoricoChamadaAtiva()
        {
            try
            {
                if (string.IsNullOrWhiteSpace(_historicoChamadaAtivaId)) return;

                var duracao = CalcularDuracaoHistorico();
                var itens = HistoricoStorageService.Carregar();
                var item = itens.FirstOrDefault(i => string.Equals(i.Id, _historicoChamadaAtivaId, StringComparison.OrdinalIgnoreCase));
                if (item != null)
                {
                    item.Duracao = duracao;
                    HistoricoStorageService.Salvar(itens);
                    AtualizarHistoricoShell();
                }
            }
            catch { }
            finally
            {
                _historicoChamadaAtivaId = string.Empty;
                _inicioHistoricoChamadaAtiva = DateTime.MinValue;
            }
        }

        private string CalcularDuracaoHistorico()
        {
            try
            {
                var tempo = TimeSpan.Zero;
                if (_inicioHistoricoChamadaAtiva != DateTime.MinValue)
                    tempo = DateTime.Now - _inicioHistoricoChamadaAtiva;

                if (tempo.TotalSeconds < 0) tempo = TimeSpan.Zero;
                return tempo.ToString(tempo.TotalHours >= 1 ? @"hh\:mm\:ss" : @"mm\:ss");
            }
            catch { return "00:00"; }
        }

        private string OrigemEntradaAtual(string caller = "")
        {
            var origem = !string.IsNullOrWhiteSpace(_sipService.LastIncomingOrigin)
                ? _sipService.LastIncomingOrigin
                : _ultimaOrigemEntradaPendente;

            if (string.IsNullOrWhiteSpace(origem) ||
                origem.Equals("Entrada não identificada", StringComparison.OrdinalIgnoreCase))
            {
                var numCaller = DialPlanService.RemoverDuplicacaoSequencial(caller ?? string.Empty);
                return DialPlanService.EhRamalInterno(numCaller) ? "Ramal interno" : "Operadora";
            }

            return origem;
        }

        private void BtnApagar_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrEmpty(txtNumero.Text))
            {
                txtNumero.Text = txtNumero.Text.Substring(0, txtNumero.Text.Length - 1);
                txtNumero.CaretIndex = txtNumero.Text.Length;
            }
            txtNumero.Focus();
        }

        // ── v2.5.0: aviso de cliente aguardando (fila / fora do horário) ─────────────
        // A cada 3 s lê as chamadas ativas (Waven API ou AMI) e mantém UM popup com as que estão
        // esperando alguém: aparece quando surge uma, atualiza sozinho e some quando a chamada é
        // atendida ou encerrada. Cada chamada (canal do cliente) avisa uma vez só; dispensada,
        // não volta. A chamada que este próprio ramal atende nunca entra na lista.
        private System.Windows.Threading.DispatcherTimer? _timerAvisoAguardando;
        private string _numeroTocandoNoRamal = string.Empty;   // v2.5.1 — chamada tocando neste ramal agora
        private readonly HashSet<string> _avisoFilaSuprimidoLogado = new(StringComparer.OrdinalIgnoreCase);

        // v2.5.1 — a ligação da fila começou a tocar neste ramal: o aviso dela sai do popup na hora
        // (o operador já vê a chamada recebida) e não volta enquanto durar essa espera.
        private void SuprimirAvisoDaChamadaTocando(string caller)
        {
            try
            {
                var m = System.Text.RegularExpressions.Regex.Match(caller ?? string.Empty, @"\(([^()]*)\)\s*$");
                _numeroTocandoNoRamal = m.Success ? m.Groups[1].Value : caller ?? string.Empty;
                var canais = _avisoFila.SuprimirTocandoAqui(_numeroTocandoNoRamal);
                if (canais.Count == 0) return;
                RegistrarUiDiagnostico($"AVISO_FILA_FECHADO motivo=tocando_no_meu_ramal numero={MascararNumero(_numeroTocandoNoRamal)} linhas={canais.Count}");
                _popupAguardando?.RemoverCanais(canais);
                if (_popupAguardando != null && _popupAguardando.Quantidade == 0) FecharPopupAguardando();
            }
            catch { }
        }
        private ChamadasAguardandoPopup? _popupAguardando;
        private readonly Services.AvisoFilaPolicy _avisoFila = new();
        private bool _lendoAvisoAguardando;
        private DateTime _ultimoErroAvisoLogado = DateTime.MinValue;
        private int _tickAvisoAguardando;

        private void IniciarAvisoClienteAguardando()
        {
            try
            {
                if (_timerAvisoAguardando != null) return;
                _timerAvisoAguardando = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                _timerAvisoAguardando.Tick += async (_, _) =>
                {
                    try { _popupAguardando?.AtualizarTempos(); } catch { }
                    // em conferência, lê o estado a cada segundo para perceber logo a saída do cliente
                    if (_tickAvisoAguardando % 3 != 2 && _sipService.IsInCall && _sipService.EmConferenciaAgora)
                        await AtualizarParticipantesDaLigacaoAsync(lerChamadas: true);
                    if (++_tickAvisoAguardando % 3 == 0)
                    {
                        await VerificarClientesAguardandoAsync();
                        // participantes da ligação em conferência (lê as chamadas aqui só se o
                        // aviso de cliente aguardando estiver desligado e não tiver lido acima)
                        var avisoLigado = SipConfig.CarregarSalva()?.AvisoClienteAguardandoHabilitado ?? false;
                        await AtualizarParticipantesDaLigacaoAsync(lerChamadas: !avisoLigado);
                    }
                };
                _timerAvisoAguardando.Start();
                RegistrarUiDiagnostico("AVISO_AGUARDANDO_MONITOR_INICIADO");
            }
            catch { }
        }

        private async System.Threading.Tasks.Task VerificarClientesAguardandoAsync()
        {
            if (_lendoAvisoAguardando || _sipService == null) return;
            _lendoAvisoAguardando = true;
            try
            {
                var cfg = SipConfig.CarregarSalva();
                if (cfg == null || !cfg.AvisoClienteAguardandoHabilitado) { FecharPopupAguardando(); return; }

                List<Models.ChamadaAtivaInfo> ativas;
                try { ativas = await _sipService.ListarChamadasAtivasAsync(); }
                catch (Exception ex)
                {
                    if (DateTime.Now - _ultimoErroAvisoLogado > TimeSpan.FromMinutes(10))
                    {
                        _ultimoErroAvisoLogado = DateTime.Now;
                        RegistrarUiDiagnostico($"AVISO_AGUARDANDO_SEM_LEITURA {ex.Message}");
                    }
                    FecharPopupAguardando();
                    return;
                }

                AvisarEntradaNaMinhaLigacao(_sipService.RamaisNaMinhaConferencia);

                // só cliente parado na fila (ver AvisoFilaPolicy); URA, mensagens, fora do horário
                // e grupo tocando ficam apenas na janela "Puxar Ligação"
                _avisoFila.DefinirFilas(cfg.AvisoClienteAguardandoFilas);
                _avisoFila.DefinirMeuRamal(cfg.Ramal, _incomingPopup != null ? _numeroTocandoNoRamal : string.Empty);
                var aguardando = _avisoFila.Avaliar(ativas, out var novasNaFila, out var saidasDaFila);
                foreach (var a in novasNaFila)
                    RegistrarUiDiagnostico($"AVISO_FILA_EXIBIDO fila={a.Fila} tronco={a.Tronco} numero={MascararNumero(a.Numero)} espera_s={a.DuracaoSeg} linkedid={a.Linkedid}");
                foreach (var a in ativas.Where(x => _avisoFila.FilaComAviso(x) && _avisoFila.TocaNoMeuRamal(x)).GroupBy(Services.AvisoFilaPolicy.Chave).Select(g => g.First()))
                    if (_avisoFilaSuprimidoLogado.Add(Services.AvisoFilaPolicy.Chave(a)))
                        RegistrarUiDiagnostico($"AVISO_FILA_SUPRIMIDO motivo=tocando_no_meu_ramal fila={a.Fila} numero={MascararNumero(a.Numero)} linkedid={a.Linkedid}");
                if (_avisoFilaSuprimidoLogado.Count > 200) _avisoFilaSuprimidoLogado.Clear();
                foreach (var (a, motivo) in saidasDaFila)
                    RegistrarUiDiagnostico($"AVISO_FILA_FECHADO motivo={motivo} fila={a.Fila} numero={MascararNumero(a.Numero)} linkedid={a.Linkedid}");

                if (aguardando.Count == 0) { FecharPopupAguardando(); return; }

                if (_popupAguardando == null)
                {
                    _popupAguardando = new ChamadasAguardandoPopup();
                    _popupAguardando.PuxarSolicitado += async info => await PuxarPeloAvisoAsync(info);
                    _popupAguardando.VerTudoSolicitado += () => BtnPuxarLigacao_Click(this, new RoutedEventArgs());
                    _popupAguardando.Dispensado += canais =>
                    {
                        foreach (var c in canais) _avisoFila.DispensarCanal(c);
                        if (_popupAguardando != null && _popupAguardando.Quantidade == 0) FecharPopupAguardando();
                    };
                    _popupAguardando.Closed += (_, _) => _popupAguardando = null;
                    _popupAguardando.Show();
                }
                _popupAguardando.Atualizar(aguardando);
            }
            catch { }
            finally { _lendoAvisoAguardando = false; }
        }

        // v2.5.0 — outro operador entrou na ligação deste ramal (Puxar ligação em conferência):
        // aviso discreto no canto da tela, uma vez por operador, sem tirar o foco da chamada.
        private readonly HashSet<string> _ramaisJaAvisadosNaConferencia = new(StringComparer.OrdinalIgnoreCase);

        private void AvisarEntradaNaMinhaLigacao(IReadOnlyList<string> ramaisNaSala)
        {
            try
            {
                if (ramaisNaSala == null || ramaisNaSala.Count == 0) { _ramaisJaAvisadosNaConferencia.Clear(); return; }
                // quem pediu para entrar não precisa ser avisado de que os outros estão lá
                var fuiEuQuePuxei = DateTime.Now - _sipService.UltimoPedidoDeConferencia < TimeSpan.FromMinutes(3);
                foreach (var r in ramaisNaSala)
                {
                    if (!_ramaisJaAvisadosNaConferencia.Add(r) || fuiEuQuePuxei) continue;
                    string nome;
                    try { nome = ContatoStorageService.ResolverNomePorNumero(r); } catch { nome = r; }
                    var quem = string.Equals(nome, r, StringComparison.OrdinalIgnoreCase) ? $"Ramal {r}" : $"{nome} (ramal {r})";
                    RegistrarUiDiagnostico($"CONF_AVISO_OPERADOR_ENTROU ramal={r}");
                    MostrarAvisoDiscreto("Outro operador entrou na ligação", $"{quem} entrou na sua ligação em conferência. Todos continuam na chamada.");
                }
            }
            catch { }
        }

        private void MostrarAvisoDiscreto(string titulo, string texto)
        {
            try
            {
                var painel = new StackPanel { Margin = new Thickness(16, 12, 16, 14) };
                painel.Children.Add(new TextBlock { Text = titulo, FontSize = 14, FontWeight = FontWeights.Bold, Foreground = Brushes.White });
                painel.Children.Add(new TextBlock { Text = texto, FontSize = 12.5, Foreground = new SolidColorBrush(Color.FromRgb(233, 213, 255)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
                var borda = new Border
                {
                    CornerRadius = new CornerRadius(14), Margin = new Thickness(10), Child = painel,
                    Background = new LinearGradientBrush(Color.FromRgb(124, 58, 237), Color.FromRgb(91, 33, 182), 45),
                    Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 18, ShadowDepth = 3, Opacity = 0.25 }
                };
                var w = new Window
                {
                    Width = 360, SizeToContent = SizeToContent.Height, WindowStyle = WindowStyle.None, AllowsTransparency = true,
                    Background = Brushes.Transparent, ShowInTaskbar = false, Topmost = true, ShowActivated = false, ResizeMode = ResizeMode.NoResize, Content = borda
                };
                w.Loaded += (_, _) => { var a = SystemParameters.WorkArea; w.Left = a.Right - w.ActualWidth - 8; w.Top = a.Top + 8; };
                w.MouseLeftButtonDown += (_, _) => { try { w.Close(); } catch { } };
                w.Show();
                var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(9) };
                t.Tick += (_, _) => { t.Stop(); try { w.Close(); } catch { } };
                t.Start();
            }
            catch { }
        }

        private void FecharPopupAguardando()
        {
            try { var p = _popupAguardando; _popupAguardando = null; p?.Close(); } catch { }
        }

        private async System.Threading.Tasks.Task PuxarPeloAvisoAsync(Models.ChamadaAtivaInfo info)
        {
            try
            {
                _popupAguardando?.MostrarMensagem("Conferindo a ligação no PABX…");
                var (ok, mensagem) = await _sipService.PuxarChamadaAsync(info);
                RegistrarUiDiagnostico($"AVISO_AGUARDANDO_PUXAR ok={ok} status={info.Status} linkedid={info.Linkedid}");
                _popupAguardando?.MostrarMensagem(mensagem);
                if (ok) _avisoFila.Dispensar(info);   // já está vindo para este ramal
            }
            catch (Exception ex) { _popupAguardando?.MostrarMensagem("Não foi possível puxar: " + ex.Message); }
        }

        // v2.5.0 — abre a lista de ligações em andamento nos outros ramais (ver PuxarLigacaoWindow).
        private PuxarLigacaoWindow? _puxarLigacaoWindow;
        private void BtnPuxarLigacao_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var cfg = SipConfig.CarregarSalva();
                if (cfg != null && !cfg.PuxarLigacaoHabilitado)
                {
                    MessageBox.Show(this, "Puxar ligação está desabilitado neste computador.", "Puxar ligação", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                if (_puxarLigacaoWindow != null) { _puxarLigacaoWindow.Activate(); return; }
                var ramal = string.IsNullOrWhiteSpace(cfg?.Ramal) ? cfg?.Login : cfg?.Ramal;
                _puxarLigacaoWindow = new PuxarLigacaoWindow(_sipService, ramal ?? string.Empty) { Owner = this };
                _puxarLigacaoWindow.Closed += (_, _) => _puxarLigacaoWindow = null;
                _puxarLigacaoWindow.Show();
                RegistrarUiDiagnostico("PUXAR_LIGACAO_JANELA_ABERTA");
            }
            catch (Exception ex) { RegistrarUiDiagnostico($"PUXAR_LIGACAO_JANELA_ERRO {ex.Message}"); }
        }

        private void BtnLimparNumero_Click(object sender, RoutedEventArgs e)
        {
            txtNumero.Text = string.Empty;
            txtNumero.Focus();
        }

        private int ObterDiasRetencaoHistorico()
        {
            var config = SipConfig.CarregarSalva();
            var dias = config?.HistoricoRetencaoDias ?? 7;
            return dias <= 0 ? 7 : dias;
        }

        private void CarregarDispositivosAudioNaTela()
        {
            try
            {
                if (cmbCfgMicrofone == null || cmbCfgAltoFalante == null) return;

                // Auto-detecção em segundo plano para campos vazios
                var sipCfg = SipConfig.CarregarSalva() ?? new SipConfig();
                AudioDeviceService.AplicarSelecaoAutomatica(sipCfg);

                var audio = ConfiguracaoAudioService.Carregar();
                cmbCfgMicrofone.Items.Clear();
                cmbCfgAltoFalante.Items.Clear();
                cmbCfgDispToque.Items.Clear();
                cmbCfgMicrofone.Items.Add("Automático");
                cmbCfgAltoFalante.Items.Add("Automático");
                cmbCfgDispToque.Items.Add(new RingDeviceItem("", "Automático"));

                try
                {
                    using var enumerator = new MMDeviceEnumerator();
                    foreach (var mic in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
                        cmbCfgMicrofone.Items.Add(mic.FriendlyName);
                    foreach (var speaker in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
                    {
                        cmbCfgAltoFalante.Items.Add(speaker.FriendlyName);
                        cmbCfgDispToque.Items.Add(new RingDeviceItem(speaker.ID, speaker.FriendlyName));
                    }
                }
                catch { }

                cmbCfgMicrofone.SelectedItem = string.IsNullOrEmpty(sipCfg.AudioInputDevice)
                    ? cmbCfgMicrofone.Items[0]
                    : cmbCfgMicrofone.Items.Cast<object>().FirstOrDefault(i => i?.ToString() == sipCfg.AudioInputDevice)
                      ?? cmbCfgMicrofone.Items[0];

                cmbCfgAltoFalante.SelectedItem = string.IsNullOrEmpty(sipCfg.CallOutputDevice)
                    ? cmbCfgAltoFalante.Items[0]
                    : cmbCfgAltoFalante.Items.Cast<object>().FirstOrDefault(i => i?.ToString() == sipCfg.CallOutputDevice)
                      ?? cmbCfgAltoFalante.Items[0];

                txtCfgToque.Text = audio.Toque;
                chkCfgInvadirTela.IsChecked = audio.TocarEmTelaCheia;
                if (chkToqueSpeakerPrincipal != null) chkToqueSpeakerPrincipal.IsChecked = true;

                if (cmbCfgDispToque != null)
                {
                    // v2.6.2 — reencontra pelo ID/nome sem a numeração da porta USB
                    object? selToque = null;
                    if (!AudioDeviceService.EhNomeAutomatico(sipCfg.RingOutputDevice))
                    {
                        var itens = cmbCfgDispToque.Items.OfType<RingDeviceItem>().Where(r => !r.Automatico).ToList();
                        var (escT, motT) = AudioDeviceService.EscolherSaidaToque(sipCfg.RingOutputDevice, sipCfg.RingOutputDeviceId,
                            itens.Select(r => new AudioDeviceService.SaidaAudio(r.Id, r.Nome, true, -1, string.Empty, false)).ToList());
                        if (escT != null && !motT.StartsWith("configurado_ausente") && motT.StartsWith("configurado"))
                            selToque = itens.First(r => r.Id == escT.Id);
                    }
                    cmbCfgDispToque.SelectedItem = selToque ?? cmbCfgDispToque.Items[0];
                }

                if (cmbGoogleSyncInterval != null)
                {
                    var intervalo = audio.GoogleSyncIntervalMinutes;
                    var found = cmbGoogleSyncInterval.Items.Cast<ComboBoxItem>()
                        .FirstOrDefault(i => i.Tag is string t && int.TryParse(t, out var v) && v == intervalo);
                    cmbGoogleSyncInterval.SelectedItem = found ?? cmbGoogleSyncInterval.Items[0];
                }
            }
            catch { }
        }

        private void BtnTrocarToquePrincipal_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var dlg = new OpenFileDialog
                {
                    Filter = "Áudio (*.mp3;*.wav)|*.mp3;*.wav|Todos os arquivos (*.*)|*.*"
                };
                if (dlg.ShowDialog() == true)
                    txtCfgToque.Text = dlg.FileName;
            }
            catch (Exception ex)
            {
                TratarErroSemTravamento(ex, "Não foi possível selecionar o toque.");
            }
        }

        private void BtnTestarToque_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _testRingtoneService ??= new RingtoneService();

                var dispSelecionado = cmbCfgDispToque?.SelectedItem as RingDeviceItem;
                var auto = dispSelecionado == null || dispSelecionado.Automatico;
                var deviceId = auto ? string.Empty : dispSelecionado!.Id;
                var deviceNome = auto ? string.Empty : dispSelecionado!.Nome;

                var path = string.IsNullOrWhiteSpace(txtCfgToque?.Text)
                    ? (ConfiguracaoAudioService.Carregar().Toque ?? "Assets\\toque_padrao.mp3")
                    : txtCfgToque.Text.Trim();
                var fullPath = Path.IsPathRooted(path) ? path : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, path);
                if (!File.Exists(fullPath)) { MessageBox.Show("Arquivo de toque não encontrado:\n" + fullPath, "Waven VoIP"); return; }

                // v2.6.2 — fora da interface (driver USB lento não trava a tela)
                var svc = _testRingtoneService;
                _ = Task.Run(async () =>
                {
                    try { svc.Tocar(fullPath, deviceId, deviceNome, "TestButton", loop: false); await Task.Delay(4000); svc.Parar(); }
                    catch { }
                });
            }
            catch (Exception ex)
            {
                TratarErroSemTravamento(ex, "Erro ao testar toque.");
            }
        }

        private void CarregarPreferenciasNaTela()
        {
            try
            {
                var config = SipConfig.CarregarSalva() ?? new SipConfig();
                config.RepairDefaults();

                txtHistoricoRetencaoDias.Text = ObterDiasRetencaoHistorico().ToString();

                txtCfgRamal.Text = config.Ramal ?? string.Empty;
                if (txtCfgRamalNome != null) txtCfgRamalNome.Text = config.RamalNome ?? string.Empty;
                txtCfgLogin.Text = config.Login ?? string.Empty;
                txtCfgSenha.Password = config.Senha ?? string.Empty;
                txtCfgServidor.Text = config.ServerIp ?? string.Empty;
                txtCfgPorta.Text = config.Port.ToString();
                txtCfgDominio.Text = config.Domain ?? string.Empty;
                txtCfgProxy.Text = config.ProxySip ?? string.Empty;
                if (chkPermitirTransferenciaExterna != null)
                    chkPermitirTransferenciaExterna.IsChecked = config.PermitirTransferenciaExterna;

                chkAmiAtivo.IsChecked = config.AmiAtivo;
                txtAmiHost.Text = string.IsNullOrWhiteSpace(config.AmiHost) ? config.ServerIp : config.AmiHost;
                txtAmiPorta.Text = (config.AmiPorta <= 0 ? 5038 : config.AmiPorta).ToString();
                txtAmiUsuario.Text = string.IsNullOrWhiteSpace(config.AmiUsuario) ? "waven" : config.AmiUsuario;
                txtAmiSenha.Password = string.IsNullOrWhiteSpace(config.AmiSenha) ? "Waven@2025" : config.AmiSenha;
                if (cmbAmiIntervalo != null)
                {
                    var alvo = config.AmiIntervaloMinutos;
                    var item = cmbAmiIntervalo.Items.Cast<ComboBoxItem>()
                        .FirstOrDefault(i => i.Tag is string t && int.TryParse(t, out var v) && v == alvo);
                    cmbAmiIntervalo.SelectedItem = item ?? cmbAmiIntervalo.Items[0];
                }
                try { AtualizarStatusAmiContatos(config.AmiAtivo ? "AMI: configurado • aguardando sincronização" : "AMI: desativado nas configurações", config.AmiAtivo ? "#F59E0B" : "#94A3B8"); } catch { }
                try { AtualizarBotaoStatus(); } catch { }

                txtCanalOperadora.Text = string.IsNullOrWhiteSpace(config.CanalOperadora) ? "6631998716;IN-BRDID-6631998716" : config.CanalOperadora;
                txtCanal0800.Text = string.IsNullOrWhiteSpace(config.Canal0800) ? "08001901900;VONO-0800-ENTRADA" : config.Canal0800;
                txtCanalTim.Text = string.IsNullOrWhiteSpace(config.CanalWhatsAppTim) ? "556684263277;WAVOIP-556684263277" : config.CanalWhatsAppTim;
                txtCanalVivo.Text = string.IsNullOrWhiteSpace(config.CanalWhatsAppVivo) ? "556696308630;WAVOIP-556696308630" : config.CanalWhatsAppVivo;

                var whats = WhatsAppConfigService.Carregar();
                if (txtWhatsApiUrl != null)
                    txtWhatsApiUrl.Text = string.IsNullOrWhiteSpace(whats.ApiUrl) ? "https://api.wavenchat.com.br/v2/api/external/SEU_API_ID" : whats.ApiUrl;
                if (txtWhatsBearerToken != null)
                    txtWhatsBearerToken.Password = whats.BearerToken ?? string.Empty;
                if (txtWhatsNumeroTeste != null)
                    txtWhatsNumeroTeste.Text = whats.NumeroTeste ?? string.Empty;
                if (txtWhatsMensagemTeste != null)
                    txtWhatsMensagemTeste.Text = string.IsNullOrWhiteSpace(whats.MensagemTeste) ? "Teste de envio pelo Waven VoIP." : whats.MensagemTeste;
                if (txtWhatsStatus != null)
                    txtWhatsStatus.Text = string.IsNullOrWhiteSpace(whats.BearerToken) ? "WhatsApp: configure URL e token" : "WhatsApp: configurado";

                // CDR
                if (chkCdrAtivo != null) chkCdrAtivo.IsChecked = config.CdrAtivo;
                if (txtCdrHost != null) txtCdrHost.Text = string.IsNullOrWhiteSpace(config.CdrHost) ? config.ServerIp : config.CdrHost;
                if (txtCdrPorta != null) txtCdrPorta.Text = (config.CdrPorta <= 0 ? 3306 : config.CdrPorta).ToString();
                if (txtCdrBanco != null) txtCdrBanco.Text = string.IsNullOrWhiteSpace(config.CdrBanco) ? "asteriskcdrdb" : config.CdrBanco;
                if (txtCdrTabela != null) txtCdrTabela.Text = string.IsNullOrWhiteSpace(config.CdrTabela) ? "cdr" : config.CdrTabela;
                if (txtCdrUsuario != null) txtCdrUsuario.Text = string.IsNullOrWhiteSpace(config.CdrUsuario) ? "waven" : config.CdrUsuario;
                if (txtCdrSenha != null) txtCdrSenha.Password = config.CdrSenha ?? string.Empty;

                if (cmbHistoricoModo != null)
                {
                    var modoTodos = string.Equals(config.HistoricoModoExibicao, "TodosRamais", StringComparison.OrdinalIgnoreCase);
                    cmbHistoricoModo.SelectedIndex = modoTodos ? 1 : 0;
                }
                if (cmbHistoricoSyncInterval != null)
                {
                    var sec = config.HistoricoSyncIntervalSeconds > 0
                        ? config.HistoricoSyncIntervalSeconds
                        : (config.HistoricoSyncIntervalMinutes > 0 ? config.HistoricoSyncIntervalMinutes * 60 : 5);
                    var found = cmbHistoricoSyncInterval.Items.Cast<ComboBoxItem>()
                        .FirstOrDefault(i => i.Tag is string t && int.TryParse(t, out var v) && v == sec);
                    cmbHistoricoSyncInterval.SelectedItem = found ?? cmbHistoricoSyncInterval.Items[0];
                }

                // Gravações
                if (chkGravacaoAtiva != null) chkGravacaoAtiva.IsChecked = config.GravacaoAtiva;
                if (cmbGravacaoTipo != null)
                    cmbGravacaoTipo.SelectedIndex = string.Equals(config.GravacaoTipoAcesso, "Local", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                if (txtGravacaoUrlBase != null)
                {
                    var urlVal = !string.IsNullOrWhiteSpace(config.GravacaoCaminhoLocal)
                        ? config.GravacaoCaminhoLocal : config.GravacaoUrlBase;
                    txtGravacaoUrlBase.Text = string.IsNullOrWhiteSpace(urlVal)
                        ? "http://pabx.almeidagas.com/gravacoes/monitor/"
                        : urlVal;
                }

            }
            catch
            {
                try { txtHistoricoRetencaoDias.Text = "7"; } catch { }
            }
        }

        private void BtnSalvarPreferencias_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!int.TryParse(txtHistoricoRetencaoDias.Text?.Trim(), out var dias) || dias < 1)
                    throw new InvalidOperationException("Informe uma quantidade de dias maior que zero.");

                var config = SipConfig.CarregarSalva() ?? new SipConfig();
                config.HistoricoRetencaoDias = dias;

                config.Ramal = txtCfgRamal.Text?.Trim() ?? string.Empty;
                config.RamalNome   = txtCfgRamalNome?.Text?.Trim() ?? string.Empty;
                config.NomeUsuario = config.RamalNome; // keep in sync
                config.Login = txtCfgLogin.Text?.Trim() ?? string.Empty;
                config.Senha = txtCfgSenha.Password?.Trim() ?? string.Empty;
                config.ServerIp = txtCfgServidor.Text?.Trim() ?? config.ServerIp;
                config.Domain = txtCfgDominio.Text?.Trim() ?? config.Domain;
                config.ProxySip = txtCfgProxy.Text?.Trim() ?? config.ProxySip;
                if (int.TryParse(txtCfgPorta.Text?.Trim(), out var porta) && porta > 0) config.Port = porta;
                config.PermitirTransferenciaExterna = chkPermitirTransferenciaExterna?.IsChecked == true;

                config.AmiAtivo = chkAmiAtivo?.IsChecked == true;
                config.AmiHost = txtAmiHost.Text?.Trim() ?? string.Empty;
                if (int.TryParse(txtAmiPorta.Text?.Trim(), out var amiPorta) && amiPorta > 0) config.AmiPorta = amiPorta;
                config.AmiUsuario = string.IsNullOrWhiteSpace(txtAmiUsuario.Text) ? "waven" : txtAmiUsuario.Text.Trim();
                config.AmiSenha = string.IsNullOrWhiteSpace(txtAmiSenha.Password) ? "Waven@2025" : txtAmiSenha.Password.Trim();
                if (cmbAmiIntervalo?.SelectedItem is ComboBoxItem amiItem && amiItem.Tag is string amiTag && int.TryParse(amiTag, out var amiMin))
                    config.AmiIntervaloMinutos = amiMin;
                AtualizarBotaoStatus();

                config.CanalOperadora = txtCanalOperadora.Text?.Trim() ?? string.Empty;
                config.Canal0800 = txtCanal0800.Text?.Trim() ?? string.Empty;
                config.CanalWhatsAppTim = txtCanalTim.Text?.Trim() ?? string.Empty;
                config.CanalWhatsAppVivo = txtCanalVivo.Text?.Trim() ?? string.Empty;

                WhatsAppConfigService.Salvar(new WhatsAppConfig
                {
                    ApiUrl = txtWhatsApiUrl?.Text?.Trim() ?? string.Empty,
                    BearerToken = txtWhatsBearerToken?.Password?.Trim() ?? string.Empty,
                    NumeroTeste = txtWhatsNumeroTeste?.Text?.Trim() ?? string.Empty,
                    MensagemTeste = txtWhatsMensagemTeste?.Text?.Trim() ?? "Teste de envio pelo Waven VoIP."
                });

                try
                {
                    var audio = ConfiguracaoAudioService.Carregar();
                    var selMicCfg     = cmbCfgMicrofone?.SelectedItem?.ToString() ?? string.Empty;
                    var selSpeakerCfg = cmbCfgAltoFalante?.SelectedItem?.ToString() ?? string.Empty;
                    var dispSelecionado = cmbCfgDispToque?.SelectedItem as RingDeviceItem;

                    // Salvar novos campos no SipConfig
                    config.AudioInputDevice = selMicCfg == "Automático" ? string.Empty : selMicCfg;
                    config.CallOutputDevice = selSpeakerCfg == "Automático" ? string.Empty : selSpeakerCfg;
                    var toqueAuto = dispSelecionado == null || dispSelecionado.Automatico;
                    config.RingOutputDevice   = toqueAuto ? string.Empty : dispSelecionado!.Nome;
                    config.RingOutputDeviceId = toqueAuto ? string.Empty : dispSelecionado!.Id;

                    // Manter compatibilidade audio-config.json
                    audio.Microfone   = string.IsNullOrEmpty(config.AudioInputDevice) ? "Padrão do sistema" : config.AudioInputDevice;
                    audio.AltoFalante = string.IsNullOrEmpty(config.CallOutputDevice) ? "Padrão do sistema" : config.CallOutputDevice;
                    audio.Toque = txtCfgToque?.Text?.Trim() ?? "Assets\\toque_padrao.mp3";
                    audio.TocarEmTelaCheia = chkCfgInvadirTela?.IsChecked == true;
                    audio.ToqueSempreNoSpeakerPrincipal = true;
                    audio.DispositivoToqueId   = config.RingOutputDeviceId;
                    audio.DispositivoToqueNome = config.RingOutputDevice;   // nunca o rótulo "Automático"

                    var intervaloItem = cmbGoogleSyncInterval?.SelectedItem as ComboBoxItem;
                    if (intervaloItem?.Tag is string tagStr && int.TryParse(tagStr, out var intervMin))
                        audio.GoogleSyncIntervalMinutes = intervMin;

                    ConfiguracaoAudioService.Salvar(audio);
                    ConfigurarSincronizacaoGoogle();
                }
                catch { }

                // CDR + Gravações
                var cdrCfg = MontarConfigCdrAtual();
                config.CdrAtivo = cdrCfg.CdrAtivo;
                config.CdrHost = cdrCfg.CdrHost;
                config.CdrPorta = cdrCfg.CdrPorta;
                config.CdrBanco = cdrCfg.CdrBanco;
                config.CdrTabela = cdrCfg.CdrTabela;
                config.CdrUsuario = cdrCfg.CdrUsuario;
                config.CdrSenha = cdrCfg.CdrSenha;
                config.HistoricoModoExibicao = cdrCfg.HistoricoModoExibicao;
                config.HistoricoSyncIntervalMinutes = cdrCfg.HistoricoSyncIntervalMinutes;
                config.HistoricoSyncIntervalSeconds = cdrCfg.HistoricoSyncIntervalSeconds;
                config.GravacaoAtiva = cdrCfg.GravacaoAtiva;
                config.GravacaoTipoAcesso = cdrCfg.GravacaoTipoAcesso;
                config.GravacaoUrlBase = cdrCfg.GravacaoUrlBase;
                config.GravacaoCaminhoLocal = cdrCfg.GravacaoCaminhoLocal;

                config.Salvar();
                ConfigurarSincronizacaoAmi();
                ConfigurarSincronizacaoCdr();
                AtualizarStatusAmiContatos(config.AmiAtivo ? "AMI: configurações salvas • clique em Sincronizar ramais AMI" : "AMI: desativado nas configurações", config.AmiAtivo ? "#F59E0B" : "#94A3B8");

                HistoricoStorageService.LimparAntigas(dias);
                AtualizarHistoricoShell();
                txtStatus.Text = "Configurações salvas. Reinicie o registro se alterar servidor/ramal.";
                MessageBox.Show("Configurações salvas.", "Waven VoIP");
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Waven VoIP", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }


        private async void BtnEnviarTesteWhatsApp_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var config = new WhatsAppConfig
                {
                    ApiUrl = txtWhatsApiUrl?.Text?.Trim() ?? string.Empty,
                    BearerToken = txtWhatsBearerToken?.Password?.Trim() ?? string.Empty,
                    NumeroTeste = txtWhatsNumeroTeste?.Text?.Trim() ?? string.Empty,
                    MensagemTeste = txtWhatsMensagemTeste?.Text?.Trim() ?? "Teste de envio pelo Waven VoIP."
                };

                WhatsAppConfigService.Salvar(config);

                if (string.IsNullOrWhiteSpace(config.NumeroTeste))
                {
                    MessageBox.Show("Informe um número de teste para enviar a mensagem.", "Waven VoIP", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                txtWhatsStatus.Text = "WhatsApp: enviando teste...";
                var resultado = await WhatsAppService.EnviarMensagemAsync(config.NumeroTeste, config.MensagemTeste, "teste_configuracao");
                txtWhatsStatus.Text = resultado.Sucesso ? $"WhatsApp: teste enviado • HTTP {resultado.HttpStatusCode}" : $"WhatsApp: falha • HTTP {resultado.HttpStatusCode}";

                MessageBox.Show(
                    $"HTTP: {resultado.HttpStatusCode}\nSucesso: {resultado.Sucesso}\n\nResposta:\n{resultado.RespostaBruta}\n\nDebug:\n{resultado.Debug}",
                    "Teste WhatsApp",
                    MessageBoxButton.OK,
                    resultado.Sucesso ? MessageBoxImage.Information : MessageBoxImage.Warning);
            }
            catch (Exception ex)
            {
                if (txtWhatsStatus != null) txtWhatsStatus.Text = "WhatsApp: erro no teste";
                MessageBox.Show(ex.Message, "Waven VoIP", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }


        private void BtnTrocarUsuario_Click(object sender, RoutedEventArgs e) => TrocarUsuario();

        private void BtnSairConta_Click(object sender, RoutedEventArgs e) => TrocarUsuario();

        public void TrocarUsuario()
        {
            var confirma = MessageBox.Show(
                "Trocar usuário?\n\n" +
                "Nome, Ramal, Login e Senha serão limpos.\n" +
                "Todas as configurações da empresa (servidor SIP, AMI, CDR, áudio, WhatsApp, histórico e contatos) serão mantidas.",
                "Waven VoIP — Trocar Usuário",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (confirma != MessageBoxResult.Yes) return;

            try
            {
                _reconnectTimer?.Stop();
                _sipService.Desligar();

                // Clear only user-specific fields — preserve all company settings
                var config = SipConfig.CarregarSalva() ?? new SipConfig();
                config.NomeUsuario   = string.Empty;
                config.RamalNome     = string.Empty;
                config.DisplayName   = string.Empty;
                config.Ramal         = string.Empty;
                config.Login         = string.Empty;
                config.Senha         = string.Empty;
                config.Salvar();
            }
            catch { }

            _fechamentoReal = true;
            try { _trayIcon?.Dispose(); } catch { }

            var setup = new SetupWindow();
            Application.Current.MainWindow = setup;
            setup.Show();
            Close();
        }

        private void BtnAlterarContaSip_Click(object sender, RoutedEventArgs e)
        {
            var setup = new SetupWindow(_sipService) { Owner = this };
            setup.ShowDialog();
        }

        private void BtnContatos_Click(object sender, RoutedEventArgs e)
        {
            var win = new ContactsWindow(async numero => await IniciarLigacaoAsync(numero), null, false, numero => AbrirTelaWhatsApp(numero, "contato"));
            AbrirDialogSeguro(win);
        }

        private void BtnHistorico_Click(object sender, RoutedEventArgs e)
        {
            var win = new HistoryWindow(async numero => await IniciarLigacaoDoHistoricoAsync(numero), numero => AbrirTelaWhatsApp(numero, "historico"));
            AbrirDialogSeguro(win);
        }

        private void BtnConfiguracoes_Click(object sender, RoutedEventArgs e) { var win = new SettingsWindow(); AbrirDialogSeguro(win); }


        private void AbrirTelaWhatsApp(string numero, string tipoEvento)
        {
            var numLimpo = NaoAtendidasPolicy.NumeroParaWhatsApp(numero);
            if (numLimpo == null)
            {
                MessageBox.Show(
                    "Este registro não possui telefone externo válido para WhatsApp.\n\n" +
                    $"Número recebido: {(string.IsNullOrWhiteSpace(numero) ? "(vazio)" : numero)}\n\n" +
                    "Apenas celulares e fixos externos (8+ dígitos, sem ramal/fila/URA) podem receber mensagens.",
                    "Waven VoIP — WhatsApp",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var nome = BuscarNomeContatoPorNumero(numLimpo);
            var win = new WhatsAppMessageWindow(numLimpo, string.Empty, tipoEvento, nome);
            AbrirDialogSeguro(win);
        }

        // v2.4.0 — antes usava NormalizeForSearch (só dígitos, sem equivalência de 9º dígito)
        // pra comparar diretamente, então um contato salvo antes de 2016 sem o 9 (comum vindo
        // de sync antigo/Google) nunca era encontrado quando o número chegava do WhatsApp já
        // com o 9. Delega para ContatoStorageService.ResolverNomePorNumero — a mesma função
        // central usada pelo restante do app, que já trata as duas variantes (com/sem 9º
        // dígito) e faz fallback por sufixo de 8 dígitos.
        private static string BuscarNomeContatoPorNumero(string numero)
        {
            try
            {
                var nome = ContatoStorageService.ResolverNomePorNumero(numero);
                // ResolverNomePorNumero devolve o próprio número de entrada, inalterado,
                // quando não encontra contato — nesse caso não é nome, é "sem match".
                return string.Equals(nome, numero, StringComparison.Ordinal) ? string.Empty : nome;
            }
            catch { return string.Empty; }
        }




        // v2.3.6 — Exclusivo do botão "Ligar" do Histórico. Quando o canal externo é conhecido com
        // segurança, oferece "retornar/religar pelo mesmo canal" antes do seletor genérico. Nunca
        // chamado por Discador/Contatos/Favoritos/Dashboard — esses continuam indo direto para
        // AbrirSeletorSaidaAsync, sem qualquer alteração de comportamento.
        //
        // CanalEntrada (por onde uma chamada RECEBIDA entrou) e OrigemSaida (por onde uma chamada
        // REALIZADA saiu) nunca se misturam — cada família de Tipo lê APENAS o campo que faz
        // sentido pra ela (ver HistoricoLigacaoItem):
        //   Recebida/Perdida              → CanalEntrada
        //   Realizada/Recusada/NaoAtendida → OrigemSaida
        // Qualquer outro Tipo (CaixaPostal, NaoAtendidaNesseRamal) ou campo vazio/não reconhecido
        // (ex.: "Ramal interno", "Queue", "Saída não identificada") nunca abre este diálogo — regra
        // explícita: não inventar, não presumir, não usar o último canal — cai direto pro seletor.
        private async Task<SaidaChamada?> ResolverSaidaHistoricoAsync(string numeroDigitado, HistoricoLigacaoItem? item, bool retornoAutomatico = false)
        {
            // v2.5.0 — retorno do aviso de não atendida: mesmo canal da chamada original, sem diálogo
            // (WhatsApp TIM → TIM, WhatsApp Vivo → Vivo, Operadora → Operadora, 0800 → Operadora).
            if (retornoAutomatico && item != null)
            {
                var saidaAuto = NaoAtendidasPolicy.SaidaDeRetorno(item.CanalEntrada);
                RegistrarUiDiagnostico(
                    $"RETORNO_AUTOMATICO canalEntrada=\"{item.CanalEntrada}\" " +
                    $"saida={(saidaAuto.HasValue ? saidaAuto.Value.ToString() : "desconhecido_abre_seletor")} numero={MascararNumero(numeroDigitado)}");
                if (saidaAuto.HasValue) return saidaAuto;
                return await AbrirSeletorSaidaAsync(numeroDigitado);
            }

            // v2.3.6 — REGRA (investigação do botão Ligar sem resposta): qualquer falha inesperada
            // aqui dentro NUNCA pode resultar em "nada acontece" — cai para o seletor normal, com a
            // exceção completa (stack trace) registrada. Cada estágio pedido na investigação tem
            // seu próprio log: item recebido → número extraído → CanalEntrada/OrigemSaida →
            // tentativa de mapear SaidaChamada → abertura de RetornarChamadaWindow → abertura do
            // seletor → início da chamada (log desse último estágio já existe em IniciarLigacaoAsync).
            var swResolucao = Stopwatch.StartNew(); // tempo até o diálogo ficar visível (não inclui a espera pelo clique do operador)
            try
            {
                string canalBruto;
                bool familiaRecebida;
                switch (item?.Tipo)
                {
                    case TipoHistoricoLigacao.Recebida:
                    case TipoHistoricoLigacao.Perdida:
                        canalBruto = item.CanalEntrada;
                        familiaRecebida = true;
                        break;
                    case TipoHistoricoLigacao.Realizada:
                    case TipoHistoricoLigacao.Recusada:
                    case TipoHistoricoLigacao.NaoAtendida:
                    case TipoHistoricoLigacao.Cancelada:
                        canalBruto = item.OrigemSaida;
                        familiaRecebida = false;
                        break;
                    default:
                        canalBruto = string.Empty;
                        familiaRecebida = false;
                        break;
                }

                // 0800 só é tratável como canal de RETORNO na família "recebida" (CanalEntrada) —
                // uma chamada de SAÍDA nunca deveria legitimamente ter OrigemSaida="0800" (não
                // existe rota de saída por 0800), mas se acontecer por algum motivo inesperado,
                // NÃO aplica a regra especial (que só faz sentido pra "o cliente ligou pelo 0800").
                var eh0800 = familiaRecebida && string.Equals(canalBruto, "0800", StringComparison.OrdinalIgnoreCase);
                var canalReconhecido = !string.IsNullOrWhiteSpace(canalBruto) &&
                    (eh0800 || MapearCanalParaSaidaDisponivel(canalBruto) != null);

                RegistrarUiDiagnostico(
                    $"RETORNO_CANAL_ELEGIVEL tipo={item?.Tipo} familiaRecebida={familiaRecebida} " +
                    $"canal=\"{canalBruto}\" eh0800={eh0800} reconhecido={canalReconhecido} numero={numeroDigitado}");

                if (item == null || !canalReconhecido)
                    return await AbrirSeletorSaidaAsync(numeroDigitado);

                // Regra explícita: retorno padrão de uma chamada recebida pelo 0800 é a Operadora —
                // nunca discado pelo 0800 em si (não existe rota de saída para esse canal).
                var canalAcao = eh0800 ? "Operadora" : canalBruto;
                var saidaAcao = eh0800 ? SaidaChamada.Operadora : MapearCanalParaSaidaDisponivel(canalBruto);
                RegistrarUiDiagnostico(
                    $"RETORNO_CANAL_MAPEAMENTO canalExibido=\"{canalBruto}\" canalAcao=\"{canalAcao}\" " +
                    $"saidaAcao={(saidaAcao.HasValue ? saidaAcao.Value.ToString() : "null")}");

                if (saidaAcao == null)
                {
                    // Defensivo — canalReconhecido já deveria garantir isto, mas nunca deixa o
                    // clique sem ação nenhuma se algo inesperado passar pela checagem acima.
                    RegistrarUiDiagnostico($"RETORNO_CANAL_SEM_ACAO_INESPERADO canal=\"{canalBruto}\"");
                    return await AbrirSeletorSaidaAsync(numeroDigitado);
                }

                RetornarChamadaWindow dlg;
                try
                {
                    dlg = new RetornarChamadaWindow(item.NomeExibido, item.NumeroLimpoVisual, item.Tipo, canalBruto, canalAcao)
                    {
                        WindowStartupLocation = WindowStartupLocation.CenterScreen,
                        Topmost = true
                    };
                    try { if (IsVisible) dlg.Owner = this; } catch { }
                }
                catch (Exception exDlg)
                {
                    RegistrarUiDiagnostico($"RETORNO_CANAL_DIALOG_CONSTRUCAO_FALHOU {exDlg}");
                    return await AbrirSeletorSaidaAsync(numeroDigitado);
                }

                RegistrarUiDiagnostico(
                    $"RETORNO_CANAL_DIALOG_ABRINDO canal=\"{canalBruto}\" numero={numeroDigitado} " +
                    $"resolucao_ms={swResolucao.ElapsedMilliseconds}");
                dlg.ShowDialog();
                RegistrarUiDiagnostico($"RETORNO_CANAL_DIALOG_RESULTADO resultado={dlg.Resultado} canal=\"{canalBruto}\" numero={numeroDigitado}");

                switch (dlg.Resultado)
                {
                    case RetornarChamadaResultado.UsarMesmoCanal:
                        return saidaAcao;
                    case RetornarChamadaResultado.EscolherOutro:
                        RegistrarUiDiagnostico($"RETORNO_CANAL_ABRINDO_SELETOR numero={numeroDigitado}");
                        return await AbrirSeletorSaidaAsync(numeroDigitado);
                    default:
                        return null; // cancelado — não abre seletor nem liga
                }
            }
            catch (Exception ex)
            {
                RegistrarUiDiagnostico($"RETORNO_CANAL_EXCEPTION {ex}");
                return await AbrirSeletorSaidaAsync(numeroDigitado);
            }
        }

        // Vínculo canal → rota de saída, por identificador estável (SaidaChamada), não por texto de
        // interface. Retorna null quando o canal não tem rota de saída própria (ex.: "0800" é DID
        // só de entrada — tratado separadamente em ResolverSaidaHistoricoAsync, nunca aqui) ou
        // quando o canal não é reconhecido (fluxo interno, vazio, etc.).
        private static SaidaChamada? MapearCanalParaSaidaDisponivel(string canal) => canal switch
        {
            "Operadora"     => SaidaChamada.Operadora,
            "WhatsApp TIM"  => SaidaChamada.WhatsAppTim,
            "WhatsApp Vivo" => SaidaChamada.WhatsAppVivo,
            _               => null
        };

        private Task<SaidaChamada?> AbrirSeletorSaidaAsync(string numero)
        {
            try
            {
                numero = DialPlanService.RemoverDuplicacaoSequencial(numero ?? string.Empty);
                var seletor = new RouteSelectorWindow(numero)
                {
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                    Topmost = true
                };

                // Só define Owner se a janela principal estiver realmente visível/ativa.
                // Isso evita que o seletor fique preso a uma janela que acabou de ser ocultada/fechada
                // no fluxo de Contatos/Histórico.
                try
                {
                    if (_activeCallWindow is Window cw && cw.IsVisible) seletor.Owner = cw;
                    else if (IsVisible) seletor.Owner = this;
                }
                catch { }

                seletor.ShowDialog();
                return Task.FromResult(seletor.Confirmado ? seletor.SaidaSelecionada : null);
            }
            catch (Exception ex)
            {
                TratarErroSemTravamento(ex, "Não foi possível abrir a seleção de saída.");
                return Task.FromResult<SaidaChamada?>(null);
            }
        }

        private void FecharSeletorSaida(SaidaChamada? saida)
        {
            try
            {
                routeSelectorOverlay.Visibility = Visibility.Collapsed;
                _routeSelectorTcs?.TrySetResult(saida);
                _routeSelectorTcs = null;
            }
            catch { }
        }

        private void RouteOperadora_Click(object sender, RoutedEventArgs e) => FecharSeletorSaida(SaidaChamada.Operadora);
        private void RouteWhatsAppTim_Click(object sender, RoutedEventArgs e) => FecharSeletorSaida(SaidaChamada.WhatsAppTim);
        private void RouteWhatsAppVivo_Click(object sender, RoutedEventArgs e) => FecharSeletorSaida(SaidaChamada.WhatsAppVivo);
        private void RouteCancelar_Click(object sender, RoutedEventArgs e) => FecharSeletorSaida(null);

        private bool AbrirPromptSeguro(InputPromptWindow prompt)
        {
            try
            {
                return prompt.ShowDialog() == true || prompt.Confirmado;
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 0)
            {
                return prompt.Confirmado;
            }
            catch (InvalidOperationException ex)
            {
                TratarErroSemTravamento(ex, "Não foi possível abrir a tela de transferência.");
                return prompt.Confirmado;
            }
        }

        private bool? AbrirDialogSeguro(Window janela)
        {
            try
            {
                if (janela == null) return false;
                if (janela.Owner == null && janela != this) janela.Owner = this;
                janela.WindowStartupLocation = WindowStartupLocation.CenterOwner;
                // Padrão seguro: abrir como janela normal. Evita travamentos de ShowDialog
                // quando o Windows/WPF acusa handle inválido.
                janela.Show();
                janela.Activate();
                return null;
            }
            catch (Exception ex)
            {
                TratarErroSemTravamento(ex, "Não foi possível abrir a janela solicitada.");
                return false;
            }
        }

        private void TratarErroSemTravamento(Exception ex, string mensagemPadrao)
        {
            // v2.3.6 — nunca mais totalmente silencioso: investigação do botão "Ligar" do
            // Histórico às vezes não responder achou estes dois retornos antecipados como suspeitos
            // — supersistem o MessageBox por bom motivo (ruído conhecido: .NET às vezes lança
            // Win32Exception código 0 / "operação concluída com êxito" para uma chamada Win32 que
            // na verdade teve SUCESSO), mas qualquer exceção que caia aqui, mesmo suprimida da UI,
            // agora sempre vai pro log com stack trace completo — antes desaparecia sem deixar
            // nenhum rastro, tornando impossível diferenciar "ruído esperado" de "falha real".
            RegistrarUiDiagnostico($"TRATAR_ERRO_SEM_TRAVAMENTO tipo={ex?.GetType().FullName} msg={ex?.Message} stacktrace={ex?.StackTrace}");

            if (ex is System.ComponentModel.Win32Exception w32 && w32.NativeErrorCode == 0)
                return;

            var msg = ex?.Message ?? string.Empty;
            if (msg.Contains("A operação foi concluída com êxito", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("The operation completed successfully", StringComparison.OrdinalIgnoreCase))
                return;

            try
            {
                txtStatus.Text = mensagemPadrao;
            }
            catch { }

            MessageBox.Show(mensagemPadrao + "\n" + msg, "Waven VoIP", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        private void BtnDndToggle_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.ContextMenu != null)
            {
                btn.ContextMenu.PlacementTarget = btn;
                btn.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
                btn.ContextMenu.IsOpen = true;
            }
        }

        private async void MenuOnline_Click(object sender, RoutedEventArgs e)
        {
            try { await VoltarOnlineAsync(); }
            catch (Exception ex) { TratarErroSemTravamento(ex, "Não foi possível ativar Online."); }
        }

        private async void MenuOffline_Click(object sender, RoutedEventArgs e)
        {
            try { await EntrarOfflineAsync(); }
            catch (Exception ex) { TratarErroSemTravamento(ex, "Não foi possível ativar Offline."); }
        }

        // v2.1.1 — Offline/Online controlados localmente pelo WavenVoIP, sem depender
        // de discagem de código de função (*78/*79) no Issabel/Asterisk.
        private async Task EntrarOfflineAsync()
        {
            LogHelper.Info("USUARIO_CLICOU_OFFLINE");

            // Confirmação antes de ir Offline — modal customizado
            bool emChamada = _activeCallWindow != null && _activeCallWindow.IsVisible;
            var dlg = new OfflineConfirmDialog(emChamada) { Owner = this };
            if (dlg.ShowDialog() != true)
            {
                LogHelper.Info("USUARIO_CANCELOU_OFFLINE");
                return;
            }

            _sipService.EntrarOffline();
            _dndAtivo = true;
            AtualizarBotaoStatus();
            txtStatus.Text = "Offline — chamadas não serão tocadas neste dispositivo.";

            try
            {
                var cfg = SipConfig.CarregarSalva() ?? new SipConfig();
                cfg.IsOfflinePersistido = true;
                cfg.Salvar();
            }
            catch (Exception ex) { App.LogCrash("OFFLINE_PERSIST_FAILED", "Falha ao salvar estado Offline", ex); }

            LogHelper.Info("OFFLINE_ATIVADO_LOCAL");
            await Task.CompletedTask;
        }

        private async Task VoltarOnlineAsync()
        {
            LogHelper.Info("USUARIO_CLICOU_ONLINE");

            txtStatus.Text = "Voltando online...";
            if (txtDndStatusLabel != null) txtDndStatusLabel.Text = "Voltando online...";

            try
            {
                var cfg = SipConfig.CarregarSalva() ?? new SipConfig();
                cfg.IsOfflinePersistido = false;
                cfg.Salvar();
            }
            catch (Exception ex) { App.LogCrash("ONLINE_PERSIST_FAILED", "Falha ao salvar estado Online", ex); }

            _sipService.SairOffline();

            bool pronto = await GarantirSipProntoParaReceberAsync();

            if (!pronto)
            {
                _dndAtivo = false; // estado salvo é Online; visual reflete falha temporária da recuperação
                txtStatus.Text = "Falha ao voltar Online. Verifique servidor SIP/internet.";
                if (txtDndStatusLabel != null) txtDndStatusLabel.Text = "Falha ao voltar Online";
                LogHelper.Error("FALHA_AO_VOLTAR_ONLINE | motivo=SIP_NAO_REGISTRADO");
                MessageBox.Show("Não foi possível voltar Online. Verifique servidor SIP/internet.",
                    "Waven VoIP", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _dndAtivo = false;
            AtualizarBotaoStatus();
            txtStatus.Text = "Pronto para receber chamadas";
            LogHelper.Info("RAMAL_PRONTO_PARA_RECEBER_CHAMADAS");
        }

        /// Confere/recupera tudo que é necessário para o ramal voltar a receber chamadas:
        /// transporte SIP, registro, eventos de chamada recebida e serviço de toque.
        private async Task<bool> GarantirSipProntoParaReceberAsync()
        {
            txtStatus.Text = "Registrando ramal...";
            bool registrado = await _sipService.GarantirRegistradoAsync();
            if (!registrado) return false;

            LogHelper.Info("INCOMING_CALL_EVENTOS_INSCRITOS_OK");
            LogHelper.Info("SERVICO_TOQUE_OK");
            return true;
        }

        private void AtualizarBotaoStatus()
        {
            try
            {
                if (btnDndToggle == null) return;
                var config = SipConfig.CarregarSalva() ?? new SipConfig();
                var ramal  = config.Ramal?.Trim() ?? string.Empty;

                // Priority: NomeUsuario → RamalNome → DisplayName → contacts/AMI lookup
                var nome = config.NomeUsuario?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(nome))
                    nome = config.RamalNome?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(nome))
                    nome = config.DisplayName?.Trim() ?? string.Empty;
                // Strip ramal number from DisplayName if it equals the ramal (avoid "100 (100)")
                if (string.Equals(nome, ramal, StringComparison.OrdinalIgnoreCase))
                    nome = string.Empty;
                if (string.IsNullOrWhiteSpace(nome) && !string.IsNullOrWhiteSpace(ramal))
                {
                    var resolvido = ContatoStorageService.ResolverNomePorNumero(ramal);
                    if (!string.Equals(resolvido, ramal, StringComparison.OrdinalIgnoreCase))
                        nome = resolvido;
                }

                var label = !string.IsNullOrWhiteSpace(nome)
                    ? $"{nome} ({ramal})"
                    : (!string.IsNullOrWhiteSpace(ramal) ? $"Ramal {ramal}" : "Online");

                if (txtDndNomeRamal != null)
                    txtDndNomeRamal.Text = label;
                if (txtDndStatusLabel != null)
                {
                    txtDndStatusLabel.Text = _dndAtivo ? "Offline" : "Online";
                    // v2.5.0: botão do usuário é um cartão branco — a situação fica na cor do texto e do ponto
                    txtDndStatusLabel.Foreground = new SolidColorBrush(_dndAtivo
                        ? Color.FromRgb(220, 38, 38)
                        : Color.FromRgb(22, 163, 74));
                }
                if (dotStatusBtn != null)
                    dotStatusBtn.Background = new SolidColorBrush(_dndAtivo
                        ? Color.FromRgb(239, 68, 68)
                        : Color.FromRgb(34, 197, 94));
            }
            catch { }
        }


        // ── System log panel — real-time streaming ───────────────────────────────

        private void InicializarPainelLogs()
        {
            listSysLogs.ItemsSource = _logItems;
            LogHelper.LogWritten   += OnLogWritten;
            Closed += (_, _) => LogHelper.LogWritten -= OnLogWritten;
            AtualizarBotoesFiltroLogs(btnLogFiltroTodos);
            CarregarLogsExistentes();
        }

        private void OnLogWritten(LogEntry entry)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _allLogs.Add(entry);
                if (_allLogs.Count > 2000) _allLogs.RemoveAt(0);

                if (!LogPassaFiltro(entry)) return;

                _logItems.Add(new LogViewModel
                {
                    Text   = FormatarEntrada(entry),
                    Color  = CorLog(entry),
                    Source = entry
                });
                if (_logItems.Count > 2000) _logItems.RemoveAt(0);

                if (chkLogAutoScroll?.IsChecked == true)
                    listSysLogs.ScrollIntoView(_logItems[_logItems.Count - 1]);
            }));
        }

        private void BtnLogFiltro_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn) return;
            _activeFilter = btn.Tag?.ToString() ?? "ALL";
            AtualizarBotoesFiltroLogs(btn);

            _logItems.Clear();
            foreach (var entry in _allLogs)
            {
                if (!LogPassaFiltro(entry)) continue;
                _logItems.Add(new LogViewModel { Text = FormatarEntrada(entry), Color = CorLog(entry), Source = entry });
                if (_logItems.Count >= 2000) break;
            }

            if (chkLogAutoScroll?.IsChecked == true && _logItems.Count > 0)
                listSysLogs.ScrollIntoView(_logItems[_logItems.Count - 1]);
        }

        private void AtualizarBotoesFiltroLogs(Button active)
        {
            var ativos   = new SolidColorBrush(Color.FromRgb(124, 58, 237));   ativos.Freeze();
            var inativos = new SolidColorBrush(Color.FromRgb(241, 245, 249));  inativos.Freeze();
            var txOn     = new SolidColorBrush(Colors.White);                  txOn.Freeze();
            var txOff    = new SolidColorBrush(Color.FromRgb(71, 85, 105));    txOff.Freeze();

            foreach (var btn in new[] { btnLogFiltroTodos, btnLogFiltroErros, btnLogFiltroUpdater,
                                        btnLogFiltroGoogle, btnLogFiltroAmi, btnLogFiltroWhatsApp, btnLogFiltroSip })
            {
                if (btn == null) continue;
                btn.Background  = btn == active ? ativos   : inativos;
                btn.Foreground  = btn == active ? txOn     : txOff;
                btn.BorderThickness = new Thickness(0);
            }
        }

        private bool LogPassaFiltro(LogEntry e) => _activeFilter switch
        {
            "ERROR"  => e.Level == LogLevel.ERROR,
            "update" => e.Channel.Contains("update", StringComparison.OrdinalIgnoreCase),
            "google" => e.Message.Contains("GOOGLE",  StringComparison.OrdinalIgnoreCase) ||
                        e.Caller.Contains("Google",   StringComparison.OrdinalIgnoreCase),
            "ami"    => e.Channel.Contains("ami",     StringComparison.OrdinalIgnoreCase) ||
                        e.Message.Contains("[AMI",    StringComparison.OrdinalIgnoreCase),
            "whats"  => e.Channel.Contains("whats",  StringComparison.OrdinalIgnoreCase) ||
                        e.Message.Contains("WHATS",  StringComparison.OrdinalIgnoreCase),
            "sip"    => e.Channel.Contains("sip",    StringComparison.OrdinalIgnoreCase),
            _        => true
        };

        private static string FormatarEntrada(LogEntry e)
            => $"{e.Timestamp:HH:mm:ss.fff} [{e.Level,-5}] [{e.Channel}] {e.Message}";

        private static Brush CorLog(LogEntry e)
        {
            Brush b;
            if (e.Level == LogLevel.ERROR)
            {
                b = new SolidColorBrush(Color.FromRgb(248, 113, 113)); b.Freeze(); return b;
            }
            if (e.Level == LogLevel.WARN)
            {
                b = new SolidColorBrush(Color.FromRgb(252, 211, 77));  b.Freeze(); return b;
            }
            var m = e.Message;
            if (m.Contains("_OK") || m.Contains("SUCCESS") || m.Contains("SUCESSO") ||
                m.Contains("Conectado") || m.Contains("CONNECTED") || m.Contains("✔") ||
                m.Contains("sincronizado") || m.Contains("funcionando") || m.Contains("online"))
            {
                b = new SolidColorBrush(Color.FromRgb(74, 222, 128)); b.Freeze(); return b;
            }
            b = new SolidColorBrush(Color.FromRgb(203, 213, 225)); b.Freeze(); return b;
        }

        private void BtnLimparLogsShell_Click(object sender, RoutedEventArgs e)
        {
            _logItems.Clear(); // visual only — _allLogs and disk files are untouched
        }

        private void BtnCopiarLogsShell_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var sb = new StringBuilder();
                foreach (LogViewModel item in listSysLogs.Items) sb.AppendLine(item.Text);
                Clipboard.SetText(sb.ToString());
            }
            catch (Exception ex) { MessageBox.Show("Não foi possível copiar.\n\n" + ex.Message, "Waven VoIP"); }
        }

        private void BtnAbrirPastaLogs_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var pasta = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "WavenVoIP", "Logs");
                Directory.CreateDirectory(pasta);
                System.Diagnostics.Process.Start(
                    new System.Diagnostics.ProcessStartInfo(pasta) { UseShellExecute = true });
            }
            catch (Exception ex) { MessageBox.Show("Não foi possível abrir a pasta.\n\n" + ex.Message, "Waven VoIP"); }
        }

        private void CarregarLogsExistentes()
        {
            Task.Run(() =>
            {
                var logDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "WavenVoIP", "Logs");
                if (!Directory.Exists(logDir)) return;

                var entries  = new List<LogEntry>();
                var channels = new[] { "ui_flow", "sip_signal", "ami_sync", "cdr_sync", "update" };

                foreach (var ch in channels)
                {
                    var path = Path.Combine(logDir, $"{ch}.log");
                    if (!File.Exists(path)) continue;
                    try
                    {
                        var lines = File.ReadLines(path)
                                        .Where(l => !string.IsNullOrWhiteSpace(l))
                                        .TakeLast(400)
                                        .ToList();
                        foreach (var line in lines)
                        {
                            var entry = ParsearLinhaLog(line, ch);
                            if (entry != null) entries.Add(entry);
                        }
                    }
                    catch { }
                }

                entries.Sort((a, b) => a.Timestamp.CompareTo(b.Timestamp));
                if (entries.Count > 2000) entries = entries.GetRange(entries.Count - 2000, 2000);

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    foreach (var entry in entries)
                    {
                        _allLogs.Add(entry);
                        if (LogPassaFiltro(entry))
                            _logItems.Add(new LogViewModel
                            {
                                Text   = FormatarEntrada(entry),
                                Color  = CorLog(entry),
                                Source = entry
                            });
                    }
                    if (chkLogAutoScroll?.IsChecked == true && _logItems.Count > 0)
                        listSysLogs.ScrollIntoView(_logItems[_logItems.Count - 1]);
                }));
            });
        }

        // Format: "2026-05-24 10:30:45.123 [INFO ] [CallerName] message"
        private static LogEntry? ParsearLinhaLog(string line, string channel)
        {
            try
            {
                if (line.Length < 26) return null;
                var ts = DateTime.ParseExact(line[..23], "yyyy-MM-dd HH:mm:ss.fff",
                                             System.Globalization.CultureInfo.InvariantCulture);
                var rest = line[24..].TrimStart();

                var level = LogLevel.INFO;
                if (rest.StartsWith("[WARN"))  level = LogLevel.WARN;
                if (rest.StartsWith("[ERROR")) level = LogLevel.ERROR;

                var b1 = rest.IndexOf(']');
                var caller = "";
                var msg    = rest;
                if (b1 >= 0 && b1 + 1 < rest.Length)
                {
                    var rem = rest[(b1 + 1)..].TrimStart();
                    var b2  = rem.IndexOf(']');
                    if (b2 >= 0)
                    {
                        caller = rem[1..b2];
                        msg    = b2 + 1 < rem.Length ? rem[(b2 + 1)..].TrimStart() : "";
                    }
                }
                return new LogEntry { Timestamp = ts, Level = level, Channel = channel, Caller = caller, Message = msg };
            }
            catch { return null; }
        }

        private void BtnDesligarPrincipal_Click(object sender, RoutedEventArgs e)
        {
            _sipService.Desligar();
            txtStatus.Text = "Chamada encerrada.";
        }
    }

    internal sealed class RingDeviceItem
    {
        public string Id { get; }
        public string Nome { get; }
        // v2.6.2 — texto exibido (ex.: "… — headset"); configurado mas desconectado
        public string? Rotulo { get; }
        public bool Desconectado { get; }
        public bool Automatico => string.IsNullOrEmpty(Id) && !Desconectado && Services.AudioDeviceService.EhNomeAutomatico(Nome);
        public RingDeviceItem(string id, string nome, string? rotulo = null, bool desconectado = false)
        { Id = id; Nome = nome; Rotulo = rotulo; Desconectado = desconectado; }
        public override string ToString() => Desconectado ? $"⚠ {Nome} (desconectado)" : (Rotulo ?? Nome);
    }
}
