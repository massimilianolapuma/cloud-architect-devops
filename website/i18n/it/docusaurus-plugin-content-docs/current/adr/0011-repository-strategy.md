---
doc_type: adr
title: Strategia dei repository, con un repository per prodotto e repository separati dove i lettori sono diversi
status: proposed
date: 2026-12-22
deciders: Massimiliano La Puma
source_sha256: d6f3d40ec7d464dd6044aaba7f8b35d5955375324c449c65103e5a32d8d36be7
---

# ADR 0011: Strategia dei repository, con un repository per prodotto e repository separati dove i lettori sono diversi

## Contesto e problema

Un prodotto della piattaforma è fatto di diversi servizi in .NET, Node/TypeScript e Python, con librerie condivise, codice di infrastruttura e lo stato desiderato dei suoi ambienti. Il codice è ospitato e costruito su GitHub, Azure DevOps e Google Cloud, per clienti in settori regolamentati. Il decisore ha fissato il trunk-based development con branch brevi, un repository applicativo sempre separato dal repository GitOps e, il 2026-12-22, l'intero prodotto come unità di rilascio, con un solo numero di versione, come nell'[ADR 0009](/adr/0009-tenant-release-rings-and-version-policy.md); l'[ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) tiene lo stato desiderato dei tenant in un repository che solo il control plane scrive. La domanda è in quanti repository si divida il resto, con quale regola, come il codice sia condiviso tra di essi e quale forma abbia il repository GitOps.

## Fattori decisionali

Il primo fattore è l'unità di rilascio: l'intero prodotto, con un solo numero di versione. Gli altri ricevono un punteggio come verifica. I loro pesi sono la proposta dell'autore, confermata dal decisore il 2026-12-22 nel blocco descritto in Ulteriori informazioni, e sommano a 100. I totali si leggono con la regola del pareggio dell'[ADR 0003](/adr/0003-agnostic-or-native-per-capability.md): una differenza di 15 punti o meno è un pareggio, risolto dal costo di uscita minore, poi dal maggior guadagno operativo, poi dal tema.

- Separazione degli accessi (25): chi può leggere e chi deve approvare quale codice.
- Modifica tra componenti, e un insieme noto (20): se un solo passo rivisto modifica diversi componenti, e se qualcosa dà un nome all'insieme di versioni che vanno insieme.
- Indipendenza di release e team (15).
- Costo del codice condiviso (15): che cosa serve per modificare una libreria e i suoi consumatori.
- Pipeline e gate da costruire e mantenere (15).
- Portabilità tra forge, servizi di CI e registry (10).

Un gate viene prima del punteggio: se alcune persone che lavorano al prodotto non possono leggere una parte del suo codice, quella parte va in un repository proprio.

L'audit non riceve un punteggio. Su GitHub Enterprise Server gli [eventi di clone, fetch e push](https://docs.github.com/en/enterprise-server@latest/admin/monitoring-activity-in-your-enterprise/reviewing-audit-logs-for-your-enterprise/audit-log-events-for-your-enterprise) nominano il repository e nessun percorso. Gli [eventi Git di Azure DevOps](https://learn.microsoft.com/azure/devops/organizations/audit/auditing-events?view=azure-devops) letti non includono clone, fetch o push ordinario, e nessuna pagina dice se questi siano registrati; gli eventi che includono, come il bypass di una policy, nominano il repository. Su Google Cloud, [Secure Source Manager](https://docs.cloud.google.com/secure-source-manager/docs/audit-logging) registra le operazioni su repository e pull request come eventi Data Access, la cui registrazione va controllata per progetto, e la sua pagina non elenca alcun metodo per un push; se i suoi eventi si possano filtrare per repository non è stato ricercato. Quindi, dove gli eventi nominano il repository, un repository per componente permette di filtrare il log per componente, un punto a favore dei molti repository che il punteggio non conta. Contarlo toglie 25 punti al monorepo e lascia un pareggio.

## Opzioni considerate

- Monorepo per prodotto
- Un repository per componente, con pacchetti versionati
- Un repository per componente, con un repository umbrella che contiene un manifest di versioni
- Ibrido: un repository di prodotto, almeno uno dei suoi componenti in un repository proprio, e un manifest di versioni

Un monorepo virtuale, una copia sincronizzata dei sorgenti di molti repository come [`dotnet/dotnet`](https://github.com/dotnet/dotnet), è stato trovato e non valutato: è un insieme di strumenti sopra la seconda opzione.

## Decisione

Opzione scelta: "Monorepo per prodotto", perché l'unità di rilascio è l'intero prodotto con un solo numero di versione, e in un repository solo un commit dà un nome all'insieme dei componenti che lo compongono. Il decisore l'ha scelta per questo motivo il 2026-12-22. Il motivo non è il punteggio; questo record resta proposed finché il decisore non lo accetta.

**Come si legge il punteggio.** Ogni opzione è valutata in un'unica configurazione, con tutto ciò che le serve: un prodotto, diversi team di una sola organizzazione, librerie interne usate solo da questo prodotto, tutti autorizzati a leggerne tutto il codice, clienti regolamentati, un piano del forge che include la responsabilità per percorso e, tra repository, un registry di pacchetti, un aggiornatore e un'automazione che mantiene uguali le impostazioni.

- I totali sono **355** per il monorepo, **320** per un repository per componente, e **310** sia per lo stesso con un umbrella sia per l'ibrido. Nessuna fonte descrive gli ultimi due come sono valutati; i loro totali sono deduzioni.
- **Il vantaggio di 35 punti non è robusto.** Se ogni repository mantiene le proprie impostazioni, i totali sono 355, 345, 335 e 320, e i primi due pareggiano. Se si conta l'audit per componente, sono 330, 320, 310 e 310, di nuovo un pareggio. Con entrambi, un repository per componente è primo, 345 contro 330, un pareggio. I totali lasciano fuori un punto contro il monorepo: una versione precedente contava il gate sui componenti toccati come qualcosa da rifare su ogni forge, il che mette il monorepo 10 punti più in basso, a 345. Non contarlo poggia su un'inferenza. Se lo si conta, un repository per componente è in testa di 25 in quest'ultima lettura, fuori dalla fascia di pareggio: il punteggio allora lo favorisce, e la scelta poggia solo sull'unità di rilascio. La parte del vantaggio oltre la fascia di pareggio poggia su deduzioni: che le impostazioni vadano allineate, che un commit dia un nome all'insieme e che il gate non vada rifatto per ogni forge.
- **In un pareggio la regola arriva al tema.** Nessuna fonte dà una cifra per il costo di uscita, e nessun riscontro pesa le pipeline più semplici (un repository per componente) contro il codice condiviso più economico (il monorepo). A decidere è l'unità di rilascio.
- **Pesi.** Dei 30 modi di spostare 10 punti tra due criteri, il monorepo è primo in 24 e un repository per componente in 6, tutti pareggi. Se si conta il gate, è primo in 8, e in due di essi, dove i punti vanno alla separazione degli accessi, di 25, fuori dalla fascia di pareggio.
- **Due fonti che prendono posizione pendono dall'altra parte.** La guida di Microsoft per .NET dice che un repository unico [nella maggior parte dei casi non vale il suo sovraccarico](https://learn.microsoft.com/dotnet/architecture/cloud-native/devops), e gli ingegneri di Google non pensano che il monorepo sia [la risposta perfetta per tutti](https://abseil.io/resources/swe-book/html/ch16.html). La decisione se ne discosta per via della release numerata.

**Che cosa cambierebbe la scelta:**

- *Rilasciare singoli componenti.* Un repository per componente, senza umbrella, è allora il modello naturale. Richiede di riscrivere l'ADR 0009, i cui release, train, limiti sullo scarto di versione e sulle release in volo, e il file di release, presuppongono tutti un solo prodotto numerato.
- *Una parte del codice che qualcuno che lavora al prodotto non può leggere.* Quella parte va in un repository proprio, qualunque sia il modello. Se le condizioni qui sotto valgono per la maggior parte dei componenti, il modello diventa un repository per componente con l'umbrella, perché il prodotto è ancora rilasciato come un unico insieme.

La decisione per parti:

- **Quando una parte lascia il repository del prodotto.** Deve uscire quando qualcuno che lavora al prodotto non può leggerla, o qualcuno all'esterno deve leggerla. Git [non è progettato per limitare l'accesso a certi file di un repository](https://raw.githubusercontent.com/fluxcd/website/main/content/en/flux/guides/repository-structure.md), e le pagine lette descrivono permessi di lettura per repository su [GitHub](https://docs.github.com/en/organizations/managing-user-access-to-your-organizations-repositories/managing-repository-roles/repository-roles-for-an-organization) e per repository o branch su [Azure Repos](https://learn.microsoft.com/azure/devops/organizations/security/permissions?view=azure-devops); una [risposta di Microsoft Q&A](https://learn.microsoft.com/answers/a/2066911) nomina anche le cartelle, e nessuna pagina ufficiale lo conferma. Esce anche quando il suo responsabile che approva è diverso e il forge non può imporre l'approvazione per percorso. In questi casi il prodotto si fa carico del costo dell'ibrido: pacchetti o immagini attraverso il taglio e un manifest. Altre due condizioni descrivono parti che non sono solo del prodotto: la usa più di un prodotto, oppure è un prodotto a sé con propri utenti e proprio ritmo. Un componente di questo prodotto che vuole un proprio ritmo non è un taglio: riapre l'unità di rilascio. Il README del nuovo repository dice quale condizione vale. La dimensione e il numero di team non sono condizioni: nessuna fonte dà una soglia.
- **Repository che non sono del prodotto.** Il codice usato da più di un prodotto, la piattaforma, il codice di infrastruttura condiviso, i template di pipeline condivisi, gli ambienti del prodotto e il repository dei tenant sono separati in ogni caso. Google consiglia di separare in repository diversi le [configurazioni con requisiti di approvazione diversi](https://docs.cloud.google.com/docs/terraform/best-practices/version-control).
- **Codice condiviso.** Riferimenti diretti all'interno di un repository. Tra repository, pacchetti con versioni esatte, un aggiornatore automatico e una sola versione supportata alla volta: gli ingegneri di Google mettono il [principio One-Version](https://abseil.io/resources/swe-book/html/ch16.html) al di sopra della scelta della struttura, e i pacchetti permettono di nuovo ai consumatori di scegliere una versione. I Git submodule non si usano per il codice condiviso: hanno [guasti documentati](https://git-scm.com/book/en/v2/Git-Tools-Submodules) e [vincoli sulle credenziali di CI](https://learn.microsoft.com/en-us/azure/devops/pipelines/repos/pipeline-options-for-git?view=azure-devops). Git subtree è un mezzo per spostare codice con la sua storia, non per condividerlo.
- **L'umbrella è un manifest, e solo quando serve.** Con un solo repository di prodotto basta il commit. Quando i componenti di una release provengono da più di un repository di sorgenti, un repository umbrella contiene un file per ogni build di una release, mai sovrascritto, con repository, versione e commit di ciascun componente. Un umbrella chart è un'altra cosa: Helm crea [una sola release](https://helm.sh/docs/topics/charts/) con tutte le sue parti, quindi lega insieme i componenti. Se usarne uno spetta a `02-delivery/packaging-gitops`.
- **Il controllo obbligatorio.** Un solo controllo obbligatorio che parte sempre, non ha filtro di percorso, calcola che cosa una modifica tocca e fallisce se quel calcolo fallisce. Su GitHub un workflow saltato da un filtro di percorso [resta in attesa e blocca il merge](https://docs.github.com/en/pull-requests/collaborating-with-pull-requests/collaborating-on-repositories-with-code-quality-features/troubleshooting-required-status-checks), mentre un job saltato da una condizione [riporta successo](https://docs.github.com/en/actions/how-tos/write-workflows/choose-when-workflows-run/control-jobs-with-conditions); gli altri forge si comportano in modo diverso.
- **Il repository degli ambienti.** Uno per prodotto, un solo branch, una cartella per ambiente, come [Google](https://docs.cloud.google.com/kubernetes-engine/config-sync/docs/concepts/gitops-best-practices) e [Red Hat](https://developers.redhat.com/articles/2022/07/20/git-workflows-best-practices-gitops-deployments) consigliano per la configurazione di Kubernetes. "Uno per prodotto" è l'interpretazione dell'autore; nessuna fonte nomina quella struttura. Le pipeline di build vi aprono pull request e non fanno push. Un limite a certi percorsi vale solo dove lo impone una regola del forge sui percorsi; altrimenti è una convenzione. La produzione passa a un repository proprio quando persone senza diritti di produzione non possono leggerne o scriverne lo stato, o quando non si può imporre l'approvazione per percorso.
- **Il repository dei tenant resta a parte**, scritto solo da `tenant-manager`, come dichiara l'[ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md).
- **Un solo file dichiara ciascun fatto.** Il commit da cui è stata fatta una build, o il manifest di quella build, dice che cosa contiene; una release che riceve patch ha diverse build sotto un solo numero. Quale release esegue un tenant è dichiarato solo nel file di release per tenant dell'ADR 0009. Il repository degli ambienti contiene la configurazione di un ambiente, e mai una sola versione per un intero ambiente di un'applicazione che i tenant eseguono. I file di release, uno per tenant, non ne sono esclusi: il loro posto è aperto, vedi sotto.
- **Nessuno fa commit a mano sul repository dei tenant, nemmeno in un'emergenza.** Un commit senza la chiave fidata in testa ferma la sincronizzazione dei tenant, e `tenant-manager` non vi scrive sopra. Una modifica urgente passa per l'API del servizio; se è fermo, le modifiche attendono che sia ripristinato. Un commit estraneo si rimuove, non ci si costruisce mai sopra. Una credenziale rubata può ancora lasciarne uno, un rischio residuo che il capitolo dell'ADR 0006 registra.
- **Il repository dei file di release qui non è deciso.** L'ADR 0009 non ne nomina alcuno. Questo record lascia il posto aperto, il repository degli ambienti compreso; il repository dei tenant è escluso finché `tenant-manager` è l'unico che vi scrive. La domanda passa a `02-delivery/packaging-gitops`, una scelta di ambito approvata il 2026-12-22 (RS-D3). [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md) (proposto, 2026-12-23) risponde: due repository per prodotto per i file di release, `<product>-releases` e `<product>-releases-prod`. Questo record non chiede modifiche all'ADR 0006 né all'ADR 0009.

Non decisi qui: branch, numeri di versione e hotfix ([Branching e flusso di rilascio](/02-delivery/branching.mdx)); lo strumento GitOps, Helm o Kustomize, lo strumento di promozione, dove vivono i chart e dove vivono i file di release (`02-delivery/packaging-gitops`); la firma e i wrapper delle pipeline (`02-delivery/pipelines-supply-chain`); il prodotto per i pacchetti di linguaggio, che richiede una scheda di punteggio secondo l'ADR 0003.

### Conseguenze

- Positivo, perché una modifica a diversi componenti, o a una libreria del prodotto e ai suoi consumatori, è una sola pull request, e un commit dà un nome all'insieme che viene rilasciato.
- Positivo, perché le librerie proprie del prodotto non hanno bisogno di un registry di pacchetti. Tra i registry cloud ricercati, solo [Azure Artifacts](https://learn.microsoft.com/azure/devops/artifacts/reference/limits?view=azure-devops) copre tutti e tre i linguaggi: [Artifact Registry](https://docs.cloud.google.com/artifact-registry/docs/supported-formats) non elenca NuGet e [GitHub Packages](https://docs.github.com/en/packages/learn-github-packages/introduction-to-github-packages) non elenca Python.
- Positivo, perché un componente può uscire in seguito con la sua storia, con [un percorso documentato](https://docs.github.com/en/get-started/using-git/splitting-a-subfolder-out-into-a-new-repository).
- Negativo, perché chiunque possa leggere il repository del prodotto lo legge tutto, e [una sua fuga potrebbe esporre tutto](https://learn.microsoft.com/dotnet/architecture/cloud-native/devops).
- Negativo, perché il gate sui componenti toccati va costruito e mantenuto, e un errore al suo interno può lasciar passare codice non provato; il gate deve fallire quando fallisce il rilevamento. Una modifica a codice condiviso o a un file comune fa provare ogni componente che ne è toccato, uno dopo l'altro oppure su più macchine di build (inferenza).
- Negativo, perché l'approvazione per percorso dipende dal forge e dal piano: [GitLab](https://docs.gitlab.com/user/project/codeowners/) e i [repository GitHub privati](https://raw.githubusercontent.com/github/docs/main/data/reusables/gated-features/code-owners.md) richiedono un livello a pagamento, e su Azure Repos la regola è [una branch policy](https://learn.microsoft.com/en-us/azure/devops/repos/git/branch-policies?view=azure-devops), non un file nel repository.
- Negativo, perché i team condividono un solo branch predefinito, le sue impostazioni e i suoi limiti di attività.
- Negativo, perché gli eventi di audit del forge non si possono filtrare per componente.
- Negativo, perché tagliare in seguito riscrive gli id dei commit e [rimuove le firme](https://raw.githubusercontent.com/newren/git-filter-repo/main/Documentation/git-filter-repo.txt) quando lo si fa con `git filter-repo`, quindi in un contesto regolamentato il repository originale si conserva in sola lettura come evidenza.
- Negativo, perché senza `tenant-manager` nessuno può modificare un tenant: mentre il servizio è fermo, attende anche una sospensione necessaria in un incidente di sicurezza, e la regola contro i commit a mano non lascia vie per aggirarlo.
- Negativo, perché una cartella per ambiente limita chi approva una modifica alla produzione e non chi la legge, e Google definisce inoltre [una buona idea separare i repository di produzione e non di produzione](https://docs.cloud.google.com/kubernetes-engine/config-sync/docs/concepts/gitops-best-practices).

### Conferma

- `task multirepo:check`, sullo scheletro in `reference/multirepo-sample/`, si esegue in locale senza container né cluster e controlla: versioni esatte nel manifest, nessun riferimento da un repository a un altro, un responsabile per ogni cartella di componente, la selezione dei componenti toccati con un caso che fallisce, una cartella per ambiente, nessuna versione unica per un intero ambiente di un'applicazione che i tenant eseguono, nessuna coppia di componenti con versioni diverse di una libreria interna, e una separazione che conserva la storia. Il 2026-12-23 è terminato con exit 0, 68 test su 68 superati (`reference/multirepo-sample/RESULTS.md`). Prova lo scheletro e la logica di selezione, non un forge, un servizio di build o un registry. I suoi controlli da M1 a M5 fanno parte di `task verify` e del workflow di CI di questo repository (RS-D5).
- Revisione di ogni nuovo repository: il suo README nomina la condizione che soddisfa.
- Un repository che si discosta dalla regola ha una scheda di eccezione secondo l'[ADR 0002](/adr/0002-guideline-governance-in-the-repository.md).
- `task content:lint` passa su questo record e sul capitolo.

## Pro e contro delle opzioni

### Monorepo per prodotto

- Positivo, perché la condivisione del codice, il refactoring e la reperibilità sono [più facili](https://learn.microsoft.com/azure/architecture/microservices/ci-cd), e una sola pull request modifica qualunque insieme di componenti.
- Positivo, perché le release separate per servizio da un solo repository sono [documentate](https://learn.microsoft.com/azure/architecture/microservices/ci-cd-kubernetes).
- Negativo, perché nessuna pagina letta descrive un modo di dividere la lettura al suo interno, quindi non è ammissibile dove un lettore deve essere escluso.
- Negativo, perché la responsabilità per percorso va rifatta su un altro forge.
- Negativo, perché i limiti di attività raccomandati da GitHub sono [per repository](https://docs.github.com/en/repositories/creating-and-managing-repositories/repository-limits), e vanno progettati i filtri di percorso, i controlli obbligatori e un grafo di build per linguaggio.

### Un repository per componente, con pacchetti versionati

- Positivo, perché accesso e responsabilità seguono il componente, gli eventi di audit che nominano un repository si possono filtrare per componente, e i team sono autonomi.
- Positivo, perché ogni pipeline è semplice, e pareggia con il monorepo se ogni repository mantiene le proprie impostazioni.
- Positivo, perché la guida di Microsoft per .NET [lo preferisce nella maggior parte dei casi](https://learn.microsoft.com/dotnet/architecture/cloud-native/devops). Il blueprint applicativo di Google [crea repository per ciascuna applicazione](https://docs.cloud.google.com/architecture/blueprints/enterprise-application-blueprint/deployment-methodology), senza dire se si tratti di un prodotto o di un componente.
- Negativo, perché una modifica tra componenti è una sequenza di pull request, e una libreria è pubblicata e poi aggiornata in ogni consumatore, con i [conflitti di versione](https://learn.microsoft.com/dotnet/standard/library-guidance/dependencies) come modalità di guasto.
- Negativo, perché il registry dei pacchetti e l'automazione che allinea le impostazioni tra repository vanno rifatti su un altro forge o cloud.
- Negativo, perché nulla dà un nome all'insieme di versioni che compone una release prima che sia distribuita, quindi non si adatta a un prodotto rilasciato come un tutt'uno.

### Un repository per componente, con un repository umbrella che contiene un manifest di versioni

- Positivo, perché l'insieme di una release è un file che si può rivedere, come nel [source manifest di .NET](https://raw.githubusercontent.com/dotnet/dotnet/main/src/source-manifest.json), e i confini dell'opzione precedente restano. Si adatta a un prodotto rilasciato come un tutt'uno.
- Negativo, perché la modifica stessa è ancora una sequenza, e il manifest richiede strumenti e un passo proprio.
- Negativo, perché un repository in più dichiara ciò che un solo commit dichiara nel monorepo.

### Ibrido

- Positivo, perché i tagli seguono lettori e responsabili, e ciò che cambia insieme resta insieme. È ciò che il monorepo diventa quando una parte deve uscire.
- Negativo, perché ha bisogno insieme del gate sui componenti toccati, del registry dei pacchetti e del manifest.
- Negativo, perché il suo valore dipende da dove si fanno i tagli.
- Negativo, perché nessuna fonte lo descrive o lo misura come modello.

## Ulteriori informazioni

- Capitolo: [Strategia dei repository](/02-delivery/repo-strategy.mdx).
- Correlati: [ADR 0002](/adr/0002-guideline-governance-in-the-repository.md) (eccezioni), [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md) (regola di punteggio, registry OCI), [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) (repository dei tenant), [ADR 0009](/adr/0009-tenant-release-rings-and-version-policy.md) (ring di rilascio, file di release per tenant), [ADR 0010](/adr/0010-trunk-based-release-flow.md) (branch, versioni, tag).
- Deciso il 2026-12-22. L'unità di rilascio (RS-D1) è stata la risposta a una domanda diretta. Gli altri punti sono stati approvati con il design e tutte le sue raccomandazioni (le parole del decisore, "ok approvo"), in blocco e non uno per uno; il decisore può ribaltarne uno qualsiasi prima di accettare questo record:
  - RS-D2: l'intero prodotto è l'unità di rilascio anche per i tenant premium, cosa che l'ADR 0009 aveva lasciato aperta;
  - RS-D3: il repository dei file di release si decide in `02-delivery/packaging-gitops`;
  - RS-D4: si assume che chi lavora a un prodotto possa leggerlo tutto, e il gate si applica quando compare un caso;
  - RS-D5: i pesi così come sono; un manifest, se ne serve uno, in un repository umbrella; il registry del forge stesso per i pacchetti di linguaggio dove copre i linguaggi, con il prodotto scelto in `02-delivery/pipelines-supply-chain`; un repository degli ambienti di produzione solo a una condizione dichiarata; i controlli da M1 a M5 in `task verify`; `git filter-repo` solo documentato.
- Rivedere la decisione quando:
  - singoli componenti devono essere rilasciati per conto proprio (prima si riscrive l'ADR 0009);
  - qualcuno che lavora a un prodotto deve essere escluso dalla lettura di una sua parte (quella parte esce; se questo vale per la maggior parte dei componenti, un repository per componente con un umbrella);
  - un repository si avvicina a un limite che il suo forge documenta.
- UNVERIFIED: un numero di team, una dimensione o un numero di componenti a cui un modello vince; lo sforzo di passare da un modello o da un forge a un altro, senza il quale il costo di uscita non ordina alcuna opzione; se Azure Repos possa negare la lettura di una cartella; se l'auditing di Azure DevOps registri clone, fetch o push; se Secure Source Manager registri i push; i campi degli eventi Git su GitHub Enterprise Cloud; che cosa faccia un controllo obbligatorio su GitHub quando un trigger di Cloud Build è saltato, e su Azure Repos quando il filtro di percorso è nello YAML e non nella policy; se un push su un repository GitHub avvii una pipeline Azure tramite una repository resource, su cui due pagine Microsoft sono in disaccordo.
