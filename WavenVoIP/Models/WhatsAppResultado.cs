namespace WavenVoIP.Models
{
    public class WhatsAppResultado
    {
        public bool Sucesso { get; set; }
        public bool Bloqueado { get; set; }
        public int HttpStatusCode { get; set; }
        public string RespostaBruta { get; set; } = string.Empty;
        public string Debug { get; set; } = string.Empty;
        public string ExternalKey { get; set; } = string.Empty;
        public string NumeroNormalizado { get; set; } = string.Empty;
        // v2.6.7 — HTTP 200 do Waven Chat = "aceito", nunca "entregue".
        public StatusEnvioWhatsApp Status { get; set; } = StatusEnvioWhatsApp.NaoEnviado;
        public string TicketId { get; set; } = string.Empty;
    }

    public enum StatusEnvioWhatsApp
    {
        NaoEnviado,       // bloqueado antes de chamar a API (validação, configuração)
        AceitoPelaApi,    // Waven Chat respondeu 2xx: entrega no WhatsApp ainda não confirmada
        Entregue,
        Lido,
        Falhou
    }
}
