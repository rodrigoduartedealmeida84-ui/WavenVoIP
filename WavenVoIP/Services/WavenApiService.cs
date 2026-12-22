using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using WavenVoIP.Models;

namespace WavenVoIP.Services
{
    /// <summary>
    /// Cliente HTTP para a Waven API. Sem estado — usa a config atual do SipConfig a cada chamada.
    /// </summary>
    public static class WavenApiService
    {
        private static readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };

        private static readonly JsonSerializerOptions _jsonOpts = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        // ── Config helpers ────────────────────────────────────────────────────

        private static (string url, string token) ObterConfig()
        {
            var cfg = SipConfig.CarregarSalva();
            return (cfg?.WavenApiUrl?.TrimEnd('/') ?? string.Empty,
                    cfg?.WavenApiToken ?? string.Empty);
        }

        private static HttpRequestMessage CriarRequest(HttpMethod method, string url, string token, object? body = null)
        {
            var req = new HttpRequestMessage(method, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            // v2.6.4 — chave de administrador dos favoritos globais: só no ramal admin e só
            // nas rotas de contatos/favoritos (nunca vai para CDR, AMI, diagnóstico etc.).
            if (url.Contains("/api/contacts", StringComparison.OrdinalIgnoreCase) ||
                url.Contains("/api/favorites", StringComparison.OrdinalIgnoreCase))
            {
                var cfgId = SipConfig.CarregarSalva();
                var chave = cfgId?.WavenApiChaveAdmin;
                if (!string.IsNullOrWhiteSpace(chave))
                    req.Headers.TryAddWithoutValidation("X-Waven-Admin-Key", chave.Trim());
            }
            if (body != null)
            {
                var json = JsonSerializer.Serialize(body);
                req.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }
            return req;
        }

        // ── Health ────────────────────────────────────────────────────────────

        public static async Task<(bool ok, string versao, string erro)> TestarAsync()
        {
            var (url, _) = ObterConfig();
            if (string.IsNullOrWhiteSpace(url)) return (false, "", "URL não configurada");
            try
            {
                var resp = await _http.GetAsync($"{url}/health").ConfigureAwait(false);
                var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                var health = JsonSerializer.Deserialize<WavenApiHealth>(json, _jsonOpts);
                return (health?.Status == "ok", health?.Version ?? "", "");
            }
            catch (Exception ex)
            {
                return (false, "", ex.Message);
            }
        }

        // ── Sync ──────────────────────────────────────────────────────────────

        public static async Task<WavenApiSyncResponse?> SyncAsync(string ramal, DateTime? since)
        {
            var (url, token) = ObterConfig();
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(token)) return null;

            var sinceStr = since.HasValue
                ? Uri.EscapeDataString(since.Value.ToUniversalTime().ToString("O"))
                : Uri.EscapeDataString(DateTime.MinValue.ToString("O"));

            var uri = $"{url}/api/contacts/sync?ramal={Uri.EscapeDataString(ramal)}&since={sinceStr}";
            try
            {
                using var req = CriarRequest(HttpMethod.Get, uri, token);
                using var resp = await _http.SendAsync(req).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return null;
                var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                return JsonSerializer.Deserialize<WavenApiSyncResponse>(json, _jsonOpts);
            }
            catch
            {
                return null;
            }
        }

        // ── CRUD contatos ─────────────────────────────────────────────────────

        public static async Task<(bool ok, WavenApiContact? contato, string erro)> CriarContatoAsync(
            string nome, string numero, string? empresa, string? observacao, string ramal)
        {
            var (url, token) = ObterConfig();
            if (string.IsNullOrWhiteSpace(url)) return (false, null, "URL não configurada");

            var body = new { nome, numero, empresa, observacao, criadoPor = ramal };
            try
            {
                using var req = CriarRequest(HttpMethod.Post, $"{url}/api/contacts", token, body);
                using var resp = await _http.SendAsync(req).ConfigureAwait(false);

                var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);

                if (resp.IsSuccessStatusCode || (int)resp.StatusCode == 201)
                {
                    var c = JsonSerializer.Deserialize<WavenApiContact>(json, _jsonOpts);
                    return (true, c, "");
                }
                // 409 = duplicado — retorna o existente
                if ((int)resp.StatusCode == 409)
                {
                    Log($"API_CONTACT_DUPLICATE | numero={numero}");
                    // v2.5.0 — a API devolve o contato que já existe: sem aproveitá-lo, o contato
                    // local ficava sem vínculo e nunca era sincronizado com os outros computadores.
                    WavenApiContact? existente = null;
                    try
                    {
                        using var doc = JsonDocument.Parse(json);
                        if (doc.RootElement.TryGetProperty("contact", out var ce))
                            existente = JsonSerializer.Deserialize<WavenApiContact>(ce.GetRawText(), _jsonOpts);
                    }
                    catch { }
                    return (true, existente, "Duplicado");
                }
                return (false, null, $"HTTP {(int)resp.StatusCode}");
            }
            catch (Exception ex)
            {
                return (false, null, ex.Message);
            }
        }

        public static async Task<bool> AtualizarContatoAsync(
            string id, string nome, string? empresa, string? observacao, string ramal, DateTime atualizadoEm)
            => (await AtualizarContatoComStatusAsync(id, nome, empresa, observacao, ramal, atualizadoEm).ConfigureAwait(false)) is >= 200 and < 300;

        // v2.6.5 — devolve o código HTTP (null = sem rede/erro de envio) para a fila offline saber
        // quando a API recusou de vez (ex.: 409 "servidor vence", 404 contato excluído).
        public static async Task<int?> AtualizarContatoComStatusAsync(
            string id, string nome, string? empresa, string? observacao, string ramal, DateTime atualizadoEm)
        {
            var (url, token) = ObterConfig();
            if (string.IsNullOrWhiteSpace(url)) return null;

            var body = new { nome, empresa, observacao, atualizadoPor = ramal, atualizadoEm };
            try
            {
                using var req = CriarRequest(HttpMethod.Put, $"{url}/api/contacts/{id}", token, body);
                using var resp = await _http.SendAsync(req).ConfigureAwait(false);
                return (int)resp.StatusCode;
            }
            catch { return null; }
        }

        public static async Task<bool> ExcluirContatoAsync(string id, string ramal)
            => (await ExcluirContatoComStatusAsync(id, ramal).ConfigureAwait(false)) is >= 200 and < 300;

        public static async Task<int?> ExcluirContatoComStatusAsync(string id, string ramal)
        {
            var (url, token) = ObterConfig();
            if (string.IsNullOrWhiteSpace(url)) return null;

            var body = new { excluidoPor = ramal };
            try
            {
                using var req = CriarRequest(HttpMethod.Delete, $"{url}/api/contacts/{id}", token, body);
                using var resp = await _http.SendAsync(req).ConfigureAwait(false);
                return (int)resp.StatusCode;
            }
            catch { return null; }
        }

        // ── Favoritos ─────────────────────────────────────────────────────────

        public static async Task<bool> AdicionarFavoritoAsync(
            string contactId, string ramal, string tipoFavorito = "usuario", string criadoPor = "")
        {
            var (url, token) = ObterConfig();
            if (string.IsNullOrWhiteSpace(url)) return false;

            var body = new
            {
                ramal         = tipoFavorito == "global" ? (string?)null : ramal,
                tipoFavorito,
                criadoPor     = string.IsNullOrWhiteSpace(criadoPor) ? ramal : criadoPor
            };
            try
            {
                using var req = CriarRequest(HttpMethod.Post, $"{url}/api/contacts/{contactId}/favorite", token, body);
                using var resp = await _http.SendAsync(req).ConfigureAwait(false);
                return resp.IsSuccessStatusCode || (int)resp.StatusCode == 201;
            }
            catch { return false; }
        }

        public static async Task<bool> RemoverFavoritoAsync(
            string contactId, string ramal, string tipoFavorito = "usuario")
        {
            var (url, token) = ObterConfig();
            if (string.IsNullOrWhiteSpace(url)) return false;

            var body = new
            {
                ramal         = tipoFavorito == "global" ? (string?)null : ramal,
                tipoFavorito,
                atualizadoPor = ramal
            };
            try
            {
                using var req = CriarRequest(HttpMethod.Delete, $"{url}/api/contacts/{contactId}/favorite", token, body);
                using var resp = await _http.SendAsync(req).ConfigureAwait(false);
                return resp.IsSuccessStatusCode;
            }
            catch { return false; }
        }

        // ── v2.6.4 — Favoritos globais (somente o administrador altera) ──────────
        // Retornam o status HTTP (0 = sem conexão). 403 = API recusou: não é o administrador.

        public static async Task<int> AlterarFavoritoGlobalAsync(string contactId, bool adicionar, string ramal)
        {
            var (url, token) = ObterConfig();
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(token)) return 0;
            var body = new { ramal = (string?)null, tipoFavorito = "global", criadoPor = ramal, atualizadoPor = ramal };
            try
            {
                using var req = CriarRequest(adicionar ? HttpMethod.Post : HttpMethod.Delete,
                    $"{url}/api/contacts/{contactId}/favorite", token, body);
                using var resp = await _http.SendAsync(req).ConfigureAwait(false);
                return (int)resp.StatusCode;
            }
            catch { return 0; }
        }

        public static async Task<int> ReordenarFavoritosGlobaisAsync(List<string> contactIds, string ramal)
        {
            var (url, token) = ObterConfig();
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(token)) return 0;
            try
            {
                using var req = CriarRequest(HttpMethod.Put, $"{url}/api/favorites/global/order", token,
                    new { contactIds, atualizadoPor = ramal });
                using var resp = await _http.SendAsync(req).ConfigureAwait(false);
                return (int)resp.StatusCode;
            }
            catch { return 0; }
        }

        // Migração 2.6.4: favoritos do administrador -> globais, na ordem dada. (status, ignorados)
        public static async Task<(int status, List<string> ignorados)> PromoverFavoritosGlobaisAsync(List<string> contactIds, string ramal)
        {
            var (url, token) = ObterConfig();
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(token)) return (0, new());
            try
            {
                using var req = CriarRequest(HttpMethod.Post, $"{url}/api/favorites/global/promote", token,
                    new { contactIds, atualizadoPor = ramal });
                using var resp = await _http.SendAsync(req).ConfigureAwait(false);
                var ign = new List<string>();
                if (resp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
                    if (doc.RootElement.TryGetProperty("ignorados", out var arr))
                        foreach (var x in arr.EnumerateArray()) ign.Add(x.GetString() ?? "");
                }
                return ((int)resp.StatusCode, ign);
            }
            catch { return (0, new()); }
        }

        // Consulta barata (só um número). null = sem conexão ou API anterior à 2.6.4.
        public static async Task<WavenApiFavoritosVersao?> ObterVersaoFavoritosGlobaisAsync()
        {
            var (url, token) = ObterConfig();
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(token)) return null;
            try
            {
                using var req = CriarRequest(HttpMethod.Get, $"{url}/api/favorites/global/version", token);
                using var resp = await _http.SendAsync(req).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return null;
                var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                return JsonSerializer.Deserialize<WavenApiFavoritosVersao>(json, _jsonOpts);
            }
            catch { return null; }
        }

        // ── Fase 2: CDR ──────────────────────────────────────────────────────────

        public static async Task<List<Models.ApiCdrRow>?> GetCdrCallsAsync(string ramal, int dias)
            => (await GetCdrAsync(ramal, dias, null).ConfigureAwait(false))?.Calls;

        /// <summary>URL base atual da Waven API — identifica de qual servidor veio um cache.</summary>
        internal static string UrlAtual() => ObterConfig().url;

        /// <summary>
        /// Consulta o CDR. Com <paramref name="desde"/> (o serverTime da resposta anterior) a
        /// API devolve só os grupos de chamada alterados desde então; sem ele, a janela inteira.
        /// </summary>
        public static async Task<Models.ApiCdrResponse?> GetCdrAsync(string ramal, int dias, string? desde)
        {
            var (url, token) = ObterConfig();
            if (string.IsNullOrWhiteSpace(url)) return null;

            var uri = $"{url}/api/cdr/calls?ramal={Uri.EscapeDataString(ramal)}&dias={dias}";
            if (!string.IsNullOrWhiteSpace(desde))
                uri += $"&desde={Uri.EscapeDataString(desde)}";
            try
            {
                using var req = CriarRequest(HttpMethod.Get, uri, token);
                using var resp = await _http.SendAsync(req).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    Log($"API_CDR_QUERY_ERROR | status={(int)resp.StatusCode}");
                    return null;
                }
                var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                var result = JsonSerializer.Deserialize<Models.ApiCdrResponse>(json, _jsonOpts);
                if (result != null) result.TamanhoBytes = json.Length;
                return result;
            }
            catch (Exception ex) { Log($"API_CDR_QUERY_ERROR | {ex.Message}"); return null; }
        }

        public static async Task<(bool ok, string message)> TestarCdrAsync()
        {
            var (url, token) = ObterConfig();
            if (string.IsNullOrWhiteSpace(url)) return (false, "URL nao configurada");
            try
            {
                using var req  = CriarRequest(HttpMethod.Get, $"{url}/api/cdr/test", token);
                using var resp = await _http.SendAsync(req).ConfigureAwait(false);
                return await ParseTesteResponseAsync(resp, "cdr/test");
            }
            catch (Exception ex)
            {
                Log($"API_CDR_TEST_ERROR | {ex.GetType().Name}: {ex.Message}");
                return (false, ex.Message);
            }
        }

        // ── Fase 3: AMI ──────────────────────────────────────────────────────────

        public static async Task<List<Models.ApiAmiExtension>?> GetAmiExtensionsAsync()
        {
            var (url, token) = ObterConfig();
            if (string.IsNullOrWhiteSpace(url)) return null;

            try
            {
                using var req = CriarRequest(HttpMethod.Get, $"{url}/api/ami/extensions", token);
                using var resp = await _http.SendAsync(req).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    Log($"API_AMI_CONNECT_ERROR | status={(int)resp.StatusCode}");
                    return null;
                }
                var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                return JsonSerializer.Deserialize<List<Models.ApiAmiExtension>>(json, _jsonOpts);
            }
            catch (Exception ex) { Log($"API_AMI_CONNECT_ERROR | {ex.Message}"); return null; }
        }

        /// Returns (peers, httpStatus, erro).
        /// httpStatus == 0 means network/timeout exception.
        /// peers is non-null only on HTTP 200.
        public static async Task<(List<Models.ApiAmiPeer>? peers, int httpStatus, string erro)> GetAmiPeersSafeAsync()
        {
            var (url, token) = ObterConfig();
            if (string.IsNullOrWhiteSpace(url))
                return (null, 0, "URL da Waven API não configurada");
            try
            {
                Log($"API_AMI_PEERS_REQUEST | url={url}/api/ami/peers");
                using var req  = CriarRequest(HttpMethod.Get, $"{url}/api/ami/peers", token);
                using var resp = await _http.SendAsync(req).ConfigureAwait(false);
                int code = (int)resp.StatusCode;
                Log($"API_AMI_PEERS_RESPONSE | httpStatus={code}");
                if (!resp.IsSuccessStatusCode)
                {
                    string body = string.Empty;
                    try { body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false); } catch { }
                    Log($"API_AMI_PEERS_ERROR | httpStatus={code} body={body}");
                    return (null, code, $"HTTP {code}");
                }
                var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                var list = JsonSerializer.Deserialize<List<Models.ApiAmiPeer>>(json, _jsonOpts);
                Log($"API_AMI_PEERS_OK | count={list?.Count ?? 0}");
                return (list ?? new(), code, string.Empty);
            }
            catch (Exception ex)
            {
                Log($"API_AMI_PEERS_EXCEPTION | {ex.GetType().Name}: {ex.Message}");
                return (null, 0, ex.Message);
            }
        }

        /// Testa o endpoint de Ramais ao Vivo (/api/ami/peers).
        /// Retorna (ok, mensagem) com contagem de ramais e status real.
        public static async Task<(bool ok, string message)> TestarRamaisAoVivoAsync()
        {
            var (url, token) = ObterConfig();
            if (string.IsNullOrWhiteSpace(url))
                return (false, "URL da Waven API não configurada");
            try
            {
                Log($"API_RAMAIS_TEST | url={url}/api/ami/peers");
                using var req  = CriarRequest(HttpMethod.Get, $"{url}/api/ami/peers", token);
                using var resp = await _http.SendAsync(req).ConfigureAwait(false);
                int code = (int)resp.StatusCode;
                Log($"API_RAMAIS_TEST_RESPONSE | httpStatus={code}");

                if (code == 404)
                    return (false, "Endpoint de Ramais ao Vivo não disponível na versão atual da Waven API.\n→ Implante waven-api-linux-x64.zip no servidor e reinicie o serviço.");
                if (code == 401 || code == 403)
                    return (false, $"Token da Waven API inválido (HTTP {code})");
                if (code >= 500)
                    return (false, $"AMI indisponível no servidor (HTTP {code})");
                if (!resp.IsSuccessStatusCode)
                    return (false, $"Waven API: HTTP {code}");

                var json  = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                var peers = JsonSerializer.Deserialize<List<Models.ApiAmiPeer>>(json, _jsonOpts);
                if (peers == null || peers.Count == 0)
                    return (false, "API respondeu mas não retornou ramais");

                int total = peers.Count;
                int online = 0, offline = 0, emLig = 0, indisp = 0;
                foreach (var p in peers)
                {
                    var s = p.Status?.ToLowerInvariant() ?? "";
                    if      (s == "online")   online++;
                    else if (s == "offline")  offline++;
                    else if (s is "emligacao" or "tocando" or "chamando") emLig++;
                    else    indisp++;
                }
                bool temReal = online > 0 || offline > 0 || emLig > 0;

                Log($"API_RAMAIS_TEST_OK | total={total} online={online} offline={offline} emLig={emLig} indisp={indisp}");

                if (!temReal)
                    return (false, $"API respondeu mas sem status real — {total} ramais Indisponível.\n→ Implante a Waven API atualizada para obter status online/offline do AMI.");

                var sb = new System.Text.StringBuilder();
                sb.Append($"Ramais ao Vivo OK — {total} ramais");
                sb.Append($" | {online} online | {offline} offline");
                if (emLig  > 0) sb.Append($" | {emLig} em ligação");
                if (indisp > 0) sb.Append($" | {indisp} indisponível");
                return (true, sb.ToString());
            }
            catch (Exception ex)
            {
                Log($"API_RAMAIS_TEST_EXCEPTION | {ex.GetType().Name}: {ex.Message}");
                return (false, "Waven API offline — " + ex.Message);
            }
        }

        public static async Task<(bool ok, string message)> TestarAmiAsync()
        {
            var (url, token) = ObterConfig();
            if (string.IsNullOrWhiteSpace(url)) return (false, "URL nao configurada");
            try
            {
                using var req  = CriarRequest(HttpMethod.Post, $"{url}/api/ami/test", token);
                using var resp = await _http.SendAsync(req).ConfigureAwait(false);
                return await ParseTesteResponseAsync(resp, "ami/test");
            }
            catch (Exception ex)
            {
                Log($"API_AMI_TEST_ERROR | {ex.GetType().Name}: {ex.Message}");
                return (false, ex.Message);
            }
        }

        // ── Fase 4: Filas em Tempo Real ──────────────────────────────────────────

        /// Retorna lista de filas com status em tempo real via /api/ami/queues-live.
        /// Retorna null em qualquer erro (rede, auth, server).
        public static async Task<(List<Models.ApiAmiQueue>? filas, int httpStatus, string erro)> GetAmiQueuesAsync()
        {
            var (url, token) = ObterConfig();
            if (string.IsNullOrWhiteSpace(url))
                return (null, 0, "URL da Waven API não configurada");
            try
            {
                Log($"API_AMI_QUEUES_REQUEST | url={url}/api/ami/queues-live");
                using var req  = CriarRequest(HttpMethod.Get, $"{url}/api/ami/queues-live", token);
                using var resp = await _http.SendAsync(req).ConfigureAwait(false);
                int code = (int)resp.StatusCode;
                Log($"API_AMI_QUEUES_RESPONSE | httpStatus={code}");
                if (!resp.IsSuccessStatusCode)
                    return (null, code, $"HTTP {code}");
                var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                var list = JsonSerializer.Deserialize<List<Models.ApiAmiQueue>>(json, _jsonOpts);
                Log($"API_AMI_QUEUES_OK | count={list?.Count ?? 0}");
                return (list ?? new(), code, string.Empty);
            }
            catch (Exception ex)
            {
                Log($"API_AMI_QUEUES_EXCEPTION | {ex.GetType().Name}: {ex.Message}");
                return (null, 0, ex.Message);
            }
        }

        // ── Helpers ───────────────────────────────────────────────────────────

        // ── v2.5.0: Puxar ligação ───────────────────────────────────────────────

        /// Canais ativos no PABX via /api/ami/calls. httpStatus 404 = API ainda sem o endpoint.
        public static async Task<(List<Models.CanalAtivo>? canais, int httpStatus, string erro)> GetAmiCallsAsync()
        {
            var (url, token) = ObterConfig();
            if (string.IsNullOrWhiteSpace(url)) return (null, 0, "URL da Waven API não configurada");
            try
            {
                using var req  = CriarRequest(HttpMethod.Get, $"{url}/api/ami/calls", token);
                using var resp = await _http.SendAsync(req).ConfigureAwait(false);
                int code = (int)resp.StatusCode;
                if (!resp.IsSuccessStatusCode) return (null, code, $"HTTP {code}");
                var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                var list = JsonSerializer.Deserialize<List<Models.CanalAtivo>>(json, _jsonOpts);
                return (list ?? new(), code, string.Empty);
            }
            catch (Exception ex) { return (null, 0, ex.Message); }
        }

        /// v2.5.0 — continuações da gravação de uma ligação (arquivo, data yyyy-MM-dd). Vazio quando não há.
        public static async Task<List<(string arquivo, string data)>> GetPartesGravacaoAsync(string linkedid, DateTime dia)
        {
            var lista = new List<(string, string)>();
            var (url, token) = ObterConfig();
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(linkedid)) return lista;
            try
            {
                using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(4));
                using var req = CriarRequest(HttpMethod.Get, $"{url}/api/cdr/recording-parts?linkedid={Uri.EscapeDataString(linkedid)}&date={dia:yyyy-MM-dd}", token);
                using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return lista;
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
                if (doc.RootElement.TryGetProperty("files", out var fs) && fs.ValueKind == JsonValueKind.Array)
                    foreach (var f in fs.EnumerateArray())
                    {
                        var nome = f.TryGetProperty("file", out var n) ? n.GetString() ?? "" : "";
                        var data = f.TryGetProperty("date", out var d) ? d.GetString() ?? "" : "";
                        if (nome.Length > 0 && nome == System.IO.Path.GetFileName(nome)) lista.Add((nome, data));
                    }
            }
            catch { }
            return lista;
        }

        /// v2.5.3 — link temporário assinado para ouvir/baixar uma gravação (/api/cdr/recording-link).
        /// status 200 = url absoluta pronta; 403 = ramal sem permissão (erro traz o motivo);
        /// qualquer outro (0 = sem API/sem rede, 404 = API antiga sem a função) = usar o caminho antigo.
        public static async Task<(int status, string url, string erro)> GetLinkGravacaoAsync(string arquivo, DateTime? dia, string ramal,
            string? apiUrlTeste = null)
        {
            var (url, token) = ObterConfig();
            if (!string.IsNullOrWhiteSpace(apiUrlTeste)) url = apiUrlTeste.TrimEnd('/');   // só o V250Tests usa
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(token)) return (0, "", "Waven API não configurada");
            try
            {
                var data = dia.HasValue ? $"&date={dia.Value:yyyy-MM-dd}" : "";
                using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(8));
                using var req = CriarRequest(HttpMethod.Get,
                    $"{url}/api/cdr/recording-link?file={Uri.EscapeDataString(arquivo)}{data}&ramal={Uri.EscapeDataString(ramal)}", token);
                using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
                var corpo = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                var status = (int)resp.StatusCode;
                string link = "", erro = "";
                try
                {
                    using var doc = JsonDocument.Parse(corpo);
                    if (doc.RootElement.TryGetProperty("url", out var u)) link = u.GetString() ?? "";
                    if (doc.RootElement.TryGetProperty("error", out var e)) erro = e.GetString() ?? "";
                }
                catch (JsonException) { }
                if (status == 200)
                {
                    if (!link.StartsWith("/api/rec/", StringComparison.Ordinal)) return (0, "", "resposta inesperada da API");
                    return (200, url + link, "");
                }
                return (status, "", erro);
            }
            catch (Exception ex) { return (0, "", ex.Message); }
        }

        /// v2.5.0 — este ramal pode usar "Remover atendente"? (false também quando a API ainda não tem a função)
        public static async Task<bool> PodeRemoverAtendenteAsync(string ramal)
        {
            var (url, token) = ObterConfig();
            if (string.IsNullOrWhiteSpace(url)) return false;
            try
            {
                using var req = CriarRequest(HttpMethod.Get, $"{url}/api/ami/conference/permission?ramal={Uri.EscapeDataString(ramal)}", token);
                using var resp = await _http.SendAsync(req).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return false;
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
                return doc.RootElement.TryGetProperty("podeRemover", out var p) && p.GetBoolean();
            }
            catch { return false; }
        }

        /// v2.5.0 — tira um atendente da ligação em conferência deste ramal (/api/ami/conference/remove).
        public static async Task<(bool ok, string mensagem)> RemoverAtendenteAsync(string ramalSolicitante, string ramalAlvo)
        {
            var (url, token) = ObterConfig();
            if (string.IsNullOrWhiteSpace(url)) return (false, "URL da Waven API não configurada");
            try
            {
                using var req = CriarRequest(HttpMethod.Post, $"{url}/api/ami/conference/remove", token, new { ramalSolicitante, ramalAlvo });
                using var resp = await _http.SendAsync(req).ConfigureAwait(false);
                int code = (int)resp.StatusCode;
                var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                Log($"API_AMI_CONF_REMOVE_RESPONSE | httpStatus={code}");
                if (code == 404 || code == 405) return (false, "A Waven API ainda não tem a função de remover atendente.");
                try
                {
                    using var doc = JsonDocument.Parse(json);
                    var r = doc.RootElement;
                    if (r.TryGetProperty("ok", out var okEl) && r.TryGetProperty("mensagem", out var msgEl))
                        return (okEl.GetBoolean(), msgEl.GetString() ?? string.Empty);
                    if (r.TryGetProperty("detail", out var det)) return (false, det.GetString() ?? $"HTTP {code}");
                }
                catch { }
                return (false, $"Resposta inesperada da API (HTTP {code}).");
            }
            catch (Exception ex) { return (false, ex.Message); }
        }

        /// v2.5.1 — recuperação de desligamento: derruba SOMENTE o canal do próprio ramal
        /// (/api/ami/hangup-own; o servidor confere ramal, canal e LinkedID). ok=null → API sem a função.
        public static async Task<(bool? ok, string mensagem, int httpStatus)> PostAmiHangupOwnAsync(string ramal, string canal, string linkedid, string numero, int idadeMinSeg)
        {
            var (url, token) = ObterConfig();
            if (string.IsNullOrWhiteSpace(url)) return (null, "URL da Waven API não configurada", 0);
            try
            {
                using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(8));
                using var req = CriarRequest(HttpMethod.Post, $"{url}/api/ami/hangup-own", token, new { ramal, canal, linkedid, numero, idadeMinSeg });
                using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
                int code = (int)resp.StatusCode;
                var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                Log($"API_AMI_HANGUP_OWN_RESPONSE | httpStatus={code}");
                if (code == 404 || code == 405) return (null, "A Waven API ainda não tem a função de encerrar o canal do ramal.", code);
                try
                {
                    using var doc = JsonDocument.Parse(json);
                    var r = doc.RootElement;
                    if (r.TryGetProperty("ok", out var okEl) && r.TryGetProperty("mensagem", out var msgEl))
                        return (okEl.GetBoolean(), msgEl.GetString() ?? string.Empty, code);
                }
                catch { }
                return (false, $"Resposta inesperada da API (HTTP {code}).", code);
            }
            catch (Exception ex) { return (null, ex.Message, 0); }
        }

        /// Pede à API para assumir uma chamada no ramal informado (/api/ami/pickup).
        public static async Task<(bool? ok, string mensagem, int httpStatus)> PostAmiPickupAsync(
            string canalCliente, string linkedid, string ramal, string nome, string numero, string sala = "800")
        {
            var (url, token) = ObterConfig();
            if (string.IsNullOrWhiteSpace(url)) return (null, "URL da Waven API não configurada", 0);
            try
            {
                using var req = CriarRequest(HttpMethod.Post, $"{url}/api/ami/pickup", token,
                    new { canalCliente, linkedid, ramal, nome, numero, sala });
                using var resp = await _http.SendAsync(req).ConfigureAwait(false);
                int code = (int)resp.StatusCode;
                var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                Log($"API_AMI_PICKUP_RESPONSE | httpStatus={code}");
                if (code == 404 || code == 405) return (null, "A Waven API ainda não tem a função de puxar ligação.", code);
                try
                {
                    using var doc = JsonDocument.Parse(json);
                    var r = doc.RootElement;
                    if (r.TryGetProperty("ok", out var okEl) && r.TryGetProperty("mensagem", out var msgEl))
                        return (okEl.GetBoolean(), msgEl.GetString() ?? string.Empty, code);
                    if (r.TryGetProperty("detail", out var det)) return (false, det.GetString() ?? $"HTTP {code}", code);
                }
                catch { }
                return (false, $"Resposta inesperada da API (HTTP {code}).", code);
            }
            catch (Exception ex) { return (null, ex.Message, 0); }
        }

        private static async Task<(bool ok, string message)> ParseTesteResponseAsync(
            HttpResponseMessage resp, string endpoint)
        {
            var status = (int)resp.StatusCode;
            var ct     = resp.Content.Headers.ContentType?.MediaType ?? "";
            var body   = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);

            Log($"CLIENT_API_RAW_RESPONSE | endpoint={endpoint} status={status} ct={ct} " +
                $"body={body[..Math.Min(300, body.Length)].Replace('\n', ' ').Replace('\r', ' ')}");

            // Body vazio
            if (string.IsNullOrWhiteSpace(body))
                return (false, $"Servidor retornou HTTP {status} com body vazio — " +
                               $"endpoint pode nao existir na versao atual da API.");

            // Resposta nao-JSON (HTML de 404/502 do Apache, pagina de erro, etc.)
            if (!ct.Contains("json", StringComparison.OrdinalIgnoreCase) &&
                !body.TrimStart().StartsWith("{", StringComparison.Ordinal))
            {
                var preview = body.Length > 120 ? body[..120].Trim() + "..." : body.Trim();
                return (false, $"HTTP {status} — resposta nao-JSON recebida. " +
                               $"Provavel causa: endpoint nao existe nessa versao da API. Preview: {preview}");
            }

            try
            {
                using var doc = JsonDocument.Parse(body);

                // Formato { ok, message } — retornado pelos endpoints de teste
                if (doc.RootElement.TryGetProperty("ok", out var okProp))
                {
                    var ok  = okProp.GetBoolean();
                    var msg = doc.RootElement.TryGetProperty("message", out var mp)
                              ? (mp.GetString() ?? "")
                              : (doc.RootElement.TryGetProperty("error", out var ep)
                                 ? (ep.GetString() ?? "") : "");
                    return (ok, msg);
                }

                // Formato ProblemDetails { status, detail } — retornado por Results.Problem
                if (doc.RootElement.TryGetProperty("detail", out var detailProp))
                    return (false, $"HTTP {status}: {detailProp.GetString()}");

                return (false, $"HTTP {status} — JSON sem campo 'ok': {body[..Math.Min(200, body.Length)]}");
            }
            catch (JsonException jex)
            {
                return (false, $"HTTP {status} — falha ao parsear JSON: {jex.Message} | body: {body[..Math.Min(150, body.Length)]}");
            }
        }

        private static void Log(string msg)
        {
            try { LogHelper.Info(msg); } catch { }
        }
    }
}
