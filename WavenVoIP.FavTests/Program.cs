// WavenVoIP 2.6.4 — testes dos favoritos globais (lado do app).
// Tudo numa pasta temporária: FavoritesStorageService.UsarPastaParaTestes.
using System.IO;
using System.Text.Json;
using WavenVoIP.Models;
using WavenVoIP.Services;

int ok = 0, falha = 0;
void Check(string nome, bool cond, string extra = "")
{
    if (cond) { ok++; Console.WriteLine($"  [PASS] {nome}"); }
    else { falha++; Console.WriteLine($"  [FAIL] {nome} {extra}"); }
}

var pasta = Path.Combine(Path.GetTempPath(), "waven-favtests-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(pasta);
FavoritesStorageService.UsarPastaParaTestes(pasta);
var arqPessoal = Path.Combine(pasta, "favorites.json");

try
{
    // Pessoais existentes (inclui um que também é global: mesmo número, sem ContactId)
    FavoritesStorageService.Salvar(new List<FavoriteItem>
    {
        new() { Nome = "Pessoal X", Numero = "34991110009", Ordem = 0 },
        new() { Nome = "Cliente A (cópia antiga)", Numero = "34991110001", Ordem = 1 },
        new() { Nome = "Pessoal Y", Numero = "34991110008", ContactId = "id-y", Ordem = 2 },
    });
    var bytesPessoal = File.ReadAllBytes(arqPessoal);

    var eventos = 0;
    FavoritesStorageService.FavoritosAlterados += () => eventos++;

    var globais = new List<FavoriteItem>
    {
        new() { ContactId = "id-c", Nome = "Cliente C", Numero = "34991110003" },
        new() { ContactId = "id-a", Nome = "Cliente A", Numero = "34991110001" },
        new() { ContactId = "id-y", Nome = "Pessoal Y global", Numero = "34991110008" },
    };
    Check("F01 SalvarGlobais grava quando muda", FavoritesStorageService.SalvarGlobais(globais));
    Check("F02 SalvarGlobais avisa a tela (FavoritosAlterados)", eventos == 1, $"eventos={eventos}");
    Check("F03 favorites.json pessoal NÃO foi alterado", File.ReadAllBytes(arqPessoal).SequenceEqual(bytesPessoal));
    Check("F04 lista igual não grava de novo nem avisa", !FavoritesStorageService.SalvarGlobais(globais) && eventos == 1);

    FavoritesStorageService.PodeEditarGlobais = false;
    var exib = FavoritesStorageService.CarregarParaExibir();
    Check("F05 globais primeiro, na ordem do administrador",
          exib.Take(3).Select(f => f.ContactId).SequenceEqual(new[] { "id-c", "id-a", "id-y" }),
          string.Join(",", exib.Select(f => f.Nome)));
    Check("F06 sem duplicidade: cópia pessoal de global (mesmo número / mesmo id) não repete",
          exib.Count == 4 && exib[3].Nome == "Pessoal X", string.Join(",", exib.Select(f => f.Nome)));
    Check("F07 ramal comum: global sem botão remover/reordenar",
          exib.Where(f => f.Global).All(f => !f.PodeRemover && !f.PodeReordenar));
    Check("F08 ramal comum: pessoal pode remover", exib.Where(f => !f.Global).All(f => f.PodeRemover && !f.PodeReordenar));
    Check("F09 pessoais continuam guardados (3) no favorites.json", FavoritesStorageService.Carregar().Count == 3);

    FavoritesStorageService.PodeEditarGlobais = true;
    exib = FavoritesStorageService.CarregarParaExibir();
    Check("F10 administrador: globais com remover e reordenar", exib.Where(f => f.Global).All(f => f.PodeRemover && f.PodeReordenar));
    Check("F11 administrador: não bloqueado ao editar contato global",
          !FavoritesStorageService.BloqueadoPorSerGlobal(new Contato { Nome = "Cliente A", Numero = "34991110001", WavenApiId = "id-a" }));

    Check("F12 EhGlobal por número (com/sem 55)", FavoritesStorageService.EhGlobal("5534991110003") && FavoritesStorageService.EhGlobal("34991110003"));
    Check("F13 EhGlobal por ContactId", FavoritesStorageService.EhGlobal("000", "id-a"));
    Check("F14 contato não global não é global", !FavoritesStorageService.EhGlobal("34991110009"));
    Check("F15 EhFavoritoExibido cobre pessoal e global",
          FavoritesStorageService.EhFavoritoExibido("34991110009") && FavoritesStorageService.EhFavoritoExibido("34991110003"));

    // Administrador removeu "Cliente A" e "Pessoal Y global" dos globais
    FavoritesStorageService.SalvarGlobais(new List<FavoriteItem> { globais[0] });
    exib = FavoritesStorageService.CarregarParaExibir();
    Check("F16 global removido: cópia pessoal guardada volta a aparecer (nada some indevidamente)",
          exib.Count == 4 && exib.Count(f => f.Global) == 1 &&
          exib.Any(f => !f.Global && f.Numero == "34991110001") && exib.Any(f => !f.Global && f.ContactId == "id-y"),
          string.Join(",", exib.Select(f => $"{f.Nome}{(f.Global ? "*" : "")}")));

    // Cache local permite abrir sem internet
    FavoritesStorageService.UsarPastaParaTestes(pasta); // limpa caches, relê do disco
    Check("F17 lista global relida do disco (abrir offline)",
          FavoritesStorageService.CarregarGlobais().Select(g => g.ContactId).SequenceEqual(new[] { "id-c" }) &&
          FavoritesStorageService.CarregarGlobais().All(g => g.Global));

    FavoritesStorageService.BackupAntesDaMigracao264();
    var baks = Directory.GetFiles(pasta, "favorites.json.bak-pre-2.6.4-*");
    Check("F18 backup do favorites.json criado e idêntico",
          baks.Length == 1 && File.ReadAllBytes(baks[0]).SequenceEqual(File.ReadAllBytes(arqPessoal)));

    // Contrato JSON
    var novo = JsonSerializer.Deserialize<WavenApiSyncResponse>(
        """
        {"serverTime":"2026-12-16T12:00:00Z","contacts":[],"favoritosAtuais":["a","b"],
         "favoritosGlobais":[{"contactId":"a","ordem":0,"nome":"A","numero":"34991110001"}],
         "favoritosPessoais":["b"],"globaisVersao":7,"adminRamal":"100","podeEditarGlobais":false}
        """);
    Check("F19 JSON da API 2.6.4 lido (globais/pessoais/versão)",
          novo?.FavoritosGlobais?.Count == 1 && novo.FavoritosGlobais[0].Numero == "34991110001" &&
          novo.FavoritosPessoais?.SequenceEqual(new[] { "b" }) == true && novo.GlobaisVersao == 7);
    var antigo = JsonSerializer.Deserialize<WavenApiSyncResponse>(
        """{"serverTime":"2026-12-16T12:00:00Z","contacts":[],"favoritosAtuais":["a"]}""");
    Check("F20 JSON de API antiga: campos novos nulos (app usa o caminho antigo)",
          antigo?.FavoritosGlobais == null && antigo?.FavoritosPessoais == null);
}
finally
{
    try { Directory.Delete(pasta, true); } catch { }
}

Console.WriteLine($"\nResultado: {ok} PASS / {falha} FAIL");
return falha == 0 ? 0 : 1;
