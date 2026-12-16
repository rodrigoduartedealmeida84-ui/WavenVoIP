using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using WavenApi.Data;
using WavenApi.Models;

namespace WavenApi.Services;

// v2.6.4 — favoritos globais centralizados no ramal administrador (padrão 100).
//
// Autorização no BACKEND: todos os apps usam o mesmo Bearer, então o "ramal" que vem no
// corpo/query não prova nada. Só altera favoritos globais (e os favoritos do próprio ramal
// admin) quem mandar o header X-Waven-Admin-Key cuja SHA-256 bate com
// WavenApi:Favoritos:AdminChaveSha256. A chave só existe na configuração do ramal admin.
public static class FavoritosGlobais
{
    public const string HeaderChaveAdmin = "X-Waven-Admin-Key";
    public const string Global  = "global";
    public const string Usuario = "usuario";

    public static bool EhAdmin(HttpContext ctx, WavenApiOptions.FavoritosOptions o)
    {
        var esperado = (o.AdminChaveSha256 ?? "").Trim();
        if (esperado.Length != 64) return false;
        var chave = ctx.Request.Headers[HeaderChaveAdmin].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(chave)) return false;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(chave.Trim())));
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(hash.ToLowerInvariant()),
            Encoding.ASCII.GetBytes(esperado.ToLowerInvariant()));
    }

    public static bool EhRamalAdmin(string? ramal, WavenApiOptions.FavoritosOptions o) =>
        !string.IsNullOrWhiteSpace(ramal) &&
        string.Equals(ramal.Trim(), (o.AdminRamal ?? "").Trim(), StringComparison.OrdinalIgnoreCase);

    public static IResult Proibido(string motivo) =>
        Results.Json(new { ok = false, error = motivo, codigo = "FAVORITO_GLOBAL_SOMENTE_ADMIN" }, statusCode: 403);

    public static async Task<long> VersaoAsync(WavenDbContext db) =>
        (await db.FavoritosGlobaisMeta.AsNoTracking().FirstOrDefaultAsync(m => m.Id == 1))?.Versao ?? 0;

    // Chamado na MESMA unidade de trabalho da alteração (antes do SaveChanges).
    public static async Task IncrementarVersaoAsync(WavenDbContext db, string por)
    {
        var meta = await db.FavoritosGlobaisMeta.FirstOrDefaultAsync(m => m.Id == 1);
        if (meta is null) { meta = new FavoritosGlobaisMeta { Id = 1 }; db.FavoritosGlobaisMeta.Add(meta); }
        meta.Versao++;
        meta.AtualizadoEm = DateTime.UtcNow;
        meta.AtualizadoPor = por;
    }

    public static Task<bool> ContatoEhGlobalAsync(WavenDbContext db, string contactId) =>
        db.Favoritos.AnyAsync(f => f.ContactId == contactId && f.TipoFavorito == Global);

    // Lista ordenada e SEM duplicidade (no SQLite, NULL em índice UNIQUE não conflita —
    // duas linhas globais do mesmo contato são possíveis em bancos antigos).
    public record Item(string ContactId, int Ordem, string Nome, string Numero);

    public static async Task<List<Item>> ListarAsync(WavenDbContext db)
    {
        var linhas = await db.Favoritos.AsNoTracking()
            .Where(f => f.TipoFavorito == Global && f.Contact != null && !f.Contact.Excluido)
            .Select(f => new { f.ContactId, f.Ordem, f.CriadoEm, f.Contact!.Nome, f.Contact.NumeroNormalizado })
            .ToListAsync();
        return linhas
            .GroupBy(l => l.ContactId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderBy(x => x.Ordem).ThenBy(x => x.CriadoEm).First())
            .OrderBy(l => l.Ordem).ThenBy(l => l.CriadoEm)
            .Select(l => new Item(l.ContactId, l.Ordem, l.Nome, l.NumeroNormalizado))
            .ToList();
    }

    // ── Migração do banco (idempotente) ─────────────────────────────────────────
    // Bancos anteriores à 2.6.4 não têm Favoritos.Ordem. Antes de alterar qualquer coisa,
    // copia o banco inteiro (VACUUM INTO) para <db>.bak-pre-2.6.4-<data>. Nada é apagado:
    // só ganha a coluna e os globais recebem uma ordem inicial (ordem de criação).
    public static void MigrarBanco(WavenDbContext db, string dbPath, ILogger log)
    {
        var conn = db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open) conn.Open();

        bool tabelaExiste, temOrdem = false;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='Favoritos'";
            tabelaExiste = Convert.ToInt64(cmd.ExecuteScalar()) > 0;
        }
        if (!tabelaExiste) return; // banco novo: EnsureCreated já cria com Ordem

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA table_info(Favoritos)";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                if (string.Equals(r.GetString(1), "Ordem", StringComparison.OrdinalIgnoreCase)) temOrdem = true;
        }
        if (temOrdem) return;

        var backup = $"{dbPath}.bak-pre-2.6.4-{DateTime.UtcNow:yyyyMMdd_HHmmss}";
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "VACUUM INTO $p";
            cmd.Parameters.Add(new SqliteParameter("$p", backup));
            cmd.ExecuteNonQuery();
        }
        log.LogWarning("FAVORITOS_MIGRACAO_BACKUP | arquivo={Arquivo}", backup);

        using (var tx = conn.BeginTransaction())
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText =
                "ALTER TABLE Favoritos ADD COLUMN Ordem INTEGER NOT NULL DEFAULT 0;" +
                // ordem inicial dos globais = ordem de criação (0,1,2...)
                "UPDATE Favoritos SET Ordem = (SELECT count(*) FROM Favoritos f2 " +
                "  WHERE f2.TipoFavorito='global' AND (f2.CriadoEm < Favoritos.CriadoEm " +
                "  OR (f2.CriadoEm = Favoritos.CriadoEm AND f2.Id < Favoritos.Id))) " +
                "WHERE TipoFavorito='global';";
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
        log.LogWarning("FAVORITOS_MIGRACAO_OK | coluna Ordem criada; globais ordenados por criação");
    }
}
