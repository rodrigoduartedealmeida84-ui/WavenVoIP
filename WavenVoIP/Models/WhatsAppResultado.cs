namespace WavenVoIP.Models
{
    public class WhatsAppResultado
    {
        public bool Sucesso { get; set; }
        public bool Bloqueado { get; set; }
        // v2.6.5 — a API oficial recusou texto livre: passou a janela de 24 h do cliente
        public bool ForaDaJanela24h { get; set; }
        public int HttpStatusCode { get; set; }
        public string RespostaBruta { get; set; } = string.Empty;
        public string Debug { get; set; } = string.Empty;
        public string ExternalKey { get; set; } = string.Empty;
        public string NumeroNormalizado { get; set; } = string.Empty;
    }
}
