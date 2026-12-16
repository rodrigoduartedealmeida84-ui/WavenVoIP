// WavenVoIP 2.6.4 — teste de INTEGRAÇÃO entre o ramal 100 (administrador) e outros ramais.
// Usa o código real do app (WavenApiService, WavenApiSyncService.PromoverFavoritosDoAdminAsync,
// FavoritesStorageService) contra a Waven API real compilada (bin/Release), com banco
// e pastas temporárias. Não toca sipconfig.json, favoritos nem a API de produção.
// Uso: WavenVoIP.FavIntegTests <caminho do WavenApi.dll>
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using WavenVoIP;
using WavenVoIP.Models;
using WavenVoIP.Services;

int ok = 0, falha = 0;
void Check(string nome, bool cond, string extra = "")
{
    if (cond) { ok++; Console.WriteLine($"  [PASS] {nome}"); }
    else { falha++; Console.WriteLine($"  [FAIL] {nome} {extra}"); }
}

var dll = Path.GetFullPath(args.Length > 0 ? args[0] : @"..\..\..\..\WavenApi\bin\Release\net8.0\WavenApi.dll");
var tmp = Path.Combine(Path.GetTempPath(), "waven-integ-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(tmp);
const string Url = "http://127.0.0.1:5098", Token = "TOKEN_INTEG_264_abcdefghijklmnop", ChaveAdmin = "chave-admin-integ-264";

var psi = new ProcessStartInfo("dotnet", $"\"{dll}\"")
{
    WorkingDirectory = Path.GetDirectoryName(dll)!, UseShellExecute = false,
    RedirectStandardOutput = true, RedirectStandardError = true
};
psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Testing";
psi.Environment["Urls"] = Url;
psi.Environment["WavenApi__DbPath"] = Path.Combine(tmp, "waven.db");
psi.Environment["WavenApi__BearerToken"] = Token;
psi.Environment["WavenApi__Favoritos__AdminRamal"] = "100";
psi.Environment["WavenApi__Favoritos__AdminChaveSha256"] =
    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ChaveAdmin))).ToLowerInvariant();
psi.Environment["Serilog__WriteTo__1__Args__path"] = Path.Combine(tmp, "log-.log");
var api = Process.Start(psi)!;
api.OutputDataReceived += (_, _) => { }; api.ErrorDataReceived += (_, _) => { };
api.BeginOutputReadLine(); api.BeginErrorReadLine();

// "Ser" um ramal = configuração em memória + pasta própria de favoritos.
void Ser(string ramal, bool chave = false, bool chaveErrada = false)
{
    SipConfig.DefinirParaTestes(new SipConfig
    {
        Ramal = ramal, Senha = "",   // nenhuma senha SIP é usada na autenticação dos favoritos
        UsarWavenApi = true, WavenApiUrl = Url, WavenApiToken = Token,
        WavenApiChaveAdmin = chave ? ChaveAdmin : (chaveErrada ? "chave-errada" : "")
    });
    var pasta = Path.Combine(tmp, "pc-" + ramal);
    Directory.CreateDirectory(pasta);
    FavoritesStorageService.UsarPastaParaTestes(pasta);
}
// Aplica no "PC" atual o que a API mandou (mesmo caminho do sync do app).
async Task<WavenApiSyncResponse> Sincronizar(string ramal)
{
    var s = (await WavenApiService.SyncAsync(ramal, null))!;
    FavoritesStorageService.PodeEditarGlobais = s.PodeEditarGlobais;
    WavenApiSyncService.AplicarFavoritosGlobais(s.FavoritosGlobais!);
    return s;
}
string Nomes(IEnumerable<FavoriteItem> l) => string.Join(",", l.Select(f => f.Nome + (f.Global ? "*" : "")));

try
{
    using (var http = new HttpClient())
        for (var i = 0; i < 60; i++)
        {
            try { if ((await http.GetAsync(Url + "/health")).IsSuccessStatusCode) break; } catch { }
            await Task.Delay(500);
        }

    // ── Preparação: contatos da empresa ─────────────────────────────────────
    Ser("100", chave: true);
    var ids = new Dictionary<string, string>();
    foreach (var (nome, num) in new[] { ("Cliente A", "34991220001"), ("Cliente B", "34991220002"), ("Cliente C", "34991220003"),
                                         ("Cliente D", "34991220004"), ("Fornecedor E", "34991220005") })
        ids[nome] = (await WavenApiService.CriarContatoAsync(nome, num, null, null, "100")).contato!.Id;

    // Pessoais existentes: 105 tem "Cliente B" e "Fornecedor E"; 104 tem "Cliente D".
    Ser("105");
    Check("01 105 adiciona favorito pessoal (Bearer da API, sem chave)",
          await WavenApiService.AdicionarFavoritoAsync(ids["Cliente B"], "105") &&
          await WavenApiService.AdicionarFavoritoAsync(ids["Fornecedor E"], "105"));
    Ser("104");
    Check("02 104 adiciona favorito pessoal", await WavenApiService.AdicionarFavoritoAsync(ids["Cliente D"], "104"));

    // Favoritos atuais do 100 (como na 2.6.3): C, A, B — com um sem vínculo (resolvido pela API).
    Ser("100", chave: true);
    Check("03 100 tem favoritos pessoais na API (com chave)",
          await WavenApiService.AdicionarFavoritoAsync(ids["Cliente C"], "100") &&
          await WavenApiService.AdicionarFavoritoAsync(ids["Cliente A"], "100"));
    FavoritesStorageService.Salvar(new List<FavoriteItem>
    {
        new() { Nome = "Cliente C", Numero = "34991220003", ContactId = ids["Cliente C"], Ordem = 0 },
        new() { Nome = "Cliente A", Numero = "34991220001", ContactId = ids["Cliente A"], Ordem = 1 },
        new() { Nome = "Cliente B", Numero = "34991220002", ContactId = null,             Ordem = 2 },
        new() { Nome = "Novo F",    Numero = "34991220006", ContactId = null,             Ordem = 3 },
    });

    // ── Promoção dos favoritos do 100 a globais (código real do app) ─────────
    var s100 = await Sincronizar("100");
    Check("04 API reconhece o 100 como administrador", s100.PodeEditarGlobais);
    Check("05 promoção dos favoritos do 100 concluída",
          await WavenApiSyncService.PromoverFavoritosDoAdminAsync(new List<Contato>(), "100"));
    s100 = await Sincronizar("100");
    Check("06 globais na MESMA ordem do 100 (C,A,B,F), F criado na API",
          string.Join(",", s100.FavoritosGlobais!.Select(g => g.Nome)) == "Cliente C,Cliente A,Cliente B,Novo F",
          string.Join(",", s100.FavoritosGlobais!.Select(g => g.Nome)));
    Check("07 100 sem duplicidade (pessoais viraram globais)", s100.FavoritosPessoais!.Count == 0 &&
          FavoritesStorageService.Carregar().Count == 0 && FavoritesStorageService.CarregarParaExibir().Count == 4);
    Check("08 repetir a promoção não duplica",
          await WavenApiSyncService.PromoverFavoritosDoAdminAsync(new List<Contato>(), "100") &&
          (await WavenApiService.SyncAsync("100", null))!.FavoritosGlobais!.Count == 4);

    // ── Outro ramal recebe ───────────────────────────────────────────────────
    Ser("105");
    var s105 = await Sincronizar("105");
    var v105 = (await WavenApiService.ObterVersaoFavoritosGlobaisAsync())!.Versao;
    var exib = FavoritesStorageService.CarregarParaExibir();
    Check("09 105 vê os globais do 100 na ordem + o pessoal dele, sem repetir B",
          Nomes(exib) == "Cliente C*,Cliente A*,Cliente B*,Novo F*" && s105.FavoritosPessoais!.Count == 2, Nomes(exib));
    Check("10 105 não pode editar globais", !s105.PodeEditarGlobais && exib.Where(f => f.Global).All(f => !f.PodeRemover));

    // ── 100 altera: inclui, edita, reordena, remove ─────────────────────────
    Ser("100", chave: true);
    Check("11 100 inclui global D", await WavenApiService.AlterarFavoritoGlobalAsync(ids["Cliente D"], true, "100") == 201);
    Check("12 100 edita contato global A",
          await WavenApiService.AtualizarContatoAsync(ids["Cliente A"], "Cliente A (editado)", null, null, "100", DateTime.UtcNow));
    var ordem = (await WavenApiService.SyncAsync("100", null))!.FavoritosGlobais!.Select(g => g.ContactId).ToList();
    ordem.Reverse();
    Check("13 100 reordena (inverte)", await WavenApiService.ReordenarFavoritosGlobaisAsync(ordem, "100") == 200);
    Check("14 100 remove global B", await WavenApiService.AlterarFavoritoGlobalAsync(ids["Cliente B"], false, "100") == 200);

    Ser("105");
    var v105b = (await WavenApiService.ObterVersaoFavoritosGlobaisAsync())!.Versao;
    Check("15 105 percebe a mudança só pela versão (sem reiniciar)", v105b > v105, $"{v105}->{v105b}");
    s105 = await Sincronizar("105");
    exib = FavoritesStorageService.CarregarParaExibir();
    Check("16 105 recebe inclusão, edição, nova ordem e remoção",
          Nomes(exib.Where(f => f.Global)) == "Cliente D*,Novo F*,Cliente A (editado)*,Cliente C*", Nomes(exib));
    Check("17 B removido dos globais volta como pessoal do 105 (o dele não foi apagado)",
          s105.FavoritosPessoais!.Contains(ids["Cliente B"]) && s105.FavoritosPessoais.Contains(ids["Fornecedor E"]));

    // ── Outro ramal tenta mexer nos globais / no 100 / em outro ramal ────────
    Check("18 105 não inclui global (403)", await WavenApiService.AlterarFavoritoGlobalAsync(ids["Fornecedor E"], true, "105") == 403);
    Check("19 105 não remove global (403)", await WavenApiService.AlterarFavoritoGlobalAsync(ids["Cliente C"], false, "105") == 403);
    Check("20 105 não reordena globais (403)", await WavenApiService.ReordenarFavoritosGlobaisAsync(ordem, "105") == 403);
    Check("21 105 não edita contato global",
          !await WavenApiService.AtualizarContatoAsync(ids["Cliente C"], "hack", null, null, "105", DateTime.UtcNow));
    Check("22 105 não exclui contato global", !await WavenApiService.ExcluirContatoAsync(ids["Cliente C"], "105"));
    Check("23 105 não mexe em favorito do 100", !await WavenApiService.AdicionarFavoritoAsync(ids["Fornecedor E"], "100"));
    Check("24 105 não remove favorito do 100", !await WavenApiService.RemoverFavoritoAsync(ids["Cliente C"], "100"));
    Ser("105", chaveErrada: true);
    Check("25 105 com chave de admin errada continua sem poder",
          await WavenApiService.AlterarFavoritoGlobalAsync(ids["Cliente C"], false, "105") == 403);
    Ser("105");
    Check("26 105 sem chave não promove favoritos a globais",
          (await WavenApiService.PromoverFavoritosGlobaisAsync(new List<string> { ids["Fornecedor E"] }, "105")).status == 403);
    Ser("104");
    var s104 = await Sincronizar("104");
    Check("27 104 com pessoal preservado e globais atualizados",
          s104.FavoritosPessoais!.SequenceEqual(new[] { ids["Cliente D"] }) && s104.FavoritosGlobais!.Count == 4);
    Check("28 104 remove o próprio pessoal", await WavenApiService.RemoverFavoritoAsync(ids["Cliente D"], "104"));

    Ser("100", chave: true);
    var f100 = await Sincronizar("100");
    Check("29 nada do que os outros tentaram mudou os favoritos do 100",
          string.Join(",", f100.FavoritosGlobais!.Select(g => g.Nome)) == "Cliente D,Novo F,Cliente A (editado),Cliente C" &&
          f100.FavoritosPessoais!.Count == 0);
}
finally
{
    try { api.Kill(true); api.WaitForExit(5000); } catch { }
    try { Directory.Delete(tmp, true); } catch { }
}
Console.WriteLine($"\nResultado: {ok} PASS / {falha} FAIL");
return falha == 0 ? 0 : 1;
