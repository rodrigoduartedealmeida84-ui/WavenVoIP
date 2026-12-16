namespace WavenApi.Models;

public class Favorito
{
    public string Id { get; set; } = string.Empty;
    public string ContactId { get; set; } = string.Empty;
    public Contact? Contact { get; set; }

    // null quando TipoFavorito="global"
    public string? Ramal { get; set; }

    // "usuario" | "global"
    public string TipoFavorito { get; set; } = "usuario";

    public DateTime CriadoEm { get; set; } = DateTime.UtcNow;
    public string CriadoPor { get; set; } = string.Empty;

    // v2.6.4 — posição do favorito GLOBAL na lista (definida só pelo administrador).
    // Favoritos pessoais ficam com 0 (a ordem pessoal continua só no computador).
    public int Ordem { get; set; }
}

// v2.6.4 — linha única (Id=1): versão dos favoritos globais. Sobe a cada alteração feita
// pelo administrador; os apps consultam só este número (barato) e, quando muda, fazem o
// sync normal de /api/contacts/sync.
public class FavoritosGlobaisMeta
{
    public int Id { get; set; } = 1;
    public long Versao { get; set; }
    public DateTime AtualizadoEm { get; set; } = DateTime.UtcNow;
    public string AtualizadoPor { get; set; } = string.Empty;
}
