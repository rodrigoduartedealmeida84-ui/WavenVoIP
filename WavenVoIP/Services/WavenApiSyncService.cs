using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WavenVoIP.Models;

namespace WavenVoIP.Services
{
    /// <summary>
    /// Gerencia sincronização periódica de contatos com a Waven API.
    /// Inclui: migração inicial de favoritos globais, offline queue, sync incremental.
    /// </summary>
    public sealed class WavenApiSyncService : IDisposable
    {
        // ── Paths ─────────────────────────────────────────────────────────────

        private static readonly string StateFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WavenVoIP", "api-sync.json");

        private static readonly string QueueFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WavenVoIP", "api-queue.json");

        // ── Estado ────────────────────────────────────────────────────────────

        private readonly string _ramal;
        private readonly Timer _timer;
        private readonly CancellationTokenSource _cts = new();
        private int _syncEmAndamento;

        // v2.6.4 — favoritos globais quase em tempo real: a cada 10s pergunta só a VERSÃO dos
        // globais (um número). Se mudou, dispara o MESMO sync de sempre (OnTick) — nenhuma
        // sincronização paralela. Só liga depois que a API mostrou ser 2.6.4+.
        private readonly Timer _timerVersao;
        private long _versaoGlobaisConhecida = -1;
        private int _versaoEmAndamento;
        private volatile bool _apiTemGlobais;
        private static WavenApiSyncService? _instancia;

        public WavenApiSyncService(string ramal)
        {
            _ramal = ramal;
            _instancia = this;
            // Sync a cada 60 segundos; primeira execução após 3s (deixa a UI carregar)
            _timer = new Timer(OnTick, null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(60));
            _timerVersao = new Timer(OnTickVersao, null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(10));
        }

        /// <summary>Pede um sync agora (ex.: logo depois do administrador alterar um global).</summary>
        public static void SolicitarSyncImediato() => _instancia?.OnTick(null);

        private void OnTickVersao(object? _)
        {
            if (_cts.IsCancellationRequested || !_apiTemGlobais) return;
            if (Interlocked.CompareExchange(ref _versaoEmAndamento, 1, 0) != 0) return;
            Task.Run(async () =>
            {
                try
                {
                    var v = await WavenApiService.ObterVersaoFavoritosGlobaisAsync().ConfigureAwait(false);
                    if (v == null) return;
                    FavoritesStorageService.PodeEditarGlobais = v.PodeEditarGlobais;
                    if (v.Versao != Interlocked.Read(ref _versaoGlobaisConhecida))
                    {
                        Log($"FAVORITO_GLOBAL_VERSAO_MUDOU | de={Interlocked.Read(ref _versaoGlobaisConhecida)} para={v.Versao}");
                        OnTick(null);
                    }
                }
                finally { Interlocked.Exchange(ref _versaoEmAndamento, 0); }
            }, _cts.Token).FireAndForget("WavenApiSyncService.OnTickVersao");
        }

        // ── Timer callback ────────────────────────────────────────────────────

        private void OnTick(object? _)
        {
            if (_cts.IsCancellationRequested) return;
            if (Interlocked.CompareExchange(ref _syncEmAndamento, 1, 0) != 0) return;
            // v2.4.4 — catalogado como fire-and-forget NÃO PROTEGIDO (try/finally sem catch):
            // qualquer exceção não tratada dentro de SincronizarAsync() (rede, JSON, I/O de
            // state file) escapava silenciosa até o GC coletar esta Task. Agora observada no
            // momento real da falha. Comportamento do sync em si não muda.
            Task.Run(async () =>
            {
                try   { await SincronizarAsync().ConfigureAwait(false); }
                finally { Interlocked.Exchange(ref _syncEmAndamento, 0); }
            }, _cts.Token).FireAndForget("WavenApiSyncService.OnTick");
        }

        // ── Sync principal ────────────────────────────────────────────────────

        private static bool _syncCompletoFeito;

        public async Task SincronizarAsync()
        {
            var cfg = SipConfig.CarregarSalva();
            if (cfg?.UsarWavenApi != true ||
                string.IsNullOrWhiteSpace(cfg.WavenApiUrl) ||
                string.IsNullOrWhiteSpace(cfg.WavenApiToken)) return;

            Log("API_CONTACT_SYNC_START");

            // 1. Migração única: exporta favoritos atuais como globais de sistema
            var state = CarregarState();
            if (!state.MigracaoConcluida)
            {
                // v2.6.4 — NÃO promove mais os favoritos deste computador a globais: só o
                // administrador define globais (a API recusaria de qualquer outro ramal).
                Log("API_CONTACT_GLOBAL_FAVORITE_MIGRATION_SKIPPED | v2.6.4: globais só pelo administrador");
                state.MigracaoConcluida = true;
                SalvarState(state);
            }

            // 1b. Seed único: garante contatos globais pré-configurados em todas as instalações
            if (!state.SeedGlobaisConcluido)
            {
                await SeedContatosGlobaisAsync();
                state.SeedGlobaisConcluido = true;
                SalvarState(state);
            }

            // 1c. Nomes que mudaram neste computador (ex.: o Google tinha o nome mais recente) e
            // precisam chegar à Waven API para valer em todos os computadores.
            while (ContatoSyncCoordinator.RenomearNaApi.TryDequeue(out var r))
            {
                EnfileirarOffline(new WavenApiOfflineOp
                {
                    Op = "UPDATE", ContactId = r.wavenApiId, Ramal = _ramal,
                    Payload = JsonSerializer.Serialize(new UpdateOpPayload(r.nome, null, r.observacao, r.quandoUtc))
                });
            }

            // 2. Drena fila offline antes de sincronizar
            await DrenaFilaOfflineAsync();

            // 3. Sync incremental
            // v2.5.0 — a primeira sincronização de cada abertura do app é COMPLETA: um contato da
            // empresa que tenha se perdido neste computador volta sozinho (a incremental só traz
            // o que mudou desde a última vez e nunca o devolveria).
            var completo = !_syncCompletoFeito;
            var sync = await WavenApiService.SyncAsync(_ramal, completo ? null : state.LastSyncUtc).ConfigureAwait(false);

            if (sync == null)
            {
                Log("API_CONTACT_SYNC_FAILED | offline ou erro de autenticação");
                return;
            }

            // 4. Aplica contatos recebidos na storage local
            if (sync.FavoritosGlobais != null)
            {
                // v2.6.4 — API com favoritos globais separados. O favorites.json passa a
                // guardar só os PESSOAIS; os globais vão para favoritos-globais.json.
                if (!state.BackupFavoritos264)
                {
                    FavoritesStorageService.BackupAntesDaMigracao264();
                    state.BackupFavoritos264 = true;
                    SalvarState(state);
                }
                FavoritesStorageService.PodeEditarGlobais = sync.PodeEditarGlobais;

                // v2.6.4 — 1ª vez do administrador: os favoritos dele viram globais, na ordem dele.
                if (sync.PodeEditarGlobais && !state.PromocaoAdmin264)
                {
                    if (await PromoverFavoritosDoAdminAsync(ContatoStorageService.Carregar(), _ramal).ConfigureAwait(false))
                    {
                        state.PromocaoAdmin264 = true;
                        SalvarState(state);
                        sync = await WavenApiService.SyncAsync(_ramal, null).ConfigureAwait(false) ?? sync;
                    }
                }

                // Enquanto a promoção do administrador não terminar, não remove nada dos
                // favoritos locais dele (usa a lista completa, como na 2.6.3).
                var adminPendente = sync.PodeEditarGlobais && !state.PromocaoAdmin264;
                AplicarContatos(sync.Contacts, adminPendente ? sync.FavoritosAtuais : (sync.FavoritosPessoais ?? new List<string>()));
                AplicarFavoritosGlobais(sync.FavoritosGlobais ?? new List<WavenApiFavoritoGlobal>());
                Interlocked.Exchange(ref _versaoGlobaisConhecida, sync.GlobaisVersao);
                state.GlobaisVersao = sync.GlobaisVersao;
                _apiTemGlobais = true;
            }
            else
            {
                AplicarContatos(sync.Contacts, sync.FavoritosAtuais);
            }
            if (completo) { _syncCompletoFeito = true; Log($"API_CONTACT_SYNC_FULL | contacts={sync.Contacts.Count}"); }

            state.LastSyncUtc = sync.ServerTime;
            SalvarState(state);

            Log($"API_CONTACT_SYNC_DONE | contacts={sync.Contacts.Count} favoritos={sync.FavoritosAtuais.Count}");
        }

        // ── Migração inicial dos 7 favoritos globais ──────────────────────────

        private async Task MigrarFavoritosGlobaisAsync()
        {
            Log("API_CONTACT_GLOBAL_FAVORITE_MIGRATION_START");

            var favoritos = FavoritesStorageService.Carregar();
            if (favoritos.Count == 0)
            {
                Log("API_CONTACT_GLOBAL_FAVORITE_MIGRATION_DONE | nenhum favorito local para migrar");
                return;
            }

            var contatos = ContatoStorageService.Carregar();
            var migrados = 0;

            foreach (var fav in favoritos)
            {
                var numNorm = PhoneNumberNormalizer.NormalizeBrazilPhone(
                    new string(fav.Numero.Where(char.IsDigit).ToArray()));

                // Encontra o contato local correspondente
                var contatoLocal = contatos.FirstOrDefault(c =>
                {
                    var cn = PhoneNumberNormalizer.NormalizeBrazilPhone(
                        new string(c.Numero.Where(char.IsDigit).ToArray()));
                    return cn == numNorm;
                });

                var nome = contatoLocal?.Nome ?? fav.Nome;
                var numero = numNorm;

                if (string.IsNullOrWhiteSpace(nome) || string.IsNullOrWhiteSpace(numero)) continue;

                // Cria o contato na API (retorna existente se já existe)
                var (ok, apiContact, _) = await WavenApiService.CriarContatoAsync(
                    nome, numero,
                    empresa: contatoLocal?.Observacao,
                    observacao: null,
                    ramal: "system").ConfigureAwait(false);

                if (!ok || apiContact == null)
                {
                    // Contato duplicado (409) — tenta obter o ID via sync full
                    var syncFull = await WavenApiService.SyncAsync(_ramal, null).ConfigureAwait(false);
                    apiContact = syncFull?.Contacts.FirstOrDefault(c => c.NumeroNormalizado == numNorm);
                }

                if (apiContact == null) continue;

                // Marca como favorito GLOBAL (CriadoPor="system")
                var favOk = await WavenApiService.AdicionarFavoritoAsync(
                    apiContact.Id, ramal: "", tipoFavorito: "global", criadoPor: "system")
                    .ConfigureAwait(false);

                if (favOk)
                {
                    Log($"API_CONTACT_FAVORITE_MIGRATED | id={apiContact.Id} nome={nome} tipo=global");
                    migrados++;
                }
            }

            Log($"API_CONTACT_GLOBAL_FAVORITE_MIGRATION_DONE | migrados={migrados}");
        }

        // ── Seed de contatos globais pré-configurados ─────────────────────────

        private static readonly (string Nome, string Numero)[] _contatosGlobaisSeed = new[]
        {
            ("Suporte Dlink Sistemas", "3832010900"),
        };

        private async Task SeedContatosGlobaisAsync()
        {
            Log("API_CONTACT_GLOBAL_SEED_START");

            // Garante que os contatos existem localmente independente da API
            var contatos = ContatoStorageService.Carregar();
            var favs = FavoritesStorageService.Carregar();
            var localAlterou = false;

            foreach (var (nome, numero) in _contatosGlobaisSeed)
            {
                var numNorm = PhoneNumberNormalizer.NormalizeBrazilPhone(
                    new string(numero.Where(char.IsDigit).ToArray()));
                if (string.IsNullOrWhiteSpace(numNorm)) numNorm = numero;

                // Adiciona localmente se não existe
                var existeLocal = contatos.Any(c =>
                {
                    var cn = PhoneNumberNormalizer.NormalizeBrazilPhone(
                        new string(c.Numero.Where(char.IsDigit).ToArray()));
                    return cn == numNorm;
                });

                if (!existeLocal)
                {
                    contatos.Add(new Contato
                    {
                        Nome         = nome,
                        Numero       = numNorm,
                        Observacao   = "Suporte técnico",
                        AtualizadoEm = DateTime.UtcNow
                    });
                    localAlterou = true;
                    Log($"API_CONTACT_GLOBAL_SEED_LOCAL_ADDED | nome={nome} numero={numNorm}");
                }

                // Adiciona como favorito local se não existe
                if (!FavoritesStorageService.EhFavorito(numNorm))
                {
                    FavoritesStorageService.Adicionar(new FavoriteItem
                    {
                        Nome     = nome,
                        Numero   = numNorm,
                        Favorito = true
                    });
                    Log($"API_CONTACT_GLOBAL_SEED_FAVORITE_LOCAL | nome={nome}");
                }

                // Propaga para a API (CREATE + FAVORITE_ADD global) para distribuir a todos os ramais
                var (apiOk, apiContact, _) = await WavenApiService.CriarContatoAsync(
                    nome, numNorm, empresa: null, observacao: "Suporte técnico", ramal: "system")
                    .ConfigureAwait(false);

                if (!apiOk || apiContact == null)
                {
                    // offline — enfileira para tentar na próxima sync
                    EnfileirarOffline(new WavenApiOfflineOp
                    {
                        Op      = "CREATE",
                        Payload = JsonSerializer.Serialize(
                            new { nome, numero = numNorm, observacao = "Suporte técnico", criadoPor = "system" }),
                        Ramal   = "system"
                    });
                    Log($"API_CONTACT_GLOBAL_SEED_API_FAIL | nome={nome} motivo=offline_queued");
                    continue;
                }

                // Vincula WavenApiId localmente
                if (localAlterou)
                {
                    var novo = contatos.FirstOrDefault(c =>
                    {
                        var cn = PhoneNumberNormalizer.NormalizeBrazilPhone(
                            new string(c.Numero.Where(char.IsDigit).ToArray()));
                        return cn == numNorm && string.IsNullOrWhiteSpace(c.WavenApiId);
                    });
                    if (novo != null) novo.WavenApiId = apiContact.Id;
                }

                var favOk = await WavenApiService.AdicionarFavoritoAsync(
                    apiContact.Id, ramal: "", tipoFavorito: "global", criadoPor: "system")
                    .ConfigureAwait(false);

                Log($"API_CONTACT_GLOBAL_SEED_API_OK | id={apiContact.Id} nome={nome} favorito={favOk}");
            }

            if (localAlterou)
                ContatoStorageService.Salvar(contatos);

            Log("API_CONTACT_GLOBAL_SEED_DONE");
        }

        // ── Aplica contatos da API na storage local ───────────────────────────

        private void AplicarContatos(List<WavenApiContact> apiContacts, List<string> favoritosAtuaisIds)
        {
            var favSet = new HashSet<string>(favoritosAtuaisIds, StringComparer.OrdinalIgnoreCase);
            var contatos = ContatoStorageService.Carregar();
            var alterou = false;

            foreach (var ac in apiContacts)
            {
                if (ac.Excluido)
                {
                    // Tombstone da API: remove contato local se existir (não ramal, não Google)
                    var removidos = contatos.RemoveAll(c =>
                    {
                        if (c.EhRamalIssabel || c.FonteGoogle) return false;
                        var cn = PhoneNumberNormalizer.NormalizeBrazilPhone(
                            new string(c.Numero.Where(char.IsDigit).ToArray()));
                        return cn == ac.NumeroNormalizado;
                    });
                    if (removidos > 0)
                    {
                        Log($"API_CONTACT_DELETED | nome={ac.Nome} numero={ac.NumeroNormalizado}");
                        alterou = true;
                    }
                    continue;
                }

                var existente = contatos.FirstOrDefault(c =>
                {
                    if (c.EhRamalIssabel || c.FonteGoogle) return false;
                    var cn = PhoneNumberNormalizer.NormalizeBrazilPhone(
                        new string(c.Numero.Where(char.IsDigit).ToArray()));
                    return cn == ac.NumeroNormalizado;
                });

                if (existente != null)
                {
                    // Normaliza ambos para UTC antes de comparar (evita bug de timezone)
                    var localDtUtc = NormalizarParaUtc(existente.AtualizadoEm ?? DateTime.MinValue);
                    var apiDtUtc   = NormalizarParaUtc(ac.AtualizadoEm);

                    // Não sobrescrever se há UPDATE pendente na fila — preserva edição local
                    if (TemOpPendenteOffline(ac.Id, "UPDATE"))
                    {
                        Log($"API_CONTACT_UPDATE_SKIPPED_PENDING | id={ac.Id} nome={ac.Nome}");
                    }
                    else if (apiDtUtc > localDtUtc)
                    {
                        existente.Nome        = ac.Nome;
                        existente.Observacao  = ac.Empresa ?? ac.Observacao ?? string.Empty;
                        existente.AtualizadoEm = ContatoSyncCoordinator.ParaUtc(ac.AtualizadoEm);
                        Log($"API_CONTACT_UPDATED | nome={ac.Nome} numero={ac.NumeroNormalizado}");
                        alterou = true;
                    }

                    // Sempre atualiza WavenApiId se ainda não estava vinculado
                    if (string.IsNullOrWhiteSpace(existente.WavenApiId))
                    {
                        existente.WavenApiId = ac.Id;
                        alterou = true;
                    }
                }
                else
                {
                    // Anti-ressurreição: não recriar contato que foi excluído localmente
                    if (ContactTombstoneService.EstaSuprimidoPorWavenApiId(ac.Id))
                    {
                        Log($"API_SYNC_SUPPRESSED_BY_TOMBSTONE | id={ac.Id} nome={ac.Nome}");
                        continue;
                    }

                    // Anti-ressurreição: não recriar se DELETE ainda está na fila offline
                    if (TemOpPendenteOffline(ac.Id, "DELETE"))
                    {
                        Log($"API_SYNC_SKIPPED_DELETE_PENDING | id={ac.Id} nome={ac.Nome}");
                        continue;
                    }

                    contatos.Add(new Contato
                    {
                        Nome         = ac.Nome,
                        Numero       = ac.NumeroNormalizado,
                        Observacao   = ac.Empresa ?? ac.Observacao ?? string.Empty,
                        AtualizadoEm = ac.AtualizadoEm,
                        WavenApiId   = ac.Id
                    });
                    Log($"API_CONTACT_CREATED | nome={ac.Nome} numero={ac.NumeroNormalizado}");
                    alterou = true;
                }
            }

            if (alterou)
                ContatoStorageService.Salvar(contatos);

            // Atualiza favoritos locais baseado na lista atual da API
            AtualizarFavoritosLocais(contatos, favSet);
        }

        // v2.6.4 — substitui a cópia local da lista global pela lista da API (já ordenada e sem
        // duplicidade). Só mexe em favoritos-globais.json; pessoais ficam intactos.
        /// <summary>
        /// Promove os favoritos deste computador (administrador) a globais, preservando a ordem.
        /// Resolve o ID de cada um (vínculo, telefone ou criando o contato na API). Os promovidos
        /// saem do favorites.json (passam a vir da lista global — sem duplicidade). Os que não
        /// puderam ser resolvidos ficam como pessoais e a promoção é tentada de novo no próximo sync.
        /// Retorna true quando TODOS foram promovidos.
        /// </summary>
        public static async Task<bool> PromoverFavoritosDoAdminAsync(List<Contato> contatos, string ramal)
        {
            var pessoais = FavoritesStorageService.Carregar().OrderBy(f => f.Ordem).ThenBy(f => f.Nome).ToList();
            var ids = new List<string>();
            var porId = new Dictionary<string, FavoriteItem>(StringComparer.OrdinalIgnoreCase);
            var falhas = 0;
            foreach (var f in pessoais)
            {
                var num = PhoneNumberNormalizer.NormalizeBrazilPhone(new string((f.Numero ?? "").Where(char.IsDigit).ToArray()));
                var id = f.ContactId;
                if (string.IsNullOrWhiteSpace(id))
                    id = contatos.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.WavenApiId) &&
                        PhoneNumberNormalizer.NormalizeBrazilPhone(new string((c.Numero ?? "").Where(char.IsDigit).ToArray())) == num)?.WavenApiId;
                if (string.IsNullOrWhiteSpace(id))
                {
                    var (ok, c, _) = await WavenApiService.CriarContatoAsync(f.Nome, string.IsNullOrEmpty(num) ? f.Numero : num,
                        empresa: null, observacao: null, ramal: ramal).ConfigureAwait(false);
                    id = ok || c != null ? c?.Id : null;
                }
                if (string.IsNullOrWhiteSpace(id)) { falhas++; Log($"FAVORITO_PROMOCAO_SEM_ID | numero={FavoritesStorageService.MascararTelefone(f.Numero)}"); continue; }
                if (porId.ContainsKey(id)) continue;
                porId[id] = f; ids.Add(id);
            }
            if (ids.Count == 0) { Log($"FAVORITO_PROMOCAO | nada a promover falhas={falhas}"); return falhas == 0; }

            var (st, ignorados) = await WavenApiService.PromoverFavoritosGlobaisAsync(ids, ramal).ConfigureAwait(false);
            Log($"FAVORITO_PROMOCAO | status={st} enviados={ids.Count} ignorados={ignorados.Count} semId={falhas}");
            if (st is < 200 or >= 300) return false;

            var ign = new HashSet<string>(ignorados, StringComparer.OrdinalIgnoreCase);
            var promovidos = new HashSet<FavoriteItem>(porId.Where(kv => !ign.Contains(kv.Key)).Select(kv => kv.Value));
            FavoritesStorageService.Salvar(pessoais.Where(p => !promovidos.Contains(p)).ToList());
            return falhas == 0 && ign.Count == 0;
        }

        public static void AplicarFavoritosGlobais(List<WavenApiFavoritoGlobal> globais)
        {
            var lista = globais
                .Where(g => !string.IsNullOrWhiteSpace(g.ContactId) && !string.IsNullOrWhiteSpace(g.Numero))
                .GroupBy(g => g.ContactId, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
                .OrderBy(g => g.Ordem)
                .Select(g => new FavoriteItem { ContactId = g.ContactId, Nome = g.Nome, Numero = g.Numero, Global = true })
                .ToList();
            if (FavoritesStorageService.SalvarGlobais(lista))
                Log($"FAVORITO_GLOBAL_APLICADO | count={lista.Count}");
        }

        private void AtualizarFavoritosLocais(List<Contato> contatos, HashSet<string> favoritosIds)
        {
            Log("FAVORITO_REFRESH | inicio sync de favoritos");

            // Monta set de números normalizados que devem ser favoritos
            var favNums = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var favNomes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var favContactIds = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

            foreach (var id in favoritosIds)
            {
                var c = contatos.FirstOrDefault(x => x.WavenApiId == id);
                if (c == null) continue;
                var num = PhoneNumberNormalizer.NormalizeBrazilPhone(
                    new string(c.Numero.Where(char.IsDigit).ToArray()));
                favNums.Add(num);
                favNomes[num] = c.Nome;
                favContactIds[num] = c.WavenApiId;
            }

            // Adiciona favoritos que faltam localmente
            foreach (var num in favNums)
            {
                if (!FavoritesStorageService.EhFavorito(num))
                {
                    FavoritesStorageService.Adicionar(new FavoriteItem
                    {
                        Nome      = favNomes.TryGetValue(num, out var n) ? n : num,
                        Numero    = num,
                        Favorito  = true,
                        ContactId = favContactIds.TryGetValue(num, out var cid) ? cid : null
                    });
                    Log($"API_CONTACT_FAVORITE_UPDATED | numero={FavoritesStorageService.MascararTelefone(num)} favorito=true");
                }
            }

            // Atualiza o nome exibido dos favoritos já existentes a partir do contato atual
            // (cobre o caso do nome do contato ter sido alterado por outro usuário).
            FavoritesStorageService.AtualizarNomesPorContatos(contatos);

            // v2.4.1 — Reconciliação com estado ConfirmadoPelaApi. O contrato do endpoint
            // /sync (WavenApi/Endpoints/ContactEndpoints.cs, SyncContacts) confirma que
            // favoritosAtuais é uma consulta ao banco em tempo real, SEM filtro incremental —
            // é sempre um snapshot completo e autoritativo dos favoritos deste ramal + globais.
            // Isso significa que É seguro aceitar uma remoção legítima feita em outro
            // computador/sessão do mesmo ramal — mas SÓ depois que este favorito já foi
            // confirmado pela API pelo menos uma vez (ConfirmadoPelaApi=true). Antes disso,
            // ausência pode ser só o push local ainda não ter chegado (bug real observado em
            // produção: ADD/REMOVE em loop a cada ciclo de 60s por remover cedo demais).
            // Depois de confirmado, exige 2 ciclos consecutivos ausente (~2min) antes de
            // remover de fato, para não tratar uma resposta pontualmente incompleta como remoção.
            var favLocais = FavoritesStorageService.Carregar();
            var alterou = false;
            var paraRemover = new List<FavoriteItem>();

            foreach (var fLocal in favLocais)
            {
                var fNum = PhoneNumberNormalizer.NormalizeBrazilPhone(
                    new string(fLocal.Numero.Where(char.IsDigit).ToArray()));

                // Só é avaliado para remoção quem é gerenciado pela API (tem WavenApiId) —
                // favoritos locais/Google sem WavenApiId nunca entram nesta reconciliação.
                var contatoApi = contatos.FirstOrDefault(c =>
                {
                    var cn = PhoneNumberNormalizer.NormalizeBrazilPhone(
                        new string(c.Numero.Where(char.IsDigit).ToArray()));
                    return cn == fNum && !string.IsNullOrWhiteSpace(c.WavenApiId);
                });
                if (contatoApi == null)
                {
                    Log($"FAVORITO_MATCH_FAIL | numero={FavoritesStorageService.MascararTelefone(fNum)} motivo=contato_nao_resolvido_por_id");
                    continue;
                }

                var contactId = fLocal.ContactId ?? contatoApi.WavenApiId;

                if (favNums.Contains(fNum))
                {
                    // Confirmado pela API neste ciclo.
                    if (!fLocal.ConfirmadoPelaApi || fLocal.Orfao)
                    {
                        fLocal.ConfirmadoPelaApi = true;
                        fLocal.Orfao = false;
                        fLocal.OrfaoDesde = null;
                        alterou = true;
                        Log($"FAVORITO_MATCH | contactId={contactId} numero={FavoritesStorageService.MascararTelefone(fNum)} motivo=confirmado_pela_api");
                    }
                    continue;
                }

                // Ausente em favoritosAtuais neste ciclo.
                if (!fLocal.ConfirmadoPelaApi)
                {
                    // Nunca foi confirmado — pode ser push pendente/offline. Só marca órfão.
                    if (!fLocal.Orfao)
                    {
                        fLocal.Orfao = true;
                        fLocal.OrfaoDesde = DateTime.UtcNow;
                        alterou = true;
                        Log($"FAVORITO_ORPHAN | contactId={contactId} numero={FavoritesStorageService.MascararTelefone(fNum)} motivo=nunca_confirmado_pela_api");
                    }
                    continue;
                }

                if (!fLocal.Orfao)
                {
                    // Já tinha sido confirmado antes e sumiu agora — primeiro ciclo ausente,
                    // ainda não decide nada (pode ser resposta incompleta pontual).
                    fLocal.Orfao = true;
                    fLocal.OrfaoDesde = DateTime.UtcNow;
                    alterou = true;
                    Log($"FAVORITO_ORPHAN | contactId={contactId} numero={FavoritesStorageService.MascararTelefone(fNum)} motivo=ausente_apos_confirmado_ciclo1");
                    continue;
                }

                if (fLocal.OrfaoDesde.HasValue && DateTime.UtcNow - fLocal.OrfaoDesde.Value >= TimeSpan.FromMinutes(2))
                {
                    // Ausente por 2+ ciclos consecutivos depois de já confirmado — aceita
                    // como remoção legítima (feita em outro computador/sessão/usuário).
                    Log($"FAVORITO_REMOVE | contactId={contactId} numero={FavoritesStorageService.MascararTelefone(fNum)} motivo=removido_confirmado_pela_api_apos_2_ciclos");
                    paraRemover.Add(fLocal);
                }
            }

            if (alterou)
                FavoritesStorageService.Salvar(favLocais);

            foreach (var f in paraRemover)
                FavoritesStorageService.Remover(f.Numero, f.ContactId);
        }

        // ── Fila offline ──────────────────────────────────────────────────────

        public static void EnfileirarOffline(WavenApiOfflineOp op)
        {
            try
            {
                var lista = CarregarFila();
                lista.Add(op);
                SalvarFila(lista);
                Log($"API_CONTACT_OFFLINE_QUEUE_SAVED | op={op.Op} contactId={op.ContactId}");
            }
            catch { }
        }

        private static async Task DrenaFilaOfflineAsync()
        {
            var fila = CarregarFila();
            if (fila.Count == 0) return;

            Log($"API_CONTACT_OFFLINE_QUEUE_SENDING | ops={fila.Count}");
            var pendentes = new List<WavenApiOfflineOp>();

            foreach (var op in fila)
            {
                var ok = await ExecutarOpAsync(op).ConfigureAwait(false);
                if (ok) continue;
                // v2.5.0 — havia operações de junho/agosto sendo reenviadas a cada minuto: depois
                // de 30 dias falhando, a operação é descartada (com registro) em vez de repetir.
                if (DateTime.UtcNow - NormalizarParaUtc(op.CriadoEm) > TimeSpan.FromDays(30))
                {
                    Log($"API_CONTACT_OFFLINE_QUEUE_EXPIRED | op={op.Op} contactId={op.ContactId} criadoEm={op.CriadoEm:yyyy-MM-dd}");
                    continue;
                }
                pendentes.Add(op); // reenfileira se falhar
            }

            SalvarFila(pendentes);
            var enviados = fila.Count - pendentes.Count;
            if (enviados > 0)
                Log($"API_CONTACT_OFFLINE_QUEUE_SENT | enviados={enviados} restantes={pendentes.Count}");
        }

        // As operações são gravadas com chaves minúsculas ("nome") e lidas em registros com
        // inicial maiúscula ("Nome"): sem isto o nome chegava vazio e a API recusava para sempre.
        private static readonly JsonSerializerOptions _payloadOpts = new() { PropertyNameCaseInsensitive = true };

        private static async Task<bool> ExecutarOpAsync(WavenApiOfflineOp op)
        {
            try
            {
                // v2.6.4 — operação pendente que mexeria num favorito/contato GLOBAL sem ser o
                // administrador: a API recusaria (403) para sempre. Descarta em vez de insistir.
                if (!FavoritesStorageService.PodeEditarGlobais && string.IsNullOrWhiteSpace(SipConfig.CarregarSalva()?.WavenApiChaveAdmin) &&
                    op.ContactId != null &&
                    (op.Op is "UPDATE" or "DELETE" || op.Payload.Contains("\"global\"", StringComparison.OrdinalIgnoreCase)) &&
                    (FavoritesStorageService.EhGlobal(null, op.ContactId) || op.Payload.Contains("\"global\"", StringComparison.OrdinalIgnoreCase)))
                {
                    Log($"API_OFFLINE_OP_DESCARTADA_GLOBAL | op={op.Op} id={op.ContactId}");
                    return true;
                }

                switch (op.Op)
                {
                    case "CREATE":
                    {
                        var p = JsonSerializer.Deserialize<CreateOpPayload>(op.Payload, _payloadOpts);
                        if (p == null) return true;
                        var (ok, _, _) = await WavenApiService.CriarContatoAsync(
                            p.Nome, p.Numero, empresa: null, observacao: p.Observacao,
                            ramal: p.CriadoPor).ConfigureAwait(false);
                        return ok;
                    }

                    case "UPDATE" when op.ContactId != null:
                    {
                        var p = JsonSerializer.Deserialize<UpdateOpPayload>(op.Payload, _payloadOpts);
                        if (p != null && string.IsNullOrWhiteSpace(p.Nome)) return true;   // operação antiga sem nome: descarta
                        if (p == null) return true;
                        var st = await WavenApiService.AtualizarContatoComStatusAsync(
                            op.ContactId, p.Nome, empresa: p.Empresa, observacao: p.Observacao,
                            ramal: op.Ramal ?? "", atualizadoEm: p.AtualizadoEm).ConfigureAwait(false);
                        return ResultadoOp(op, st);
                    }

                    case "DELETE" when op.ContactId != null:
                        return ResultadoOp(op, await WavenApiService.ExcluirContatoComStatusAsync(op.ContactId, op.Ramal ?? "").ConfigureAwait(false));

                    case "FAVORITE_ADD" when op.ContactId != null:
                    {
                        var p = JsonSerializer.Deserialize<FavoriteOpPayload>(op.Payload);
                        if (p == null) return true;
                        return await WavenApiService.AdicionarFavoritoAsync(
                            op.ContactId, op.Ramal ?? "", p.TipoFavorito, p.CriadoPor).ConfigureAwait(false);
                    }

                    case "FAVORITE_REMOVE" when op.ContactId != null:
                    {
                        var p = JsonSerializer.Deserialize<FavoriteOpPayload>(op.Payload);
                        if (p == null) return true;
                        return await WavenApiService.RemoverFavoritoAsync(
                            op.ContactId, op.Ramal ?? "", p.TipoFavorito).ConfigureAwait(false);
                    }

                    default:
                        Log($"API_OFFLINE_QUEUE_UNKNOWN_OP | op={op.Op} — descartando");
                        return true;
                }
            }
            catch { return false; }
        }

        // v2.6.5 — havia edições de novembro reenviadas a cada minuto: a API respondia 409
        // ("versão do servidor é mais recente — servidor vence") ou 404, recusas definitivas, e a
        // operação pendente ainda impedia o contato local de receber a versão do servidor.
        // Recusa definitiva = sai da fila (com registro); rede/5xx/401/403/429 continuam tentando
        // (403 pode ser chave de administrador mal configurada: não descarta a edição do 100).
        internal static bool ResultadoOp(WavenApiOfflineOp op, int? status)
        {
            if (status is >= 200 and < 300) return true;
            if (status is 400 or 404 or 409 or 410 or 422)
            {
                Log($"API_OFFLINE_OP_RECUSADA_DESCARTADA | op={op.Op} id={op.ContactId} http={status}");
                return true;
            }
            return false;
        }

        // ── Persistência do estado ────────────────────────────────────────────

        private static WavenApiSyncState CarregarState()
        {
            try
            {
                if (!File.Exists(StateFile)) return new WavenApiSyncState();
                return JsonSerializer.Deserialize<WavenApiSyncState>(File.ReadAllText(StateFile))
                       ?? new WavenApiSyncState();
            }
            catch { return new WavenApiSyncState(); }
        }

        private static void SalvarState(WavenApiSyncState state)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(StateFile)!);
                File.WriteAllText(StateFile,
                    JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
        }

        private static List<WavenApiOfflineOp> CarregarFila()
        {
            try
            {
                if (!File.Exists(QueueFile)) return new List<WavenApiOfflineOp>();
                return JsonSerializer.Deserialize<List<WavenApiOfflineOp>>(File.ReadAllText(QueueFile))
                       ?? new List<WavenApiOfflineOp>();
            }
            catch { return new List<WavenApiOfflineOp>(); }
        }

        private static void SalvarFila(List<WavenApiOfflineOp> fila)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(QueueFile)!);
                File.WriteAllText(QueueFile,
                    JsonSerializer.Serialize(fila, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
        }

        // ── IDisposable ───────────────────────────────────────────────────────

        public void Dispose()
        {
            try { _timerVersao.Dispose(); } catch { }
            if (ReferenceEquals(_instancia, this)) _instancia = null;
            _cts.Cancel();
            _timer.Dispose();
            _cts.Dispose();
        }

        // ── Helpers ───────────────────────────────────────────────────────────

        private static void Log(string msg)
        {
            try { LogHelper.Info(msg); } catch { }
        }

        // Normaliza qualquer DateTime para UTC para comparações corretas entre fuso horários
        private static DateTime NormalizarParaUtc(DateTime dt)
        {
            if (dt == DateTime.MinValue) return DateTime.MinValue;
            return dt.Kind switch
            {
                DateTimeKind.Utc   => dt,
                DateTimeKind.Local => dt.ToUniversalTime(),
                // v2.5.0 — data sem fuso vem da Waven API, que grava em UTC. Tratá-la como hora local
                // fazia o nome antigo da API parecer 3–4 h mais novo que uma edição recém-feita.
                _                  => DateTime.SpecifyKind(dt, DateTimeKind.Utc)
            };
        }

        // Verifica se há operação pendente na fila offline para o contactId e op indicados
        private static bool TemOpPendenteOffline(string contactId, string op)
        {
            if (string.IsNullOrWhiteSpace(contactId)) return false;
            try
            {
                var fila = CarregarFila();
                return fila.Any(o =>
                    string.Equals(o.Op, op, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(o.ContactId, contactId, StringComparison.OrdinalIgnoreCase));
            }
            catch { return false; }
        }

        private record FavoriteOpPayload(string TipoFavorito, string CriadoPor);
        private record CreateOpPayload(string Nome, string Numero, string? Observacao, string CriadoPor);
        private record UpdateOpPayload(string Nome, string? Empresa, string? Observacao, DateTime AtualizadoEm);
    }
}
