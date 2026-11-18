# Fase 1 — Multi-tenant agnostico: piano di implementazione

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Pubblicare i capitoli e gli ADR del tema A (multi-tenant agnostico) e provare in locale, su minikube nella macchina `cad`, Argo CD, il servizio `tenant-manager`, due tenant creati via API (uno condiviso, uno dedicato) e l'isolamento fra tenant.

**Architecture:** I capitoli passano per la catena collaudata in fase 0: `topic-design` → cancello umano → `topic-build`, un tema per volta per la costruzione, i design anche in parallelo. I pezzi eseguibili stanno in `reference/` con un task `ref:<pezzo>` ciascuno; `task e2e` li esegue tutti e parte sempre da `task machine:status`. Il control plane è troppo grande per un solo `impl-builder`: dopo l'approvazione del suo design viene costruito con task TDD propri (Task 8–11), e `topic-build` lo trova già fatto.

**Tech Stack:** catena di fase 0 (Docusaurus 3.10.2, `tools/*.mjs`, workflow in `.claude/workflows/`) · minikube profilo `cad` (driver podman, containerd, CNI Calico) · Argo CD con ApplicationSet · .NET SDK 11.0.100 (`net11.0`, l'unico runtime installato) · PostgreSQL 17 · SQL Server 2022 (Rosetta) · MongoDB 8 · Helm · Kyverno.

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
- Il repository è pubblico: nessun segreto, password o dato reale nei file, nei log dei workflow o nelle descrizioni delle PR. Le password dei database di prova si generano a ogni esecuzione e non si scrivono su disco.

## Review Focus

1. **NetworkPolicy che il CNI non applica.** Su un CNI che ignora le policy, una prova "traffico negato" passa per il motivo sbagliato. Atteso: la prova ha sempre il controllo positivo (stesso namespace raggiungibile) e il negativo (altro namespace bloccato, curl esce 28), sul profilo `cad` con Calico. (Task 5)
2. **Contesto tenant che passa da una richiesta all'altra sul pool di connessioni.** Un `SET app.tenant_id` di sessione resta sulla connessione riusata e la richiesta successiva legge i dati di un altro tenant. Atteso: il contesto vale solo per la transazione (`SET LOCAL` / `set_config(..., true)`), e un test riusa la stessa connessione per due tenant. (Task 6)
3. **Identificatore di tenant non valido per Kubernetes o per SQL.** `Acme`, `a_b`, 64 caratteri, `x;drop table t`. Atteso: `400` dall'API, nessun commit, nessun namespace. (Task 8)
4. **Onboarding ripetuto o concorrente dello stesso tenant.** Due `POST /tenants` uguali, anche in parallelo. Atteso: uno `202`, l'altro `409`, un solo commit nel repo GitOps; il Job di provisioning rieseguito non cambia nulla. (Task 8, Task 10)
5. **Offboarding che lascia dati.** Dopo `DELETE /tenants/{id}` restano lo schema o il database, o il namespace. Atteso: nessuno dei due resta; un nuovo onboarding con lo stesso id parte vuoto. (Task 10, Task 11)

---

## Mappa dei contenuti (spec, sezione A → temi)

| Tema (`01-multi-tenant/<t>`) | Voci della spec coperte | Pezzo eseguibile |
|---|---|---|
| `agnostic-vs-native` | regola "agnostico vs servizio nativo" con matrice a punteggio; mappa capacità Azure ↔ GCP ↔ on-prem; substrato comune; DB gestito vs CloudNativePG, Dapr, Crossplane | nessuno |
| `tenancy-models` | silo / pool / bridge sui casi dell'utente; isolamento namespace / vCluster / cluster dedicato, Capsule; vicini rumorosi: quote, limiti, rate limiting, Kyverno, NetworkPolicy | `reference/isolation/` (Task 5) |
| `tenant-data` | database / schema / riga con RLS (PostgreSQL, SQL Server); MongoDB senza RLS; chiavi per tenant; isolamento oltre il database (storage, cache, ricerca, job ed eventi, pool di connessioni) | `reference/tenant-data/` (Task 6) |
| `control-plane` | registro tenant, onboarding/offboarding automatici, cancellazione dati, passaggio di tier con fermo misurato | `reference/control-plane/` + `reference/gitops/` (Task 8–11) |
| `identity-routing` | OIDC con claim tenant (Entra ID / Keycloak), Gateway API, sottodominio o header | `reference/identity/` (Task 13), deciso dal design |
| `operator-access` | break-glass, accesso just-in-time, audit per tenant | nessuno, salvo diversa decisione del design |
| `tenant-releases` | deployment stamp / celle, anelli di rilascio per tenant, tenant dedicati su versioni diverse, finestre di manutenzione | nessuno |

Il playbook di migrazione tra provider resta alla fase 5, come da spec. Ogni design può cambiare il pezzo eseguibile proposto qui; se lo toglie o lo sposta, il task corrispondente di questo piano si aggiorna prima di eseguirlo.

---

### Task 1: Banco di prova su `cad` (chiude il Task 10b della fase 0)

**Files:**
- Modify: `reference/testbed/RESULTS.md`, `CLAUDE.md` (regola 2), `docs/superpowers/specs/2026-11-10-cloud-architect-devops-design.md` (decisioni dell'utente, prerequisiti), `docs/superpowers/plans/2026-11-10-phase-0-foundations.md` (spunte del 10b)

**Interfaces:**
- Produces: `task machine:status` esce con 0 quando `cad` è la macchina attiva; i task `testbed:*`, `ref:*` ed `e2e` sono eseguibili dagli agenti solo in quel caso.

- [ ] **Step 1: Cancello umano** — chiedere all'utente di fermare `podman-machine-default` e avviare `cad` (si fermano il suo `minikube` e i suoi container). Non procedere senza il suo via. Poi `task machine:status` → exit 0.
- [ ] **Step 2: Eseguire** — `task testbed:smoke`. Atteso: exit 0, sette asserzioni PASS, compresa SQL Server (6) e la memoria con tutto acceso (7).
- [ ] **Step 3: Registrare** — `RESULTS.md`: nuova esecuzione con data, macchina, esito delle 7 asserzioni, memoria misurata. `CLAUDE.md`, regola 2: togliere le due frasi "The machine `cad` and the `machine:status` task are not available yet" e "The existing `testbed:*` tasks still target the user's default Podman machine…". Spec: riga "Macchina Podman dedicata" fra le decisioni dell'utente; tolti i rischi chiusi dai prerequisiti. Phase-0 plan: spuntare 10b step 3–6.
- [ ] **Step 4: Smontare** — `task testbed:down`; dire all'utente che può tornare alla sua macchina.
- [ ] **Step 5: `task verify`** → exit 0. **Commit** — `test: run test bed in dedicated podman machine cad`.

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

- [ ] **Step 1:** `topic-build` con `scriptPath`, `{ topic: "01-multi-tenant/agnostic-vs-native", title: "…" }`. Atteso: `verify: "pass"`, `openFindings` vuoto o solo `minor`.
- [ ] **Step 2: Controlli del coordinatore** — modelli effettivi degli agenti nel journal; `followUps` portati all'utente; nessuna frase nello Stato di verifica che diventi falsa dopo la traduzione; `task verify` eseguito di persona → exit 0.
- [ ] **Step 3: Commit** — `docs(multi-tenant): add agnostic-vs-native chapter and ADR 0003`.

Gli stessi Step 2 e 3 valgono per ogni `topic-build` di questo piano (Task 5, 6, 11, 13, 14).

### Task 5: Costruire `tenancy-models` con la prova di isolamento

**Files (dal design; qui l'ipotesi):**
- Create: `reference/isolation/` (manifest per due tenant in namespace distinti: NetworkPolicy default-deny, ResourceQuota, LimitRange; una policy Kyverno che rifiuta un Pod senza limiti), `reference/isolation/check.sh`, `reference/isolation/RESULTS.md`
- Modify: `Taskfile.yml` (`ref:isolation`, aggiunto a `e2e`)

**Interfaces:**
- Consumes: `task machine:status`, profilo minikube `cad` con Calico (come `testbed:smoke`).
- Produces: `task ref:isolation`, exit 0 solo se tutte le asserzioni passano; namespace `tenant-<id>` con etichetta `tenant.cad/id=<id>` (convenzione riusata dai Task 10–11).

- [ ] **Step 1:** `topic-build` (`impl-builder` attivo). Le asserzioni di `check.sh` sono quelle approvate dall'utente il 2026-11-18 nel design, sezione "Planned runnable piece" di `.work/tenancy-models/design.md`: preflight P1–P6, attese W1 e W2, namespace `isolation-control`, asserzioni A0–A6 (A0, A1/A1b, A2/A2b, A3a, A3, A3b, A4, A5, A6a, A6b, A6), quota 500m CPU / 512Mi / `pods: 8`, LimitRange con il solo `defaultRequest`, etichetta `tenant.cad/tier`. Il design prevale su questo piano dove differiscono. Le cinque asserzioni originali del piano sono incluse (A1, A2, A3, A4, A5).
- [ ] **Step 2:** con `cad` attiva, `task ref:isolation` → exit 0; `RESULTS.md` con data e output. Con `cad` spenta, il capitolo dice "non provato dal vivo" e il task resta non eseguito.
- [ ] **Step 3:** Step 2–3 del Task 4. Commit — `docs(multi-tenant): add tenancy-models chapter, ADR 0004 and isolation proof`.

### Task 6: Costruire `tenant-data` con la prova sui database

**Files (dal design; qui l'ipotesi):**
- Create: `reference/tenant-data/postgres/` (un database per tenant con `CONNECT` revocato a `PUBLIC`; per l'eccezione, tabelle con RLS e ruolo applicativo senza `BYPASSRLS`), `reference/tenant-data/sqlserver/` (un database per tenant; per l'eccezione, security policy con predicato filtro e blocchi `AFTER INSERT` / `AFTER UPDATE`, `DENY UPDATE` sulla colonna del tenant), `reference/tenant-data/mongo/` (un database per tenant), un container PgBouncer in modalità transazione, `reference/tenant-data/check.sh`, `RESULTS.md`
- Decisioni dell'utente del 2026-11-18 (design `tenant-data`, TD-D1–TD-D10): tier standard e unità interne = un database per tenant su server condiviso; premium = istanza propria; row-level security solo come eccezione dichiarata; PostgreSQL del tier standard su cloud = CloudNativePG.
- Modify: `Taskfile.yml` (`ref:tenant-data`, in `e2e`)

**Interfaces:**
- Consumes: i container del banco di prova (`postgres:17`, `mongo:8`, SQL Server 2022) nella connessione `cad`.
- Produces: `task ref:tenant-data`; convenzione del contesto tenant: in PostgreSQL `set_config('app.tenant_id', <id>, true)` dentro la transazione; in SQL Server `sp_set_session_context @key=N'tenant_id', @value=<id>, @read_only=1`.

- [ ] **Step 1:** `topic-build`. Le asserzioni di `check.sh` sono quelle approvate nel design, sezione "Planned runnable piece" di `.work/tenant-data/design.md`: P1–P15 (PostgreSQL, database per tenant e RLS), Q1–Q10 (SQL Server), M1–M4 (MongoDB), B1–B2 (PgBouncer), più il preflight che ferma la prova come errore di setup. Ogni rifiuto ha il suo controllo positivo e il codice d'errore atteso. Le cinque asserzioni originali del piano restano come prova dell'eccezione RLS (Review Focus 2 = P10, con il controllo negativo P11). Se SQL Server non parte su `cad`, la prova va avanti con PostgreSQL e MongoDB e SQL Server è "non provato dal vivo" (TD-D6). Il design prevale su questo piano dove differiscono.
- [ ] **Step 2:** `task ref:tenant-data` → exit 0 con `cad` attiva; `RESULTS.md`.
- [ ] **Step 3:** Step 2–3 del Task 4. Commit — `docs(multi-tenant): add tenant-data chapter, ADR 0005 and data isolation proof`.

### Task 7: Design del secondo lotto (in parallelo)

- [ ] **Step 1:** tre `topic-design` come nel Task 3: `01-multi-tenant/control-plane` ("Tenant control plane"), `01-multi-tenant/identity-routing` ("Tenant identity and routing"), `01-multi-tenant/operator-access` ("Operator access to tenant data"); poi, appena uno finisce, `01-multi-tenant/tenant-releases` ("Tenant release rings and versions") per restare sotto i 10 agenti per workflow. Il brief di `control-plane` riporta l'ipotesi della spec (scelta 10: servizio `tenant-manager` .NET + PostgreSQL che scrive lo stato desiderato nel repo GitOps, Argo CD ApplicationSet, Job di provisioning idempotente; alternative: operator con CRD `Tenant`, Crossplane) e chiede che l'ADR la confermi o la sostituisca.
- [ ] **Step 2–4:** come Task 3 (numeri ADR in ordine, al massimo due giri di revisione, cancello umano).
- [ ] **Step 5: Se l'ADR del control plane non sceglie `tenant-manager`**, fermarsi e riscrivere i Task 8–11 su ciò che ha scelto prima di eseguirli.

### Task 8: `tenant-manager` — API e registro

**Files:**
- Create: `reference/control-plane/tenant-manager/` (`TenantManager.sln`, `src/TenantManager.Api/`, `tests/TenantManager.Tests/`), `reference/control-plane/README.md`
- Modify: `Taskfile.yml` (`services:test` = `dotnet test reference/control-plane/tenant-manager`, aggiunto a `verify`), `.github/workflows/verify.yml` (passo `actions/setup-dotnet` fissato per SHA, `dotnet-version: 11.0.100`, poi `task services:test`)

**Interfaces (ipotesi della spec, valida se l'ADR la conferma):**
- `POST /tenants` body `{ "id": string, "displayName": string, "tier": "shared" | "dedicated" }` → `202` `{ id, tier, state: "provisioning" }`; `400` se `id` non rispetta `^[a-z][a-z0-9-]{1,28}[a-z0-9]$` o `tier` non è ammesso; `409` se `id` esiste.
- `GET /tenants/{id}` → `200` `{ id, displayName, tier, state }` con `state` ∈ `provisioning | ready | failed | deleting`; `404`.
- `GET /tenants` → `200` lista ordinata per `id`.
- `PUT /tenants/{id}/tier` body `{ "tier": … }` → `202`; `409` se lo stato non è `ready`.
- `DELETE /tenants/{id}` → `202`, stato `deleting`.
- Registro in PostgreSQL, tabella `tenants(id text primary key, display_name text not null, tier text not null, state text not null, updated_at timestamptz not null)`; l'unicità di `id` la garantisce il vincolo, non un controllo prima dell'insert.
- Interfaccia `IGitOpsWriter` con `Task<string> WriteTenantAsync(TenantSpec spec, CancellationToken ct)` e `Task<string> RemoveTenantAsync(string id, CancellationToken ct)`, che restituiscono lo SHA del commit (implementata nel Task 9).

- [ ] **Step 1: Test che falliscono** (xUnit, `WebApplicationFactory`, registro e `IGitOpsWriter` finti):
  - `Post_ValidTenant_Returns202AndProvisioning`
  - `Post_InvalidId_Returns400` con `[Theory]` su `Acme`, `a_b`, `ab`, 31 caratteri, `x;drop table t`, `-ab` (Review Focus 3)
  - `Post_UnknownTier_Returns400`
  - `Post_DuplicateId_Returns409_AndWritesOneCommit`
  - `Post_SameIdInParallel_OneAcceptedOneConflict` (due richieste concorrenti; il finto `IGitOpsWriter` registra un solo commit) (Review Focus 4)
  - `Get_Unknown_Returns404`
  - `PutTier_WhenNotReady_Returns409`
  - `Delete_SetsStateDeleting_AndRemovesFromGitOps`
- [ ] **Step 2:** `task services:test` → FAIL (progetto vuoto).
- [ ] **Step 3: Implementare** l'API minimale ASP.NET Core, `net11.0`, accesso a PostgreSQL con Npgsql; il `409` viene dalla violazione del vincolo (`23505`), non da una lettura preventiva.
- [ ] **Step 4:** `task services:test` → PASS; `task verify` → exit 0.
- [ ] **Step 5: Commit** — `feat(control-plane): add tenant-manager API and registry`.

### Task 9: Scrittura nel repo GitOps

**Files:**
- Create: `reference/gitops/tenants/README.md`, `reference/control-plane/tenant-manager/src/TenantManager.Api/GitOps/GitCliWriter.cs`, test in `tests/TenantManager.Tests/GitOps/`

**Interfaces:**
- Consumes: `IGitOpsWriter` (Task 8).
- Produces: nel repo GitOps, un file per tenant `tenants/<id>.yaml` con `id`, `tier` e nient'altro; commit con messaggio `tenant(<id>): onboard|change tier to <tier>|offboard` e autore `tenant-manager <tenant-manager@cad.local>`.

- [ ] **Step 1: Test che falliscono** (repo git temporaneo, `git init --bare` + clone):
  - `Write_CreatesFileAndOneCommit`
  - `Write_SameSpecTwice_SecondIsNoOp` (nessun commit vuoto)
  - `Remove_DeletesFileWithOffboardMessage`
  - `Write_PushRejected_RebasesAndRetriesOnce` (un commit concorrente sul remoto)
- [ ] **Step 2:** FAIL. **Step 3:** `GitCliWriter` con `git` lanciato via `ProcessStartInfo` con `ArgumentList` (mai una stringa a una shell). **Step 4:** PASS. **Step 5: Commit** — `feat(control-plane): write tenant state to the gitops repository`.

### Task 10: Argo CD, ApplicationSet e provisioning su minikube

**Files:**
- Create: `reference/gitops/bootstrap/` (installazione Argo CD fissata a una versione, server git nel cluster, l'operatore CloudNativePG con un cluster PostgreSQL condiviso nel namespace `data` per il registro e per i database dei tenant `shared`), `reference/charts/tenant-manager/` (il servizio nel namespace `control-plane`, immagine costruita con `minikube -p cad image build`, raggiunto dai test con `kubectl --context cad port-forward`; il suo remoto git è il server nel cluster), `reference/gitops/applicationset.yaml` (generatore git sui file `tenants/*.yaml`), `reference/charts/tenant/` (chart per tenant: namespace `tenant-<id>` con le risorse di isolamento del Task 5; per `dedicated` anche il proprio database), `reference/control-plane/provisioning/` (Job idempotente: crea schema o database del tenant; in offboarding li rimuove)
- Modify: `Taskfile.yml` (`charts:check` = `helm lint` + `helm template` + `kubeconform` sul chart, aggiunto a `verify` e alla CI)

**Interfaces:**
- Consumes: convenzioni di namespace ed etichette del Task 5; file `tenants/<id>.yaml` del Task 9; contesto dati del Task 6.
- Produces: per ogni file tenant, un'Application Argo CD `tenant-<id>`; `shared` → database e ruolo `tenant_<id>` (trattini → underscore) sul cluster CloudNativePG condiviso, con `CONNECT` revocato a `PUBLIC`; `dedicated` → un cluster CloudNativePG proprio nel namespace `tenant-<id>` (in locale; su cloud il premium usa un'istanza gestita, non provata dal vivo). Il LimitRange del chart imposta solo `defaultRequest` (design `tenancy-models`). Ogni tenant dedicato aggiunge memoria su `cad`: il margine non è misurato, il Task 1 lo misura. I container del banco di prova restano per il Task 6; il control plane usa solo il PostgreSQL nel cluster.

- [ ] **Step 1: Test statici** — `task charts:check` con due valori di esempio (`shared`, `dedicated`) → oggi FAIL (chart assente).
- [ ] **Step 2: Chart e manifest** finché `task charts:check` passa.
- [ ] **Step 3: Test del Job** (`reference/control-plane/provisioning/`, stesso linguaggio del servizio, test contro il PostgreSQL del banco di prova): `Provision_Twice_SecondIsNoOp`, `Deprovision_RemovesDatabaseAndRole`, `Provision_AfterDeprovision_StartsEmpty` (Review Focus 5, 4).
- [ ] **Step 4:** con `cad` attiva, Argo CD installato dal bootstrap risulta `Healthy`. **Commit** — `feat(gitops): add argo cd bootstrap, tenant applicationset and provisioning job`.

### Task 11: Costruire `control-plane` e la prova end-to-end

**Files:**
- Create: `reference/control-plane/check.sh`, `reference/control-plane/RESULTS.md`
- Modify: `Taskfile.yml` (`ref:control-plane`, in `e2e`)

- [ ] **Step 1: `topic-build`** del tema; `impl-builder` trova il pezzo già costruito e aggiunge solo `check.sh`, il task e `RESULTS.md`. Asserzioni di `check.sh`:
  1. `POST /tenants` `{ id: "acme", tier: "shared" }` e `{ id: "globex", tier: "dedicated" }` → `202`;
  2. entro 5 minuti entrambi `state: ready`, senza interventi manuali; nel repo GitOps due commit `tenant(acme): onboard`, `tenant(globex): onboard`;
  3. `acme` ha il database `tenant_acme` sul cluster CloudNativePG condiviso e il suo ruolo non apre altri database; `globex` ha un cluster CloudNativePG proprio nel namespace `tenant-globex`;
  4. un Pod di `tenant-acme` non raggiunge un Service di `tenant-globex` (curl 28);
  5. `PUT /tenants/acme/tier` a `dedicated` → `ready`: il database `tenant_acme` passa dal cluster condiviso a un cluster proprio con i dati intatti; il tempo di fermo misurato è scritto in `RESULTS.md` (dichiarato, non promesso a zero);
  6. `DELETE /tenants/globex` → namespace e database rimossi; un nuovo onboarding di `globex` parte vuoto.
- [ ] **Step 2:** `task ref:control-plane` → exit 0. **Step 3:** Step 2–3 del Task 4. Commit — `docs(multi-tenant): add control-plane chapter and ADR`.

### Task 12: Costruire `operator-access` e `tenant-releases`

- [ ] **Step 1:** `topic-build` per ciascuno, uno dopo l'altro (pezzo eseguibile `none` salvo diversa decisione del design). **Step 2–3:** come Task 4.

### Task 13: Costruire `identity-routing` con il rifiuto cross-tenant

**Files (dal design; qui l'ipotesi):** `reference/identity/` (Keycloak nel cluster con un realm e due client di tenant; Gateway API con instradamento per sottodominio; un servizio minimo che legge il claim `tenant`), `check.sh`, `RESULTS.md`; `Taskfile.yml` (`ref:identity`, in `e2e`).

- [ ] **Step 1:** `topic-build`. Asserzioni: un token del tenant `acme` su `acme.cad.local` → `200`; lo stesso token su `globex.cad.local` → `403`; senza token → `401`; un token con claim `tenant` mancante → `403`.
- [ ] **Step 2:** `task ref:identity` → exit 0. **Step 3:** come Task 4.

### Task 14: Chiusura della fase

- [ ] **Step 1:** con `cad` attiva, `task e2e` → exit 0 (guardia, `ref:isolation`, `ref:tenant-data`, `ref:control-plane`, `ref:identity`); output in `reference/RESULTS-phase-1.md`.
- [ ] **Step 2:** `task verify` → exit 0; CI della PR verde.
- [ ] **Step 3: Controllo a mano** con `task site:dev`: i sette capitoli in EN e IT, diagrammi leggibili in tema chiaro e scuro, ADR raggiungibili.
- [ ] **Step 4: Correzioni alla catena** emerse in fase (primo uso reale di `impl-builder` e della skill `reference-impl`): correggere skill o agente responsabile, elencarle nel commit.
- [ ] **Step 5:** `task testbed:down`; dire all'utente che può tornare alla sua macchina. Chiedere conferma per push e PR.
