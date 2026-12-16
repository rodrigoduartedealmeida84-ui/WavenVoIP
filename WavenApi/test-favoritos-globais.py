# WavenApi v2.6.4 — testes dos favoritos globais (autorização no backend, ordem, versão,
# migração com backup). Sobe a API compilada (bin/Release) numa porta e banco próprios.
# Uso: python -I WavenApi/test-favoritos-globais.py   (depois de dotnet build -c Release)
import hashlib, hmac, json, os, shutil, sqlite3, subprocess, sys, tempfile, time, urllib.request, urllib.error, glob

AQUI   = os.path.dirname(os.path.abspath(__file__))
DLL    = os.path.join(AQUI, "bin", "Release", "net8.0", "WavenApi.dll")
PORTA  = 5097
BASE   = f"http://127.0.0.1:{PORTA}"
TOKEN  = "TOKEN_TESTE_FAVORITOS_1234567890"
CHAVE  = "chave-admin-teste-2.6.4"
TMP    = tempfile.mkdtemp(prefix="waven-fav-")
DB     = os.path.join(TMP, "waven.db")
SIP    = os.path.join(TMP, "sip_additional.conf")
SEG    = {"100": "senha100", "104": "senha104", "105": "senha105"}
with open(SIP, "w") as f:
    for r, sg in SEG.items(): f.write(f"[{r}]\ntype=friend\nsecret={sg}\n\n")
OK = FALHA = 0

def check(nome, cond, extra=""):
    global OK, FALHA
    if cond: OK += 1; print(f"  [PASS] {nome}")
    else:    FALHA += 1; print(f"  [FAIL] {nome} {extra}")

def assinar(h, ramal, metodo, rota, segredo=None, ts=None):
    ts = str(ts if ts is not None else int(time.time()))
    caminho = rota.split("?")[0]
    msg = f"{ramal}|{ts}|{metodo}|{caminho}".encode()
    h.update({"X-Waven-Ramal": ramal, "X-Waven-Ts": ts,
              "X-Waven-Assinatura": hmac.new((segredo or SEG[ramal]).encode(), msg, hashlib.sha256).hexdigest()})

def api(metodo, rota, corpo=None, admin=False, chave=None, como=None, segredo=None, ts=None):
    h = {"Authorization": f"Bearer {TOKEN}", "Content-Type": "application/json"}
    if admin and como is None: como = "100"
    if como: assinar(h, como, metodo, rota, segredo, ts)
    if admin: h["X-Waven-Admin-Key"] = CHAVE
    if chave is not None: h["X-Waven-Admin-Key"] = chave
    dados = json.dumps(corpo).encode() if corpo is not None else None
    req = urllib.request.Request(BASE + rota, data=dados, method=metodo, headers=h)
    try:
        with urllib.request.urlopen(req, timeout=10) as r:
            t = r.read().decode() or "{}"
            return r.status, json.loads(t)
    except urllib.error.HTTPError as e:
        t = e.read().decode() or "{}"
        try: return e.code, json.loads(t)
        except Exception: return e.code, {}

def subir():
    env = dict(os.environ)
    env.update({
        "ASPNETCORE_ENVIRONMENT": "Testing",
        "Urls": BASE,
        "WavenApi__DbPath": DB,
        "WavenApi__BearerToken": TOKEN,
        "WavenApi__Favoritos__AdminRamal": "100",
        "WavenApi__Favoritos__AdminChaveSha256": hashlib.sha256(CHAVE.encode()).hexdigest(),
        "Serilog__WriteTo__1__Args__path": os.path.join(TMP, "log-.log"),
    })
    p = subprocess.Popen(["dotnet", DLL], cwd=os.path.dirname(DLL), env=env,
                         stdout=open(os.path.join(TMP, "out.txt"), "w"), stderr=subprocess.STDOUT)
    for _ in range(40):
        time.sleep(0.5)
        try:
            urllib.request.urlopen(BASE + "/health", timeout=2); return p
        except Exception: pass
    p.kill(); print(open(os.path.join(TMP, "out.txt")).read()[-3000:]); sys.exit(2)

def descer(p):
    p.kill(); p.wait()

def _cod401(url):
    try:
        urllib.request.urlopen(urllib.request.Request(url, data=b"{}", method="POST",
            headers={"Content-Type": "application/json"}), timeout=5); return False
    except urllib.error.HTTPError as e: return e.code == 401

def sync(ramal, admin=False):
    s, r = api("GET", f"/api/contacts/sync?ramal={ramal}", admin=admin, como=ramal if ramal in SEG else None); assert s == 200, (s, r); return r

def criar(nome, numero):
    s, r = api("POST", "/api/contacts", {"nome": nome, "numero": numero, "criadoPor": "100"})
    return r.get("id") or r.get("contact", {}).get("id")

def fav(id_, tipo, ramal, admin=False, chave=None, remover=False, como="__dono__", segredo=None, ts=None):
    corpo = {"ramal": ramal, "tipoFavorito": tipo, "criadoPor": ramal or "100", "atualizadoPor": ramal or "100"}
    if como == "__dono__": como = ramal if ramal in SEG else ("100" if admin else "105")
    return api("DELETE" if remover else "POST", f"/api/contacts/{id_}/favorite", corpo, admin=admin, chave=chave,
               como=como, segredo=segredo, ts=ts)

print("== Fase 1: banco novo ==")
p = subir()
try:
    a, b, c, d = (criar("Cliente A", "34991110001"), criar("Cliente B", "34991110002"),
                  criar("Cliente C", "34991110003"), criar("Pessoal 105", "34991110004"))
    v0 = api("GET", "/api/favorites/global/version")[1]["versao"]

    # 100 (com chave) adiciona globais
    check("T01 admin adiciona global A -> 201", fav(a, "global", None, admin=True)[0] == 201)
    check("T02 admin adiciona global B -> 201", fav(b, "global", None, admin=True)[0] == 201)
    check("T03 admin adiciona global C -> 201", fav(c, "global", None, admin=True)[0] == 201)
    check("T04 global repetido não duplica (200 'Já é favorito')", fav(a, "global", None, admin=True)[0] == 200)
    v1 = api("GET", "/api/favorites/global/version")[1]["versao"]
    check("T05 versão subiu após alterações do admin", v1 == v0 + 3, f"v0={v0} v1={v1}")

    # Outros ramais: sem chave / chave errada / se passando por 100
    check("T06 ramal 105 adiciona global sem chave -> 403", fav(d, "global", None)[0] == 403)
    check("T07 chave errada -> 403", fav(d, "global", None, chave="errada")[0] == 403)
    check("T08 ramal 105 remove global -> 403", fav(a, "global", None, remover=True)[0] == 403)
    check("T09 ramal 105 se passando por 100 (pessoal ramal=100) -> 403", fav(d, "usuario", "100")[0] == 403)
    check("T10 ramal 105 edita contato global -> 403",
          api("PUT", f"/api/contacts/{a}", {"nome": "Hack", "atualizadoPor": "105"})[0] == 403)
    check("T11 ramal 105 exclui contato global -> 403",
          api("DELETE", f"/api/contacts/{b}", {"excluidoPor": "105"})[0] == 403)
    check("T12 ramal 105 reordena globais -> 403",
          api("PUT", "/api/favorites/global/order", {"contactIds": [c, b, a]})[0] == 403)
    check("T13 versão NÃO mudou com tentativas negadas",
          api("GET", "/api/favorites/global/version")[1]["versao"] == v1)

    # Pessoais do 105 continuam livres e separados
    check("T14 ramal 105 adiciona pessoal -> 201", fav(d, "usuario", "105")[0] == 201)
    s105 = sync("105")
    check("T15 105 vê os 3 globais na ordem A,B,C",
          [g["contactId"] for g in s105["favoritosGlobais"]] == [a, b, c], s105["favoritosGlobais"])
    check("T16 105 vê seu pessoal em favoritosPessoais", s105["favoritosPessoais"] == [d])
    check("T17 favoritosAtuais (apps 2.6.3) = pessoais + globais", set(s105["favoritosAtuais"]) == {a, b, c, d})
    check("T18 105 não pode editar globais", s105["podeEditarGlobais"] is False)
    s104 = sync("104")
    check("T19 104 não vê o pessoal do 105", d not in s104["favoritosAtuais"] and s104["favoritosPessoais"] == [])
    check("T20 104 vê os globais", [g["contactId"] for g in s104["favoritosGlobais"]] == [a, b, c])
    check("T21 sync com chave informa podeEditarGlobais=true", sync("100", admin=True)["podeEditarGlobais"] is True)

    # Reordenar (admin)
    check("T22 admin reordena C,A,B -> 200", api("PUT", "/api/favorites/global/order", {"contactIds": [c, a, b]}, admin=True)[0] == 200)
    check("T23 todos veem a nova ordem C,A,B", [g["contactId"] for g in sync("104")["favoritosGlobais"]] == [c, a, b])
    check("T24 reordenar com lista incompleta -> 409 (não remove nada)",
          api("PUT", "/api/favorites/global/order", {"contactIds": [c, a]}, admin=True)[0] == 409)
    check("T25 reordenar com repetido -> 400",
          api("PUT", "/api/favorites/global/order", {"contactIds": [c, c, a]}, admin=True)[0] == 400)
    check("T26 após 409/400 continuam 3 globais", len(sync("104")["favoritosGlobais"]) == 3)

    # Editar e remover (admin)
    check("T27 admin edita contato global -> 200",
          api("PUT", f"/api/contacts/{a}", {"nome": "Cliente A Editado", "atualizadoPor": "100"}, admin=True)[0] == 200)
    s = sync("104")
    check("T28 nome editado chega aos outros", any(x["id"] == a and x["nome"] == "Cliente A Editado" for x in s["contacts"]))
    check("T29 admin remove global B -> 200", fav(b, "global", None, admin=True, remover=True)[0] == 200)
    s = sync("105")
    check("T30 B sumiu dos globais de todos; pessoal do 105 intacto",
          [g["contactId"] for g in s["favoritosGlobais"]] == [c, a] and s["favoritosPessoais"] == [d])
    check("T31 pessoal do 100 com chave -> 201", fav(d, "usuario", "100", admin=True)[0] == 201)
    check("T32 105 remove o próprio pessoal -> 200", fav(d, "usuario", "105", remover=True)[0] == 200)
    check("T33 pessoal do 100 não foi afetado", sync("100", admin=True)["favoritosPessoais"] == [d])
    check("T34 contato comum (não global) segue editável por qualquer ramal",
          api("PUT", f"/api/contacts/{d}", {"nome": "Pessoal 105 v2", "atualizadoPor": "105"})[0] == 200)
    # ── v2.6.4 autenticação existente: Bearer + chave do administrador (sem senha SIP) ──
    check("K01 105 (Bearer válido, sem chave) não mexe nos favoritos do 100 -> 403", fav(a, "usuario", "100", como="105")[0] == 403)
    check("K02 chave de admin errada não promove", api("POST", "/api/favorites/global/promote", {"contactIds": [a]}, chave="x")[0] == 403)
    check("K03 sem Bearer não altera nada -> 401",
          (lambda: urllib.request.urlopen(urllib.request.Request(BASE + f"/api/contacts/{a}/favorite", data=b"{}", method="POST",
              headers={"Content-Type": "application/json"}), timeout=5))
          and _cod401(BASE + f"/api/contacts/{a}/favorite"))
    check("K04 leitura normal de outro ramal continua 200", api("GET", "/api/contacts/sync?ramal=104")[0] == 200)

    # ── v2.6.4 promoção dos favoritos do 100 a globais ──
    e, g2 = criar("Cliente E", "34991110005"), criar("Cliente G", "34991110006")
    check("P01 100 tem pessoais E e G", fav(e, "usuario", "100", admin=True)[0] == 201 and fav(g2, "usuario", "100", admin=True)[0] == 201)
    check("P02 105 tem pessoal E (preservar)", fav(e, "usuario", "105")[0] == 201)
    antes = [x["contactId"] for x in sync("104")["favoritosGlobais"]]
    check("P03 promover por não-admin -> 403",
          api("POST", "/api/favorites/global/promote", {"contactIds": [g2, e]}, como="105")[0] == 403)
    st, r = api("POST", "/api/favorites/global/promote", {"contactIds": [g2, e, d, "id-inexistente"], "atualizadoPor": "100"}, admin=True)
    check("P04 admin promove [G,E,D] -> 200, inexistente ignorado", st == 200 and r["ignorados"] == ["id-inexistente"], r)
    gl = [x["contactId"] for x in sync("105")["favoritosGlobais"]]
    check("P05 ordem = ordem do 100, globais antigos depois", gl == [g2, e, d] + [x for x in antes if x not in (g2, e, d)], gl)
    check("P06 sem duplicidade nos globais", len(gl) == len(set(gl)))
    check("P07 pessoais do 100 viraram globais (não ficam duplicados)", sync("100", admin=True)["favoritosPessoais"] == [])
    check("P08 pessoal do 105 preservado", sync("105")["favoritosPessoais"] == [e])
    check("P09 104 sem pessoais segue sem pessoais (nada criado indevidamente)", sync("104")["favoritosPessoais"] == [])
    v1p = api("GET", "/api/favorites/global/version")[1]["versao"] if False else sync("104")["globaisVersao"]
    st2, r2 = api("POST", "/api/favorites/global/promote", {"contactIds": [g2, e, d]}, admin=True)
    check("P10 repetir a promoção não muda nada (idempotente)",
          st2 == 200 and r2["novos"] == 0 and sync("104")["globaisVersao"] == v1p and
          [x["contactId"] for x in sync("104")["favoritosGlobais"]] == gl)
    check("P11 105 não remove global promovido -> 403", fav(e, "global", None, remover=True)[0] == 403)
    check("P12 105 não edita contato do 100 promovido -> 403",
          api("PUT", f"/api/contacts/{g2}", {"nome": "x", "atualizadoPor": "105"}, como="105")[0] == 403)

    try:
        urllib.request.urlopen(BASE + "/api/favorites/global/version", timeout=5); cod = 200
    except urllib.error.HTTPError as e: cod = e.code
    check("T35 sem Bearer -> 401", cod == 401, cod)
finally:
    descer(p)

print("== Fase 2: migração de banco anterior à 2.6.4 ==")
con = sqlite3.connect(DB)
con.execute("DROP TABLE IF EXISTS FavoritosGlobaisMeta")
con.execute("ALTER TABLE Favoritos DROP COLUMN Ordem")
# duplicata global (possível em bancos antigos: NULL não conflita no índice único)
con.execute("INSERT INTO Favoritos (Id, ContactId, Ramal, TipoFavorito, CriadoEm, CriadoPor) "
            "VALUES ('dup1', ?, NULL, 'global', '2030-01-01 00:00:00', 'system')", (c,))
con.commit()
antes = con.execute("SELECT count(*) FROM Favoritos").fetchone()[0]
con.close()
p = subir()
try:
    baks = glob.glob(DB + ".bak-pre-2.6.4-*")
    check("M01 backup do banco criado antes da migração", len(baks) == 1, baks)
    if baks:
        bc = sqlite3.connect(baks[0])
        check("M02 backup tem todos os favoritos", bc.execute("SELECT count(*) FROM Favoritos").fetchone()[0] == antes)
        bc.close()
    con = sqlite3.connect(DB)
    cols = [r[1] for r in con.execute("PRAGMA table_info(Favoritos)")]
    check("M03 coluna Ordem criada", "Ordem" in cols)
    check("M04 nenhum favorito apagado", con.execute("SELECT count(*) FROM Favoritos").fetchone()[0] == antes)
    con.close()
    g = [x["contactId"] for x in sync("104")["favoritosGlobais"]]
    check("M05 globais sem duplicidade após migração (linha duplicada de C filtrada)", len(g) == len(set(g)) and c in g, g)
    check("M06 versão disponível após migração", api("GET", "/api/favorites/global/version")[0] == 200)
    check("M07 admin remove global com linha duplicada -> some de vez",
          fav(c, "global", None, admin=True, remover=True)[0] == 200 and
          c not in [x["contactId"] for x in sync("104")["favoritosGlobais"]])
finally:
    descer(p)
p = subir()
try:
    check("M08 segunda subida não cria outro backup", len(glob.glob(DB + ".bak-pre-2.6.4-*")) == 1)
finally:
    descer(p)

shutil.rmtree(TMP, ignore_errors=True)
print(f"\nResultado: {OK} PASS / {FALHA} FAIL")
sys.exit(1 if FALHA else 0)
