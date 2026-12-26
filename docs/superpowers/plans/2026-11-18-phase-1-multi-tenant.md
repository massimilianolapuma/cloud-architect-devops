# Fase 1 — Multi-tenant agnostico: piano di implementazione

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Pubblicare i capitoli e gli ADR del tema A (multi-tenant agnostico) e provare in locale, su minikube nella macchina `cad`, Argo CD, il servizio `tenant-manager`, quattro tenant creati via API (tre `standard`, uno `premium`) e l'isolamento fra tenant, e l'accesso di un operatore ai dati di un solo tenant con approvazione di una seconda persona, scadenza e registrazioni (`reference/operator-access/`), e il rilascio per anelli di tenant con Argo CD: una versione per tenant nello stesso cluster, una migrazione fallita che ferma solo il suo tenant, un tenant `premium` trattenuto da una finestra `deny` e poi aggiornato un rilascio alla volta (`reference/tenant-releases/`).

**Architecture:** I capitoli passano per la catena collaudata in fase 0: `topic-design` → cancello umano → `topic-build`, un tema per volta per la costruzione, i design anche in parallelo. I pezzi eseguibili stanno in `reference/` con un task `ref:<pezzo>` ciascuno; `task e2e` li esegue tutti e parte sempre da `task machine:status`. Il control plane è troppo grande per un solo `impl-builder`: dopo l'approvazione del suo design viene costruito con task TDD propri (Task 8–11), e `topic-build` lo trova già fatto.

**Tech Stack:** catena di fase 0 (Docusaurus 3.10.2, `tools/*.mjs`, workflow in `.claude/workflows/`) · minikube profilo `cad` (driver podman, containerd, CNI Calico) · Argo CD con ApplicationSet · .NET SDK 11.0.100 (`net11.0`, l'unico runtime installato) · PostgreSQL 17 · SQL Server 2022 (Rosetta) · MongoDB 8 · Helm · Kyverno · OpenBao 2.7.3 o successivo · CloudNativePG · RustFS (prova di `operator-access`).

**Spec:** `docs/superpowers/specs/2026-11-10-cloud-architect-devops-design.md`, sezioni "Contenuti → A", "Fasi" (riga 1), "Verifica" (`task e2e`). Leggerla prima di iniziare, insieme a `CLAUDE.md`.

## Global Constraints

- Nessuna risorsa cloud, nessuna credenziale cloud, nessuna spesa (CLAUDE.md, regola 1). Ciò che dipende da AKS, GKE, Entra ID o servizi gestiti è "non provato dal vivo" nei capitoli.
- Container e cluster solo nella macchina Podman `cad`. Gli agenti non avviano, non fermano e non cambiano macchine; prima di ogni lavoro su container o cluster, `task machine:status`; se non esce con 0, fermarsi e riferire (CLAUDE.md, regola 2).
- Mai il contesto kube `dol-lab-aks`, mai il profilo minikube `minikube`; sempre `--context cad` / `-p cad` (regola 3).
- Commit su branch di feature, Conventional Commits, `git add` con percorsi espliciti; nessun `git push` senza conferma dell'utente (regola 4).
- Solo l'utente cambia `status` e `last_reviewed` (regola 5). Nessun `topic-build` prima che l'utente approvi il `design.md` del tema.
- Stato di verifica onesto: solo ciò che è stato eseguito, con comando, data, esito (regola 6).
- Inglese canonico, italiano tradotto e timbrato; codice, nomi, identificatori, commit in inglese (regola 7). Link fra documenti dalla radice dei contenuti (`/adr/...md`).
- I workflow salvati si lanciano con `scriptPath` sul file del repo (`.claude/workflows/<nome>.js`), non per nome: il lancio per nome ha usato una copia vecchia dello script il 2026-11-14.
- Modelli: `researcher`, `diagrammer`, `impl-builder` su opus; `translator` su sonnet; `verifier` su haiku; `architect-author` e `adversarial-reviewer` sul modello di sessione. Ogni workflow sotto i 10 agenti.
- Il design di un tema si chiude come in fase 0: al massimo due giri revisione → controllo avversario; se i rilievi non calano, si porta all'utente come scelta dichiarata (precedente: ADR 0001, ADR 0002).
- Il repository è pubblico: nessun segreto, password o dato reale nei file, nei log dei workflow o nelle descrizioni delle PR. Le password dei database di prova si generano a ogni esecuzione e non si scrivono su disco (file e log del repository; lo storage effimero di OpenBao nella prova è dentro il cluster, punto 7 sotto il Task 7).
- Ovunque sia un valore, `shared` diventa `standard` e `dedicated` diventa `premium`: corpo di `POST /tenants` (`"tier": "standard" | "premium"`), `PUT /tenants/{id}/tier`, colonna `tier`, file del tenant, messaggio `change tier to <tier>`, valori del chart e i due valori di esempio di `charts:check`, etichetta `tenant.cad/tier`, asserzioni del Task 11.

## Review Focus

1. **NetworkPolicy che il CNI non applica.** Su un CNI che ignora le policy, una prova "traffico negato" passa per il motivo sbagliato. Atteso: la prova ha sempre il controllo positivo (stesso namespace raggiungibile) e il negativo (altro namespace bloccato, curl esce 28), sul profilo `cad` con Calico. (Task 5)
2. **Contesto tenant che passa da una richiesta all'altra sul pool di connessioni.** Un `SET app.tenant_id` di sessione resta sulla connessione riusata e la richiesta successiva legge i dati di un altro tenant. Atteso: il contesto vale solo per la transazione (`SET LOCAL` / `set_config(..., true)`), e un test riusa la stessa connessione per due tenant. (Task 6)
3. **Identificatore di tenant non valido per Kubernetes o per SQL.** `Acme`, `a_b`, 64 caratteri, `x;drop table t`. Atteso: `400` dall'API, nessun commit, nessun namespace. (Task 8)
4. **Onboarding ripetuto o concorrente dello stesso tenant.** Due `POST /tenants` uguali, anche in parallelo. Atteso: uno `202`, l'altro `409`, un solo commit nel repo GitOps; il Job di provisioning rieseguito non cambia nulla. (Task 8, Task 10)
5. **Offboarding che lascia dati, o file rimosso che li elimina.** Dopo l'offboarding approvato e il purge restano il database, il ruolo, il namespace o un volume. Atteso: nessuno resta; un nuovo onboarding con lo stesso id parte vuoto. E il contrario: un file di tenant rimosso senza purge non elimina nulla. (Task 10, Task 11)

---

## Mappa dei contenuti (spec, sezione A → temi)

| Tema (`01-multi-tenant/<t>`) | Voci della spec coperte | Pezzo eseguibile |
|---|---|---|
| `agnostic-vs-native` | regola "agnostico vs servizio nativo" con matrice a punteggio; mappa capacità Azure ↔ GCP ↔ on-prem; substrato comune; DB gestito vs CloudNativePG, Dapr, Crossplane | nessuno |
| `tenancy-models` | silo / pool / bridge sui casi dell'utente; isolamento namespace / vCluster / cluster dedicato, Capsule; vicini rumorosi: quote, limiti, rate limiting, Kyverno, NetworkPolicy | `reference/isolation/` (Task 5) |
| `tenant-data` | database / schema / riga con RLS (PostgreSQL, SQL Server); MongoDB senza RLS; chiavi per tenant; isolamento oltre il database (storage, cache, ricerca, job ed eventi, pool di connessioni) | `reference/tenant-data/` (Task 6) |
| `control-plane` | registro tenant, onboarding/offboarding automatici, cancellazione dati, passaggio di tier con fermo misurato | `reference/control-plane/` + `reference/gitops/` (Task 8–11) |
| `identity-routing` | OIDC con il claim `tenant` emesso da Keycloak; Gateway API su Traefik Proxy con un validatore ForwardAuth scritto dal team; un sottodominio per tenant | `reference/identity/` (Task 13), deciso dal design |
| `operator-access` | break-glass, accesso just-in-time, audit per tenant | `reference/operator-access/` (Task 12), deciso dal design (decisione dell'utente OA-D2 del 2026-12-05) |
| `tenant-releases` | deployment stamp / celle, anelli di rilascio per tenant, tenant dedicati su versioni diverse, finestre di manutenzione | `reference/tenant-releases/` (Task 12, dopo l'Argo CD del Task 10), deciso dal design (decisione dell'utente TR-D7 del 2026-12-05) |

Il playbook di migrazione tra provider resta alla fase 5, come da spec. Ogni design può cambiare il pezzo eseguibile proposto qui; se lo toglie o lo sposta, il task corrispondente di questo piano si aggiorna prima di eseguirlo.

---

### Task 1: Banco di prova su `cad` (chiude il Task 10b della fase 0)

**Files:**
- Modify: `reference/testbed/RESULTS.md`, `CLAUDE.md` (regola 2), `docs/superpowers/specs/2026-11-10-cloud-architect-devops-design.md` (decisioni dell'utente, prerequisiti), `docs/superpowers/plans/2026-11-10-phase-0-foundations.md` (spunte del 10b)

**Interfaces:**
- Produces: `task machine:status` esce con 0 quando `cad` è la macchina attiva; i task `testbed:*`, `ref:*` ed `e2e` sono eseguibili dagli agenti solo in quel caso.

- [x] **Step 1: Cancello umano** — chiedere all'utente di fermare `podman-machine-default` e avviare `cad` (si fermano il suo `minikube` e i suoi container). Non procedere senza il suo via. Poi `task machine:status` → exit 0.
- [x] **Step 2: Eseguire** — `task testbed:smoke`. Atteso: exit 0, sette asserzioni PASS, compresa SQL Server (6) e la memoria con tutto acceso (7).
- [x] **Step 3: Registrare** — `RESULTS.md`: nuova esecuzione con data, macchina, esito delle 7 asserzioni, memoria misurata. `CLAUDE.md`, regola 2: togliere le due frasi "The machine `cad` and the `machine:status` task are not available yet" e "The existing `testbed:*` tasks still target the user's default Podman machine…". Spec: riga "Macchina Podman dedicata" fra le decisioni dell'utente; tolti i rischi chiusi dai prerequisiti. Phase-0 plan: spuntare 10b step 3–6.
- [x] **Step 4: Smontare** — `task testbed:down`; dire all'utente che può tornare alla sua macchina.
- [x] **Step 5: `task verify`** → exit 0. **Commit** — `test: run test bed in dedicated podman machine cad`.

Se SQL Server fallisce anche sotto Rosetta: fermarsi, registrare l'esito in `RESULTS.md` e chiedere all'utente se `tenant-data` prosegue con PostgreSQL e MongoDB soli (SQL Server "non provato dal vivo").

### Task 2: `task e2e` e la guardia della macchina

**Files:**
- Modify: `Taskfile.yml` (task `e2e`), `.claude/skills/reference-impl/SKILL.md` (come un `ref:<pezzo>` entra in `e2e`)
- Test: `tools/taskfile-e2e.test.mjs`

**Interfaces:**
- Produces: `task e2e` = `task machine:status`, poi ogni `ref:*` elencato nel task `e2e` in ordine, fermandosi al primo errore. Ogni task `ref:*` inizia anch'esso con `task machine:status`. `e2e` non entra in `task verify` né nella CI (richiede la macchina).

- [ ] **Step 1: Test che fallisce** — `tools/taskfile-e2e.test.mjs` legge `Taskfile.yml` con il parser YAML già presente (`matter.engines.yaml.parse` di `gray-matter`, nessuna dipendenza nuova) e verifica: `e2e` esiste; il suo primo comando è `task: machine:status`; ogni task il cui nome inizia con `ref:` ha come primo comando `task: machine:status`; ogni `ref:*` del Taskfile compare in `e2e`. Con zero task `ref:*`, il test passa e `e2e` contiene solo la guardia.
- [ ] **Step 2: Eseguire** `node --test tools/taskfile-e2e.test.mjs` → FAIL (`e2e` non esiste).
- [ ] **Step 3: Aggiungere `e2e`** al Taskfile con la sola guardia; aggiungere alla skill `reference-impl` la regola: il nuovo `ref:<pezzo>` parte da `machine:status` e va aggiunto in coda a `e2e`.
- [ ] **Step 4: Eseguire** il test → PASS; con `cad` spenta, `task e2e` esce con 1 e stampa `project machine "cad" is not active`.
- [ ] **Step 5: Commit** — `feat(testbed): add e2e task guarded by the cad machine`.

### Task 3: Design del primo lotto (in parallelo)

**Files:** `.work/agnostic-vs-native/`, `.work/tenancy-models/`, `.work/tenant-data/`; ADR `website/docs/adr/0003-…`, `0004-…`, `0005-…` (`proposed`)

- [ ] **Step 1: Lanciare i tre `topic-design`** nello stesso messaggio, con `scriptPath` e questi argomenti:
  - `{ topic: "01-multi-tenant/agnostic-vs-native", title: "Agnostic or native: choosing per capability", brief: "<voci della riga agnostic-vs-native della mappa>. Runnable piece: none." }`
  - `{ topic: "01-multi-tenant/tenancy-models", title: "Tenancy models and compute isolation", brief: "<voci della riga tenancy-models>. Runnable piece: reference/isolation/, proved on minikube profile cad." }`
  - `{ topic: "01-multi-tenant/tenant-data", title: "Tenant data isolation", brief: "<voci della riga tenant-data>. Runnable piece: reference/tenant-data/, proved on the cad test bed databases." }`
  Il brief ripete per esteso le voci della spec, con i casi dell'utente (tier standard condiviso, premium dedicato, unità interne dello stesso gruppo; settori regolati).
- [ ] **Step 2: Numeri ADR** — i tre design partono in parallelo e possono scegliere lo stesso numero. Prima del cancello, assegnare 0003, 0004, 0005 nell'ordine della tabella e rinominare file e riferimenti.
- [ ] **Step 3: Controllo e revisione** — per ogni design con rilievi `blocker` o `major`: un giro `architect-author` (revisione) → `adversarial-reviewer` (controllo), salvando le versioni come `*.vN.md`. Al massimo due giri.
- [ ] **Step 4: Cancello umano** — portare all'utente, per ogni tema, raccomandazione, totali, rilievi aperti, domande aperte. Registrare le sue decisioni nel `design.md` con data e id. Nessun `topic-build` senza approvazione.

### Task 4: Costruire `agnostic-vs-native`

Emendato il 2026-12-07 secondo i design di `operator-access` (revisione 4.1) e `tenant-releases` (revisione 4): PA6.

- [ ] **Step 1:** `topic-build` con `scriptPath`, `{ topic: "01-multi-tenant/agnostic-vs-native", title: "…" }`. Atteso: `verify: "pass"`, `openFindings` vuoto o solo `minor`.
- [ ] **Step 2: Controlli del coordinatore** — modelli effettivi degli agenti nel journal; `followUps` portati all'utente; nessuna frase nello Stato di verifica che diventi falsa dopo la traduzione; `task verify` eseguito di persona → exit 0.
- [ ] **Step 3: Commit** — `docs(multi-tenant): add agnostic-vs-native chapter and ADR 0003`.

Gli stessi Step 2 e 3 valgono per ogni `topic-build` di questo piano (Task 5, 6, 11, 12, 13, 14).

### Task 5: Costruire `tenancy-models` con la prova di isolamento

**Files (dal design; qui l'ipotesi):**
- Create: `reference/isolation/` (manifest per due tenant in namespace distinti: NetworkPolicy default-deny, ResourceQuota, LimitRange; una policy Kyverno che rifiuta un Pod senza limiti), `reference/isolation/check.sh`, `reference/isolation/RESULTS.md`
- Modify: `Taskfile.yml` (`ref:isolation`, aggiunto a `e2e`)

**Interfaces:**
- Consumes: `task machine:status`, profilo minikube `cad` con Calico (come `testbed:smoke`).
- Produces: `task ref:isolation`, exit 0 solo se tutte le asserzioni passano; namespace `tenant-<id>` con etichetta `tenant.cad/id=<id>` (convenzione riusata dai Task 10–11).

- [x] **Step 1:** `topic-build` (`impl-builder` attivo). Le asserzioni di `check.sh` sono quelle approvate dall'utente il 2026-11-18 nel design, sezione "Planned runnable piece" di `.work/tenancy-models/design.md`: preflight P1–P6, attese W1 e W2, namespace `isolation-control`, asserzioni A0–A6 (A0, A1/A1b, A2/A2b, A3a, A3, A3b, A4, A5, A6a, A6b, A6), quota 500m CPU / 512Mi / `pods: 8`, LimitRange con il solo `defaultRequest`, etichetta `tenant.cad/tier`. Il design prevale su questo piano dove differiscono. Le cinque asserzioni originali del piano sono incluse (A1, A2, A3, A4, A5).
- [x] **Step 2:** con `cad` attiva, `task ref:isolation` → exit 0; `RESULTS.md` con data e output. Con `cad` spenta, il capitolo dice "non provato dal vivo" e il task resta non eseguito.
- [x] **Step 3:** Step 2–3 del Task 4. Commit — `docs(multi-tenant): add tenancy-models chapter, ADR 0004 and isolation proof`.

### Task 6: Costruire `tenant-data` con la prova sui database

**Files (dal design; qui l'ipotesi):**
- Create: `reference/tenant-data/postgres/` (un database per tenant con `CONNECT` revocato a `PUBLIC`; per l'eccezione, tabelle con RLS e ruolo applicativo senza `BYPASSRLS`), `reference/tenant-data/sqlserver/` (un database per tenant; per l'eccezione, security policy con predicato filtro e blocchi `AFTER INSERT` / `AFTER UPDATE`, `DENY UPDATE` sulla colonna del tenant), `reference/tenant-data/mongo/` (un database per tenant), un container PgBouncer in modalità transazione, `reference/tenant-data/check.sh`, `RESULTS.md`
- Decisioni dell'utente del 2026-11-18 (design `tenant-data`, TD-D1–TD-D10): tier standard e unità interne = un database per tenant su server condiviso; premium = istanza propria; row-level security solo come eccezione dichiarata; PostgreSQL del tier standard su cloud = CloudNativePG.
- Modify: `Taskfile.yml` (`ref:tenant-data`, in `e2e`)

**Interfaces:**
- Consumes: i container del banco di prova (`postgres:17`, `mongo:8`, SQL Server 2022) nella connessione `cad`.
- Produces: `task ref:tenant-data`; convenzione del contesto tenant: in PostgreSQL `set_config('app.tenant_id', <id>, true)` dentro la transazione; in SQL Server `sp_set_session_context @key=N'tenant_id', @value=<id>, @read_only=1`.

- [x] **Step 1:** `topic-build`. Le asserzioni di `check.sh` sono quelle approvate nel design, sezione "Planned runnable piece" di `.work/tenant-data/design.md`: P1–P15 (PostgreSQL, database per tenant e RLS), Q1–Q10 (SQL Server), M1–M4 (MongoDB), B1–B2 (PgBouncer), più il preflight che ferma la prova come errore di setup. Ogni rifiuto ha il suo controllo positivo e il codice d'errore atteso. Le cinque asserzioni originali del piano restano come prova dell'eccezione RLS (Review Focus 2 = P10, con il controllo negativo P11). Se SQL Server non parte su `cad`, la prova va avanti con PostgreSQL e MongoDB e SQL Server è "non provato dal vivo" (TD-D6). Il design prevale su questo piano dove differiscono.
- [x] **Step 2:** `task ref:tenant-data` → exit 0 con `cad` attiva; `RESULTS.md`.
- [x] **Step 3:** Step 2–3 del Task 4. Commit — `docs(multi-tenant): add tenant-data chapter, ADR 0005 and data isolation proof`.

### Task 7: Design del secondo lotto (in parallelo)

- [x] **Step 1:** tre `topic-design` come nel Task 3: `01-multi-tenant/control-plane` ("Tenant control plane"), `01-multi-tenant/identity-routing` ("Tenant identity and routing"), `01-multi-tenant/operator-access` ("Operator access to tenant data"); poi, appena uno finisce, `01-multi-tenant/tenant-releases` ("Tenant release rings and versions") per restare sotto i 10 agenti per workflow. Il brief di `control-plane` riporta l'ipotesi della spec (scelta 10: servizio `tenant-manager` .NET + PostgreSQL che scrive lo stato desiderato nel repo GitOps, Argo CD ApplicationSet, Job di provisioning idempotente; alternative: operator con CRD `Tenant`, Crossplane) e chiede che l'ADR la confermi o la sostituisca.
- [x] **Step 2–4:** come Task 3 (numeri ADR in ordine, al massimo due giri di revisione, cancello umano).
- [x] **Step 5: Se l'ADR del control plane non sceglie `tenant-manager`**, fermarsi e riscrivere i Task 8–11 su ciò che ha scelto prima di eseguirli.

### Punti sciolti prima dei Task 8–11 (decisi dall'utente il 2026-12-07)

Gli emendamenti PC1–PC19 del design di `control-plane` (revisione 4) sono applicati qui sotto parola per parola. Rilette insieme al resto del piano, lasciavano otto punti; il coordinatore li ha portati all'utente con un consiglio ciascuno e l'utente li ha accettati uno per uno il 2026-12-07. Sono applicati nei Task 8–11 qui sotto.

1. **Due livelli di test nel Task 8.** I test del contratto HTTP usano registro e `IGitOpsWriter` finti e stanno in `services:test` (in `verify` e in CI). I test che dipendono dal vincolo di PostgreSQL (`409`, richieste in parallelo, nuovo onboarding di un id cancellato) girano contro un PostgreSQL vero nella macchina `cad`, nel task `services:test:db` (primo comando `task: machine:status`, aggiunto a `e2e`, fuori da `verify` e dalla CI).
2. **Commit e outbox.** I test del Task 8 contano le voci di outbox (una per richiesta accettata); il worker che trasforma una voce in un commit si prova nel Task 9.
3. **`generation` nella risposta.** `GET /tenants/{id}` restituisce anche `generation`; A7 e A7b la leggono dall'API.
4. **`IGitOpsWriter`.** Sospensione e purge passano da `WriteTenantAsync`, con il campo `lifecycle` di `TenantSpec`; `RemoveTenantAsync` riceve un `PurgeVerified` (l'id dell'evento di verifica in `tenant_events`), senza il quale la chiamata non compila, e il writer rifiuta se l'evento non esiste.
5. **Test del Job (Task 10).** Riscritti su ciò che il Job fa ancora: `REVOKE CONNECT` e oggetti OpenBao.
6. **Task 11, memoria e limite di tempo.** Testo chiarito: la somma è quella stampata da `charts:check` (Task 10); il limite di 5 minuti tolto è quello del piano originale (PC9).
7. **Password e OpenBao.** La regola "non si scrivono su disco" vale per i file e i log del repository. OpenBao nella prova non è in modalità dev (servono audit e control group, ADR 0008): storage su `emptyDir`, che sparisce con il cluster; chiavi di unseal e token root solo nell'ambiente dello script di bootstrap. Il capitolo lo dichiara come prova effimera, non come installazione da copiare.
8. **Task 11, Step 3.** L'ADR 0006 è già nel repository (`47bb6d8`): il commit del task aggiunge il capitolo e aggiorna l'ADR.

Chiuso il 2026-12-07: i quattro design sono alla revisione 4 (o 4.1) con le decisioni dell'utente del 2026-11-21, 2026-12-05 e 2026-12-07; ADR 0006–0009 pubblicati come `proposed` (commit `47bb6d8`, `eb1cf09`, `d2ab533`, `a060fd9`). L'ADR del control plane sceglie `tenant-manager`: lo Step 5 non si applica.

### Task 8: `tenant-manager` — API e registro

Emendato il 2026-12-05 secondo il design di `control-plane`, revisione 4: PC4, PC6, PC11, PC13.

**Files:**
- Create: `reference/control-plane/tenant-manager/` (`TenantManager.sln`, `src/TenantManager.Api/`, `tests/TenantManager.Tests/`), `reference/control-plane/README.md`
- Modify: `Taskfile.yml` (`services:test` = `dotnet test reference/control-plane/tenant-manager --filter Category!=Database`, aggiunto a `verify`; `services:test:db` = primo comando `task: machine:status`, poi un PostgreSQL 17 in un container della macchina `cad` creato e rimosso dal task, con password generata a ogni esecuzione, e `dotnet test ... --filter Category=Database`; aggiunto a `e2e`, non a `verify` né alla CI), `.github/workflows/verify.yml` (passo `actions/setup-dotnet` fissato per SHA, `dotnet-version: 11.0.100`, poi `task services:test`)

**Interfaces (ipotesi della spec, valida se l'ADR la conferma):**
- `POST /tenants` body `{ "id": string, "displayName": string, "tier": "standard" | "premium" }` → `202` `{ id, tier, state: "provisioning" }`; `400` se `id` non rispetta `^[a-z][a-z0-9-]{1,28}[a-z0-9]$`, se contiene due trattini consecutivi o se `tier` non è ammesso; `409` se `id` esiste.
- `GET /tenants/{id}` → `200` `{ id, displayName, tier, state, generation }` con `state` ∈ `provisioning | ready | migrating | suspended | deleting | deleted | failed`; `404`.
- `GET /tenants` → `200` lista ordinata per `id`.
- `PUT /tenants/{id}/tier` body `{ "tier": … }` → `202`; `409` se lo stato non è `ready`.
- `DELETE /tenants/{id}` (ruolo `offboarder`) → `202`: registra la richiesta di offboarding e non cambia altro (stato invariato, nessun commit). `POST /tenants/{id}/offboarding/approval` (ruolo `offboarder`, soggetto del token diverso da quello del richiedente; lo stesso soggetto → `403`) → `202`: stato `suspended`, oppure `deleting` se il periodo di grazia è 0.
- Registro in PostgreSQL, tabella `tenants(id text primary key, display_name text not null, tier text not null, state text not null, generation integer not null, updated_at timestamptz not null)`: una riga per id per sempre, la riga in stato `deleted` resta; tabella `tenant_events` di sola aggiunta (chi, cosa, quando, id della richiesta, generation, SHA del commit, esito); tabella `outbox`. L'unicità di `id` la garantisce il vincolo, non un controllo prima dell'insert.
- Interfaccia `IGitOpsWriter` con `Task<string> WriteTenantAsync(TenantSpec spec, CancellationToken ct)` e `Task<string> RemoveTenantAsync(string id, PurgeVerified proof, CancellationToken ct)`, che restituiscono lo SHA del commit (implementata nel Task 9). `TenantSpec` porta `lifecycle` (`active` | `suspended` | `purge`): sospensione e purge sono commit di `WriteTenantAsync`. `PurgeVerified` è l'id dell'evento di verifica del purge in `tenant_events`; il writer rifiuta se l'evento non esiste.
- Il commit non è scritto dentro la richiesta: la transazione che registra il tenant inserisce una voce di outbox, l'API risponde `202`, un worker scrive il file e fa il push.
- Ogni chiamata richiede un token bearer con un ruolo: `reader`, `operator` (onboarding, cambio di tier), `offboarder`; senza token `401`, con ruolo insufficiente `403`. Nella prova la chiave che firma i token è generata a ogni esecuzione e non è scritta su disco.

- [x] **Step 1: Test che falliscono** (xUnit, `WebApplicationFactory`).
  - Contratto HTTP, registro e `IGitOpsWriter` finti (`services:test`):
    - `Post_ValidTenant_Returns202AndProvisioning_AndQueuesOneOutboxEntry`
    - `Post_InvalidId_Returns400` con `[Theory]` su `Acme`, `a_b`, `ab`, 31 caratteri, `x;drop table t`, `-ab`, `a--b` (Review Focus 3)
    - `Post_UnknownTier_Returns400`
    - `Get_Unknown_Returns404`
    - `Get_ReturnsGeneration`
    - `PutTier_WhenNotReady_Returns409`
    - `Delete_WithoutApproval_ChangesNothing` (nessuna voce di outbox)
    - `Approve_BySameSubject_Returns403`
    - `Approve_BySecondOffboarder_GraceZero_SetsStateDeleting_AndQueuesPurgeEntry`
    - `Post_WithoutToken_Returns401`
    - `Post_AsReader_Returns403`
    - `Delete_AsOperator_Returns403`
  - Registro su PostgreSQL vero, `[Trait("Category", "Database")]` (`services:test:db`):
    - `Post_DuplicateId_Returns409_AndQueuesOneOutboxEntry`
    - `Post_SameIdInParallel_OneAcceptedOneConflict` (due richieste concorrenti; una sola voce di outbox) (Review Focus 4)
    - `Post_DeletedIdInParallel_OneAcceptedOneConflict` (la riga `deleted` torna attiva una volta sola, `generation` aumenta di uno)
- [x] **Step 2:** `task services:test` e `task services:test:db` → FAIL (progetto vuoto).
- [x] **Step 3: Implementare** l'API minimale ASP.NET Core, `net11.0`, accesso a PostgreSQL con Npgsql; onboarding e re-onboarding sono un solo `INSERT ... ON CONFLICT (id) DO UPDATE`, che aggiorna soltanto una riga in stato `deleted` e ne aumenta `generation`; il `409` viene dal conflitto che non aggiorna alcuna riga, non da una lettura preventiva: l'unicità resta del vincolo.
- [x] **Step 4:** `task services:test` → PASS; con `cad` attiva `task services:test:db` → PASS; `task verify` → exit 0.
- [x] **Step 5: Commit** — `feat(control-plane): add tenant-manager API and registry`.

### Task 9: Scrittura nel repo GitOps

Emendato il 2026-12-05 secondo il design di `control-plane`, revisione 4: PC3, PC5, PC15.

Emendato il 2026-12-07 per decisione dell'utente: la sospensione da parte di un solo `operator` (ADR 0006, CP-D24) entra in questo task. Proposta del coordinatore, applicata: `POST /tenants/{id}/suspension` (ruolo `operator`) → `202`, stato `suspended`, voce di outbox `suspend`; `DELETE /tenants/{id}/suspension` (ruolo `operator`) → `202`, stato `provisioning`, voce di outbox `resume`, commit `tenant(<id>): resume`, rifiutato con `409` se la sospensione viene da un offboarding approvato; un tenant sospeso da un operatore può essere messo in offboarding.

**Files:**
- Create: `reference/gitops/tenants/README.md`, `reference/control-plane/tenant-manager/src/TenantManager.Api/GitOps/GitCliWriter.cs`, test in `tests/TenantManager.Tests/GitOps/`

**Interfaces:**
- Consumes: `IGitOpsWriter` (Task 8).
- Produces: nel repo GitOps, un file per tenant `tenants/<id>.yaml` con `id`, `generation`, `tier` (`standard` | `premium`), `class` (`customer` | `internal`), `cluster`, `lifecycle` (`active` | `suspended` | `purge`) e, solo durante un cambio di tier, `move`; nient'altro; commit con messaggio `tenant(<id>): onboard|change tier to <tier>|suspend|purge|offboard` e autore `tenant-manager <tenant-manager@cad.local>`.

- [x] **Step 1: Test che falliscono** (repo git temporaneo, `git init --bare` + clone):
  - `Write_CreatesFileAndOneCommit`
  - `Write_SameSpecTwice_SecondIsNoOp` (nessun commit vuoto)
  - `Remove_DeletesFileWithOffboardMessage`
  - `Remove_BeforePurgeVerified_IsRefused` (evento di verifica assente nel registro)
  - `Write_SuspendAndPurge_ChangeOnlyLifecycle`
  - `Worker_OneOutboxEntry_WritesOneCommit`
  - `Worker_RestartAfterPush_DoesNotWriteSecondCommit`
  - `Write_PushRejected_RebasesAndRetriesOnce` (un commit concorrente sul remoto)
  - `Write_CommitIsSigned`
  - `Write_OnHeadNotSignedByService_DoesNotPush`
- [x] **Step 2:** FAIL. **Step 3:** `GitCliWriter` con `git` lanciato via `ProcessStartInfo` con `ArgumentList` (mai una stringa a una shell). `GitCliWriter` firma ogni commit (`git commit -S`) con la chiave GnuPG del servizio; l'autore resta `tenant-manager <tenant-manager@cad.local>`; prima del push verifica che la testa su cui costruisce sia un commit firmato con la stessa chiave, altrimenti non scrive e lo segnala. **Step 4:** PASS. **Step 5: Commit** — `feat(control-plane): write tenant state to the gitops repository`.

### Task 10: Argo CD, ApplicationSet e provisioning su minikube

Emendato il 2026-12-05 secondo il design di `control-plane`, revisione 4: PC1, PC2, PC5, PC7, PC8, PC10, PC13, PC14, PC15, PC16, PC18, PC19.

**Files:**
- Create: `reference/gitops/bootstrap/` (installazione Argo CD fissata a una versione, 3.5 o successiva; l'AppProject dei tenant ha `sourceIntegrity` sul repository dei tenant in modalità `strict`, con la chiave pubblica del servizio fra le chiavi fidate. Nella prova la coppia di chiavi è generata a ogni esecuzione e la chiave privata non entra nel repository né nei log, server git nel cluster, l'operatore CloudNativePG (1.30 o successivo, versione fissata) con due cluster PostgreSQL: uno nel namespace `control-plane` per il solo registro, uno condiviso nel namespace `data` per i soli database dei tenant `standard`; OpenBao ed External Secrets, a versioni fissate e registrate in `RESULTS.md`; OpenBao non in modalità dev, storage su `emptyDir`, chiavi di unseal e token root solo nell'ambiente dello script di bootstrap, mai su file o nei log), `reference/charts/tenant-manager/` (il servizio nel namespace `control-plane`, immagine costruita con `minikube -p cad image build`, raggiunto dai test con `kubectl --context cad port-forward`; il suo remoto git è il server nel cluster; con un Role di sola lettura sulle risorse `Application` nel namespace di Argo CD), `reference/gitops/applicationset.yaml` (generatore git sui file `tenants/*.yaml`, `requeueAfterSeconds: 30`, `project` fisso; dal generatore il template prende solo l'id, e il chart legge gli altri campi dal file del tenant come file di valori dello stesso repository), `reference/charts/tenant/` (chart per tenant: namespace `tenant-<id>` con le risorse di isolamento del Task 5; per `premium` anche il proprio database; il chart mette `Prune=false` e `Delete=false` su Namespace, `Database`, `DatabaseRole` e, per un tenant `premium`, sul suo `Cluster`; con `lifecycle: purge` toglie i due contrassegni, mette `ensure: absent` sul `Database` e `databaseRoleReclaimPolicy: delete` sul `DatabaseRole`. L'offboarding è: `suspended` (saltato con periodo di grazia 0), commit di purge, verifica di ogni assenza, rimozione del file), `reference/control-plane/provisioning/` (Job idempotente per ciò che nessuna risorsa dichiara: `REVOKE CONNECT ... FROM PUBLIC` sul database del tenant, oggetti del tenant in OpenBao, verifica delle postcondizioni prima di uscire; database e ruolo di un tenant `standard` sono risorse `Database` e `DatabaseRole` del chart del tenant). Il bootstrap crea una StorageClass `tenant-data-retain` con `reclaimPolicy: Retain` e lo stesso provisioner della StorageClass predefinita del profilo, letto dal cluster; i cluster CloudNativePG dei tenant `premium` la usano. Ogni workload installato dal pezzo dichiara richieste e limiti di CPU e memoria, con una replica.
- Modify: `Taskfile.yml` (`charts:check` = `helm lint` + `helm template` + `kubeconform` sul chart, aggiunto a `verify` e alla CI). `charts:check` stampa la somma delle richieste di memoria dei manifest renderizzati.

**Interfaces:**
- Consumes: convenzioni di namespace ed etichette del Task 5; file `tenants/<id>.yaml` del Task 9; contesto dati del Task 6.
- Produces: per ogni file tenant, un'Application Argo CD `tenant-<id>`; `standard` → database e ruolo `tenant_<id>` (trattini → underscore) sul cluster CloudNativePG condiviso, con `CONNECT` revocato a `PUBLIC`; `premium` → un cluster CloudNativePG proprio nel namespace `tenant-<id>` (in locale; su cloud il premium usa un'istanza gestita, non provata dal vivo). Il LimitRange del chart imposta solo `defaultRequest` (design `tenancy-models`). Ogni tenant dedicato aggiunge memoria su `cad`: il Task 1 ha misurato il banco di prova senza i componenti di questo pezzo (nodo 733 MB su 6,4 GB); il margine per questo pezzo non è misurato e lo misura la prova stessa (PC18). I container del banco di prova restano per il Task 6; il control plane usa solo il PostgreSQL nel cluster. Nel namespace del tenant le protezioni di ADR 0004 valgono anche per il cluster CloudNativePG dedicato: limiti sui Pod e quota che li contiene, regole di rete per l'operatore e, durante uno spostamento, fra `data` e il namespace del tenant, Pod Security `restricted`. Se CloudNativePG non gira sotto queste protezioni, fermarsi e riferire. Per ogni tenant il Job crea in OpenBao una policy e un ruolo dell'autenticazione Kubernetes legato al service account e al namespace del tenant, e scrive la credenziale del database in un percorso KV v2 del tenant; il chart crea nel namespace del tenant un `SecretStore` e un `ExternalSecret`. Il Job non copia il Secret di connessione. Al purge il Job elimina policy, ruolo e percorso e ne verifica l'assenza. Al purge un passo esplicito elimina le PVC, poi i PersistentVolume rilasciati, poi i dati dietro di essi, e verifica ogni assenza.

- [x] **Step 1: Test statici** — `task charts:check` con due valori di esempio (`standard`, `premium`) → oggi FAIL (chart assente).
- [x] **Step 2: Chart e manifest** finché `task charts:check` passa.
- [x] **Step 3: Test del Job** (`reference/control-plane/provisioning/`, stesso linguaggio del servizio, test in `cad` contro il PostgreSQL condiviso e l'OpenBao installati dal bootstrap): `Provision_Twice_SecondIsNoOp` (`REVOKE CONNECT`, policy, ruolo e percorso OpenBao invariati alla seconda esecuzione), `Provision_AfterDeprovision_StartsEmpty` (chiave transit nuova, nessun segreto del tenant precedente) (Review Focus 5, 4); `Deprovision_RemovesDatabaseAndRole` è sostituito dall'asserzione A7b di `check.sh` (Task 11).
- [x] **Step 4:** con `cad` attiva, Argo CD installato dal bootstrap risulta `Healthy`. **Commit** — `feat(gitops): add argo cd bootstrap, tenant applicationset and provisioning job`.

### Task 11: Costruire `control-plane` e la prova end-to-end

Emendato il 2026-12-05 secondo il design di `control-plane`, revisione 4: PC9, PC12, PC17, PC18.

Stato al 2026-12-08: il pezzo eseguibile è costruito prima di `topic-build` (osservatore, riconciliatore, purge dei volumi, cambio di tier, `check.sh` A0–A11 e `RESULTS.md`); `task ref:control-plane` è uscito 0 due volte da profilo pulito. Restano lo Step 1 (`topic-build`: capitolo, diagrammi, revisione, traduzione), con le quattro scoperte di `reference/control-plane/RESULTS.md` da riportare in design, ADR 0006 e capitolo (la sorgente `ref` non verificata da Argo CD, il generatore che verifica le firme, il finalizer dei Job hook, il periodo del riconciliatore), e gli Step 2–3.

**Files:**
- Create: `reference/control-plane/check.sh`, `reference/control-plane/RESULTS.md`
- Modify: `Taskfile.yml` (`ref:control-plane`, in `e2e`)

- [x] **Step 1: `topic-build`** del tema; `impl-builder` trova il pezzo già costruito e aggiunge solo `check.sh`, il task e `RESULTS.md`. Asserzioni di `check.sh`: A0–A9, A7b e A11 del design (`.work/control-plane/design.md`, sezione "Planned runnable piece"); il design prevale su questo piano dove differiscono. Tenant della prova: `acme` (`standard`, poi `premium`), `globex` (`premium`), `initech` (`standard`, resta tale), `umbrella` (`standard`, eliminato in A7b).
  - `RESULTS.md` registra il fermo di A6 sotto il titolo "tier change, data move inside one Kubernetes cluster", con una riga che dice che workload, instradamento e registrazione del cluster non si sono spostati; non è il fermo di una migrazione fra cluster. SQL Server e MongoDB: "not measured".
  - Il limite di 5 minuti del piano originale è tolto (PC9): l'unico limite di tempo asserito è la scadenza di `failed`, 30 minuti; ogni altra durata è misurata e scritta in `RESULTS.md`. Nessuna prova di scala: la scala è "not exercised" fino alla fase cloud.
  - `check.sh` inizia con un preflight che confronta la somma delle richieste di memoria stampata da `charts:check` (Task 10) con la memoria allocabile del nodo e si ferma come errore di setup se non basta; un Pod `Pending` per memoria insufficiente o un container `OOMKilled` ferma la prova come errore di setup, mai come asserzione saltata o superata. `RESULTS.md` registra la memoria del nodo e della macchina dopo il bootstrap, dopo A2 e dopo A6.
- [x] **Step 2:** `task ref:control-plane` → exit 0. **Step 3:** Step 2–3 del Task 4. Commit — `docs(multi-tenant): add control-plane chapter and update ADR 0006` (l'ADR è già nel repository, `47bb6d8`).

### Task 12: Costruire `operator-access` con la prova di accesso, e `tenant-releases` con la prova di rilascio per anelli

Emendato il 2026-12-07 secondo i design di `operator-access` (revisione 4.1) e `tenant-releases` (revisione 4): PA2, TRA2.

**Files (dal design `operator-access`):**
- Create: `reference/operator-access/` (`up.sh`, `check.sh`, `down.sh`, manifest e configurazioni, `README.md`, `RESULTS.md`)
- Modify: `Taskfile.yml` (`ref:operator-access`, primo comando `task: machine:status`, aggiunto in coda a `e2e`)

**Interfaces:**
- Consumes: `task machine:status`; profilo minikube `cad` con Calico. Non usa i container di database del banco di prova né i namespace `tenant-a` e `tenant-b` di `reference/isolation/`.
- Produces: `task ref:operator-access`, exit 0 solo se tutte le asserzioni passano; namespace `tenant-oa-a`, `tenant-oa-b`, `oa-data` e `operator-access`, rimossi a fine prova; `RESULTS.md` con versioni, esiti, memoria misurata e l'osservazione E12. Il profilo `cad` resta avviato con la policy di audit finché non viene eliminato (`task testbed:down`).

Decisione dell'utente del 2026-12-05 (design `operator-access`, OA-D2): la prova locale si costruisce; E10 (policy di audit sul profilo `cad`) è nella prova; E11 (accesso a OpenBao tramite Keycloak) si aggiunge dopo il Task 13.

Decisioni dell'utente del 2026-12-07 (design `operator-access`, OA-D19–OA-D21), che prevalgono sul design dove differiscono: un solo OpenBao per le prove, installato dal bootstrap del Task 10 e condiviso con il pezzo del control plane (questo pezzo aspetta il Task 10 e non installa un OpenBao proprio); il Job di accesso al database condiviso gira in un namespace runner per tenant; `up.sh` può fermare e riavviare il profilo `cad` per i flag di audit e può scrivere il file della policy sotto `~/.minikube/files` nella home dell'utente, rimuovendolo a fine prova.

Decisioni dell'utente del 2026-12-10 (design `operator-access`, OA-D26–OA-D28), dopo che la prima costruzione del pezzo si è fermata il 2026-12-09 prima della prima asserzione (`reference/operator-access/RESULTS.md`): il bootstrap del Task 10 revoca il root token di OpenBao e non lasciava al pezzo alcun percorso amministrativo, e il riavvio del profilo `cad` per i flag di audit avrebbe riportato sigillato l'OpenBao condiviso. Prevalgono su quanto sopra dove differiscono: resta un solo OpenBao e il bootstrap, prima di revocare il root token, crea per questo pezzo una policy e un ruolo limitati al prefisso `oa-` e il dispositivo di audit su file; i flag di audit dell'API server si mettono alla creazione del profilo `cad`, con un solo helper usato da `reference/testbed/smoke.sh`, `reference/isolation/up.sh` e `reference/gitops/bootstrap/up.sh`; nessuno script ferma e riavvia un profilo con dei workload (cade quella parte di OA-D21); il cluster si ricrea una volta. Altri file toccati, oltre a quelli elencati sopra: `reference/testbed/` (helper e policy di audit), `reference/isolation/up.sh`, `reference/gitops/bootstrap/` (`up.sh`, `check.sh`, valori di OpenBao, `README.md`, `RESULTS.md`). `task ref:gitops-bootstrap` si riesegue sul bootstrap cambiato; `task ref:control-plane` al più tardi nel Task 14.

**Files (dal design `tenant-releases`):**
- Create: `reference/tenant-releases/` (`up.sh`, `check.sh`, `down.sh`, manifest, chart dei tenant della prova, repository dei rilasci, `README.md`, `RESULTS.md`)
- Modify: `Taskfile.yml` (`ref:tenant-releases`, primo comando `task: machine:status`, inserito in `e2e` subito dopo `ref:control-plane`)

**Interfaces:**
- Consumes: `task machine:status`; profilo minikube `cad`; l'Argo CD installato dal bootstrap del Task 10 (`reference/gitops/bootstrap/`), alla versione lì fissata, con i controller ApplicationSet e notifications. Non usa i namespace `tenant-a` e `tenant-b` di `reference/isolation/`, né i tenant, i namespace, l'AppProject o il repository del `control-plane`, né quelli di `operator-access`.
- Produces: `task ref:tenant-releases`, exit 0 solo se il preflight e le asserzioni E1–E5 passano e l'osservazione E6 è registrata; i tenant `tr-int`, `tr-early`, `tr-std-a`, `tr-std-b`, `tr-prem` nei namespace `tenant-<id>` e il namespace `tenant-releases`, con AppProject, ApplicationSet e repository propri, rimossi a fine prova; le impostazioni condivise di Argo CD toccate dalla prova (voci di notifica `tr-`, progressive syncs per E6) ripristinate; `RESULTS.md` con versioni, esiti, tempi e memoria misurata. Argo CD resta installato.

Decisione dell'utente del 2026-12-05 (design `tenant-releases`, TR-D7): la prova locale si costruisce, dopo che Argo CD è in piedi (Task 10).

- [x] **Step 1:** `topic-build` di `operator-access` (`impl-builder` attivo). Le asserzioni di `check.sh` sono quelle del design, sezione "Planned runnable piece" di `.work/operator-access/design.md`: preflight, E1–E10 e l'osservazione E12. Ogni rifiuto ha il suo controllo positivo. Ogni workload installato dal pezzo dichiara richieste e limiti di CPU e memoria, con una replica; un Pod `Pending` per risorse insufficienti o un container `OOMKilled` ferma la prova come errore di setup, mai come asserzione saltata o superata. Il design prevale su questo piano dove differiscono.
- [x] **Step 2:** con `cad` attiva, `task ref:operator-access` → exit 0; `RESULTS.md` con data e output. Con `cad` spenta, il capitolo dice "non provato dal vivo" e il task resta non eseguito. La condizione C1 del design (token emesso da OpenBao accettato da AKS e da GKE) non è provabile in locale: resta "non provato dal vivo" in ogni caso.
- [x] **Step 3:** `topic-build` di `tenant-releases` (`impl-builder` attivo), dopo i Task 10 e 11 e dopo gli Step 1–2 di questo task. Le asserzioni di `check.sh` sono quelle del design, sezione "Planned runnable piece" di `.work/tenant-releases/design.md`: preflight, E1–E5 e l'osservazione E6. Ogni rifiuto ha il suo controllo positivo. Ogni workload installato dal pezzo dichiara richieste e limiti di CPU e memoria, con una replica; un Pod `Pending` per risorse insufficienti o un container `OOMKilled` ferma la prova come errore di setup, mai come asserzione saltata o superata. Se Argo CD non è installato, o non è alla versione fissata dal bootstrap del Task 10, la prova si ferma come errore di setup. Il design prevale su questo piano dove differiscono.
- [x] **Step 4:** con `cad` attiva, `task ref:tenant-releases` → exit 0; `RESULTS.md` con data e output. Con `cad` spenta, il capitolo dice "non provato dal vivo" e il task resta non eseguito. Lo strumento di promozione, le attese, lo slot, il gate, i limiti sulle finestre saltate, l'approvazione, le patch e i cluster dedicati non sono provati da questa prova: restano "non provati dal vivo" in ogni caso.
- [ ] **Step 5:** per ciascuno dei due, Step 2–3 del Task 4. Commit di `operator-access` — `docs(multi-tenant): add operator-access chapter, ADR 0008 and access proof`; di `tenant-releases` — `docs(multi-tenant): add tenant-releases chapter, ADR 0009 and release proof`.

### Task 13: Costruire `identity-routing` con il rifiuto cross-tenant

Emendato il 2026-12-21 secondo il design di `identity-routing` (revisione 4.1, sezione "Amendments to the plan's Task 13", punti 1–11). Il design prevale su questo piano dove differiscono.

**Files (dal design):**
- Create: `reference/identity/` (`up.sh`, `check.sh`, manifest e configurazioni, `README.md`, `RESULTS.md`):
  - Keycloak 26.8.2 nel cluster con il realm `cad` (utenti `alice`, `bob`, `carol` con l'attributo `tenant`, un client macchina `acme-batch` con il claim fissato) e un secondo realm `other`, usato solo come emittente non fidato;
  - le CRD di Gateway API v1.6.3 (canale Standard) e Traefik Proxy v3.7.19 dal chart Helm upstream 42.4.1, installati e fissati dal pezzo perché minikube non include Traefik; un Gateway con un listener wildcard; per ogni tenant un `HTTPRoute` e due oggetti `Middleware` (`ForwardAuth`, `RateLimit`);
  - un'immagine Node/TypeScript (`jose`) in tre modalità, `service`, `validator` ed `echo`, con test unitari offline (`node --test`); il validatore è un esempio, non il validatore della piattaforma.
- Modify: `Taskfile.yml` (`ref:identity`, primo comando `task: machine:status`, ultimo in `e2e`)

**Interfaces:**
- Consumes: `task machine:status`; profilo minikube `cad`.
- Produces: `task ref:identity`; `check.sh` esce con 0, 1 o 2 (tutte le asserzioni passano, un'asserzione fallita, un errore di setup). Il pezzo crea ed elimina solo namespace con l'etichetta `cad.local/piece=identity`.

Decisioni dell'utente (design `identity-routing`): IR-D1 del 2026-11-21 (confine al gateway e in ogni servizio; Traefik Proxy con un validatore; Envoy Gateway come alternativa documentata); IR-D1b–IR-D17 del 2026-12-05 e IR-D5, IR-D19, IR-D20b, IR-D21, IR-D22 del 2026-12-07, accettate in blocco. Accettate anche Q18 (IR-D18: il validatore fermo è la 26ª asserzione, A17) e Q20 (a) (IR-D20: la policy di ammissione Kyverno sul filtro `ForwardAuth`), registrate nel design il 2026-12-05; questo piano le dava per errore senza risposta fino al 2026-12-22. La policy di IR-D20 è descritta nel capitolo e non è nel pezzo eseguibile.

Namespace condivisi con un altro pezzo (IR-D9): `tenant-acme` e `tenant-globex` sono creati anche da `ref:control-plane` (Task 11). Il preflight di `ref:identity` si ferma come errore di setup se esiste un namespace con quel nome senza l'etichetta `cad.local/piece=identity`.

Risorse: il pezzo aggiunge Traefik, il validatore, Keycloak e il suo database a un nodo da 6 GiB; il builder misura su `cad` e, se non ci stanno, si ferma e lo riferisce.

Fuori da questo pezzo, più avanti: il chart per tenant `reference/charts/tenant/` (Task 10) riceve l'`HTTPRoute`, i due `Middleware` e le due regole NetworkPolicy di D12 (ingresso dai Pod di Traefik, uscita verso Keycloak).

- [x] **Step 1:** `topic-build` (`impl-builder` attivo). Le quattro asserzioni previste restano come A1, A2, A3 e A4, con lo stesso significato: un token del tenant `acme` su `acme.cad.local` → `200`; lo stesso token su `globex.cad.local` → `403`; senza token → `401`; un token con claim `tenant` mancante → `403`. Il `403` e il `401` vengono dal validatore dietro Traefik, e il servizio dà le stesse risposte se chiamato direttamente (A8). Le asserzioni sono 25 (A0, A0b, A1, A1b, A1c, A2, A2b, A2c, A3, A4c, A4d, A4–A9, A12, A13c, A13–A16, A10, A11), con quattro osservazioni registrate (OB1–OB4), dieci controlli di preflight e tre attese limitate (IR-D8). Se l'utente accetta Q18 diventano 26, con A17 per il validatore fermo.
- [x] **Step 2:** con `cad` attiva, `task ref:identity` → exit 0; `RESULTS.md` con le versioni installate, l'esito osservato delle tre previsioni, le quattro osservazioni e l'elenco "Not exercised live". **Step 3:** come Task 4.

Esito del 2026-12-21 (run `wf_75c11419-a45`): la prova è passata con gli id `idr-acme` e `idr-globex` (exit 0, 26 asserzioni), perché con `acme` e `globex` il pezzo si ferma alla sua guardia (exit 2) accanto a `ref:control-plane`; nessuna esecuzione con `acme` e `globex` esiste. Il builder ha incluso A17 (il validatore fermo), accettata con IR-D18. `task e2e` passa i due id a `ref:identity`.

### Task 14: Chiusura della fase

Emendato il 2026-12-07 secondo i design di `operator-access` (revisione 4.1) e `tenant-releases` (revisione 4): PA3, TRA3.

- [x] **Step 1:** con `cad` attiva, `task e2e` → exit 0 (guardia, `ref:isolation`, `ref:tenant-data`, `ref:control-plane`, `ref:tenant-releases`, `ref:identity`, `ref:operator-access`); output in `reference/RESULTS-phase-1.md`.
- [x] **Step 2:** `task verify` → exit 0; CI della PR verde. (2026-12-23: PR #4, commit `2849f21`, job `gates` verde in 3m47s.)
- [ ] **Step 3: Controllo a mano** con `task site:dev`: i sette capitoli in EN e IT, diagrammi leggibili in tema chiaro e scuro, ADR raggiungibili.
- [x] **Step 4: Correzioni alla catena** emerse in fase (primo uso reale di `impl-builder` e della skill `reference-impl`): correggere skill o agente responsabile, elencarle nel commit.
- [ ] **Step 5:** `task testbed:down`; dire all'utente che può tornare alla sua macchina. Chiedere conferma per push e PR.
