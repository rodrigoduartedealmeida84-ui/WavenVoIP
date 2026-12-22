// v2.6.5 — WhatsApp texto simples (servidor HTTP local, nunca a API real), fila offline e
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

// ── Mensagem padrão / operador ─────────────────────────────────────────────
Check("msg com nome", WhatsAppService.MontarMensagemPadrao("Rodrigo") == "Olá! Aqui é Rodrigo, da Almeida Gás. Em que posso ajudar?");
Check("msg sem nome", WhatsAppService.MontarMensagemPadrao("  ") == "Olá! Aqui é a equipe da Almeida Gás. Em que posso ajudar?");
Check("operador NomeUsuario", WhatsAppService.NomeOperadorLogado(new SipConfig { NomeUsuario = " Ana ", DisplayName = "X", RamalNome = "Y" }) == "Ana");
Check("operador DisplayName", WhatsAppService.NomeOperadorLogado(new SipConfig { DisplayName = "Bia", RamalNome = "Y" }) == "Bia");
Check("operador RamalNome", WhatsAppService.NomeOperadorLogado(new SipConfig { RamalNome = "Caio" }) == "Caio");
Check("operador null", WhatsAppService.NomeOperadorLogado(null) == "");

// ── Janela 24 h ─────────────────────────────────────────────────────────────
Check("24h 131047", WhatsAppService.EhRestricaoJanela24h(400, "{\"error\":{\"code\":131047,\"message\":\"Re-engagement message\"}}"));
Check("24h 200+131047", WhatsAppService.EhRestricaoJanela24h(200, "{\"status\":\"failed\",\"code\":131047}"));
Check("24h frase em erro", WhatsAppService.EhRestricaoJanela24h(400, "Message failed: more than 24 hours since last customer message"));
Check("24h eco em sucesso NAO", !WhatsAppService.EhRestricaoJanela24h(200, "{\"body\":\"entregamos em 24 horas\"}"));
Check("24h outro erro NAO", !WhatsAppService.EhRestricaoJanela24h(500, "Internal error"));
Check("24h vazio NAO", !WhatsAppService.EhRestricaoJanela24h(400, ""));

// ── Envio com servidor local ───────────────────────────────────────────────
var porta = new Random().Next(52000, 58000);
var prefixo = $"http://127.0.0.1:{porta}/v2/api/external/canal-teste/";
var requisicoes = new List<(string Metodo, string Caminho, string Auth, string Corpo)>();
var proximaResposta = (Status: 200, Corpo: "{\"ok\":true}");
var listener = new HttpListener(); listener.Prefixes.Add(prefixo); listener.Start();
_ = Task.Run(async () =>
{
    while (listener.IsListening)
    {
        HttpListenerContext ctx; try { ctx = await listener.GetContextAsync(); } catch { break; }
        using var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
        lock (requisicoes) requisicoes.Add((ctx.Request.HttpMethod, ctx.Request.Url!.AbsolutePath, ctx.Request.Headers["Authorization"] ?? "", sr.ReadToEnd()));
        var b = Encoding.UTF8.GetBytes(proximaResposta.Corpo);
        ctx.Response.StatusCode = proximaResposta.Status; ctx.Response.ContentType = "application/json";
        ctx.Response.OutputStream.Write(b); ctx.Response.Close();
    }
});
WhatsAppConfigService.Salvar(new WhatsAppConfig { ApiUrl = prefixo.TrimEnd('/'), BearerToken = "TOKEN_TESTE_LOCAL" });

var editada = "Olá! Aqui é Rodrigo, da Almeida Gás. Seu pedido sai em 24 horas 🙂\nLinha 2 \"aspas\"";
var r1 = await WhatsAppService.EnviarTextoAsync("(66) 8467-1226", editada, "teste");
Check("texto sucesso", r1.Sucesso && !r1.ForaDaJanela24h, r1.Debug);
Check("texto 1 requisição", requisicoes.Count == 1, requisicoes.Count.ToString());
if (requisicoes.Count >= 1)
{
    var q = requisicoes[0];
    Check("texto POST na URL do canal", q.Metodo == "POST" && q.Caminho == "/v2/api/external/canal-teste", q.Caminho);
    Check("texto Bearer no cabeçalho", q.Auth == "Bearer TOKEN_TESTE_LOCAL");
    using var d = JsonDocument.Parse(q.Corpo);
    Check("texto número normalizado (9º dígito)", d.RootElement.GetProperty("number").GetString() == "5566984671226", q.Corpo);
    Check("texto corpo = mensagem editada", d.RootElement.GetProperty("body").GetString() == editada);
    Check("texto externalKey", (d.RootElement.GetProperty("externalKey").GetString() ?? "").StartsWith("waven_teste_"));
    Check("texto sem template", !q.Corpo.Contains("template"));
    Check("token fora da URL", !q.Caminho.Contains("TOKEN"));
}
Check("log registrou mensagem", WhatsAppLogService.Carregar().Any(l => l.Mensagem == editada && l.HttpStatusCode == 200));

requisicoes.Clear();
proximaResposta = (400, "{\"error\":{\"code\":131047,\"message\":\"Re-engagement message\"}}");
var r2 = await WhatsAppService.EnviarTextoAsync("66984671226", "oi", "teste");
Check("fora 24h detectado", r2.ForaDaJanela24h && !r2.Sucesso);
Check("fora 24h sem template automático", requisicoes.Count == 1 && !requisicoes[0].Caminho.EndsWith("/template"));

requisicoes.Clear();
proximaResposta = (200, "{\"ok\":true}");
var r3 = await WhatsAppService.EnviarTextoAsync("104", "oi", "teste");
Check("número inválido não envia", !r3.Sucesso && requisicoes.Count == 0);
var r4 = await WhatsAppService.EnviarTextoAsync("66984671226", "   ", "teste");
Check("mensagem vazia não envia", !r4.Sucesso && requisicoes.Count == 0);

var r5 = await WhatsAppService.EnviarTemplateWabaAsync("66984671226", "teste");
Check("template continua funcionando", r5.Sucesso && requisicoes.Count == 1 && requisicoes[0].Caminho.EndsWith("/template") && requisicoes[0].Corpo.Contains("\"atendimento\""));

// ── Janela (UI) ─────────────────────────────────────────────────────────────
SipConfig.DefinirParaTestes(new SipConfig { NomeUsuario = "Rodrigo", Ramal = "100" });
Exception? erroUi = null; string textoUi = ""; bool botaoAtivo = false, painelOculto = false;
var th = new Thread(() =>
{
    try
    {
        if (Application.Current == null) new App().InitializeComponent();
        var w = new WhatsAppMessageWindow("66984671226", "", "teste", "Cliente Teste");
        textoUi = w.txtMensagem.Text; botaoAtivo = w.btnEnviar.IsEnabled;
        painelOculto = w.panelJanela24h.Visibility == Visibility.Collapsed;
        w.txtMensagem.Text = ""; var desativou = !w.btnEnviar.IsEnabled;
        w.txtMensagem.Text = "editado"; if (!desativou || !w.btnEnviar.IsEnabled) throw new Exception("botão não acompanha o texto");
        // opcional: grava PNG da janela (normal e com o aviso de 24 h) na pasta do 1º argumento
        if (args.Length > 0)
        {
            w.txtMensagem.Text = textoUi;
            void Png(string nome)
            {
                w.Show(); w.UpdateLayout();
                var el = (FrameworkElement)w.Content;
                var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)el.ActualWidth, (int)el.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                bmp.Render(el);
                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder(); enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                using var fs = File.Create(Path.Combine(args[0], nome)); enc.Save(fs);
            }
            Png("whatsapp-texto.png");
            w.panelJanela24h.Visibility = Visibility.Visible; w.UpdateLayout(); w.panelJanela24h.BringIntoView(); w.txtRetorno.Text = "Mensagem não enviada: fora da janela de 24 h do WhatsApp.";
            Png("whatsapp-fora-24h.png");
        }
        w.Close();
    }
    catch (Exception ex) { erroUi = ex; }
});
th.SetApartmentState(ApartmentState.STA); th.Start(); th.Join();
Check("janela abre", erroUi == null, erroUi?.Message ?? "");
Check("janela msg preenchida c/ operador", textoUi == "Olá! Aqui é Rodrigo, da Almeida Gás. Em que posso ajudar?", textoUi);
Check("janela enviar ativo e painel 24h oculto", botaoAtivo && painelOculto);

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
