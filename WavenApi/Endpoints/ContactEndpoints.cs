using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using WavenApi.Data;
using WavenApi.Models;
using WavenApi.Services;

namespace WavenApi.Endpoints;

public static class ContactEndpoints
{
    public static void MapContactEndpoints(this WebApplication app)
    {
        var g = app.MapGroup("/api/contacts");
        g.MapGet("",            GetContacts);
        g.MapGet("/sync",       SyncContacts);
        g.MapPost("",           CreateContact);
        g.MapPut("/{id}",       UpdateContact);
        g.MapDelete("/{id}",    DeleteContact);
        g.MapPost("/{id}/favorite",   AddFavorite);
        g.MapDelete("/{id}/favorite", RemoveFavorite);

        // v2.6.4 — favoritos globais (somente admin altera; todos leem)
        var fg = app.MapGroup("/api/favorites/global");
        fg.MapGet("/version", GetGlobalVersion);
        fg.MapPut("/order",   ReorderGlobal);
        fg.MapPost("/promote", PromoteToGlobal);
    }

    private static WavenApiOptions.FavoritosOptions Fav(IOptions<WavenApiOptions> o) => o.Value.Favoritos ?? new();

    // Administrador (ramal 100) = Bearer da Waven API (middleware) + chave de administrador
    // conferida pelo hash no servidor. Nenhuma senha SIP é usada.
    private static bool Admin(HttpContext ctx, IOptions<WavenApiOptions> o) => FavoritosGlobais.EhAdmin(ctx, Fav(o));

    // ── GET /api/favorites/global/version ─────────────────────────────────────
    // Consulta barata feita pelos apps a cada poucos segundos; quando muda, o app faz o sync normal.
    private static async Task<IResult> GetGlobalVersion(HttpContext ctx, WavenDbContext db, IOptions<WavenApiOptions> opts)
    {
        var f = Fav(opts);
        return Results.Ok(new
        {
            versao            = await FavoritosGlobais.VersaoAsync(db),
            adminRamal        = f.AdminRamal,
            podeEditarGlobais = Admin(ctx, opts)
        });
    }

    // ── POST /api/favorites/global/promote ────────────────────────────────────
    // Migração 2.6.4: os favoritos do administrador viram globais NA ORDEM enviada. Globais que
    // já existiam e não vieram na lista ficam depois, na ordem atual (nada é apagado). As linhas
    // pessoais do administrador para esses contatos saem (agora são globais — sem duplicidade).
    // Idempotente: repetir não duplica nem muda nada.
    private static async Task<IResult> PromoteToGlobal(
        ReorderGlobalFavoritesRequest req, HttpContext ctx, WavenDbContext db,
        IOptions<WavenApiOptions> opts, ILoggerFactory lf)
    {
        var logger = lf.CreateLogger("WavenApi.Favoritos");
        var f = Fav(opts);
        if (!Admin(ctx, opts))
        {
            logger.LogWarning("FAVORITE_GLOBAL_DENIED | acao=promover por={Por}", req.AtualizadoPor ?? "?");
            return FavoritosGlobais.Proibido("Somente o administrador promove favoritos a globais.");
        }

        var pedidos = (req.ContactIds ?? new()).Where(i => !string.IsNullOrWhiteSpace(i))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var validos = await db.Contacts.Where(c => pedidos.Contains(c.Id) && !c.Excluido).Select(c => c.Id).ToListAsync();
        var setValidos = new HashSet<string>(validos, StringComparer.OrdinalIgnoreCase);
        var ignorados = pedidos.Where(p => !setValidos.Contains(p)).ToList();
        var ordemNova = pedidos.Where(setValidos.Contains).ToList();

        var atuais = await FavoritosGlobais.ListarAsync(db);
        var setNova = new HashSet<string>(ordemNova, StringComparer.OrdinalIgnoreCase);
        ordemNova.AddRange(atuais.Select(a => a.ContactId).Where(id => !setNova.Contains(id)));
        var pos = ordemNova.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i, StringComparer.OrdinalIgnoreCase);

        var linhasGlobais = await db.Favoritos.Where(x => x.TipoFavorito == FavoritosGlobais.Global).ToListAsync();
        var comGlobal = new HashSet<string>(linhasGlobais.Select(l => l.ContactId), StringComparer.OrdinalIgnoreCase);
        var criados = 0;
        foreach (var id in ordemNova.Where(id => !comGlobal.Contains(id)))
        {
            db.Favoritos.Add(new Favorito
            {
                Id = Guid.NewGuid().ToString(), ContactId = id, Ramal = null, TipoFavorito = FavoritosGlobais.Global,
                CriadoEm = DateTime.UtcNow, CriadoPor = req.AtualizadoPor ?? f.AdminRamal, Ordem = pos[id]
            });
            criados++;
        }
        var mudouOrdem = false;
        foreach (var l in linhasGlobais)
            if (pos.TryGetValue(l.ContactId, out var o) && l.Ordem != o) { l.Ordem = o; mudouOrdem = true; }

        var pessoaisAdmin = await db.Favoritos.Where(x => x.TipoFavorito == FavoritosGlobais.Usuario &&
            x.Ramal == f.AdminRamal).ToListAsync();
        var remPessoais = pessoaisAdmin.Where(x => setNova.Contains(x.ContactId)).ToList();
        db.Favoritos.RemoveRange(remPessoais);

        if (criados > 0 || mudouOrdem || remPessoais.Count > 0)
            await FavoritosGlobais.IncrementarVersaoAsync(db, req.AtualizadoPor ?? f.AdminRamal);
        await db.SaveChangesAsync();
        logger.LogWarning("FAVORITE_GLOBAL_PROMOTED | novos={Novos} total={Total} pessoaisAdminConvertidos={Pess} ignorados={Ign}",
            criados, ordemNova.Count, remPessoais.Count, ignorados.Count);
        return Results.Ok(new { ok = true, novos = criados, total = ordemNova.Count, ignorados,
            versao = await FavoritosGlobais.VersaoAsync(db) });
    }

    // ── PUT /api/favorites/global/order ───────────────────────────────────────
    private static async Task<IResult> ReorderGlobal(
        ReorderGlobalFavoritesRequest req, HttpContext ctx, WavenDbContext db,
        IOptions<WavenApiOptions> opts, ILoggerFactory lf)
    {
        var logger = lf.CreateLogger("WavenApi.Favoritos");
        var f = Fav(opts);
        if (!Admin(ctx, opts))
        {
            logger.LogWarning("FAVORITE_GLOBAL_DENIED | acao=reordenar por={Por}", req.AtualizadoPor ?? "?");
            return FavoritosGlobais.Proibido("Somente o administrador reorganiza os favoritos globais.");
        }

        var ids = (req.ContactIds ?? new()).Where(i => !string.IsNullOrWhiteSpace(i)).ToList();
        if (ids.Distinct(StringComparer.OrdinalIgnoreCase).Count() != ids.Count)
            return Results.BadRequest(new { error = "Lista com contato repetido" });

        var atuais = await FavoritosGlobais.ListarAsync(db);
        var setAtual = new HashSet<string>(atuais.Select(a => a.ContactId), StringComparer.OrdinalIgnoreCase);
        if (ids.Count != setAtual.Count || !ids.All(setAtual.Contains))
            return Results.Conflict(new
            {
                error   = "A lista de favoritos globais mudou. Atualize e tente de novo.",
                versao  = await FavoritosGlobais.VersaoAsync(db)
            });

        var pos = ids.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i, StringComparer.OrdinalIgnoreCase);
        var linhas = await db.Favoritos.Where(x => x.TipoFavorito == FavoritosGlobais.Global).ToListAsync();
        foreach (var l in linhas)
            if (pos.TryGetValue(l.ContactId, out var o)) l.Ordem = o;

        await FavoritosGlobais.IncrementarVersaoAsync(db, req.AtualizadoPor ?? f.AdminRamal);
        await db.SaveChangesAsync();
        logger.LogInformation("FAVORITE_GLOBAL_REORDERED | count={Count}", ids.Count);
        return Results.Ok(new { ok = true, versao = await FavoritosGlobais.VersaoAsync(db) });
    }

    // ── GET /api/contacts?ramal=100 ───────────────────────────────────────────

    private static async Task<IResult> GetContacts(string ramal, WavenDbContext db)
    {
        var contacts = await db.Contacts
            .Where(c => !c.Excluido)
            .Include(c => c.Favoritos)
            .OrderBy(c => c.Nome)
            .ToListAsync();

        return Results.Ok(contacts.Select(c => ToResponse(c, ramal)));
    }

    // ── GET /api/contacts/sync?since=<ISO8601>&ramal=100 ─────────────────────

    private static async Task<IResult> SyncContacts(
        string ramal, string? since, HttpContext ctx, WavenDbContext db, IOptions<WavenApiOptions> opts)
    {
        var sinceDate = DateTime.MinValue;
        if (!string.IsNullOrWhiteSpace(since))
            DateTime.TryParse(since, null, System.Globalization.DateTimeStyles.RoundtripKind, out sinceDate);

        var contacts = await db.Contacts
            .Where(c => c.AtualizadoEm > sinceDate)
            .Include(c => c.Favoritos)
            .OrderBy(c => c.AtualizadoEm)
            .ToListAsync();

        var favoritosAtuais = await db.Favoritos
            .Where(f => (f.Ramal == ramal || f.TipoFavorito == "global")
                     && db.Contacts.Any(c => c.Id == f.ContactId && !c.Excluido))
            .Select(f => f.ContactId)
            .Distinct()
            .ToListAsync();

        // v2.6.4 — globais (ordenados) e pessoais separados. favoritosAtuais continua igual
        // (pessoais + globais) para os apps 2.6.3 ou anteriores.
        var globais = await FavoritosGlobais.ListarAsync(db);
        var pessoais = await db.Favoritos
            .Where(f => f.TipoFavorito == FavoritosGlobais.Usuario && f.Ramal == ramal
                     && db.Contacts.Any(c => c.Id == f.ContactId && !c.Excluido))
            .Select(f => f.ContactId)
            .Distinct()
            .ToListAsync();
        var fav = Fav(opts);

        return Results.Ok(new
        {
            serverTime      = DateTime.UtcNow,
            contacts        = contacts.Select(c => ToResponse(c, ramal)),
            favoritosAtuais,
            favoritosGlobais  = globais.Select(g => new { contactId = g.ContactId, ordem = g.Ordem, nome = g.Nome, numero = g.Numero }),
            favoritosPessoais = pessoais,
            globaisVersao     = await FavoritosGlobais.VersaoAsync(db),
            adminRamal        = fav.AdminRamal,
            podeEditarGlobais = Admin(ctx, opts)
        });
    }

    // ── POST /api/contacts ────────────────────────────────────────────────────

    private static async Task<IResult> CreateContact(
        CreateContactRequest req, WavenDbContext db, ILoggerFactory lf)
    {
        var logger = lf.CreateLogger("WavenApi.Contacts");

        if (string.IsNullOrWhiteSpace(req.Nome) || string.IsNullOrWhiteSpace(req.Numero))
            return Results.BadRequest(new { error = "Nome e Numero são obrigatórios" });

        var numNorm = PhoneNormalizer.Normalize(req.Numero);

        var existing = await db.Contacts
            .Include(c => c.Favoritos)
            .FirstOrDefaultAsync(c => c.NumeroNormalizado == numNorm);

        Contact contact;

        if (existing is { Excluido: false })
        {
            logger.LogInformation("CONTACT_DUPLICATE | numero={Numero}", numNorm);
            return Results.Conflict(new
            {
                message = "Contato já existe",
                contact = ToResponse(existing, req.CriadoPor ?? string.Empty)
            });
        }

        if (existing is { Excluido: true })
        {
            existing.Nome         = req.Nome;
            existing.Empresa      = req.Empresa;
            existing.Observacao   = req.Observacao;
            existing.Excluido     = false;
            existing.ExcluidoEm   = null;
            existing.AtualizadoEm  = DateTime.UtcNow;
            existing.AtualizadoPor = req.CriadoPor ?? string.Empty;
            contact = existing;
            logger.LogInformation("CONTACT_REACTIVATED | id={Id} nome={Nome}", contact.Id, contact.Nome);
        }
        else
        {
            contact = new Contact
            {
                Id                = Guid.NewGuid().ToString(),
                Nome              = req.Nome,
                Numero            = req.Numero,
                NumeroNormalizado = numNorm,
                Empresa           = req.Empresa,
                Observacao        = req.Observacao,
                CriadoPor         = req.CriadoPor ?? string.Empty,
                AtualizadoPor     = req.CriadoPor ?? string.Empty,
                CriadoEm         = DateTime.UtcNow,
                AtualizadoEm     = DateTime.UtcNow
            };
            db.Contacts.Add(contact);
            logger.LogInformation("CONTACT_CREATED | id={Id} nome={Nome} numero={Numero}",
                contact.Id, contact.Nome, numNorm);
        }

        await db.SaveChangesAsync();
        return Results.Created($"/api/contacts/{contact.Id}",
            ToResponse(contact, req.CriadoPor ?? string.Empty));
    }

    // ── PUT /api/contacts/{id} ────────────────────────────────────────────────

    private static async Task<IResult> UpdateContact(
        string id, UpdateContactRequest req, HttpContext ctx, WavenDbContext db,
        IOptions<WavenApiOptions> opts, ILoggerFactory lf)
    {
        var logger = lf.CreateLogger("WavenApi.Contacts");

        var contact = await db.Contacts
            .Include(c => c.Favoritos)
            .FirstOrDefaultAsync(c => c.Id == id);

        if (contact is null || contact.Excluido) return Results.NotFound();

        if (req.AtualizadoEm.HasValue && req.AtualizadoEm.Value < contact.AtualizadoEm)
        {
            logger.LogInformation("CONTACT_CONFLICT | id={Id} server_wins", id);
            return Results.Conflict(new
            {
                message = "Conflito: versão do servidor é mais recente",
                contact = ToResponse(contact, req.AtualizadoPor ?? string.Empty)
            });
        }

        if (string.IsNullOrWhiteSpace(req.Nome))
            return Results.BadRequest(new { error = "Nome é obrigatório" });

        // v2.6.4 — contato que é favorito global só é editado pelo administrador.
        var ehGlobal = contact.Favoritos.Any(f => f.TipoFavorito == FavoritosGlobais.Global);
        if (ehGlobal && !Admin(ctx, opts))
        {
            logger.LogWarning("FAVORITE_GLOBAL_DENIED | acao=editar_contato id={Id} por={Por}", id, req.AtualizadoPor ?? "?");
            return FavoritosGlobais.Proibido("Este contato é um favorito global: só o administrador pode editá-lo.");
        }
        if (ehGlobal) await FavoritosGlobais.IncrementarVersaoAsync(db, req.AtualizadoPor ?? "");

        contact.Nome         = req.Nome;
        contact.Empresa      = req.Empresa;
        contact.Observacao   = req.Observacao;
        contact.AtualizadoPor = req.AtualizadoPor ?? string.Empty;
        contact.AtualizadoEm  = DateTime.UtcNow;

        await db.SaveChangesAsync();
        logger.LogInformation("CONTACT_UPDATED | id={Id} nome={Nome}", id, contact.Nome);
        return Results.Ok(ToResponse(contact, req.AtualizadoPor ?? string.Empty));
    }

    // ── DELETE /api/contacts/{id} ─────────────────────────────────────────────

    private static async Task<IResult> DeleteContact(
        string id, [FromBody] DeleteContactRequest req, HttpContext ctx, WavenDbContext db,
        IOptions<WavenApiOptions> opts, ILoggerFactory lf)
    {
        var logger = lf.CreateLogger("WavenApi.Contacts");
        var contact = await db.Contacts.FindAsync(id);
        if (contact is null || contact.Excluido) return Results.NotFound();

        // v2.6.4 — excluir o contato tiraria o favorito global de todos: só o administrador.
        if (await FavoritosGlobais.ContatoEhGlobalAsync(db, id))
        {
            if (!Admin(ctx, opts))
            {
                logger.LogWarning("FAVORITE_GLOBAL_DENIED | acao=excluir_contato id={Id} por={Por}", id, req.ExcluidoPor ?? "?");
                return FavoritosGlobais.Proibido("Este contato é um favorito global: só o administrador pode excluí-lo.");
            }
            await FavoritosGlobais.IncrementarVersaoAsync(db, req.ExcluidoPor ?? "");
        }

        contact.Excluido      = true;
        contact.ExcluidoEm    = DateTime.UtcNow;
        contact.AtualizadoEm  = DateTime.UtcNow;
        contact.AtualizadoPor = req.ExcluidoPor ?? string.Empty;

        await db.SaveChangesAsync();
        logger.LogInformation("CONTACT_DELETED | id={Id} nome={Nome}", id, contact.Nome);
        return Results.Ok(new { message = "Contato excluído" });
    }

    // ── POST /api/contacts/{id}/favorite ─────────────────────────────────────

    private static async Task<IResult> AddFavorite(
        string id, FavoriteRequest req, HttpContext ctx, WavenDbContext db,
        IOptions<WavenApiOptions> opts, ILoggerFactory lf)
    {
        var logger = lf.CreateLogger("WavenApi.Contacts");
        var contact = await db.Contacts.FindAsync(id);
        if (contact is null || contact.Excluido) return Results.NotFound();

        var tipo  = string.Equals(req.TipoFavorito, "global", StringComparison.OrdinalIgnoreCase)
                    ? "global" : "usuario";
        var ramal = tipo == "global" ? null : req.Ramal;

        if (tipo == "usuario" && string.IsNullOrWhiteSpace(ramal))
            return Results.BadRequest(new { error = "Ramal obrigatório para favorito tipo 'usuario'" });

        var negado = Autorizar(ctx, opts, tipo, ramal, "adicionar", id, req.CriadoPor, logger);
        if (negado is not null) return negado;

        var exists = tipo == FavoritosGlobais.Global
            ? await db.Favoritos.AnyAsync(f => f.ContactId == id && f.TipoFavorito == tipo)
            : await db.Favoritos.AnyAsync(f => f.ContactId == id && f.Ramal == ramal && f.TipoFavorito == tipo);

        if (exists) return Results.Ok(new { message = "Já é favorito" });

        var ordem = 0;
        if (tipo == FavoritosGlobais.Global)
        {
            ordem = (await db.Favoritos.Where(f => f.TipoFavorito == tipo)
                         .Select(f => (int?)f.Ordem).MaxAsync() ?? -1) + 1;
            await FavoritosGlobais.IncrementarVersaoAsync(db, req.CriadoPor ?? "");
        }

        db.Favoritos.Add(new Favorito
        {
            Id           = Guid.NewGuid().ToString(),
            ContactId    = id,
            Ramal        = ramal,
            TipoFavorito = tipo,
            CriadoEm    = DateTime.UtcNow,
            CriadoPor    = req.CriadoPor ?? ramal ?? "system",
            Ordem        = ordem
        });

        contact.AtualizadoEm  = DateTime.UtcNow;
        contact.AtualizadoPor = req.CriadoPor ?? ramal ?? string.Empty;

        await db.SaveChangesAsync();
        logger.LogInformation("FAVORITE_ADDED | contactId={Id} ramal={Ramal} tipo={Tipo}",
            id, ramal ?? "global", tipo);
        return Results.Created($"/api/contacts/{id}/favorite", new { message = "Favorito adicionado" });
    }

    // ── DELETE /api/contacts/{id}/favorite ───────────────────────────────────

    private static async Task<IResult> RemoveFavorite(
        string id, [FromBody] RemoveFavoriteRequest req, HttpContext ctx, WavenDbContext db,
        IOptions<WavenApiOptions> opts, ILoggerFactory lf)
    {
        var logger = lf.CreateLogger("WavenApi.Contacts");
        var tipo  = string.Equals(req.TipoFavorito, "global", StringComparison.OrdinalIgnoreCase)
                    ? "global" : "usuario";
        var ramal = tipo == "global" ? null : req.Ramal;

        var negado = Autorizar(ctx, opts, tipo, ramal, "remover", id, req.AtualizadoPor, logger);
        if (negado is not null) return negado;

        // global: remove também eventuais linhas duplicadas de bancos antigos
        var favs = await db.Favoritos.Where(f =>
            f.ContactId == id && f.Ramal == ramal && f.TipoFavorito == tipo).ToListAsync();

        if (favs.Count == 0) return Results.NotFound();

        db.Favoritos.RemoveRange(favs);
        if (tipo == FavoritosGlobais.Global)
            await FavoritosGlobais.IncrementarVersaoAsync(db, req.AtualizadoPor ?? "");

        var contact = await db.Contacts.FindAsync(id);
        if (contact is not null)
        {
            contact.AtualizadoEm  = DateTime.UtcNow;
            contact.AtualizadoPor = req.AtualizadoPor ?? ramal ?? string.Empty;
        }

        await db.SaveChangesAsync();
        logger.LogInformation("FAVORITE_REMOVED | contactId={Id} ramal={Ramal} tipo={Tipo}",
            id, ramal ?? "global", tipo);
        return Results.Ok(new { message = "Favorito removido" });
    }

    // ── Autorização (v2.6.4) ──────────────────────────────────────────────────
    // Global → exige chave de admin. Pessoal do ramal admin (ex.: 100) → também exige, para
    // que nenhum outro ramal altere os favoritos do 100 mandando ramal=100 no corpo.
    private static IResult? Autorizar(HttpContext ctx, IOptions<WavenApiOptions> opts, string tipo,
        string? ramal, string acao, string contactId, string? por, ILogger logger)
    {
        var f = Fav(opts);
        var exige = tipo == FavoritosGlobais.Global || FavoritosGlobais.EhRamalAdmin(ramal, f);
        if (!exige || Admin(ctx, opts)) return null;
        logger.LogWarning("FAVORITE_GLOBAL_DENIED | acao={Acao} tipo={Tipo} ramal={Ramal} contactId={Id} por={Por}",
            acao, tipo, ramal ?? "global", contactId, por ?? "?");
        return FavoritosGlobais.Proibido(tipo == FavoritosGlobais.Global
            ? "Somente o administrador altera os favoritos globais."
            : $"Somente o administrador altera os favoritos do ramal {f.AdminRamal}.");
    }

    // ── Helper ────────────────────────────────────────────────────────────────

    private static object ToResponse(Contact c, string ramal) => new
    {
        c.Id,
        c.Nome,
        c.Numero,
        c.NumeroNormalizado,
        c.Empresa,
        c.Observacao,
        isFavorito   = c.Favoritos.Any(f => f.Ramal == ramal || f.TipoFavorito == "global"),
        tipoFavorito = c.Favoritos
            .Where(f => f.Ramal == ramal || f.TipoFavorito == "global")
            .Select(f => f.TipoFavorito)
            .FirstOrDefault(),
        c.CriadoPor,
        c.AtualizadoPor,
        c.CriadoEm,
        c.AtualizadoEm,
        c.Excluido,
        c.ExcluidoEm
    };
}
