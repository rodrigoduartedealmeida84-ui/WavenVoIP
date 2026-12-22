// Uso: WavenUpdater.Tests.exe <zip 2.6.4> <zip 2.6.5>
using System.IO;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using WavenUpdater;

int ok = 0, falhas = 0;
void Check(string nome, bool cond, string extra = "")
{
    if (cond) { ok++; Console.WriteLine($"OK    {nome}"); }
    else { falhas++; Console.WriteLine($"FALHA {nome} {extra}"); }
}

// ── 1. Unitários ────────────────────────────────────────────────────────────
var b = @"C:\x\Backup";
string P(string n) => Path.Combine(b, n);
var pastas = new[] {
    P("backup_App_2.6.2_20261123_212308"), P("backup_App_2.6.0_20261111_165340"), P("pre-2.6.4-20261216_182715"),
    P("backup_20261216_183851"), P("backup_20261222_101419"), P("backup_20261222_101419_1"),
    P("backup_20261101_000000"), P("backup_manual"), P("backup_20261399_000000") };
Check("carimbo: backup_App_* não é do updater", UpdateWindow.LerCarimboBackup(P("backup_App_2.6.2_20261123_212308")) == null);
Check("carimbo: pre-* não é do updater", UpdateWindow.LerCarimboBackup(P("pre-2.6.4-20261216_182715")) == null);
Check("carimbo: data inválida ignorada", UpdateWindow.LerCarimboBackup(P("backup_20261399_000000")) == null);
Check("carimbo: backup_yyyyMMdd_HHmmss_1", UpdateWindow.LerCarimboBackup(P("backup_20261222_101419_1"))?.Seq == 1);
var rem = UpdateWindow.BackupsParaRemover(pastas, 3, null);
Check("prune: remove só o mais antigo do updater", rem.Count == 1 && rem[0] == P("backup_20261101_000000"), string.Join(",", rem));
var rem2 = UpdateWindow.BackupsParaRemover(pastas, 1, P("backup_20261216_183851"));
Check("prune: protegido nunca é removido", !rem2.Contains(P("backup_20261216_183851")) && rem2.Contains(P("backup_20261222_101419")) && !rem2.Contains(P("backup_20261222_101419_1")));
Check("prune: nunca remove App/pre/manual", !rem2.Any(p => p.Contains("App_") || p.Contains("pre-") || p.EndsWith("manual")));
// ordem alfabética antiga escolheria backup_App_2.6.2 como "mais novo"
Check("regressão: ordem por nome (código antigo) escolheria a isca 2.6.2", new[] { "backup_App_2.6.2_20261123_212308", "backup_App_2.6.0_20261111_165340", "backup_20261222_101419" }.OrderByDescending(x => x).First().Contains("App_2.6.2"));

var tmp = Path.Combine(Path.GetTempPath(), "WavenUpdTests_" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(tmp);
var inc = Path.Combine(tmp, "inc"); Directory.CreateDirectory(inc); File.WriteAllText(Path.Combine(inc, "WavenVoIP.exe"), "x");
Check("rollback: sem backup desta execução → nenhum", UpdateWindow.EscolherBackupRollback(null) == null);
Check("rollback: backup sem identificação → nenhum", UpdateWindow.EscolherBackupRollback(inc) == null);
File.WriteAllText(Path.Combine(inc, UpdateWindow.ArquivoInfoBackup), "versao=2.6.4");
Check("rollback: backup completo desta execução", UpdateWindow.EscolherBackupRollback(inc) == inc);
var dt = new DateTime(2026, 12, 22, 10, 0, 0);
Directory.CreateDirectory(Path.Combine(tmp, "backup_20261222_100000"));
Check("novo backup no mesmo segundo ganha sufixo", UpdateWindow.NovoCaminhoBackup(tmp, dt).EndsWith("backup_20261222_100000_1"));

// ── 2. Ponta a ponta com o WavenUpdater.exe real ─────────────────────────────
if (args.Length < 2) { Console.WriteLine($"\nWavenUpdater.Tests: {ok} OK, {falhas} falha(s) (sem ponta a ponta)"); return falhas == 0 ? 0 : 1; }
var zip264 = File.ReadAllBytes(args[0]); var zip265 = File.ReadAllBytes(args[1]);
var vOld = args.Length > 2 ? args[2] : "2.6.4"; var vNew = args.Length > 3 ? args[3] : "2.6.5";

// pacote que falha no meio da instalação: WavenVoIP.dll novo + entrada corrompida
byte[] ZipCorrompido()
{
    using var ms = new MemoryStream();
    using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true))
    {
        using var src = new ZipArchive(new MemoryStream(zip265));
        var dll = src.GetEntry("WavenVoIP.dll") ?? src.Entries.First(e => e.Name == "WavenVoIP.dll");
        using (var w = z.CreateEntry("WavenVoIP.dll").Open()) dll.Open().CopyTo(w);
        using (var w = z.CreateEntry("zz_corrompido.dll").Open()) w.Write(RandomNumberGenerator.GetBytes(4096));
    }
    var bytes = ms.ToArray();
    // estraga os dados comprimidos da 2ª entrada (cabeçalho local "PK\3\4" seguinte)
    int idx = -1; for (int i = 10; i < bytes.Length - 4; i++) if (bytes[i]==0x50&&bytes[i+1]==0x4B&&bytes[i+2]==3&&bytes[i+3]==4) { idx = i; }
    int nameLen = BitConverter.ToUInt16(bytes, idx + 26), extraLen = BitConverter.ToUInt16(bytes, idx + 28);
    int dataIni = idx + 30 + nameLen + extraLen;
    for (int i = 0; i < 64; i++) bytes[dataIni + i] = 0xFF;
    return bytes;
}
var pacotes = new Dictionary<string, byte[]> { ["/ok.zip"] = zip265, ["/ruim.zip"] = ZipCorrompido() };
int porta = 18000 + Random.Shared.Next(1000);
var http = new HttpListener(); http.Prefixes.Add($"http://127.0.0.1:{porta}/"); http.Start();
_ = Task.Run(async () => { while (http.IsListening) { try { var c = await http.GetContextAsync(); var d = pacotes.GetValueOrDefault(c.Request.Url!.AbsolutePath); c.Response.StatusCode = d == null ? 404 : 200; c.Response.ContentType = "application/zip"; if (d != null) { c.Response.ContentLength64 = d.Length; if (c.Request.HttpMethod != "HEAD") await c.Response.OutputStream.WriteAsync(d); } c.Response.Close(); } catch { } } });

var updSrc = Path.GetDirectoryName(typeof(UpdateWindow).Assembly.Location)!;
string Sha(byte[] d) => Convert.ToHexString(SHA256.HashData(d)).ToLowerInvariant();
var UpdateLog = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WavenVoIP", "Logs", "update.log");

(string app, string bk, string log) Executar(string cenario, string rota, Action<string, string>? preparar = null)
{
    var raiz = Path.Combine(tmp, cenario); var app = Path.Combine(raiz, "app"); var bk = Path.Combine(raiz, "Backup"); var upd = Path.Combine(raiz, "upd");
    Directory.CreateDirectory(app); Directory.CreateDirectory(bk); Directory.CreateDirectory(upd);
    ZipFile.ExtractToDirectory(new MemoryStream(zip264), app);
    foreach (var f in Directory.GetFiles(updSrc).Where(f => !Path.GetFileName(f).StartsWith("WavenUpdater.Tests"))) File.Copy(f, Path.Combine(upd, Path.GetFileName(f)));
    // pastas-isca que a ordem alfabética antiga escolheria
    var isca = Path.Combine(bk, "backup_App_2.6.2_20261123_212308"); Directory.CreateDirectory(isca);
    File.WriteAllText(Path.Combine(isca, "WavenVoIP.exe"), "ISCA_2.6.2"); File.WriteAllText(Path.Combine(isca, "WavenVoIP.dll"), "ISCA_2.6.2");
    Directory.CreateDirectory(Path.Combine(bk, "pre-2.6.4-20261216_182715"));
    preparar?.Invoke(app, bk);
    long ini = File.Exists(UpdateLog) ? new FileInfo(UpdateLog).Length : 0;
    var psi = new ProcessStartInfo(Path.Combine(upd, "WavenUpdater.exe"))
    { UseShellExecute = false, ArgumentList = { "--pid", "999999", "--zip", $"http://127.0.0.1:{porta}{rota}", "--sha256", Sha(pacotes[rota]),
      "--ver", vNew, "--oldver", vOld, "--app-dir", app, "--exe", "NAO_EXISTE_TESTE.exe", "--backup-dir", bk } };
    using var p = Process.Start(psi)!;
    string log = "";
    var limite = DateTime.Now.AddSeconds(90);
    while (DateTime.Now < limite)
    {
        Thread.Sleep(500);
        using (var fs = new FileStream(UpdateLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) { fs.Seek(ini, SeekOrigin.Begin); log = new StreamReader(fs).ReadToEnd(); }
        if (log.Contains("UPDATER_LAUNCH_MISSING") || log.Contains("UPDATER_ROLLBACK_OK") || log.Contains("UPDATER_ROLLBACK_SKIP") || log.Contains("UPDATER_ROLLBACK_ERROR")) break;
    }
    Thread.Sleep(800);
    if (!p.HasExited) { p.Kill(); p.WaitForExit(5000); } // tela de erro espera o usuário
    return (app, bk, log);
}
bool IgualA264(string app, out string dif)
{
    using var z = new ZipArchive(new MemoryStream(zip264));
    foreach (var e in z.Entries.Where(e => e.Name != ""))
    {
        var f = Path.Combine(app, e.FullName.Replace('\\', '/'));
        using var ms = new MemoryStream(); e.Open().CopyTo(ms);
        if (!File.Exists(f) || !File.ReadAllBytes(f).AsSpan().SequenceEqual(ms.ToArray())) { dif = e.FullName; return false; }
    }
    dif = ""; return true;
}
string Versao(string app) => FileVersionInfo.GetVersionInfo(Path.Combine(app, "WavenVoIP.exe")).ProductVersion ?? "";

// a) sucesso 2.6.4 → 2.6.5
var a = Executar("a_sucesso", "/ok.zip", (app, bk) => { for (int i = 1; i <= 4; i++) Directory.CreateDirectory(Path.Combine(bk, $"backup_2026120{i}_120000")); });
Check("E2E sucesso: versão 2.6.5", Versao(a.app) == vNew, Versao(a.app));
var novo = Directory.GetDirectories(a.bk, "backup_2026122*").FirstOrDefault();
Check("E2E sucesso: backup novo da 2.6.4 com identificação", novo != null && File.ReadAllText(Path.Combine(novo, UpdateWindow.ArquivoInfoBackup)).Contains("versao=" + vOld)
      && FileVersionInfo.GetVersionInfo(Path.Combine(novo, "WavenVoIP.exe")).ProductVersion == vOld);
Check("E2E sucesso: iscas App/pre preservadas", Directory.Exists(Path.Combine(a.bk, "backup_App_2.6.2_20261123_212308")) && Directory.Exists(Path.Combine(a.bk, "pre-2.6.4-20261216_182715")));
Check("E2E sucesso: prune mantém 3 do updater (o novo + 2 mais novos)", Directory.GetDirectories(a.bk).Count(d => UpdateWindow.LerCarimboBackup(d) != null) == 3
      && !Directory.Exists(Path.Combine(a.bk, "backup_20261201_120000")) && !Directory.Exists(Path.Combine(a.bk, "backup_20261202_120000")));

// b) falha no meio da instalação → rollback para a 2.6.4 correta
var bb = Executar("b_falha_extracao", "/ruim.zip");
Check("E2E falha: erro na instalação registrado", bb.log.Contains("UPDATER_ERROR"));
Check("E2E falha: rollback usa o backup desta execução (não a isca 2.6.2)", bb.log.Contains("UPDATER_ROLLBACK_START") && !bb.log.Contains("backup_App_2.6.2") && bb.log.Contains("UPDATER_ROLLBACK_OK"), bb.log.Split('\n').LastOrDefault(l => l.Contains("ROLLBACK")) ?? "");
Check("E2E falha: app volta idêntico à 2.6.4", IgualA264(bb.app, out var d1), d1);
Check("E2E falha: versão 2.6.4", Versao(bb.app) == vOld);
Check("E2E falha: arquivo de identificação não vai para o app", !File.Exists(Path.Combine(bb.app, UpdateWindow.ArquivoInfoBackup)));

// c) backup impossível → atualização abortada sem tocar no app
var c = Executar("c_backup_falha", "/ok.zip", (app, bk) => { Directory.Delete(bk, true); File.WriteAllText(bk, "arquivo no lugar da pasta"); });
Check("E2E backup falhou: atualização abortada", c.log.Contains("UPDATER_BACKUP_FAIL") && !c.log.Contains("UPDATER_SUCCESS"));
Check("E2E backup falhou: rollback não restaura nada de outra versão", c.log.Contains("UPDATER_ROLLBACK_SKIP"));
Check("E2E backup falhou: app intacto na 2.6.4", IgualA264(c.app, out var d2) && Versao(c.app) == vOld, d2);

http.Stop();
try { Directory.Delete(tmp, true); } catch { }
Console.WriteLine($"\nWavenUpdater.Tests: {ok} OK, {falhas} falha(s)");
return falhas == 0 ? 0 : 1;
