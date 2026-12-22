using System;

namespace WavenVoIP.Models
{
    public class WhatsAppEnvioLog
    {
        public string TipoEvento { get; set; } = string.Empty;
        public string ExternalKey { get; set; } = string.Empty;
        public string Numero { get; set; } = string.Empty;
        public string Mensagem { get; set; } = string.Empty;
        public int HttpStatusCode { get; set; }
        public string RespostaApi { get; set; } = string.Empty;
        public string Debug { get; set; } = string.Empty;
        public DateTime DataHora { get; set; } = DateTime.Now;
        // v2.6.7
        public string Modo { get; set; } = string.Empty;          // template (único modo desde a v2.6.7)
        public string Status { get; set; } = string.Empty;        // ver StatusEnvioWhatsApp
        public string TicketId { get; set; } = string.Empty;
    }
}
