# Fase 2 — Delivery: piano di implementazione (BOZZA)

> Bozza scritta dal coordinatore il 2026-12-22, da approvare dall'utente. Fino all'approvazione valgono solo i Task 1 e 2 (ricerca e design): niente si costruisce.

**Obiettivo:** capitoli, ADR, diagrammi e pezzi eseguibili della sezione B della spec (`docs/superpowers/specs/2026-11-10-cloud-architect-devops-design.md`), più le voci della sezione G che la fase 2 consegna: firma, SBOM ed evidenze di audit nelle pipeline.

**Vincoli:** quelli della fase 1 (`2026-11-18-phase-1-multi-tenant.md`, "Global Constraints") restano tutti validi.

## Mappa dei contenuti (spec, sezione B → temi)

| Tema (`02-delivery/<t>`) | Voci della spec coperte | Pezzo eseguibile proposto |
|---|---|---|
| `branching` | trunk-based con feature branch brevi; feature flag (OpenFeature); build una volta e promozione dello stesso artefatto; SemVer e Conventional Commits; hotfix; policy di branch su Azure DevOps e GitHub; CODEOWNERS; ambienti effimeri per PR | da decidere nel design |
| `repo-strategy` | monorepo o multi-repo con umbrella; build incrementali per path, ownership, versioning, dipendenze condivise; repo applicativo separato dal repo GitOps | scheletro `reference/multirepo-sample/` |
| `packaging-gitops` | Helm o Kustomize; Argo CD, Flux o Rancher Fleet; push o pull; promozione tra ambienti via PR; hub-and-spoke; vincoli on-prem e air-gapped; Argo Rollouts; segreti (External Secrets, SOPS, Sealed Secrets) | chart e GitOps, da decidere nel design |
| `pipelines-supply-chain` | involucri sottili per Azure DevOps, GitHub Actions e Cloud Build sopra il Taskfile; firma, SBOM, policy di ammissione, scansione; approvazioni ed evidenze di audit | `reference/pipelines/`, GitHub Actions con `act`; per le altre due CI solo lint |

La divisione in quattro temi è una scelta del coordinatore: la spec non la fissa.

## Task

### Task 1: Design del primo lotto

- [x] **Step 1:** `topic-design` per `branching` (ADR 0010) e `repo-strategy` (ADR 0011).
- [x] **Step 2:** revisione e controllo avversario, al massimo due giri.
- [x] **Step 3: Cancello umano.** Nessun `topic-build` senza approvazione.

Esito del 2026-12-22: due giri fatti per tema. `branching`: nessun `blocker`, 5 `major` aperti. `repo-strategy`: nessun `blocker`, 10 `major` aperti, in aumento rispetto al giro prima. Le scelte dell'utente sono in `.work/<tema>/gate.md`; gli ADR 0010 e 0011 restano in `.work/_parked-adr/` finché non hanno la versione italiana.

Decisioni dell'utente del 2026-12-22: si rilascia il prodotto intero, quindi un monorepo per prodotto; i fix di produzione li verifica una persona su un elenco al taglio, nessuno script decide. Dopo queste due scelte i design sono arrivati alla revisione 5: il controllo della revisione 4 ha dato 0 `blocker` per entrambi, 3 `major` per `branching` e 2 per `repo-strategy`, tutti applicati nella 5, che non ha avuto un altro controllo indipendente. L'utente ha poi approvato i due design con tutti i consigli in blocco (id BR-D e RS-D nei `design.md`).

Passa a `packaging-gitops`: dove stanno i file di rilascio dei tenant (RS-D3). Alla costruzione di `branching`: una frase in ADR 0009 sulla candidata che riparte dal passo 1 (BR-D4).

### Task 2: Design del secondo lotto

- [x] `packaging-gitops` (ADR 0012): design approvato dall'utente il 2026-12-23, decisioni PG-D1–D12.
- [ ] `pipelines-supply-chain` (ADR 0013): `topic-design` avviato il 2026-12-23, stessi step.

Approvazione in anticipo, 2026-12-23: l'utente approva i design fino alla fase 5 "come li proponi, importante è che si basino su best practice e che siano sensati". Quindi niente cancello umano sul `design.md`, ma restano il controllo avversario e la sua revisione, e con un `blocker` aperto non si costruisce. Push e pull request le fa il coordinatore. Restano all'utente: merge su `main`, stato di ADR e capitoli, macchine Podman, risorse cloud.

### Task 3 e seguenti: costruzione

Da scrivere dopo i cancelli, un task per tema, sui design approvati.

### Task 4: `tenant-manager` e chart tenant sul nuovo layout

Le voci sono in `.work/packaging-gitops/design.md`, "Work on `tenant-manager` and the tenant chart". Da pianificare con le misure di `ref:gitops-promotion`, prima della fase 3.

Regola per ogni nuovo pezzo: controlli normali e casi lenti in task separati. La prova unica di `packaging-gitops` dura circa due ore e mezza.

## Prerequisito

Fase 1: `task e2e` verde il 2026-12-22, CI verde il 2026-12-23. Le prove `tenant-releases`, `operator-access`, `identity` e l'intero `task e2e` vanno rilanciate dopo le correzioni di sicurezza del 2026-12-23.
