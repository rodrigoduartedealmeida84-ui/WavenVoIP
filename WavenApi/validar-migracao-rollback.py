# WavenApi 2.6.4 — validação de MIGRAÇÃO e ROLLBACK com os binários reais (API 2.6.3 x 2.6.4).
#   python -I validar-migracao-rollback.py <WavenApi-2.6.3.dll> <WavenApi-2.6.4.dll> [copia-do-waven.db]
# Sem o 3º argumento: cria um banco com a API 2.6.3 (contatos, globais, pessoais do 100 e do 105,
# duplicata antiga). Com ele: usa uma CÓPIA do banco de produção (o arquivo informado nunca é alterado).
# Etapas: backup -> API 2.6.4 migra -> confere dados -> (promoção do 100) -> API 2.6.3 roda sobre o
# banco migrado (rollback só do binário) -> restaura o backup -> confere que voltou idêntico.
import hashlib, json, os, shutil, sqlite3, subprocess, sys, tempfile, time, urllib.request, urllib.error, glob

OLD, NEW = sys.argv[1], sys.argv[2]
ORIGEM = sys.argv[3] if len(sys.argv) > 3 else None
PORTA, TOKEN, CHAVE = 5096, "TOKEN_VALIDACAO_264_xxxxxxxxxxxx", "chave-validacao-264"
BASE = f"http://127.0.0.1:{PORTA}"
TMP = tempfile.mkdtemp(prefix="waven-valid-"); DB = os.path.join(TMP, "waven.db")
OK = FALHA = 0

def check(n, c, x=""):
    global OK, FALHA
    if c: OK += 1; print(f"  [PASS] {n}")
    else: FALHA += 1; print(f"  [FAIL] {n} {x}")

def subir(dll):
    env = dict(os.environ, ASPNETCORE_ENVIRONMENT="Testing", Urls=BASE, WavenApi__DbPath=DB, WavenApi__BearerToken=TOKEN,
               WavenApi__Favoritos__AdminRamal="100",
               WavenApi__Favoritos__AdminChaveSha256=hashlib.sha256(CHAVE.encode()).hexdigest(),
               Serilog__WriteTo__1__Args__path=os.path.join(TMP, "log-.log"))
    p = subprocess.Popen(["dotnet", dll], cwd=os.path.dirname(dll), env=env,
                         stdout=open(os.path.join(TMP, "out.txt"), "a"), stderr=subprocess.STDOUT)
    for _ in range(60):
        time.sleep(0.5)
        try: urllib.request.urlopen(BASE + "/health", timeout=2); return p
        except Exception: pass
    p.kill(); print(open(os.path.join(TMP, "out.txt")).read()[-2000:]); sys.exit(2)

def descer(p): p.kill(); p.wait(); time.sleep(0.5)

def api(m, r, corpo=None, admin=False):
    h = {"Authorization": f"Bearer {TOKEN}", "Content-Type": "application/json"}
    if admin: h["X-Waven-Admin-Key"] = CHAVE
    req = urllib.request.Request(BASE + r, data=json.dumps(corpo).encode() if corpo is not None else None, method=m, headers=h)
    try:
        with urllib.request.urlopen(req, timeout=15) as x: return x.status, json.loads(x.read() or b"{}")
    except urllib.error.HTTPError as e:
        try: return e.code, json.loads(e.read() or b"{}")
        except Exception: return e.code, {}

def foto(db):
    c = sqlite3.connect(db)
    contatos = c.execute("SELECT Id,Nome,Numero,NumeroNormalizado,Empresa,Observacao,CriadoPor,AtualizadoPor,CriadoEm,AtualizadoEm,Excluido FROM Contacts ORDER BY Id").fetchall()
    favs = c.execute("SELECT Id,ContactId,Ramal,TipoFavorito,CriadoEm,CriadoPor FROM Favoritos ORDER BY Id").fetchall()
    outras = {t: c.execute(f'SELECT count(*) FROM "{t}"').fetchone()[0]
              for (t,) in c.execute("SELECT name FROM sqlite_master WHERE type='table' AND name NOT IN ('Contacts','Favoritos','FavoritosGlobaisMeta') AND name NOT LIKE 'sqlite_%'")}
    c.close(); return contatos, favs, outras

def sha(p): return hashlib.sha256(open(p, "rb").read()).hexdigest()

ids = {}
if ORIGEM:
    print(f"== Cópia do banco informado ({os.path.basename(ORIGEM)})")
    src = sqlite3.connect(f"file:{ORIGEM}?mode=ro", uri=True); dst = sqlite3.connect(DB); src.backup(dst); dst.close(); src.close()
else:
    print("== Banco criado pela API 2.6.3 (formato real de produção)")
    p = subir(OLD)
    try:
        for n, num in [("Cliente A", "34991330001"), ("Cliente B", "34991330002"), ("Cliente C", "34991330003"), ("Cliente D", "34991330004")]:
            ids[n] = api("POST", "/api/contacts", {"nome": n, "numero": num, "criadoPor": "100"})[1]["id"]
        api("POST", f"/api/contacts/{ids['Cliente A']}/favorite", {"tipoFavorito": "global", "criadoPor": "system"})
        for n in ("Cliente C", "Cliente A", "Cliente B"):
            api("POST", f"/api/contacts/{ids[n]}/favorite", {"ramal": "100", "tipoFavorito": "usuario", "criadoPor": "100"})
        for n in ("Cliente B", "Cliente D"):
            api("POST", f"/api/contacts/{ids[n]}/favorite", {"ramal": "105", "tipoFavorito": "usuario", "criadoPor": "105"})
        check("V01 API 2.6.3 montou o banco", api("GET", "/api/contacts/sync?ramal=105")[0] == 200)
    finally: descer(p)
    c = sqlite3.connect(DB)   # duplicata antiga possível no 2.6.3 (NULL não conflita no índice único)
    c.execute("INSERT INTO Favoritos (Id,ContactId,Ramal,TipoFavorito,CriadoEm,CriadoPor) VALUES ('dup-antiga',?,NULL,'global','2026-01-01 00:00:00','system')", (ids["Cliente A"],))
    c.commit(); c.close()

ANTES = foto(DB)
BACKUP = os.path.join(TMP, "backup-pre-2.6.4.db")
s = sqlite3.connect(DB); d = sqlite3.connect(BACKUP); s.backup(d); d.close(); s.close()
check("V02 backup completo criado e íntegro",
      sqlite3.connect(BACKUP).execute("PRAGMA integrity_check").fetchone()[0] == "ok" and foto(BACKUP) == ANTES)
SHA_BACKUP = sha(BACKUP)

print("== API 2.6.4 sobre o banco (migração)")
p = subir(NEW)
try:
    auto = glob.glob(DB + ".bak-pre-2.6.4-*")
    check("V03 API 2.6.4 fez o backup automático antes de migrar", len(auto) == 1 and foto(auto[0]) == ANTES)
    c = sqlite3.connect(DB)
    check("V04 integridade do banco após migração", c.execute("PRAGMA integrity_check").fetchone()[0] == "ok")
    check("V05 coluna Ordem criada", "Ordem" in [r[1] for r in c.execute("PRAGMA table_info(Favoritos)")])
    c.close()
    DEPOIS = foto(DB)
    check("V06 contatos idênticos (nenhum dado alterado)", DEPOIS[0] == ANTES[0])
    check("V07 favoritos idênticos (nenhum apagado/alterado)", DEPOIS[1] == ANTES[1])
    check("V08 demais tabelas (diagnóstico, config) com as mesmas contagens", DEPOIS[2] == ANTES[2], f"{ANTES[2]} {DEPOIS[2]}")
    g = [x["contactId"] for x in api("GET", "/api/contacts/sync?ramal=104")[1]["favoritosGlobais"]]
    check("V09 globais sem duplicidade", len(g) == len(set(g)))
    if not ORIGEM:
        s105 = api("GET", "/api/contacts/sync?ramal=105")[1]
        check("V10 pessoais do 105 preservados", sorted(s105["favoritosPessoais"]) == sorted([ids["Cliente B"], ids["Cliente D"]]))
        st, _ = api("POST", "/api/favorites/global/promote",
                    {"contactIds": [ids["Cliente C"], ids["Cliente A"], ids["Cliente B"]], "atualizadoPor": "100"}, admin=True)
        g = [x["contactId"] for x in api("GET", "/api/contacts/sync?ramal=105")[1]["favoritosGlobais"]]
        check("V11 promoção: favoritos do 100 viram globais na ordem dele (C,A,B)",
              st == 200 and g == [ids["Cliente C"], ids["Cliente A"], ids["Cliente B"]], g)
        check("V12 pessoais do 105 intactos após a promoção",
              sorted(api("GET", "/api/contacts/sync?ramal=105")[1]["favoritosPessoais"]) == sorted([ids["Cliente B"], ids["Cliente D"]]))
        check("V13 105 não altera globais na 2.6.4", api("DELETE", f"/api/contacts/{ids['Cliente C']}/favorite",
              {"tipoFavorito": "global", "atualizadoPor": "105"})[0] == 403)
finally: descer(p)

print("== Rollback 1: API 2.6.3 sobre o banco já migrado (só troca o binário)")
p = subir(OLD)
try:
    st, s = api("GET", "/api/contacts/sync?ramal=105")
    check("V14 API 2.6.3 lê o banco migrado sem erro", st == 200 and len(s["contacts"]) == len(ANTES[0]))
    if not ORIGEM:
        check("V15 na 2.6.3 o 105 vê globais + pessoais",
              set(s["favoritosAtuais"]) >= {ids["Cliente C"], ids["Cliente A"], ids["Cliente B"], ids["Cliente D"]})
        check("V16 na 2.6.3 gravação continua funcionando (favorito pessoal)",
              api("POST", f"/api/contacts/{ids['Cliente C']}/favorite", {"ramal": "104", "tipoFavorito": "usuario", "criadoPor": "104"})[0] == 201)
finally: descer(p)

print("== Rollback 2: restauração completa do backup")
for f in glob.glob(DB + "*"):
    if ".bak-pre-2.6.4-" not in f: os.remove(f)
shutil.copy2(BACKUP, DB)
check("V17 backup restaurado bit a bit", sha(DB) == SHA_BACKUP)
p = subir(OLD)
try:
    check("V18 API 2.6.3 sobe com o backup restaurado", api("GET", "/api/contacts/sync?ramal=105")[0] == 200)
finally: descer(p)
check("V19 dados restaurados idênticos ao estado anterior à 2.6.4", foto(DB) == ANTES)

shutil.rmtree(TMP, ignore_errors=True)
print(f"\nResultado: {OK} PASS / {FALHA} FAIL")
sys.exit(1 if FALHA else 0)
