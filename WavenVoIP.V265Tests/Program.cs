// v2.6.5/2.6.7 — WhatsApp SOMENTE template aprovado (servidor HTTP local, nunca a API real), fila offline e
// espera de rede do autostart. Tudo em pasta temporária.
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Windows;
using WavenVoIP;
using WavenVoIP.Models;
using WavenVoIP.Services;
using WavenVoIP.Views;

int ok = 0, falhas = 0;
void Check(string nome, bool cond, string det = "") { if (cond) ok++; else { falhas++; Console.WriteLine($"FALHA: {nome} {det}"); } }

var tmp = Path.Combine(Path.GetTempPath(), "waven-v265-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tmp);
LogHelper.UsarPastaParaTestes(Path.Combine(tmp, "Logs"));
WhatsAppConfigService.UsarPastaParaTestes(tmp);
WhatsAppLogService.UsarPastaParaTestes(tmp);

// ── v2.6.7: não existe mais caminho de texto livre nem consulta de janela no app ──
var metodosWa = typeof(WhatsAppService).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).Select(m => m.Name).ToList();
Check("sem método de texto livre", !metodosWa.Any(n => n.Contains("Texto") || n == "EnviarMensagemAsync"), string.Join(",", metodosWa));
Check("sem serviço de janela", typeof(WhatsAppService).Assembly.GetTypes().All(t => t.Name is not ("WhatsAppJanelaService" or "JanelaWhatsApp" or "EstadoJanela")));
Check("config sem UrlConsultaJanela/MensagemTeste", typeof(WhatsAppConfig).GetProperty("UrlConsultaJanela") == null && typeof(WhatsAppConfig).GetProperty("MensagemTeste") == null);

// Config antiga (2.6.6) com campos removidos continua carregando, sem perder URL/token/número
File.WriteAllText(Path.Combine(tmp, "whatsapp_config.json"), "{\"ApiUrl\":\"https://x/v2/api/external/abc\",\"BearerToken\":\"TK\",\"NumeroTeste\":\"66984671226\",\"MensagemTeste\":\"oi\",\"UrlConsultaJanela\":\"\"}");
var cfgAntiga = WhatsAppConfigService.Carregar();
Check("config antiga preservada", cfgAntiga.ApiUrl.EndsWith("/abc") && cfgAntiga.BearerToken == "TK" && cfgAntiga.NumeroTeste == "66984671226");

// ── Envio com servidor local (simula o Waven Chat REAL: 200 + ticketId mesmo fora da janela) ──
var porta = new Random().Next(52000, 58000);
var prefixo = $"http://127.0.0.1:{porta}/v2/api/external/canal-teste/";
var requisicoes = new List<(string Metodo, string Caminho, string Auth, string Corpo)>();
var todasRequisicoes = new List<string>();
int ticketSeq = 69400;
string RespostaWavenChat() => $"{{\"success\":true,\"data\":{{\"message\":\"Message sent successfully\",\"ticketId\":{Interlocked.Increment(ref ticketSeq)},\"idFront\":\"x\"}}}}";
Func<(int Status, string Corpo)> proximaResposta = () => (200, RespostaWavenChat());
var listener = new HttpListener(); listener.Prefixes.Add(prefixo); listener.Start();
_ = Task.Run(async () =>
{
    while (listener.IsListening)
    {
        HttpListenerContext ctx; try { ctx = await listener.GetContextAsync(); } catch { break; }
        using var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
        var corpo = sr.ReadToEnd();
        lock (requisicoes) { requisicoes.Add((ctx.Request.HttpMethod, ctx.Request.Url!.AbsolutePath, ctx.Request.Headers["Authorization"] ?? "", corpo)); todasRequisicoes.Add(ctx.Request.HttpMethod + " " + ctx.Request.Url.AbsolutePath); }
        var resp = proximaResposta();
        var b = Encoding.UTF8.GetBytes(resp.Corpo);
        ctx.Response.StatusCode = resp.Status; ctx.Response.ContentType = "application/json";
        ctx.Response.OutputStream.Write(b); ctx.Response.Close();
    }
});
WhatsAppConfigService.Salvar(new WhatsAppConfig { ApiUrl = prefixo.TrimEnd('/'), BearerToken = "TOKEN_TESTE_LOCAL" });
Check("config salva sem campos removidos", !File.ReadAllText(Path.Combine(tmp, "whatsapp_config.json")).Contains("MensagemTeste"));

requisicoes.Clear();
var r1 = await WhatsAppService.EnviarTemplateWabaAsync("(66) 8128-8216", "teste");
Check("template aceito, não 'entregue'", r1.Sucesso && r1.Status == StatusEnvioWhatsApp.AceitoPelaApi, r1.Debug);
Check("template ticketId extraído", r1.TicketId.StartsWith("694"), r1.TicketId);
Check("template 1 requisição", requisicoes.Count == 1, requisicoes.Count.ToString());
if (requisicoes.Count >= 1)
{
    var q = requisicoes[0];
    Check("template POST em /template", q.Metodo == "POST" && q.Caminho == "/v2/api/external/canal-teste/template", q.Caminho);
    Check("template Bearer no cabeçalho", q.Auth == "Bearer TOKEN_TESTE_LOCAL");
    using var d = JsonDocument.Parse(q.Corpo);
    Check("template número normalizado (9º dígito)", d.RootElement.GetProperty("number").GetString() == "5566981288216", q.Corpo);
    var tpl = d.RootElement.GetProperty("templateData").GetProperty("template");
    Check("template 'atendimento' pt_BR", tpl.GetProperty("name").GetString() == "atendimento" && tpl.GetProperty("language").GetProperty("code").GetString() == "pt_BR", q.Corpo);
    Check("sem campo body (texto livre)", !d.RootElement.TryGetProperty("body", out _), q.Corpo);
    Check("token fora da URL", !q.Caminho.Contains("TOKEN"));
}
var logTpl = WhatsAppLogService.Carregar().FirstOrDefault();
Check("log registra modo/status/ticket", logTpl != null && logTpl.Modo == "template" && logTpl.Status == "AceitoPelaApi" && logTpl.TicketId == r1.TicketId);

proximaResposta = () => (200, "{\"success\":false,\"error\":\"x\"}");
var rF = await WhatsAppService.EnviarTemplateWabaAsync("66984671226", "teste");
Check("200 com success:false = falha", !rF.Sucesso && rF.Status == StatusEnvioWhatsApp.Falhou);
proximaResposta = () => (500, "{\"success\":true}");
Check("HTTP 500 = falha", (await WhatsAppService.EnviarTemplateWabaAsync("66984671226", "teste")).Status == StatusEnvioWhatsApp.Falhou);
proximaResposta = () => (200, RespostaWavenChat());
Check("AnalisarResposta 200 sem corpo = aceito", WhatsAppService.AnalisarResposta(200, "").Status == StatusEnvioWhatsApp.AceitoPelaApi);
Check("AnalisarResposta ticket", WhatsAppService.AnalisarResposta(200, "{\"success\":true,\"data\":{\"ticketId\":123}}").TicketId == "123");

requisicoes.Clear();
var rInv = await WhatsAppService.EnviarTemplateWabaAsync("104", "teste");
Check("número inválido não envia", !rInv.Sucesso && rInv.Status == StatusEnvioWhatsApp.NaoEnviado && requisicoes.Count == 0);

// Duplicidade: falha registrada não conta como envio; log antigo (sem Status) com 200 conta
Check("duplicado: falha recente não conta", WhatsAppLogService.UltimoEnvioAceito("5566984671226") == null);
Check("duplicado: aceito recente conta", WhatsAppLogService.UltimoEnvioAceito("5566981288216")?.TicketId == r1.TicketId);
var dirLegado = Path.Combine(tmp, "legado"); Directory.CreateDirectory(dirLegado); WhatsAppLogService.UsarPastaParaTestes(dirLegado);
WhatsAppLogService.Registrar(new WhatsAppEnvioLog { Numero = "5566900000001", HttpStatusCode = 200, DataHora = DateTime.Now.AddMinutes(-5) });
WhatsAppLogService.Registrar(new WhatsAppEnvioLog { Numero = "5566900000002", HttpStatusCode = 200, DataHora = DateTime.Now.AddMinutes(-45) });
Check("duplicado: log 2.6.6 (só HTTP 200) conta", WhatsAppLogService.UltimoEnvioAceito("5566900000001") != null);
Check("duplicado: fora de 30 min não conta", WhatsAppLogService.UltimoEnvioAceito("5566900000002") == null);

// ── Janela (UI) — fluxo completo com dispatcher ──────────────────────────────
SipConfig.DefinirParaTestes(new SipConfig { NomeUsuario = "Rodrigo", Ramal = "100" });
Exception? erroUi = null;
// Uma thread STA com o App do WavenVoIP (recursos/estilos); cada cenário roda com PushFrame
// (sem Application.Run, para não executar o OnStartup real: mutex, autostart etc.).
var filaUi = new System.Collections.Concurrent.BlockingCollection<(Func<Task> Corpo, ManualResetEventSlim Fim)>();
var uiThread = new Thread(() =>
{
    if (Application.Current == null) new App().InitializeComponent();
    SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(System.Windows.Threading.Dispatcher.CurrentDispatcher));
    foreach (var (corpo, fim) in filaUi.GetConsumingEnumerable())
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        Task t;
        try { t = corpo(); } catch (Exception ex) { t = Task.FromException(ex); }
        t.ContinueWith(x => { if (x.Exception != null) erroUi = x.Exception.InnerException; frame.Continue = false; }, TaskScheduler.Default);
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        fim.Set();
    }
});
uiThread.SetApartmentState(ApartmentState.STA); uiThread.IsBackground = true; uiThread.Start();
void Ui(Func<Task> corpo) { var fim = new ManualResetEventSlim(); filaUi.Add((corpo, fim)); fim.Wait(); }
void Png(Window w, string nome)
{
    if (args.Length == 0) return;
    try
    {
        var el = (FrameworkElement)w.Content;
        el.Measure(new Size(w.Width, w.Height)); el.Arrange(new Rect(0, 0, w.Width, w.Height)); el.UpdateLayout();
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)w.Width, (int)w.Height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        var fundo = new System.Windows.Media.DrawingVisual();
        using (var dc = fundo.RenderOpen()) dc.DrawRectangle(System.Windows.Media.Brushes.White, null, new Rect(0, 0, w.Width, w.Height));
        bmp.Render(fundo); bmp.Render(el);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder(); enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using var fs = File.Create(Path.Combine(args[0], nome)); enc.Save(fs);
    }
    catch (Exception ex) { Console.WriteLine($"(PNG {nome} não gerado: {ex.Message})"); }
}

// O WPF descarta o Application de teste no 1º processamento do dispatcher (não há Application.Run);
// por isso todas as janelas são criadas antes, sem await.
WhatsAppMessageWindow? wInc = null, wFalha = null, wDup = null;
var fimCriar = new ManualResetEventSlim();
filaUi.Add((() => {
    wInc = new WhatsAppMessageWindow("66981288216", "", "contato", "Sebastião Entregador");
    wFalha = new WhatsAppMessageWindow("66984671226", "", "contato", "Cliente Teste");
    wDup = new WhatsAppMessageWindow("66981288216", "", "contato", "Sebastião Entregador");
    return Task.CompletedTask; }, fimCriar));
fimCriar.Wait();
Check("UI: janelas criadas", wInc != null && wDup != null, erroUi?.ToString() ?? "");
Check("UI: sem editor de texto livre", typeof(WhatsAppMessageWindow).GetField("txtMensagem", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance) == null);

// Cenário do incidente (Sebastião, janela encerrada): só template, status "aceito", sem "✔", sem reenvio
var dirUi1 = Path.Combine(tmp, "ui1"); Directory.CreateDirectory(dirUi1); WhatsAppLogService.UsarPastaParaTestes(dirUi1);
string botao = "", retorno = "", tplUi = ""; bool ativoInicio = false; int reqTemplate = -1, reqTexto = -1, reqReenvio = -1; bool ativoDepois = true;
Ui(async () =>
{
    var w = wInc!;
    botao = w.txtBotaoEnviar.Text; tplUi = w.txtTemplate.Text; ativoInicio = w.btnEnviar.IsEnabled;
    Png(w, "whatsapp-template.png");
    requisicoes.Clear();
    await w.EnviarAsync();
    reqTemplate = requisicoes.Count(r => r.Caminho.EndsWith("/template")); reqTexto = requisicoes.Count(r => !r.Caminho.EndsWith("/template"));
    retorno = w.txtRetorno.Text;
    Png(w, "whatsapp-template-aceito.png");
    requisicoes.Clear(); await w.EnviarAsync(); await w.EnviarAsync();
    reqReenvio = requisicoes.Count; ativoDepois = w.btnEnviar.IsEnabled;
});
Check("UI incidente: janela abre", erroUi == null, erroUi?.ToString() ?? "");
Check("UI incidente: botão 'Enviar template aprovado' já ativo", botao == "Enviar template aprovado" && ativoInicio && tplUi.Contains("atendimento"), botao);
Check("UI incidente: enviou template, nenhum texto livre", reqTemplate == 1 && reqTexto == 0, $"{reqTemplate}/{reqTexto}");
Check("UI incidente: sem '✔' — aceito, entrega não confirmada", retorno.StartsWith("⏳") && retorno.Contains("não confirmada") && retorno.Contains("ticket") && !retorno.Contains("✔"), retorno);
Check("UI incidente: depois de aceito não reenvia", reqReenvio == 0 && !ativoDepois);

// Falha da API: mostra falha, permite nova tentativa
erroUi = null; string retFalha = "", retFalha2 = ""; bool ativoAposFalha = false;
Ui(async () =>
{
    var w = wFalha!;
    proximaResposta = () => (500, "erro");
    await w.EnviarAsync(); retFalha = w.txtRetorno.Text; ativoAposFalha = w.btnEnviar.IsEnabled;
    Png(w, "whatsapp-falha.png");
    proximaResposta = () => (200, RespostaWavenChat());
    await w.EnviarAsync(); retFalha2 = w.txtRetorno.Text;
});
Check("UI falha: mostra '✘'", erroUi == null && retFalha.StartsWith("✘"), erroUi?.ToString() ?? retFalha);
Check("UI falha: botão volta a ficar ativo", ativoAposFalha);
Check("UI falha: nova tentativa aceita", retFalha2.StartsWith("⏳"), retFalha2);

// Duplicado: outra janela para o mesmo número logo depois → 1º clique só avisa, 2º envia
erroUi = null; string avisoDup = ""; int reqDup1 = -1, reqDup2 = -1;
Ui(async () =>
{
    var w = wDup!;
    requisicoes.Clear(); await w.EnviarAsync(); reqDup1 = requisicoes.Count; avisoDup = w.txtRetorno.Text;
    await w.EnviarAsync(); reqDup2 = requisicoes.Count;
});
Check("UI duplicado: 1º clique só avisa (com ticket)", erroUi == null && reqDup1 == 0 && avisoDup.Contains("Já foi enviado") && avisoDup.Contains("ticket"), avisoDup);
Check("UI duplicado: 2º clique consciente envia", reqDup2 == 1, reqDup2.ToString());
filaUi.CompleteAdding();
WhatsAppLogService.UsarPastaParaTestes(tmp);
Check("nenhuma requisição fora de /template em todo o teste", todasRequisicoes.All(r => r == "POST /v2/api/external/canal-teste/template"), string.Join(";", todasRequisicoes.Distinct()));

// ── v2.6.7: atualização obrigatória (servidor local de version.json; atualizador NÃO é aberto) ──
{
    var dirUp = Path.Combine(tmp, "update"); Directory.CreateDirectory(dirUp);
    UpdateService.UsarPastaParaTestes(dirUp);
    var portaUp = new Random().Next(58100, 59000);
    var prefUp = $"http://127.0.0.1:{portaUp}/";
    int consultas = 0; bool servidorNoAr = true; string corpoVersao = "";
    var lUp = new HttpListener(); lUp.Prefixes.Add(prefUp); lUp.Start();
    _ = Task.Run(async () =>
    {
        while (lUp.IsListening)
        {
            HttpListenerContext c; try { c = await lUp.GetContextAsync(); } catch { break; }
            Interlocked.Increment(ref consultas);
            var b = Encoding.UTF8.GetBytes(corpoVersao);
            c.Response.StatusCode = servidorNoAr ? 200 : 503; c.Response.OutputStream.Write(b); c.Response.Close();
        }
    });
    string VJson(bool obr) => $"{{\"versao\":\"9.9.9\",\"zip\":\"http://127.0.0.1/x.zip\",\"sha256\":\"ab\",\"obrigatoria\":{(obr ? "true" : "false")}}}";
    UpdateService.VersionUrlParaTestes = prefUp + "version.json";
    var lancamentos = new List<DateTime>();
    UpdateService.LancadorParaTestes = (z, h, v) => { lock (lancamentos) lancamentos.Add(DateTime.Now); return Task.CompletedTask; };
    UpdateService.IntervaloChamada = TimeSpan.FromMilliseconds(100);
    bool emChamada = false; UpdateService.EmChamadaAtiva = () => emChamada;
    void LimparTentativas() { foreach (var f in Directory.GetFiles(dirUp)) File.Delete(f); }

    SipConfig.DefinirParaTestes(new SipConfig { NomeUsuario = "Rodrigo", Ramal = "100", AutoUpdateEnabled = false });
    corpoVersao = VJson(false); LimparTentativas();
    await UpdateService.VerificarAutomaticaAsync();
    Check("update: não obrigatória + auto desativado = não atualiza", lancamentos.Count == 0);
    corpoVersao = VJson(true); LimparTentativas();
    await UpdateService.VerificarAutomaticaAsync();
    Check("update: obrigatória ignora auto desativado", lancamentos.Count == 1, lancamentos.Count.ToString());

    // ligação em andamento: espera (mesmo > 30 min na versão real) e atualiza logo após encerrar
    lancamentos.Clear(); LimparTentativas(); emChamada = true;
    var tUp = UpdateService.VerificarAutomaticaAsync();
    await Task.Delay(1500);
    Check("update: em ligação não atualiza", lancamentos.Count == 0 && !tUp.IsCompleted);
    var fimCham = DateTime.Now; emChamada = false;
    await tUp;
    Check("update: atualiza logo após a ligação (<1 s)", lancamentos.Count == 1 && (lancamentos[0] - fimCham).TotalSeconds < 1, lancamentos.Count.ToString());

    // falha anterior: pausa por 6 h; depois disso tenta de novo
    lancamentos.Clear(); LimparTentativas();
    var flag = Path.Combine(dirUp, "update_failed.flag"); File.WriteAllText(flag, "x");
    await UpdateService.VerificarAutomaticaAsync();
    Check("update: flag recente pausa", lancamentos.Count == 0);
    File.SetLastWriteTime(flag, DateTime.Now.AddHours(-7));
    await UpdateService.VerificarAutomaticaAsync();
    Check("update: flag > 6 h tenta de novo", lancamentos.Count == 1 && !File.Exists(flag));

    // offline → volta: verificação periódica atualiza sem reiniciar o app
    lancamentos.Clear(); LimparTentativas(); servidorNoAr = false; consultas = 0;
    UpdateService.IntervaloVerificacao = TimeSpan.FromSeconds(1);
    _ = UpdateService.VerificarAtualizacaoAsync();   // 8 s iniciais, depois a cada 1 s (+5 s de estabilização)
    await Task.Delay(TimeSpan.FromSeconds(10));
    Check("update: offline não atualiza", lancamentos.Count == 0 && consultas >= 1, consultas.ToString());
    servidorNoAr = true;
    for (int i = 0; i < 20 && lancamentos.Count == 0; i++) await Task.Delay(500);
    Check("update: reconectou → atualiza sozinho", lancamentos.Count >= 1, consultas.ToString());
    lUp.Stop();
    UpdateService.LancadorParaTestes = null; UpdateService.VersionUrlParaTestes = null;
}

// ── Fila offline: recusa definitiva sai da fila; falha temporária continua ─────
var op = new WavenApiOfflineOp { Op = "UPDATE", ContactId = "x" };
foreach (var st in new int?[] { 200, 204, 400, 404, 409, 410, 422 }) Check($"fila descarta/ok http {st}", WavenApiSyncService.ResultadoOp(op, st));
foreach (var st in new int?[] { null, 401, 403, 429, 500, 503 }) Check($"fila mantém http {st?.ToString() ?? "sem rede"}", !WavenApiSyncService.ResultadoOp(op, st));

// ── Espera de rede do autostart ─────────────────────────────────────────────
var tcp = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); tcp.Start();
var portaTcp = ((IPEndPoint)tcp.LocalEndpoint).Port;
var sw = System.Diagnostics.Stopwatch.StartNew();
Check("rede pronta (porta aberta)", await App.RedeProntaAsync("127.0.0.1", portaTcp));
Check("rede pronta rápida (<500 ms)", sw.ElapsedMilliseconds < 500, sw.ElapsedMilliseconds + "ms");
tcp.Stop();
sw.Restart();
Check("rede não pronta (porta fechada)", !await App.RedeProntaAsync("127.0.0.1", portaTcp));
Check("rede não pronta respeita timeout (<2 s)", sw.ElapsedMilliseconds < 2000, sw.ElapsedMilliseconds + "ms");

// ── v2.6.6: autostart nunca passa para uma cópia mais antiga ─────────────────
{
    var dirAs = Path.Combine(tmp, "autostart"); Directory.CreateDirectory(dirAs);
    string Extrair(string zip, string nome) { var d = Path.Combine(dirAs, nome); System.IO.Compression.ZipFile.ExtractToDirectory(zip, d); return Path.Combine(d, "WavenVoIP.exe"); }
    var repo = @"C:\Users\rodri\Downloads\WavenVoIP_v79";
    var exe264 = Extrair(Path.Combine(repo, @"release-v2.6.5\rollback-v2.6.4\WavenVoIP.zip"), "v264");
    var exe265 = Extrair(Path.Combine(repo, @"release-v2.6.5\WavenVoIP.zip"), "v265");
    var exe265b = Extrair(Path.Combine(repo, @"release-v2.6.5\WavenVoIP.zip"), "v265b");
    var exeAtual = Path.Combine(AppContext.BaseDirectory, "WavenVoIP.exe"); // build atual (2.6.6)
    Check("autostart: registrado inexistente → reaponta", App.DeveReapontarAutoStart(Path.Combine(dirAs, "nao", "WavenVoIP.exe"), exe264, out _));
    Check("autostart: vazio → reaponta", App.DeveReapontarAutoStart(null, exe264, out _));
    Check("autostart: cópia 2.6.4 NÃO toma o lugar da 2.6.5", !App.DeveReapontarAutoStart(exe265, exe264, out var m1), m1);
    Check("autostart: mesma versão em outra pasta mantém a registrada", !App.DeveReapontarAutoStart(exe265, exe265b, out var m2), m2);
    Check("autostart: versão mais nova assume (2.6.4 → 2.6.5)", App.DeveReapontarAutoStart(exe264, exe265, out var m3), m3);
    if (File.Exists(exeAtual))
        Check("autostart: build atual (2.6.6) assume no lugar da 2.6.5", App.DeveReapontarAutoStart(exe265, exeAtual, out var m4), m4);
}

listener.Stop();
try { Directory.Delete(tmp, true); } catch { }
Console.WriteLine($"V265Tests: {ok} OK, {falhas} falha(s)");
return falhas == 0 ? 0 : 1;
