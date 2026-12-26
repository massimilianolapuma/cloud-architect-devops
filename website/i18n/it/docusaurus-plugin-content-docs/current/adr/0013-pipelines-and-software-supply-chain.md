---
doc_type: adr
title: Pipeline e supply chain del software, con una firma basata su chiave verificata all'ammissione ed evidenze in storage bloccato
status: proposed
date: 2026-12-23
deciders: Massimiliano La Puma
source_sha256: b1794e551149f340fea6a40857552ca3017d5533e4899c2034398aaeeef2997f
---

# ADR 0013: Pipeline e supply chain del software, con una firma basata su chiave verificata all'ammissione ed evidenze in storage bloccato

## Contesto e problema

Un prodotto viene costruito una volta da un tag e promosso per digest attraverso quattro ambienti fino ai tenant su AKS, GKE e RKE2, alcuni dei quali regolamentati e un sito senza rete ([ADR 0010](/adr/0010-trunk-based-release-flow.md), [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md)). Può essere costruito su GitHub Actions, Azure Pipelines o Google Cloud Build. I record precedenti lasciano aperto come sono fatte le pipeline, come si dimostra che un artefatto proviene da esse, che cosa un cluster verifica prima di avviare un container, quale registry conserva gli artefatti, dove si conservano le evidenze di una release e che cosa fa il workflow che taglia una release.

## Fattori decisionali

- Gli stessi controlli sui tre target, compreso un sito senza rete.
- Nessuna chiave cloud salvata in una pipeline dove esiste la federation, e nessun diritto di firma vicino a codice che non è nostro.
- Nulla sui prodotti privati pubblicato in un log pubblico.
- Un cluster rifiuta ciò che non può verificare.
- Evidenze che nessuno può modificare, conservate più a lungo di quanto le conservino i forge: 24 mesi per la pubblica amministrazione e la sanità ([ADR 0009](/adr/0009-tenant-release-rings-and-version-policy.md)).
- Un unico modello di trust insieme ai commit firmati dell'ADR 0012.
- Poco da gestire per un piccolo team di piattaforma, e una prova sul test bed locale senza costi cloud.
- Per i registry, i cinque criteri dell'[ADR 0003](/adr/0003-agnostic-or-native-per-capability.md): guadagno operativo 25, costo di uscita 30, disponibilità on-premises 15, standard aperto 15, licenza e supporto 15. Una differenza di 15 punti o meno è un pareggio.

## Opzioni considerate

- Firma: Cosign con una chiave in un servizio di gestione delle chiavi; Cosign keyless sul Sigstore pubblico; un Sigstore privato; Notation con un certificato in Key Vault; Notation con Artifact Signing; solo le artifact attestation di GitHub
- Ammissione: Kyverno; il policy controller di Sigstore; Kubewarden (SUSE Security Admission Controller) su ogni target; quello di ciascuna piattaforma (Binary Authorization su GKE, Ratify con Azure Policy su AKS, Kubewarden su RKE2)
- Registry OCI: il registry del provider sul cloud con SUSE Private Registry on-premises; lo stesso con Harbor upstream on-premises; SUSE Private Registry ovunque; Harbor ovunque; zot ovunque; solo i registry cloud
- Pacchetti di linguaggio: Azure Artifacts; Nexus Repository Pro; Nexus Repository Community; Forgejo
- Store delle evidenze: storage cloud write-once, con Ceph RGW on-premises; Ceph RGW ovunque; log store; i record propri del forge; un repository Git; SeaweedFS o RustFS, che non superano un gate
- Patch build: ricostruire ogni servizio; riportare il digest di un servizio invariato

## Decisione

Opzione scelta: "Cosign con una chiave in un servizio di gestione delle chiavi, verificata da Kyverno all'ammissione, con il registry del provider sul cloud e SUSE Private Registry on-premises, ed evidenze in storage write-once", perché funziona senza rete ed è pensata per funzionare allo stesso modo sui tre target, non pubblica nulla e non aggiunge alcun controller ai cluster. La prova locale ha mostrato il primo punto; AKS, GKE e RKE2 non sono stati provati.

Il 2026-12-24 un pezzo eseguibile è stato costruito ed eseguito su un solo cluster locale, con un prodotto minuscolo e chiavi di test: la firma senza alcun servizio, il controllo all'ammissione e i guasti descritti sotto (`reference/pipelines/RESULTS.md`). Non è stato usato alcun forge, servizio cloud o store bloccato, e diverse parti non sono costruite; il [capitolo](/02-delivery/pipelines-supply-chain.mdx#lacune-aperte) le elenca. I punti marcati (c) sono stati decisi dal coordinatore, tutti il 2026-12-23 tranne l'owner degli script di Sign il 2026-12-24, in forza dell'approvazione anticipata dei design da parte di chi decide; chi decide può ribaltare ciascuno di essi prima di accettare questo record.

- **Pipeline.** Un Taskfile, e un wrapper sottile per ogni forge. Il wrapper contiene il trigger, l'identità, i permessi, il runner, l'approvazione e la provenance propria della piattaforma; il resto è un task. Su Cloud Build il push delle immagini resta nel wrapper, perché [un'immagine di cui fa il push uno step non riceve provenance](https://docs.cloud.google.com/build/docs/securing-builds/view-build-provenance).
- **Tre job, ciascuno con la propria identità.** *Build* esegue il codice del prodotto e fa il push delle immagini. *Check* produce l'SBOM ed esegue la scansione. *Sign* impacchetta e carica il chart con i digest, firma e salva le evidenze; non usa né i servizi del prodotto né le loro dipendenze (c), e solo la sua identità apre la chiave di firma. Esegue però `Taskfile.yml` e `ci/` del repository del prodotto, accanto alla chiave, quindi **il team di piattaforma è owner obbligatorio di quei file e dei wrapper** (c). Prendere gli script di Sign dall'immagine degli strumenti della piattaforma è più forte, e non è costruito. Su GitHub l'identità di **ogni** job è [un environment proprio](https://docs.github.com/en/actions/reference/security/oidc), [limitato ai tag di release](https://docs.github.com/en/actions/reference/workflows-and-actions/deployments-and-environments), perché repository e tag sono gli stessi per ogni job di un'esecuzione. Il wrapper indica tutti e tre, e il controllo offline rifiuta un job che non ne ha uno; il limite ai tag e la condizione di trust del cloud sono impostazioni che nessun forge ha provato. Su Cloud Build i tre sono build separate con account separati, ciascuna avviata dal [messaggio che chiude la precedente](https://docs.cloud.google.com/build/docs/subscribe-build-notifications).
- **Pinning.** Le action per [SHA completo del commit](https://docs.github.com/en/actions/reference/security/secure-use), le immagini e gli strumenti per digest. La stessa pagina dice che un lockfile sostituisce il pinning tramite SHA; non viene usato finché il suo stato di rilascio non è confermato. Per i task di Azure Pipelines non si è trovato un digest, solo [una versione completa](https://learn.microsoft.com/azure/devops/release-notes/2020/pipelines/sprint-175-update#features), che Microsoft consiglia solo come soluzione temporanea, quindi se ne usano pochi e integrati.
- **Identità.** Federation invece di chiavi salvate, su [GitHub](https://docs.github.com/en/actions/how-tos/secure-your-work/security-harden-deployments/oidc-in-azure), su Azure Pipelines con [l'issuer Entra](https://learn.microsoft.com/azure/devops/pipelines/release/configure-workload-identity?view=azure-devops#azure-devops-issuer-deprecation), e verso [Google Cloud](https://docs.cloud.google.com/iam/docs/workload-identity-federation-with-deployment-pipelines). Per Azure DevOps Server non se ne è trovata alcuna: un'eccezione registrata.
- **Le pull request non fidate** non devono ricevere alcun segreto, alcuna identità cloud e alcun diritto di push. `pull_request_target` non viene usato. GitHub nega i segreti [ai fork](https://docs.github.com/en/actions/reference/workflows-and-actions/events-that-trigger-workflows); per un branch dello stesso repository, il caso usuale di un prodotto privato, non si è trovata alcuna fonte che lo dica. Perciò nessun segreto è tenuto a livello del repository o dell'organizzazione, solo in environment limitati a un branch o a dei tag. Vanno fatte altre due impostazioni, perché nessuna delle due è scontata: il token predefinito di GitHub Actions [in sola lettura](https://docs.github.com/en/organizations/managing-organization-settings/disabling-or-limiting-github-actions-for-your-organization), e il job authorization scope di Azure DevOps [limitato al progetto](https://learn.microsoft.com/azure/devops/pipelines/process/access-tokens?view=azure-devops#job-authorization-scope). Senza la seconda ogni job YAML può raggiungere qualsiasi repository dell'organizzazione.
- **Costruire una volta sola.** Un tag costruisce l'intero prodotto, anche per le patch build (c). Il prezzo: una nuova firma, SBOM, scansione ed evidenze per ogni servizio a ogni patch. In cambio ogni digest di una release viene da un solo commit, e nessuna regola deve decidere che cosa è invariato. Non si è trovata alcuna indicazione ufficiale su questo punto.
- **Firma.** Immagini, chart, SBOM e provenance sono firmati con una chiave che resta in Key Vault, Cloud KMS o OpenBao, [che Cosign supporta](https://docs.sigstore.dev/cosign/key_management/overview/), senza un transparency log. La policy contiene la chiave pubblica. Una seconda chiave firma gli snapshot ed è accettata solo in DEV. **Per sostituire la chiave delle immagini** ([ADR 0017](/adr/0017-recovery-of-the-platform.md)): elencare i digest in esecuzione, controllare ciascuno rispetto all'evidenza bloccata, firmarli di nuovo, aggiungere la nuova chiave pubblica alle policy, e solo allora togliere la vecchia, così che un riavvio trovi sempre una firma valida. Quest'ordine è un'inferenza e non è stato provato.
- **Due tipi di firma, un solo modello.** La chiave GnuPG del workflow di release firma il tag: che cosa costruire. La chiave Cosign firma il digest: lo ha prodotto la nostra pipeline. La chiave GnuPG del release writer firma il file di release: questo tenant lo esegue. Argo CD [verifica firme GnuPG solo su Git](https://argo-cd.readthedocs.io/en/stable/user-guide/source-integrity-git-gpg/), quindi **il release writer verifica la firma Cosign e la provenance del chart e di ogni immagine, e la scansione di ogni immagine, prima del commit**. Il task per farlo esiste; al 2026-12-24 il writer non lo chiamava.
- **SBOM e scansione.** SPDX, prodotto da Trivy. Un difetto Critical o High per cui esiste una correzione ferma la build. Un'eccezione ha [una data di fine](https://trivy.dev/docs/latest/configuration/filtering/), un motivo e un ticket: al massimo 30 giorni per Critical e 90 per High (scelto qui; nessuna fonte dà una cifra). Le release soggette a patch vengono scansionate di nuovo ogni giorno. L'ammissione non controlla le vulnerabilità, così che un nuovo rilievo non impedisca mai a un servizio sano di riavviarsi.
- **Livello SLSA** ([v1.2](https://slsa.dev/spec/v1.2/build-track-basics)), dichiarato per quello che è. La nostra provenance è **Build L1** su ogni forge, perché la firma il job e non la piattaforma. GitHub Enterprise Cloud aggiunge la sua attestazione, che GitHub valuta [Build L2 di SLSA v1.0](https://docs.github.com/en/actions/concepts/security/artifact-attestations). Google dichiara il [livello 3](https://docs.cloud.google.com/build/docs/securing-builds/view-build-provenance) per Cloud Build, non dichiarato qui finché non si legge una build reale; i [private pool](https://docs.cloud.google.com/build/docs/securing-builds/use-provenance-and-binary-authorization) non ne producono se non viene richiesta. Azure Pipelines, GitHub Enterprise Server e Azure DevOps Server restano a L1.
- **Ammissione.** Una [`ImageValidatingPolicy`](https://kyverno.io/docs/policy-types/image-validating-policy/) di Kyverno nei namespace dei tenant chiede un digest, la nostra firma e la nostra provenance; una seconda policy ammette immagini solo dal repository del prodotto e dal mirror approvato, e rifiuta un'immagine montata come volume, firmata o no. Kyverno 1.20.0 prende una provenance per una firma, quindi la policy chiede anche il tipo di una firma Cosign. Non legge il repository indicato nella provenance, perché quel contenuto non è nella memoria di Kyverno; lo legge `verify:release`. Le policy coprono solo i namespace con la label `tenant.cad/env`, che il chart dei tenant di questo repository imposta. In un **guasto** di Kyverno i nuovi Pod [sono rifiutati](https://kyverno.io/docs/installation/) e quelli in esecuzione continuano; la produzione ha tre repliche. **Un arresto ordinato fa l'opposto**: scalato a zero, Kyverno ha cancellato la propria configurazione del webhook e un'immagine non firmata è stata ammessa (prova del 2026-12-24). Quindi non viene mai scalato a zero, e un alert sorveglia le repliche e la configurazione del webhook. Con il registry giù, un digest verificato negli [ultimi 60 minuti](https://kyverno.io/docs/installation/customization/) è ammesso e ogni altro è rifiutato; nella prova, con una memoria di 2 minuti, questo valeva anche per l'attestazione. Che le repliche condividano la memoria è UNVERIFIED. Anche cancellare a mano la configurazione del webhook apre il gate: due persone, a verbale.
- **Evidenze.** Un bundle per build con un indice firmato, il cui hash il commit di release firmato deve indicare. Al 2026-12-24 il bundle contiene digest, risultati dei test, SBOM, scansione, eccezioni e il contenuto della provenance. **Non contiene le firme di immagini, chart e attestazioni, che sono solo nel registry, né la lista delle correzioni, gli autori e chi ha tagliato.** Va in uno storage che [nemmeno un amministratore può modificare](https://learn.microsoft.com/en-us/azure/storage/blobs/immutable-storage-overview), o [nel suo equivalente su Google Cloud](https://docs.cloud.google.com/storage/docs/bucket-lock), e in Ceph RGW con Object Lock, [impostato quando il bucket viene creato](https://docs.ceph.com/en/latest/radosgw/s3/bucketops/), quando il forge è on-premises. Il periodo parte da 30 mesi: i 24 dell'ADR 0009 più la vita di una release; il consulente legale viene interpellato prima del lock (c). Un lock si può allungare, [su Azure cinque volte per un container](https://learn.microsoft.com/en-us/azure/storage/blobs/immutable-storage-overview). Lo amministra il custode delle evidenze dell'[ADR 0008](/adr/0008-operator-access-to-tenant-data.md). I log vi arrivano fin dal primo giorno tramite un landing store non bloccato e una copia, perché uno stream GitHub diretto in uno store bloccato è UNVERIFIED. **La maggior parte delle sorgenti di log è spenta finché non viene attivata**, tra cui quelle di [Key Vault](https://learn.microsoft.com/en-us/azure/key-vault/general/monitor-key-vault), [Cloud KMS](https://docs.cloud.google.com/kms/docs/audit-logging), [OpenBao](https://openbao.org/docs/audit/) e [RKE2](https://docs.rke2.io/security/hardening_guide); il capitolo le elenca una per una. Una sorgente che tace genera un alert.
- **Registry OCI.** ACR su Azure, Artifact Registry su Google Cloud, SUSE Private Registry on-premises (c). Harbor upstream on-premises è una deroga dichiarata per un sito senza tenant regolamentati: 40 punti in meno, nessun fornitore da chiamare, gli stessi store da gestire e nessuna subscription da pagare. Una copia tra registry porta con sé le firme ed è verificata di nuovo all'arrivo: tra due registry locali `oras cp --recursive` lo ha fatto, mentre `crane copy` e `cosign copy` hanno perso le firme. **Una seconda copia delle immagini in uso, con le loro firme, sta fuori dal provider**, accanto all'archivio di [ADR 0017](/adr/0017-recovery-of-the-platform.md): deciso, non costruito.
- **Pacchetti di linguaggio.** Il registry del forge dove copre i linguaggi, come dice l'[ADR 0011](/adr/0011-repository-strategy.md); altrimenti Azure Artifacts. Un forge on-premises diverso da Azure DevOps Server non è definito.
- **Workflow di release.** Con un'identità propria, le cui chiavi stanno in un environment limitato a `main` con gli approvatori di release come required reviewer, calcola il numero, firma il tag, apre e chiude i branch di release e copia le correzioni. **Non giudica mai la lista delle correzioni e non ne cerca la firma.** Una persona decide il taglio, conferma il numero, firma la lista, risolve i conflitti e approva.

**Come si leggono i punteggi.**

- Firma: Cosign con una chiave KMS 425, Sigstore privato 335, Notation con Artifact Signing 315, attestazioni GitHub da sole 305, Notation con Key Vault 290. Il keyless pubblico ha 375 e non supera il gate sui log pubblici. I punteggi sono quelli del design, prima della prova. La prova ha mostrato la firma senza un servizio; se fosse fallita, il primo avrebbe 335, pari a un Sigstore privato. Ha mostrato anche il controllo dell'attestazione all'ammissione, che porterebbe il primo a 465.
- Ammissione: Kyverno 385 (445 con ciò che la prova ha mostrato), Kubewarden 280, policy controller 250, quello di ciascuna piattaforma 160.
- Registry OCI: la soluzione divisa con SUSE Private Registry 380, SUSE Private Registry ovunque 380, la soluzione divisa con Harbor upstream 340, Harbor ovunque 340, zot 280. **Un pareggio tra i primi due che la regola non risolve**, e tra tutti e quattro se la subscription di SUSE non valesse nulla sul guadagno operativo (355 contro 340). La soluzione divisa è scelta perché sul cloud pipeline e nodi non hanno bisogno di alcun segreto salvato, mentre [un robot account di Harbor ne ha uno](https://goharbor.io/docs/2.16.0/administration/robot-accounts/), e perché [l'alta disponibilità del motore di Harbor](https://goharbor.io/docs/2.16.0/install-config/harbor-ha-helm/) richiede un database, Redis e storage condiviso. I soli registry cloud hanno 395 e non possono servire i tenant on-premises.
- Pacchetti di linguaggio: Azure Artifacts 380, Nexus Pro 335, Nexus Community 310, Forgejo 295. Con una cella letta un livello più in basso Azure Artifacts ha 350, un pareggio che Nexus Pro vincerebbe sul costo di uscita.
- Store delle evidenze: storage cloud write-once 440, Ceph RGW ovunque 335, log store 290 (valutati su quello di Azure, il più debole dei due cloud; 380 se su quel criterio si valutasse da solo il log bucket bloccabile di Google), record del forge 260, Git 250. SeaweedFS ha 380 e RustFS 320, ma l'ADR 0003 non ha trovato per loro alcun percorso di supporto. **In questa scheda SeaweedFS sta quindi sopra Ceph RGW**, perché il suo lock è descritto; Ceph resta perché la piattaforma lo gestisce e ha superato il gate, a condizione che la prova del suo lock riesca.

### Conseguenze

- Positivo, perché in un namespace di tenant coperto un'immagine con il nome del prodotto parte solo con la nostra firma e la nostra provenance, e ogni altra solo dal mirror approvato. Mostrato su un solo cluster locale; AKS, GKE e RKE2 non sono stati provati.
- Positivo, perché una chiave di firma rubata da sola non può rilasciare nulla, e una chiave del writer rubata può scegliere solo ciò che la nostra pipeline ha firmato. Una chiave di taglio rubata richiede il diritto di creare tag, e poi le approvazioni.
- Negativo, perché la chiave di taglio e la chiave dell'App sono nello stesso workflow: chi lo controlla può far costruire e firmare un commit, e restano solo le approvazioni.
- Positivo, perché un sito senza rete verifica tutto con una chiave pubblica. Firma e verifica sono state eseguite su una rete locale chiusa; nessun sito del genere è stato provato.
- Positivo, perché le evidenze sono pensate per sopravvivere al forge, al registry e ai nostri stessi amministratori.
- Negativo, perché non lo fanno ancora: perso il registry, si perdono anche le firme di immagini, chart e attestazioni, finché il bundle non le contiene; e nessuno store bloccato è stato provato.
- Negativo, perché il controllo della provenance dipende dal formato: [un difetto aperto](https://github.com/kyverno/kyverno/issues/19081) di Kyverno rifiuta le attestazioni firmate con una chiave e senza log nel formato più vecchio. I bundle di Cosign 3 usati qui sono stati accettati nella prova, quindi il controllo all'ammissione non va lasciato al solo release writer.
- Negativo, perché Kyverno 1.20.0 prende una provenance per una firma, quindi la policy deve chiedere anche il tipo dello statement.
- Negativo, perché un namespace senza la label non è coperto, e nulla lo segnala.
- Negativo, perché senza un log un abuso della chiave non lascia tracce pubbliche. Il servizio delle chiavi registra ogni firma una volta attivato; confrontarlo ogni giorno con le build è una proposta che nessuno ha provato (UNVERIFIED), e rileva tardi. Può anche non accorgersi di un falso: i campi elencati per il [log di Key Vault](https://learn.microsoft.com/en-us/azure/key-vault/general/logging) non includono il digest che è stato firmato, e [la pagina di Google](https://docs.cloud.google.com/kms/docs/audit-logging) non lo dice, quindi su Azure si possono confrontare solo ora, chiamante e numero. Kyverno etichetta l'impostazione che salta il log come [solo per i test](https://kyverno.io/docs/policy-types/image-validating-policy/).
- Negativo, perché un guasto di Kyverno ferma i nuovi Pod dei tenant, compresi quelli di un nodo guasto, mentre un arresto ordinato, come uno scale a zero, lascia entrare ogni immagine.
- Negativo, perché chi ottiene che una modifica a `Taskfile.yml` o `ci/` sia unita e taggata esegue codice in Sign, accanto alla chiave. L'owner obbligatorio ne fa una decisione del team di piattaforma; non elimina il rischio.
- Negativo, perché una chiave del writer rubata può ancora scegliere una vecchia build firmata con difetti noti.
- Negativo, perché le immagini del mirror approvato sono fidate per il luogo in cui stanno, e i namespace di piattaforma all'inizio non sono coperti.
- Negativo, perché con tutte le pipeline giù non si può costruire e firmare alcuna nuova correzione.
- Negativo, perché una patch build firma, scansiona, documenta e riavvia ogni servizio, anche quelli che non sono cambiati.
- Negativo, perché restano credenziali salvate: lo stream di audit di GitHub su entrambi i cloud, [che offre la federation solo per Amazon S3](https://docs.github.com/en/enterprise-cloud@latest/admin/monitoring-activity-in-your-enterprise/reviewing-audit-logs-for-your-enterprise/streaming-the-audit-log-for-your-enterprise), i robot account del registry on-premises, la chiave dell'App e la chiave di taglio del workflow di release, le chiavi del writer dell'ADR 0012, e ciò che usa Azure DevOps Server.
- Negativo, perché un periodo bloccato non si può accorciare, e i nomi di autori e approvatori vi restano.
- Negativo, perché le evidenze sullo storage del provider si discostano dall'ADR 0003, che mette l'object storage su Ceph RGW ovunque.
- Negativo, perché Azure DevOps Server [non ha un log di audit](https://learn.microsoft.com/en-us/azure/devops/organizations/audit/azure-devops-auditing?view=azure-devops), quindi le sue evidenze sono più deboli qualunque cosa si scelga qui.
- Negativo, perché se Ceph non supera la prova del suo lock, le evidenze di un forge on-premises non hanno uno store approvato.
- Neutro, perché questo record chiede modifiche all'ADR 0003 e al suo capitolo (registry, object storage, licenza di Harbor), all'ADR 0004 (la policy entra nella base), al capitolo dell'ADR 0010 (i passi manuali) e all'ADR 0012 (i controlli del writer, l'hash nel commit). Sono state accettate come proposte da applicare in fase di build (c). Al 2026-12-24 i testi di quei documenti le riportano; i controlli del writer e l'hash nel commit non sono costruiti.

### Conferma

L'esecuzione normale sul cluster qui sotto è delle 04:05 del 2026-12-24, con le policy come sono adesso. Quella dei guasti è di qualche ora prima, precedente alla label `tenant.cad/env` e al rifiuto dei volumi immagine, e non è stata ripetuta.

- `task ref:pipelines`, sulla macchina `cad`. Eseguito il 2026-12-24: exit 0, 40 asserzioni superate, 189 s. **Primo controllo: Cosign firma e attesta con una chiave e senza alcun servizio esterno, e l'immagine è ammessa.** Poi: un'immagine non firmata, una firmata con un'altra chiave, un tag spostato, una provenance mancante e uno snapshot fuori da DEV sono rifiutati con il messaggio della policy stessa; una copia in un secondo registry lì supera la verifica; la rete di firma non raggiunge i quattro indirizzi esterni provati.
- `task ref:pipelines-failures`, su richiesta. Eseguito il 2026-12-24: exit 0, 13 asserzioni superate, 329 s. Registry fermato, Kyverno in un guasto e scalato a zero, configurazione del webhook cancellata, chiave rimossa.
- `task pipelines:check`, offline. Eseguito il 2026-12-24: exit 0, 110 test superati, in 31 s. Da quel giorno fa parte di `task verify` e del workflow di CI. Copre i pin, il diritto di firmare in un solo job, un client id, una service connection o un account diverso per job, un environment per ogni job su GitHub, gli step che non sono una chiamata a un task, ciò che sta intorno a uno step (shell, cartella, variabili, il codice di cui si fa il checkout), gli stessi task nei tre wrapper, le eccezioni con una data valida, il workflow di release su repository usa e getta, un file modificato in un bundle di evidenze.
- I file di Azure Pipelines e Cloud Build sono controllati solo contro uno schema. Nessun forge, servizio cloud, store bloccato o provenance di piattaforma è esercitato.
- Prima che lo store delle evidenze sia bloccato: un tentativo di cancellare, sovrascrivere e sbloccare un record, su Ceph RGW soprattutto, su un bucket usa e getta, per il quale [è stato segnalato un aggiramento](https://bugzilla.redhat.com/show_bug.cgi?id=1989752).
- `task content:lint` passa su questo ADR.

## Pro e contro delle opzioni

### Cosign con una chiave in un servizio di gestione delle chiavi

- Positivo, perché, dice un maintainer, [una signing configuration vuota e una chiave locale](https://github.com/sigstore/cosign/issues/4831) non richiedono alcun servizio esterno, come la prova ha confermato, e passare a un altro servizio di chiavi cambia un solo indirizzo.
- Negativo, perché una chiave va custodita e ruotata, e una firma non porta una data fidata.

### Cosign keyless sul Sigstore pubblico

- Positivo, perché non c'è alcuna chiave, e la firma indica la pipeline.
- Negativo, perché [per impostazione predefinita usa i servizi pubblici](https://raw.githubusercontent.com/sigstore/cosign/main/CHANGELOG.md), il che pubblica nomi e richiede internet.

### Un Sigstore privato

- Positivo, perché dà identità al posto delle chiavi e non pubblica nulla.
- Negativo, perché sono [diversi servizi e una trust root da distribuire](https://documentation.suse.com/cloudnative/admission-controller/latest/en/howtos/policy-servers/05-private-sigstore.html).

### Notation, con Key Vault o Artifact Signing

- Positivo, perché è [la strada di Microsoft](https://learn.microsoft.com/azure/container-registry/container-registry-content-trust) e Kyverno la verifica.
- Negativo, perché aggiunge certificati, o [un account con una validazione dell'identità](https://learn.microsoft.com/azure/artifact-signing/how-to-renew-identity-validation), e i servizi documentati sono quelli di Azure.

### Solo le artifact attestation di GitHub

- Positivo, perché firma la piattaforma, a Build L2, senza alcuna chiave.
- Negativo, perché [non sono supportate su Enterprise Server](https://github.com/actions/attest), né su altri forge.

### Kyverno

- Positivo, perché gira già, rifiuta in caso di guasto e verifica firme e attestazioni.
- Negativo, perché la sua disponibilità è a nostro carico, un arresto ordinato apre il gate, prende una provenance per una firma se la policy non chiede il tipo, e per il difetto aperto nel formato più vecchio.

### Policy controller di Sigstore

- Positivo, perché è [la strada che GitHub documenta](https://docs.github.com/en/actions/how-tos/secure-your-work/use-artifact-attestations/enforce-artifact-attestations) per le sue attestazioni.
- Negativo, perché è un secondo controller e [rifiuta i bundle firmati con una chiave](https://github.com/sigstore/policy-controller/issues/1958).

### Kubewarden, su ogni target

- Positivo, perché SUSE lo supporta con Rancher.
- Negativo, perché [la sua pagina sulle firme](https://documentation.suse.com/cloudnative/admission-controller/latest/en/reference/spec/host-capabilities/02-signature-verifier-policies.html) non menziona le attestazioni.

### L'ammissione di ciascuna piattaforma

- Positivo, perché Binary Authorization è gestito da Google.
- Negativo, perché ci sono tre policy da tenere uguali, e quelle di [GKE](https://docs.cloud.google.com/binary-authorization/docs/deploying-containers) e [Azure](https://learn.microsoft.com/azure/governance/policy/troubleshoot/general#add-on-for-kubernetes-general-errors) ammettono ciò che non possono verificare.

### Registry del provider sul cloud, SUSE Private Registry on-premises

- Positivo, perché sul cloud nessun nostro registry è sul percorso di un Pod, lì non viene salvato alcun segreto di push, e [ogni release ha 18 mesi di supporto](https://documentation.suse.com/en-us/cloudnative/suse-private-registry/html/private-registry/pr-relnotes.html).
- Negativo, perché ci sono tre prodotti da conoscere, e richiede [Rancher Suite o un add-on di Rancher Prime](https://www.suse.com/c/suse-private-registry-harbor), il cui prezzo non è stato trovato. ACR non elenca le firme [quando è cifrato con una chiave del cliente](https://learn.microsoft.com/azure/container-registry/container-registry-tutorial-sign-build-push#sign-a-container-image-by-using-the-notation-cli-and-key-vault-plug-in).

### Registry del provider sul cloud, Harbor upstream on-premises

- Positivo, perché è lo stesso motore senza una subscription.
- Negativo, perché non c'è un fornitore da chiamare, e ottiene 40 punti in meno.

### SUSE Private Registry, Harbor o zot ovunque

- Positivo, perché un solo prodotto serve ogni target. Harbor è [un progetto graduated](https://www.cncf.io/projects/harbor/) sotto Apache 2.0.
- Negativo, perché il team gestisce un servizio stateful su ogni cloud; [zot](https://www.cncf.io/projects/zot/) è un progetto sandbox.

### Solo i registry cloud

- Positivo, perché non c'è nulla da gestire.
- Negativo, perché non servono un cluster on-premises senza rete.

### Azure Artifacts, Nexus, Forgejo

- Positivo, perché ciascuno copre NuGet, npm e Python. Azure Artifacts è un servizio e fa anche parte di [Azure DevOps Server](https://learn.microsoft.com/azure/devops/artifacts/start-using-azure-artifacts?view=azure-devops).
- Negativo, perché Nexus Community [smette di accettare componenti oltre i suoi limiti](https://help.sonatype.com/en/usage-center.html), il prezzo di Nexus Pro non è stato trovato, e per Forgejo non è stato trovato alcun percorso di supporto.

### Storage cloud write-once, con Ceph RGW on-premises

- Positivo, perché sul cloud il lock vincola anche gli amministratori, e GitHub fa lo stream del suo log di audit verso gli stessi servizi di storage.
- Negativo, perché i prodotti sono due, e Ceph [elenca le sue modalità di lock senza descriverle](https://docs.ceph.com/en/latest/radosgw/s3/bucketops/).

### Ceph RGW ovunque, log store, record del forge, Git

- Positivo, perché Ceph è già l'object store della piattaforma, e i record del forge non richiedono export.
- Negativo, perché i dati di Log Analytics [si possono eliminare con una purge](https://learn.microsoft.com/azure/well-architected/service-guides/azure-log-analytics#security), GitHub Enterprise Cloud conserva 180 giorni e Azure DevOps Services 90, e un amministratore può riscrivere un repository Git (inferenza). Su Google un log bucket [si può bloccare in modo definitivo](https://docs.cloud.google.com/logging/docs/buckets), per [un massimo di 3.650 giorni](https://docs.cloud.google.com/logging/quotas), ma contiene solo ciò che passa da Cloud Logging.

### SeaweedFS o RustFS

- Positivo, perché [SeaweedFS](https://github.com/seaweedfs/seaweedfs/wiki/S3-Object-Lock-and-Retention) descrive un lock che nemmeno root può rimuovere.
- Negativo, perché l'ADR 0003 non ha trovato un percorso di supporto per nessuno dei due, sarebbe uno store in più da gestire, e per le [prime build di RustFS](https://github.com/rustfs/rustfs/issues/1509) ci sono state segnalazioni di oggetti bloccati cancellati.

### Ricostruire ogni servizio, o riportare un digest

- Positivo, perché una ricostruzione completa dà un commit e un bundle per release; riportare il digest cambia meno cose nel cluster.
- Negativo, perché [le build non sono identiche per impostazione predefinita](https://github.com/moby/buildkit/blob/master/docs/build-repro.md), quindi ogni servizio richiede nuova firma, SBOM, scansione ed evidenze; riportare il digest spedisce codice vecchio quando una modifica sfugge.

## Ulteriori informazioni

- Capitolo: [Pipeline e supply chain](/02-delivery/pipelines-supply-chain.mdx). Pezzo eseguibile: `reference/pipelines/`, risultati nel suo `RESULTS.md`.
- Correlati: [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md), [ADR 0004](/adr/0004-tenancy-model-and-compute-isolation.md), [ADR 0008](/adr/0008-operator-access-to-tenant-data.md), [ADR 0009](/adr/0009-tenant-release-rings-and-version-policy.md), [ADR 0010](/adr/0010-trunk-based-release-flow.md), [ADR 0011](/adr/0011-repository-strategy.md), [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md).
- Norme considerate, come supporto tecnico e non come consulenza legale: lo standard tecnico DORA chiede [log delle modifiche protetti da manomissione, con un periodo stabilito dall'entità](https://eur-lex.europa.eu/eli/reg_del/2024/1774/2024-06-25/eng/pdf); il [Cyber Resilience Act](https://eur-lex.europa.eu/legal-content/EN/TXT/PDF/?uri=OJ:L_202402847) chiede, per i prodotti nell'ambito, un SBOM, e documentazione tecnica conservata e aggiornamenti di sicurezza disponibili per almeno 10 anni; [NIST SP 800-218](https://nvlpubs.nist.gov/nistpubs/specialpublications/nist.sp.800-218.pdf) chiede di archiviare ogni release con la sua provenance.
- Per chi decide: se il prodotto rientri nell'ambito del Cyber Resilience Act, il che allungherebbe il periodo; chi sia il custode delle evidenze, con un controllo sui dati personali prima del lock. Nessuna delle due blocca la prova locale, dove nulla viene bloccato.
- Da rivedere quando:
  - una nuova versione di Kyverno o Cosign non supera la prova, o il difetto di Kyverno viene corretto;
  - un prodotto è pubblico, e si vuole un log pubblico (keyless);
  - ogni prodotto è su GitHub Enterprise Cloud e nessun sito è senza rete (le attestazioni della piattaforma all'ammissione);
  - un cliente o una norma chiede per nome SLSA Build L3;
  - un tenant vieta il registry o lo storage del provider;
  - l'ADR 0003 rivaluta le sue capability.
- UNVERIFIED: se più repliche di Kyverno condividano la sua memoria; se il lock di Ceph regga sulla versione in uso; uno stream GitHub diretto in uno store bloccato; il confronto del log del servizio delle chiavi con le build; i log dei rifiuti di ammissione su AKS e GKE; Azure Pipelines verso Google Cloud, su cui le pagine dei due fornitori non concordano; come ciascun forge dia a un job il nome dell'approvatore; le firme elencate da Artifact Registry; il livello che Cloud Build scrive; Kyverno su GKE Autopilot; l'L2 di GitHub con runner self-hosted; i prezzi di SUSE Private Registry e Nexus Pro.
