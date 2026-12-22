using System;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using WavenVoIP.Models;

namespace WavenVoIP.Services
{
    public static class WhatsAppService
    {
        // Template WABA usado para pedir que o cliente inicie/continue a conversa.
        // "atendimento" = UTILITY, pt_BR, APROVADO (Template ID 2121957131733113) —
        // substitui o "iniciar_conversa" (MARKETING) para reduzir o custo por envio.
        public const string TemplateNome   = "atendimento";
        public const string TemplateIdioma = "pt_BR";

        public static string RemoverPrefixoRota(string telefone)
        {
            var n = SomenteDigitos(telefone);
            if (n.Length >= 11 && (n[0] == '1' || n[0] == '2' || n[0] == '3'))
                return n.Substring(1);
            return n;
        }

        // v2.6.3 — o texto da tela de chamada é "Nome (numero)". Quando o nome tinha dígitos
        // (ex.: "4260 - DEUZINA LOPES (6692327870)"), SomenteDigitos juntava o código do
        // cliente ao telefone e o template ia para 5542606692327870. Se o texto tiver letras,
        // usa só o telefone: o último grupo entre parênteses ou, sem ele, a última sequência
        // de dígitos com 8+ caracteres. Texto só com número/máscara não é alterado.
        public static string ExtrairTelefone(string? texto)
        {
            var t = (texto ?? string.Empty).Trim();
            if (!t.Any(char.IsLetter)) return t;

            var grupos = System.Text.RegularExpressions.Regex.Matches(t, @"\(([^()]*)\)");
            for (int i = grupos.Count - 1; i >= 0; i--)
            {
                var g = grupos[i].Groups[1].Value;
                if (!g.Any(char.IsLetter) && SomenteDigitos(g).Length >= 8) return g.Trim();
            }

            // Sem parênteses: junta os blocos numéricos do FIM do texto só até formar um
            // telefone (10+ dígitos), para não puxar o código do cliente que vem antes.
            var tokens = t.Split(new[] { ' ', '	', '-' }, StringSplitOptions.RemoveEmptyEntries);
            var acumulado = string.Empty;
            for (int i = tokens.Length - 1; i >= 0; i--)
            {
                var tok = tokens[i].Trim('(', ')', '+', '.');
                if (tok.Length == 0 || !tok.All(char.IsDigit)) break;
                acumulado = tok + acumulado;
                if (acumulado.Length >= 10) break;
            }
            return acumulado.Length >= 8 ? acumulado : string.Empty;
        }

        // v2.6.3 — destino válido para o template: 55 + DDD existente + celular (9 + 8 dígitos)
        // ou fixo (8 dígitos começando em 2–5). Qualquer outra coisa é bloqueada antes do POST.
        public static bool DestinoValido(string? numeroNormalizado)
        {
            var n = numeroNormalizado ?? string.Empty;
            if (!n.StartsWith("55") || !n.All(char.IsDigit)) return false;
            var local = n.Substring(2);
            if (local.Length < 10 || !PhoneNumberNormalizer.DddExiste(local.Substring(0, 2))) return false;
            var assinante = local.Substring(2);
            if (assinante.Length == 9) return assinante[0] == '9';
            if (assinante.Length == 8) return assinante[0] >= '2' && assinante[0] <= '5';
            return false;
        }

        public static string NormalizarTelefoneParaEnvio(string telefone)
        {
            var n = RemoverPrefixoRota(ExtrairTelefone(telefone));

            if (n.StartsWith("00"))
                n = n.Substring(2);

            if (n.StartsWith("0") && n.Length > 10)
                n = n.TrimStart('0');

            // v2.4.0 — normalização central (remove 55 já presente, adiciona 9º dígito em
            // celular antigo) ANTES de reprefixar com 55 para o formato exigido pela API WABA.
            // Antes desta correção, um contato salvo sem o 9º dígito (comum vindo do
            // WhatsApp/Histórico) era enviado ao template iniciar_conversa sem o 9, e a
            // operadora/WhatsApp não reconhecia o destinatário.
            n = PhoneNumberNormalizer.NormalizeBrazilPhone(n);

            if (!n.StartsWith("55"))
                n = "55" + n;

            return n;
        }

        public static string GerarExternalKey(string tipoEvento)
        {
            return $"waven_{tipoEvento}_{DateTime.Now:yyyyMMddHHmmssfff}_{Guid.NewGuid():N}";
        }

        /// <summary>
        /// Envia template WABA atendimento (UTILITY, pt_BR) via API oficial Waven Chat.
        /// Único modo de envio desde a v2.6.7 (decisão: nunca texto livre). HTTP 2xx = aceito, não entregue.
        /// </summary>
        public static async Task<WhatsAppResultado> EnviarTemplateWabaAsync(
            string telefone, string tipoEvento = "manual", string? externalKey = null)
        {
            var config = WhatsAppConfigService.Carregar();
            var resultado = new WhatsAppResultado();
            var numeroNormalizado = NormalizarTelefoneParaEnvio(telefone);
            resultado.NumeroNormalizado = numeroNormalizado;
            externalKey ??= GerarExternalKey(tipoEvento);
            resultado.ExternalKey = externalKey;

            if (!DestinoValido(numeroNormalizado))
            {
                resultado.Debug = $"Número inválido para WhatsApp ({numeroNormalizado}). Use DDD + número.";
                LogHelper.WhatsApp($"WABA_INVALID_PHONE | numero_original={telefone} normalizado={numeroNormalizado}");
                return resultado;
            }

            if (string.IsNullOrWhiteSpace(config.ApiUrl))
            {
                resultado.Debug = "Configure a URL da API do WhatsApp em Configurações.";
                return resultado;
            }

            if (string.IsNullOrWhiteSpace(config.BearerToken))
            {
                resultado.Debug = "Configure o Bearer Token do canal em Configurações.";
                return resultado;
            }

            var endpoint = config.ApiUrl.TrimEnd('/') + "/template";
            var tokenMascarado = Mascarar(config.BearerToken);

            LogHelper.WhatsApp(
                $"WABA_TEMPLATE_SEND_START | numero={numeroNormalizado} " +
                $"template={TemplateNome} idioma={TemplateIdioma} " +
                $"endpoint={endpoint} token={tokenMascarado}");

            var payload = new
            {
                number = numeroNormalizado,
                isClosed = false,
                templateData = new
                {
                    messaging_product = "whatsapp",
                    to = numeroNormalizado,
                    type = "template",
                    template = new
                    {
                        name = TemplateNome,
                        language = new { code = TemplateIdioma }
                    }
                }
            };

            try
            {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                client.DefaultRequestHeaders.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", config.BearerToken);

                var json    = JsonSerializer.Serialize(payload);
                var content = new StringContent(json, Encoding.UTF8, "application/json");
                var response = await client.PostAsync(endpoint, content);

                resultado.HttpStatusCode = (int)response.StatusCode;
                resultado.RespostaBruta  = await response.Content.ReadAsStringAsync();
                (resultado.Status, resultado.TicketId) = AnalisarResposta(resultado.HttpStatusCode, resultado.RespostaBruta);
                resultado.Sucesso        = resultado.Status == StatusEnvioWhatsApp.AceitoPelaApi;
                resultado.Debug          = $"POST {endpoint}\nNúmero: {numeroNormalizado}\nHTTP: {resultado.HttpStatusCode}";

                if (resultado.Sucesso)
                    LogHelper.WhatsApp(
                                $"WABA_TEMPLATE_SEND_ACCEPTED | numero={numeroNormalizado} template={TemplateNome} idioma={TemplateIdioma} http={resultado.HttpStatusCode} ticket={resultado.TicketId} entrega=nao_confirmada");
                else
                    LogHelper.WhatsApp(
                        $"WABA_TEMPLATE_SEND_FAIL | numero={numeroNormalizado} template={TemplateNome} idioma={TemplateIdioma} http={resultado.HttpStatusCode} resposta={resultado.RespostaBruta}");
            }
            catch (TaskCanceledException)
            {
                resultado.Debug = "API indisponível (timeout).";
                LogHelper.WhatsApp($"WABA_TEMPLATE_SEND_FAIL | numero={numeroNormalizado} timeout=true");
            }
            catch (Exception ex)
            {
                resultado.Debug = ex.Message;
                LogHelper.WhatsApp(
                    $"WABA_TEMPLATE_SEND_FAIL | numero={numeroNormalizado} " +
                    $"ex={ex.GetType().Name}: {ex.Message}");
            }

            WhatsAppLogService.Registrar(new WhatsAppEnvioLog
            {
                TipoEvento    = tipoEvento,
                ExternalKey   = externalKey,
                Numero        = numeroNormalizado,
                Mensagem      = "template:" + TemplateNome,
                HttpStatusCode = resultado.HttpStatusCode,
                RespostaApi   = resultado.RespostaBruta,
                Debug         = resultado.Debug,
                DataHora      = DateTime.Now,
                Modo          = "template",
                Status        = resultado.Status.ToString(),
                TicketId      = resultado.TicketId
            });

            return resultado;
        }

        /// <summary>v2.6.7 — 2xx com "success" diferente de false = aceito pelo Waven Chat (NÃO entregue);
        /// qualquer outro caso = falha. Extrai o ticketId quando houver.</summary>
        internal static (StatusEnvioWhatsApp Status, string TicketId) AnalisarResposta(int http, string? corpo)
        {
            string ticket = string.Empty;
            bool? success = null;
            try
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(corpo) ? "{}" : corpo);
                var r = doc.RootElement;
                if (r.ValueKind == JsonValueKind.Object)
                {
                    if (r.TryGetProperty("success", out var sc) && (sc.ValueKind == JsonValueKind.True || sc.ValueKind == JsonValueKind.False)) success = sc.GetBoolean();
                    if (r.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object && d.TryGetProperty("ticketId", out var t))
                        ticket = t.ToString();
                }
            }
            catch { }
            var ok = http >= 200 && http < 300 && success != false;
            return (ok ? StatusEnvioWhatsApp.AceitoPelaApi : StatusEnvioWhatsApp.Falhou, ticket);
        }

        // ── v2.6.5 — mensagem de texto simples (API oficial, dentro da janela de 24 h) ──────────

        private static string Mascarar(string token)
        {
            if (string.IsNullOrWhiteSpace(token)) return "(vazio)";
            if (token.Length <= 10) return "***";
            return token[..6] + "************" + token[^4..];
        }

        private static string SomenteDigitos(string texto)
        {
            return new string((texto ?? string.Empty).Where(char.IsDigit).ToArray());
        }
    }
}
