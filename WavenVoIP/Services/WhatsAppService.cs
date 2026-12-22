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
        /// Retorna Bloqueado=true se anti-spam (mesmo número nos últimos 5 min).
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
                resultado.Sucesso        = response.IsSuccessStatusCode;
                resultado.Debug          = $"POST {endpoint}\nNúmero: {numeroNormalizado}\nHTTP: {resultado.HttpStatusCode}";

                if (resultado.Sucesso)
                    LogHelper.WhatsApp(
                        $"WABA_TEMPLATE_SEND_SUCCESS | numero={numeroNormalizado} template={TemplateNome} idioma={TemplateIdioma} http={resultado.HttpStatusCode}");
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
                DataHora      = DateTime.Now
            });

            return resultado;
        }

        // ── v2.6.5 — mensagem de texto simples (API oficial, dentro da janela de 24 h) ──────────

        public const string MensagemPadrao = "Olá! Aqui é {nome_operador}, da Almeida Gás. Em que posso ajudar?";

        /// <summary>Nome do operador logado (nome do usuário configurado no ramal).</summary>
        public static string NomeOperadorLogado(SipConfig? cfg)
        {
            if (cfg == null) return string.Empty;
            foreach (var n in new[] { cfg.NomeUsuario, cfg.DisplayName, cfg.RamalNome })
                if (!string.IsNullOrWhiteSpace(n)) return n.Trim();
            return string.Empty;
        }

        public static string MontarMensagemPadrao(string? nomeOperador)
            => string.IsNullOrWhiteSpace(nomeOperador)
                ? MensagemPadrao.Replace("{nome_operador}, da", "a equipe da")
                : MensagemPadrao.Replace("{nome_operador}", nomeOperador.Trim());

        // Fora da janela de atendimento a Meta recusa texto livre (erro 131047 "Re-engagement
        // message"); o Waven Chat repassa o erro no corpo da resposta.
        public static bool EhRestricaoJanela24h(int httpStatus, string? resposta)
        {
            if (string.IsNullOrWhiteSpace(resposta)) return false;
            var r = resposta.ToLowerInvariant();
            if (r.Contains("131047") || r.Contains("re-engagement") || r.Contains("reengagement")) return true;
            // Frases genéricas só valem em erro: uma resposta de sucesso pode ecoar o texto enviado
            // (ex.: "entregamos em 24 horas") e não pode virar "fora da janela".
            if (httpStatus is >= 200 and < 300) return false;
            return r.Contains("24 hour") || r.Contains("24-hour") || r.Contains("24 horas") || r.Contains("24h") ||
                   r.Contains("customer service window") || r.Contains("janela de atendimento") || r.Contains("janela de 24");
        }

        /// <summary>
        /// Envia mensagem de texto pela API oficial (Waven Chat). Não envia template sozinho:
        /// fora da janela de 24 h devolve ForaDaJanela24h=true e a tela oferece o template.
        /// </summary>
        public static async Task<WhatsAppResultado> EnviarTextoAsync(
            string telefone, string mensagem, string tipoEvento = "manual", string? externalKey = null)
        {
            var config = WhatsAppConfigService.Carregar();
            var resultado = new WhatsAppResultado();
            var numeroNormalizado = NormalizarTelefoneParaEnvio(telefone);
            resultado.NumeroNormalizado = numeroNormalizado;
            externalKey ??= GerarExternalKey(tipoEvento);
            resultado.ExternalKey = externalKey;
            mensagem = (mensagem ?? string.Empty).Trim();

            if (!DestinoValido(numeroNormalizado))
            {
                resultado.Debug = $"Número inválido para WhatsApp ({numeroNormalizado}). Use DDD + número.";
                LogHelper.WhatsApp($"WABA_INVALID_PHONE | numero_original={telefone} normalizado={numeroNormalizado}");
                return resultado;
            }
            if (mensagem.Length == 0) { resultado.Debug = "Escreva a mensagem antes de enviar."; return resultado; }
            if (string.IsNullOrWhiteSpace(config.ApiUrl)) { resultado.Debug = "Configure a URL da API do WhatsApp em Configurações."; return resultado; }
            if (string.IsNullOrWhiteSpace(config.BearerToken)) { resultado.Debug = "Configure o Bearer Token do canal em Configurações."; return resultado; }

            var endpoint = config.ApiUrl.TrimEnd('/');
            LogHelper.WhatsApp($"WABA_TEXT_SEND_START | numero={numeroNormalizado} caracteres={mensagem.Length} endpoint={endpoint} token={Mascarar(config.BearerToken)}");
            var payload = new { number = numeroNormalizado, body = mensagem, externalKey };
            try
            {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                client.DefaultRequestHeaders.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", config.BearerToken);
                var content  = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                var response = await client.PostAsync(endpoint, content);
                resultado.HttpStatusCode  = (int)response.StatusCode;
                resultado.RespostaBruta   = await response.Content.ReadAsStringAsync();
                resultado.ForaDaJanela24h = EhRestricaoJanela24h(resultado.HttpStatusCode, resultado.RespostaBruta);
                resultado.Sucesso         = response.IsSuccessStatusCode && !resultado.ForaDaJanela24h;
                resultado.Debug           = $"POST {endpoint}\nNúmero: {numeroNormalizado}\nHTTP: {resultado.HttpStatusCode}";
                LogHelper.WhatsApp(resultado.Sucesso
                    ? $"WABA_TEXT_SEND_SUCCESS | numero={numeroNormalizado} http={resultado.HttpStatusCode}"
                    : $"WABA_TEXT_SEND_FAIL | numero={numeroNormalizado} http={resultado.HttpStatusCode} fora_janela_24h={resultado.ForaDaJanela24h} resposta={resultado.RespostaBruta}");
            }
            catch (TaskCanceledException)
            {
                resultado.Debug = "API indisponível (timeout).";
                LogHelper.WhatsApp($"WABA_TEXT_SEND_FAIL | numero={numeroNormalizado} timeout=true");
            }
            catch (Exception ex)
            {
                resultado.Debug = ex.Message;
                LogHelper.WhatsApp($"WABA_TEXT_SEND_FAIL | numero={numeroNormalizado} ex={ex.GetType().Name}: {ex.Message}");
            }

            WhatsAppLogService.Registrar(new WhatsAppEnvioLog
            {
                TipoEvento     = tipoEvento,
                ExternalKey    = externalKey,
                Numero         = numeroNormalizado,
                Mensagem       = mensagem,
                HttpStatusCode = resultado.HttpStatusCode,
                RespostaApi    = resultado.RespostaBruta,
                Debug          = resultado.Debug,
                DataHora       = DateTime.Now
            });
            return resultado;
        }

        /// <summary>
        /// Mantido para compatibilidade com telas de configuração e teste.
        /// Ignora o parâmetro mensagem e usa o template WABA atendimento.
        /// </summary>
        public static Task<WhatsAppResultado> EnviarMensagemAsync(
            string telefone, string mensagem, string tipoEvento = "manual", string? externalKey = null)
            => EnviarTemplateWabaAsync(telefone, tipoEvento, externalKey);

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
