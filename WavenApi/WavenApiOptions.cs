namespace WavenApi;

public class WavenApiOptions
{
    public string BearerToken    { get; set; } = string.Empty;
    public string DbPath         { get; set; } = "/opt/waven-api/data/waven.db";
    public int    MaxPayloadBytes { get; set; } = 1_048_576;

    // Fase 2 - CDR via MySQL local
    public MySqlOptions MySql { get; set; } = new();

    // Fase 3 - AMI via socket local
    public AmiOptions Ami { get; set; } = new();

    // Caminho local dos arquivos de gravacao do Asterisk
    public string RecordingsPath { get; set; } = "/var/spool/asterisk/monitor";

    // v2.5.3 — gravacoes por link temporario assinado (GET /api/cdr/recording-link -> GET /api/rec/{token})
    public GravacoesOptions Gravacoes { get; set; } = new();

    public class GravacoesOptions
    {
        // Chave HMAC dos links (Base64, >= 32 bytes). Vazia = chave aleatoria a cada inicio do servico:
        // links em aberto deixam de valer num reinicio e o app simplesmente pede outro.
        public string ChaveLink { get; set; } = string.Empty;
        public int ValidadeLinkSegundos { get; set; } = 300;

        // Ramais que nao podem ouvir/baixar gravacoes pelo app.
        public string[] RamaisSemAcesso { get; set; } = Array.Empty<string>();

        // true = cada ramal so recebe link de ligacoes em que aparece no CDR (mesmo linkedid);
        // os ramais de RamaisQueOuvemTodas continuam ouvindo qualquer gravacao. Desligado por
        // padrao para nao negar gravacao que hoje aparece no Historico — ligar depois de validar.
        public bool SomenteParticipantes { get; set; } = false;
        public string[] RamaisQueOuvemTodas { get; set; } = new[] { "100" };
    }

    // Diagnostico remoto (telemetria) — ver WavenApi/Endpoints/DiagnosticsEndpoints.cs
    public DiagnosticsOptions Diagnostics { get; set; } = new();

    // v2.6.4 — favoritos globais: só o ramal administrador, provando a chave de administrador
    // (header X-Waven-Admin-Key), altera favoritos globais e os favoritos do próprio ramal admin.
    // O servidor guarda só o SHA-256 (hex) da chave. Vazio = ninguém altera os globais.
    public FavoritosOptions Favoritos { get; set; } = new();

    public class FavoritosOptions
    {
        public string AdminRamal       { get; set; } = "100";
        public string AdminChaveSha256 { get; set; } = string.Empty;
    }

    public class DiagnosticsOptions
    {
        // Retencao: snapshots (heartbeats) sao volumosos e de baixo valor individual —
        // apagados apos poucos dias. Incidents (eventos de alerta) sao raros e valiosos
        // para investigacao — mantidos por mais tempo.
        public int RetencaoSnapshotsDias { get; set; } = 15;
        public int RetencaoIncidentsDias { get; set; } = 90;

        // Rate limit server-side por instalacao — rede de seguranca final independente
        // do rate limit do cliente (defende contra cliente com bug/versao antiga).
        public int MinIntervaloHeartbeatSegundos { get; set; } = 20;
        public int MinIntervaloIncidentSegundos  { get; set; } = 5;
    }

    public class MySqlOptions
    {
        public string Host                    { get; set; } = "127.0.0.1";
        public int    Port                    { get; set; } = 3306;
        public string Database                { get; set; } = "asteriskcdrdb";
        public string Table                   { get; set; } = "cdr";
        public string User                    { get; set; } = string.Empty;
        public string Password                { get; set; } = string.Empty;
        public int    ConnectionTimeoutSeconds { get; set; } = 10;
    }

    public class AmiOptions
    {
        public string Host            { get; set; } = "127.0.0.1";
        public int    Port            { get; set; } = 5038;
        public string User            { get; set; } = string.Empty;
        public string Password        { get; set; } = string.Empty;
        public int    ConnectTimeoutMs { get; set; } = 5000;

        // Ramais que podem usar "Remover atendente" numa ligação puxada em conferência
        // (WavenVoIP 2.5.0). Ajustável em appsettings: "Ami": { "RamaisQuePodemRemoverAtendente": ["100","104"] }.
        public string[] RamaisQuePodemRemoverAtendente { get; set; } = new[] { "100" };
    }
}
