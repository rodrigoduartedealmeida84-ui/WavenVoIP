// v2.6.5 — mede, com uma CÓPIA dos dados reais, as operações que rodam no ciclo de
// sincronização (Google / Waven API / tela de contatos / favoritos). Uso:
//   WavenVoIP.PerfTests <pasta-com-copia-de-contatos.json-e-google_contacts_cache.json>
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using WavenVoIP.Models;
using WavenVoIP.Services;

var pasta = args.Length > 0 ? args[0] : throw new ArgumentException("informe a pasta com a cópia dos dados");
var tmp = Path.Combine(Path.GetTempPath(), "waven-perf-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tmp);
File.Copy(Path.Combine(pasta, "contatos.json"), Path.Combine(tmp, "contatos.json"));
foreach (var f in new[] { "favorites.json", "favoritos-globais.json" })
    if (File.Exists(Path.Combine(pasta, f))) File.Copy(Path.Combine(pasta, f), Path.Combine(tmp, f));
LogHelper.UsarPastaParaTestes(Path.Combine(tmp, "Logs"));
ContatoStorageService.UsarArquivoParaTestes(Path.Combine(tmp, "contatos.json"));
FavoritesStorageService.UsarPastaParaTestes(tmp);
var google = JsonSerializer.Deserialize<List<Contato>>(File.ReadAllText(Path.Combine(pasta, "google_contacts_cache.json")))!;

double Medir(string nome, Action a, int n = 3)
{
    a(); // aquecimento (JIT)
    var tempos = new List<double>();
    for (int i = 0; i < n; i++) { var sw = Stopwatch.StartNew(); a(); tempos.Add(sw.Elapsed.TotalMilliseconds); }
    var med = tempos.OrderBy(x => x).ElementAt(tempos.Count / 2);
    Console.WriteLine($"{nome,-48} mediana={med,8:F0} ms  (min {tempos.Min():F0} max {tempos.Max():F0})");
    return med;
}

Console.WriteLine($"contatos={ContatoStorageService.Carregar().Count} google={google.Count}");
Medir("Carregar contatos", () => ContatoStorageService.Carregar());
Medir("Sync Google -> contatos (lock do arquivo)", () => ContatoStorageService.SincronizarContatosGoogle(google));
Medir("Tela contatos (dedup+favoritos+ordenação)", () =>
{
    var (list, _) = ContatoStorageService.ComArquivoTravado(() => ContatoStorageService.Deduplicar(ContatoStorageService.Carregar(), salvarSeAlterou: true));
    var fav = new HashSet<string>(FavoritesStorageService.CarregarParaExibir().Select(f => PhoneNumberNormalizer.NormalizeBrazilPhone(new string((f.Numero ?? "").Where(char.IsDigit).ToArray()))));
    var norm = list.ToDictionary(c => c, c => PhoneNumberNormalizer.NormalizeBrazilPhone(new string((c.Numero ?? "").Where(char.IsDigit).ToArray())));
    _ = list.OrderByDescending(c => fav.Contains(norm[c])).ThenBy(c => c.Nome ?? "").ToList();
});
Medir("Favoritos (nomes por contato + exibir)", () =>
{
    FavoritesStorageService.AtualizarNomesPorContatos(ContatoStorageService.Carregar());
    _ = FavoritesStorageService.CarregarParaExibir();
});
Medir("Resolver nome (cache frio)", () => { ContatoStorageService.Salvar(ContatoStorageService.Carregar()); _ = ContatoStorageService.ResolverNomePorNumero("66984671226"); });
Medir("Resolver nome (cache quente) x1000", () => { for (int i = 0; i < 1000; i++) _ = ContatoStorageService.ResolverNomePorNumero("66984671226"); });

// Espera de uma thread de tela que precise do arquivo enquanto o sync do Google roda
var t = Task.Run(() => ContatoStorageService.SincronizarContatosGoogle(google));
Thread.Sleep(30);
var sw2 = Stopwatch.StartNew(); _ = ContatoStorageService.ComArquivoTravado(() => 0);
Console.WriteLine($"{"Bloqueio p/ outra thread durante sync Google",-48} {sw2.Elapsed.TotalMilliseconds,8:F0} ms");
t.Wait();

// ── Equivalência com o algoritmo anterior (2.6.4) ───────────────────────────────
static string Dig(string? v) => string.IsNullOrWhiteSpace(v) ? "" : new string(v.Where(char.IsDigit).ToArray());
static string ResolverAntigo(List<Contato> contatos, string numero)
{
    var n = Dig(numero); if (string.IsNullOrWhiteSpace(n)) return numero;
    var nNorm = PhoneNumberNormalizer.NormalizeBrazilPhone(n);
    var vs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { n, nNorm };
    if (nNorm.Length == 11 && nNorm[2] == '9') vs.Add(nNorm.Substring(0, 2) + nNorm.Substring(3));
    if (nNorm.Length == 10 && nNorm[2] >= '6' && nNorm[2] <= '9') vs.Add(nNorm.Substring(0, 2) + "9" + nNorm.Substring(2));
    var c = contatos.FirstOrDefault(c => { var cn = Dig(c.Numero); return vs.Contains(cn) || vs.Contains(PhoneNumberNormalizer.NormalizeBrazilPhone(cn)); });
    if (c != null) return c.Nome;
    var u8 = n.Length >= 8 ? n.Substring(n.Length - 8) : n;
    if (u8.Length >= 8) c = contatos.FirstOrDefault(c => Dig(c.Numero).EndsWith(u8, StringComparison.OrdinalIgnoreCase));
    return c != null ? c.Nome : numero;
}
var falhas = 0;
{
    var lista = ContatoStorageService.Carregar();
    var amostra = lista.Select(c => c.Numero ?? "").Concat(google.Select(g => g.Numero ?? ""))
        .Concat(new[] { "5566984671226", "6684671226", "84671226", "100", "104", "0", "", "abc", "11999990000", "556699999999" })
        .Distinct().Take(4000).ToList();
    var rnd = new Random(7);
    for (int i = 0; i < 500; i++) amostra.Add("66" + rnd.Next(80000000, 99999999));
    int dif = 0;
    foreach (var num in amostra)
        if (ResolverAntigo(lista, num) != ContatoStorageService.ResolverNomePorNumero(num)) { if (dif++ < 5) Console.WriteLine($"  DIF nome: {num}"); }
    var desconhecidos = amostra.Skip(amostra.Count - 500).ToList();
    var swA = Stopwatch.StartNew(); foreach (var num in desconhecidos) ResolverAntigo(lista, num); swA.Stop();
    var swN = Stopwatch.StartNew(); foreach (var num in desconhecidos) ContatoStorageService.ResolverNomePorNumero(num); swN.Stop();
    Console.WriteLine($"MESMA EXECUÇÃO resolver 500 nºs (histórico): antes={swA.ElapsedMilliseconds} ms depois={swN.ElapsedMilliseconds} ms");
    Console.WriteLine($"EQUIV resolver nome: {amostra.Count} números, diferenças={dif}"); if (dif > 0) falhas++;
}
{
    // merge do Google: algoritmo anterior (em memória) x atual (arquivo), partindo da mesma cópia
    var arq = Path.Combine(tmp, "contatos.json");
    var opts = new JsonSerializerOptions { WriteIndented = true };
    List<Contato> Ler() => JsonSerializer.Deserialize<List<Contato>>(File.ReadAllText(Path.Combine(pasta, "contatos.json")))!;
    var swOld = Stopwatch.StartNew();
    var contatos = Ler(); contatos.RemoveAll(c => c.FonteGoogle);
    var logNada = new Action<string>(_ => { });
    foreach (var g in google)
    {
        var raw = Dig(g.Numero); if (string.IsNullOrWhiteSpace(raw) || string.IsNullOrWhiteSpace(g.Nome)) continue;
        var numero = PhoneNumberNormalizer.NormalizeBrazilPhone(raw); if (string.IsNullOrWhiteSpace(numero)) numero = raw;
        var local = contatos.FirstOrDefault(c => !c.FonteGoogle && PhoneNumberNormalizer.NormalizeBrazilPhone(Dig(c.Numero)) == numero);
        if (local != null) { if (!local.EhRamalIssabel) ContatoSyncCoordinator.Reconciliar(local, g, logNada); continue; }
        if (ContactTombstoneService.EstaSuprimido(g.GoogleContactId, numero)) continue;
        if (!string.IsNullOrWhiteSpace(g.GoogleContactId) && contatos.Any(c => !c.FonteGoogle && c.GoogleContactId == g.GoogleContactId)) continue;
        contatos.Add(new Contato { Nome = g.Nome, Numero = numero, Observacao = "Google Contacts", FonteGoogle = true, AtualizadoEm = g.AtualizadoEm ?? DateTime.Now, GoogleContactId = g.GoogleContactId });
    }
    var ord = contatos.OrderByDescending(c => c.EhRamalIssabel).ThenByDescending(c => c.FonteGoogle == false).ThenBy(c => c.Nome, StringComparer.Ordinal).ToList();
    var (sem, _) = ContatoStorageService.Deduplicar(ord, salvarSeAlterou: false);
    swOld.Stop();
    var esperado = JsonSerializer.Serialize(sem.OrderByDescending(c => c.EhRamalIssabel).ThenByDescending(c => c.FonteGoogle == false).ThenBy(c => c.Nome).ToList(), opts);
    File.Copy(Path.Combine(pasta, "contatos.json"), arq, true);
    ContatoStorageService.UsarArquivoParaTestes(arq);
    var swNew = Stopwatch.StartNew();
    ContatoStorageService.SincronizarContatosGoogle(google);
    swNew.Stop();
    Console.WriteLine($"MESMA EXECUÇÃO merge Google: antes={swOld.ElapsedMilliseconds} ms (sem gravar) depois={swNew.ElapsedMilliseconds} ms (com gravação)");
    var obtido = JsonSerializer.Serialize(ContatoStorageService.Carregar(), opts);
    var ok = esperado == obtido;
    Console.WriteLine($"EQUIV merge Google: {(ok ? "idêntico" : "DIFERENTE")} ({sem.Count} contatos)"); if (!ok) falhas++;
}
try { Directory.Delete(tmp, true); } catch { }
Console.WriteLine(falhas == 0 ? "RESULTADO: OK" : $"RESULTADO: {falhas} FALHA(S)");
return falhas == 0 ? 0 : 1;
