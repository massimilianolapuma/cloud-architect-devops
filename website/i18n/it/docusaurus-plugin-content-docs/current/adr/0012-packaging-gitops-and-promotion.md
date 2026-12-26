---
doc_type: adr
title: Packaging, GitOps e promozione, con file di release firmati e due Application per tenant
status: proposed
date: 2026-12-23
deciders: Massimiliano La Puma
source_sha256: 0dccb10964b1e7ecc1196993925f306958679c27a5ef869018f46ebf05808846
---

# ADR 0012: Packaging, GitOps e promozione, con file di release firmati e due Application per tenant

## Contesto e problema

Un prodotto è rilasciato come un tutt'uno, con un solo numero di versione, e gli stessi digest degli artefatti attraversano DEV, TEST, PREPROD e PROD su AKS, GKE e RKE2 con Rancher. L'[ADR 0009](/adr/0009-tenant-release-rings-and-version-policy.md) assegna a ogni tenant un file di release e lascia a questa sezione il suo posto, chi lo scrive e gli strumenti. L'[ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) mantiene un file firmato per tenant, scritto solo da `tenant-manager`, e presuppone Argo CD finché questa sezione non decide. La domanda è come si impacchetta un prodotto, quale strumento lo applica, come una build passa da un ambiente al successivo e dove vivono i file di release.

## Fattori decisionali

- Nessun valore non verificato di un tenant o di una release raggiunge un tenant, e una sospensione taglia l'accesso nel modo più completo possibile.
- Una modifica al chart del prodotto segue i ring, come ogni altra modifica del prodotto.
- Un solo riferimento immutabile per un'intera build, da DEV a PROD.
- Il contratto dell'ADR 0009: ordine, attese, finestre, blocchi, approvazione, evidenze.
- Lo stesso modo di lavorare su AKS, GKE e RKE2, siti air-gapped compresi.
- I cinque criteri dell'[ADR 0003](/adr/0003-agnostic-or-native-per-capability.md) per il motore e i segreti: guadagno operativo 25, costo di uscita 30, disponibilità on-prem 15, standard aperto 15, licenza e supporto 15. Una differenza di 15 punti o meno è un pareggio, e un primo in classifica che è in vantaggio solo grazie a celle senza fonte non è ammissibile.
- Dimostrabile sul banco di prova locale senza costi cloud.

## Opzioni considerate

- Packaging: un chart Helm come artefatto OCI; Kustomize in Git; Helm espanso da Kustomize; Helm con patch dopo il rendering
- Motore: Argo CD autogestito; Argo CD con l'estensione di Azure su AKS; Flux autogestito; Flux con l'estensione di Azure; Rancher Fleet; Config Sync
- Strumento di promozione: un release writer nostro; Kargo; Argo CD Image Updater; GitOps Promoter; Cloud Deploy
- Topologia: un hub per target con la produzione a parte; un solo hub per tutti i target; un motore per cluster; un hub per target con agent. Per la credenziale di un cluster RKE2 in un hub: un token memorizzato; il Connect gateway di Google
- Segreti: External Secrets con OpenBao; SOPS; Sealed Secrets
- Disposizione: due Application per tenant, una per la parte della piattaforma e una per il prodotto, con la revisione del chart presa dal file di release; una Application per tenant, con la stessa; una Application con una sola revisione del chart per tutti i tenant; una Application con una sorgente di release fissata
- Forma dei file di release: uno per tenant; uno per ring e stamp, con un file per tenant per le eccezioni
- Approvazione di una promozione: nella pipeline, prima di un commit firmato; una pull request, seguita da un commit di sigillo firmato

## Decisione

Opzione scelta: "chart Helm come artefatto OCI, applicato da Argo CD autogestito a partire da file di release firmati, con due Application per tenant e un release writer nostro", perché un solo digest nomina un'intera build, una sospensione porta a zero il workload in ogni livello, e il chart di un prodotto è applicato con un account che raggiunge solo il namespace del proprio tenant.

**Come è stata presa la decisione.** Il 2026-12-22 il decisore ha accettato, con le parole "ok vai", sei punti numerati e le scelte minori del design in blocco, non una per una. Due di essi vanno contro ciò che al decisore era stato presentato come raccomandato o premiato dal punteggio:

- *Una Application per tenant* (TR-D25 dell'ADR 0009 resta), contro la raccomandazione dell'autore di due. **Questo è valso fino al 2026-12-26**, vedi sotto. Tre condizioni: il digest o la versione del chart di ciascun tenant viene dal suo file di release, e questo è il primo controllo della dimostrazione locale; il server Git rifiuta i push non firmati dove il forge può; la procedura di ripristino rimane. Il primo controllo è stato superato il 2026-12-23, prima in un esperimento e poi nel pezzo eseguibile, quindi il punto è rimasto.
- *Il release writer*, contro la regola dei punteggi, che assegna la scelta a Kargo.

Il 2026-12-23 il decisore ha accettato, con le parole "si si vai pure", tre conseguenze che non erano in quel blocco (da O1 a O3, come raccomandate) e le 16 modifiche all'ADR 0006 e all'ADR 0009, presentate in un solo messaggio con i loro costi noti. Anche questo è stato un blocco, non una per una, e il decisore può ribaltare qualsiasi riga prima di accettare questo registro.

- *O1, approvazioni prima della produzione: sei in tutto.* TEST e PREPROD hanno un'approvazione ciascuno, accanto ai quattro passi in produzione. Il costo: sei per ogni release, per ogni normale build di patch e per ogni modifica della sola configurazione: almeno 156 all'anno con 26 release, ciascuna da una persona che non ha avviato la promozione, tagliato la release o scritto un suo commit. Non scelto: TEST automatico dopo DEV, cinque e 130.
- *O2, la migrazione è un semplice Job in una wave* invece dell'hook `PreSync` dell'ADR 0009. La ragione: dopo un file del tenant perso un hook aspetterebbe una credenziale che la stessa sync deve ancora creare, e un Job dell'ADR 0006 eseguito come hook ha bloccato la cancellazione della sua Application. La prima era un'inferenza quando è stata decisa; la dimostrazione del 2026-12-23 l'ha confermata (il tenant non era in esecuzione dopo 420 secondi) e ha mostrato un secondo caso, una ripresa, in cui l'hook è partito prima che al ruolo fosse consentito il login. Una sospensione non è una ragione, perché non renderizza alcuna migrazione. Il costo: cambia una riga accettata dell'ADR 0009, ciò che era stato eseguito con l'hook andava dimostrato di nuovo (fatto in parte il 2026-12-23; ADR 0009 elenca che cosa è stato mostrato di nuovo e che cosa no), e il successivo tema sui database è vincolato. Un costo visto solo nella dimostrazione: dopo la riparazione dei dati di una migrazione fallita, il Job ha richiesto 1186 secondi e un tentativo incrementato, l'hook 90 secondi; con `retry.refresh: true`, in una seconda esecuzione, il Job ne ha richiesti 42. Con entrambe le forme la parte del prodotto di una sospensione aspetta una migrazione in esecuzione o in fase di ritentativo. Dopo la separazione il Job sta nella Application del prodotto, e la parte della piattaforma, che chiude il login, non la aspetta. Non scelto: mantenere l'hook.
- *O3, `tenant-manager` può avviare una sync in una finestra chiusa* di un tenant premium, usata solo per una sospensione o una purge; una ripresa o un cambio di livello aspetta la finestra. La ragione: TR-D25 prevede una sync manuale "by the control plane". Il costo: un diritto di scrittura sulle Application per un componente che fino ad allora poteva solo leggerle; il limite a due usi è nel suo codice e non nel diritto; e una sync applica anche una release in attesa. Dopo la separazione sono al massimo due sync, una per ciascuna Application. Non scelto: una persona nominativa, con registrazione.

**Il 2026-12-26 la disposizione è diventata di due Application per tenant**, la prima raccomandazione dell'autore. Questo è stato deciso con l'approvazione anticipata dei design data dal decisore e non confermato riga per riga.

*La ragione.* Con una sola Application i due chart erano applicati con l'account proprio di Argo CD, che raggiunge le credenziali di tutti i tenant. Solo controlli sul contenuto tenevano il chart di un prodotto lontano da esse. Argo CD sceglie l'account in base [al progetto e alla destinazione di una Application](https://github.com/argoproj/argo-cd/blob/v3.6.7/docs/operator-manual/app-sync-using-impersonation.md), non in base alla sorgente. Quindi un account adatto a un prodotto richiede una Application propria.

*I tre difetti* per cui le due Application erano state scartate, e che cosa risponde a ciascuno:

- *Un file del tenant perso lasciava il workload senza le sue protezioni.* La negazione della rete, la quota, i limiti e l'account del prodotto ora sopravvivono alla Application della piattaforma, e la Application del prodotto cancella ciò che ha creato.
- *Una purge incontrava sessioni aperte.* Una purge ora parte solo quando la sospensione è applicata in entrambe le Application e non resta alcun Pod. Un Job del chart del tenant termina le sessioni ancora aperte sul server.
- *Le due parti dovevano concordare sul cluster.* Entrambe lo prendono dallo stesso file del tenant verificato.

*Fissato insieme*: l'impersonation può essere usata anche se Argo CD la chiama beta; un cambio di livello di un tenant con un prodotto è rifiutato finché non è costruito un passo a sé; una purge aspetta l'ultimo Pod, senza modo di aggirarlo, e il servizio può elencare i Pod nei namespace dei tenant; l'esempio `reference/gitops-promotion/` mantiene una sola Application, perché dimostra il generator, il writer e le firme, che non sono cambiati.

Questo registro è proposto. **Modifica l'ADR 0006 e l'ADR 0009**: le 16 modifiche vi sono state scritte il 2026-12-23, e 10 di esse sostituiscono, restringono o ampliano una regola già accettata. Ciò che chiedono a `tenant-manager`, al chart del tenant e all'ApplicationSet è stato costruito lo stesso giorno in `reference/control-plane`, `reference/charts` e `reference/gitops`, tranne un secondo cluster di gestione.

**Che cosa è stato eseguito, con una Application per ogni tenant.** Il 2026-12-23, su un solo cluster locale con Argo CD v3.6.7: prima un esperimento usa e getta sul generatore, poi il pezzo eseguibile, `task ref:gitops-promotion`, uscito con 0 con i controlli da G1 a G11 superati (`reference/gitops-promotion/RESULTS.md`). Ha un piccolo prodotto fittizio con un workload e una migrazione, uno script al posto di `tenant-manager`, un chart del tenant fittizio e un solo Argo CD per due hub. Ha confermato il meccanismo e cambiato quattro aspettative:

- *Una sospensione non termina un'istruzione in esecuzione.* Un workload con 20 sessioni, inattive tra istruzioni brevi, è arrivato a nessun Pod e nessuna sessione. Un'istruzione lunga era ancora in esecuzione 60 secondi dopo la fine del suo Pod, con i login già rifiutati; può anche essere una scrittura, e blocca l'eliminazione del database in una purge.
- *Una sync che viene ritentata conserva i commit con cui è partita.* Una sospensione registrata dopo tre tentativi falliti è stata applicata dopo 1089 secondi; con `retry.refresh: true` nell'ApplicationSet, dopo 100. L'esempio e gli ApplicationSet della piattaforma lo impostano dal 2026-12-23.
- *Dopo un sigillo* una sospensione in attesa è stata applicata dopo 805 secondi; con `retry.refresh: true`, nella seconda esecuzione, dopo 98. L'ApplicationSet si era ripreso dopo 33 secondi in quell'esecuzione e dopo 817 in una precedente.
- *Il chart del prodotto rifiuta un file del tenant con una chiave che non conosce*, il che ferma gli aggiornamenti del prodotto: un nuovo campo del file del tenant deve prima essere accettato da ogni chart del prodotto in uso (inferenza).

`tenant-manager` e il vero chart del tenant sono stati eseguiti il 2026-12-24 (`task ref:control-plane`, exit 0, `reference/control-plane/RESULTS.md`), e di nuovo il 2026-12-25, commit `edcf920`, con il recinto com'era allora. **Tutte queste esecuzioni sono della disposizione precedente alla separazione**; che cosa la separazione deve mostrare è sotto "Conferma". I suoi casi lenti e di errore sono stati superati in entrambi i giorni (`task ref:control-plane-failures` o il suo script): un tenant trattenuto da una finestra chiusa, l'unica sync che il servizio può avviare, nessuna purge prima di una sospensione applicata, una purge e un cambio di livello che un'istruzione o un prodotto connesso non hanno bloccato. Le finestre sono state impostate su un tenant standard in `test`. Non provati: con quel servizio, una release in produzione e la finestra di un tenant premium; qualsiasi forge; diversi hub o cluster; qualsiasi cloud.

**Deciso dall'[ADR 0014](/adr/0014-schema-change-and-rollback.md) e non costruito nella piattaforma (2026-12-24).** Le parti qui sotto enunciano queste regole, e il release writer, il chart di prodotto di esempio e il chart del tenant di `reference/` non le seguono ancora: i limiti e i codici di uscita della migrazione, e il CronJob per il lavoro lungo; commit di al massimo 10 tenant attivi, senza alcuno dopo un fallimento (oggi un solo commit contiene l'intera ondata, ed esclude solo un tenant in purge); una release alla volta dopo una ripresa o un rifiuto, e la via di ritorno da una build ritirata; la release precedente e i login nel file di release, e i login applicativi creati a partire da essi; l'ultimo file valido per un tenant rifiutato, Costruito dal 2026-12-26: il writer non scrive nulla per un tenant il cui livello sta cambiando. `reference/database-releases/` ne ha un esempio, sovrapposto ai chart di `reference/gitops-promotion/`. Ciò che il suo writer fa con gruppi di 10, un tenant sospeso e una build ritirata è stato eseguito solo in test senza cluster.

- **Pacchetto.** Un chart Helm per build, con la versione del prodotto, tenuto nel repository del prodotto. Il chart contiene i digest delle immagini, nomina le immagini solo per digest e solo dai repository del prodotto o dal mirror delle immagini approvate ([ADR 0013](/adr/0013-pipelines-and-software-supply-chain.md)), ed è [referenziato per digest](https://helm.sh/docs/topics/registries/).
- **Motore.** Argo CD, pull, autogestito su ogni target. Ottiene 390, come Flux, quindi decide il solo tema: l'ADR 0006 chiede di verificare un commit [e tutti i suoi antenati](https://argo-cd.readthedocs.io/en/stable/user-guide/source-integrity-git-gpg/), mentre Flux documenta [la testa e il tag](https://fluxcd.io/flux/components/source/gitrepositories/), e Argo CD è già dimostrato qui (`reference/control-plane/RESULTS.md`).
- **File di release.** Uno per tenant e prodotto, come nell'ADR 0009, in `<product>-releases` per DEV, TEST e PREPROD e in `<product>-releases-prod` per la produzione. Il release writer è l'unico a scrivere, con una chiave per ciascun repository. `<product>-environments` conserva la configurazione, modificata tramite pull request; il writer la copia, con il suo commit, nel file di release. Il server Git deve rifiutare, su `main` di entrambi i repository di release, ogni file tranne i file di release e la registrazione dei passi: con un `.argocd-source.yaml` firmato Argo CD v3.6.7 ha applicato un oggetto scelto dall'autore (2026-12-23), come l'ADR 0006 registra per il repository dei tenant. Il file del tenant e il file di release sono letti prima dei valori propri del chart, così che questi non possano scavalcarli, e lo schema del chart rifiuta altre chiavi. Il pezzo eseguibile ha entrambe le regole, per un semplice server Git.
- **Due Application.** `tenant-<id>` applica il chart del tenant della piattaforma con i valori del file del tenant, nel progetto `tenants`. `tenant-<id>--product` applica il chart del prodotto con i valori del file del tenant e del file di release, nel progetto `products`, la cui sola destinazione sono i namespace `tenant-*`. Per la seconda il generatore fonde i due repository su ambiente, identificatore e generazione, che sono campi piatti di entrambi i file, e fornisce il cluster e il digest del chart. Un tenant senza file di release riceve un chart segnaposto vuoto, quindi la sua seconda Application c'è sempre: una mancante significherebbe sia "nulla gira" sia "non ancora creata". Il segnaposto fallisce se esiste un file di release proprio per quel tenant e quella generazione, così che una release in attesa si veda. La migrazione del prodotto è un semplice Job in una wave prima del suo workload (O2). Ha i limiti e i codici di uscita dell'ADR 0014; il lavoro la cui durata dipende dai dati gira in un CronJob del chart del prodotto. Il chart di esempio qui ha una scadenza propria, e ancora né i codici di uscita né il CronJob; sono stati eseguiti in `reference/database-releases/`.
- **L'ordine tra le due.** Le wave non vanno da una Application all'altra. *Chiudere* non richiede un ordine: un solo commit, e ogni parte segue da sé. *Aprire* richiede due commit firmati. Il primo file del tenant dice `productWaits: true`, con il quale il chart del prodotto non renderizza alcun Pod né alcun Job. `tenant-manager` toglie il campo quando ha visto applicata la parte della piattaforma proprio a quel file. Un secondo blocco non richiede alcun servizio: il Secret con la credenziale di database esiste solo per un tenant aperto ed è creato dopo il Job di provisioning, e [un container non parte prima che il suo Secret ci sia](https://kubernetes.io/docs/concepts/configuration/secret/).
- **Che cosa tiene al suo posto il chart di un prodotto.** Tre confini, uno dietro l'altro.
  - *L'account.* Argo CD scrive la Application del prodotto come `product-deployer`, un account del namespace del tenant, con cinque verbi su otto tipi lì e nulla altrove. È l'impersonation di Argo CD, [beta dalla v3.5.0 e ancora beta nella v3.6.7](https://github.com/argoproj/argo-cd/blob/v3.6.7/docs/operator-manual/app-sync-using-impersonation.md): l'API è detta stabile, i dettagli possono cambiare. È una sola impostazione per tutte le Application, quindi ogni progetto deve nominare un account. Senza, una sync fallisce, ma una cancellazione gira con i diritti propri del controller (letto nel sorgente di Argo CD). Un test su tutti i file di progetto lo controlla.
  - *`product-fence`*, una admission policy per quell'account. I diritti conoscono i tipi, non i nomi né il contenuto. Perciò la policy gli lascia toccare solo gli oggetti con il tracking id della sua stessa Application, e rifiuta un Service raggiunto dall'esterno, un owner, un finalizer, un hook, una sync option, una priority, e un Pod che gira con un account della piattaforma.
  - *`tenant-fence`*, per ciò che Argo CD scrive con il proprio account. Resta per la Application della piattaforma, che scrive dove stanno le credenziali di tutti i tenant, da un repository che non è verificato: ogni oggetto deve essere ciò che crea il chart del tenant, campo per campo. Non ha più alcuna regola per un prodotto. **Se l'impersonation viene spenta, gli oggetti di un prodotto arrivano come del controller e sono rifiutati, non lasciati passare.** La policy sulle cancellazioni lascia che Argo CD cancelli solo ciò che ha un tracking id, e mai il database di un tenant. `FailOnSharedResource=true` negli ApplicationSet fa fallire una sync prima che scriva sopra un oggetto di un'altra Application (letto nel sorgente di Argo CD).
  - *Che cosa nessuno di essi ferma*: un prodotto che danneggia il proprio tenant entro i propri oggetti, o monta un qualsiasi Secret del proprio namespace; gli operatori, gli amministratori, o chi può modificare il repository della piattaforma. `tenant-fence` è legato ai campi che una versione di CloudNativePG compila. I file sono in `reference/gitops/fence/`.
- **I tenant esistenti** sono passati alla nuova disposizione, un hub alla volta, da uno script con un plan, un apply e una via di ritorno (`reference/gitops/split/`). Sposta il tracking id di Argo CD esattamente sugli oggetti del prodotto mentre l'hub è chiuso, così che nulla sia creato di nuovo e nessuna migrazione giri una seconda volta. Due cose vengono prima di tutto il resto: il recinto del passaggio, perché quello vecchio rifiuta il nuovo chart del tenant e quello nuovo rifiuta un prodotto nella Application del tenant; e le sync window del progetto `tenants`, scritte anche in `products`. Mentre l'hub è chiuso nessuno può sospendere un tenant. I passi sono [nel capitolo](/02-delivery/packaging-gitops.mdx#cambiare-disposizione-a-un-hub-in-funzione).
- **Hub e cluster.** Ogni `tenant-manager` ha un proprio repository dei tenant, e un hub legge solo quello. La destinazione di entrambe le Application è il campo `cluster` del file del tenant. In un hub separato dal cluster dei suoi tenant, i progetti e le policy devono nominare account che esistono in quel cluster, e l'identità dell'hub ha bisogno del diritto di impersonate: UNVERIFIED su AKS, GKE e RKE2. **Un tenant che cambia cluster dentro un hub non è progettato**, e non esiste modo di aggirare il problema a mano, perché `tenant-manager` è l'unico a scrivere il file. Un tenant che passa a un altro hub ([ADR 0018](/adr/0018-moving-between-providers.md)) tiene la sua build: durante lo spostamento il release writer non scrive nulla per lui, e il suo primo file di release nella destinazione ha il digest del chart che il suo file del tenant nomina. Se l'hub non ha una registrazione firmata di quel digest, questo tenant è saltato con un allarme e gli altri vanno avanti. Finché l'ADR 0006 non è completato non c'è passaggio a premium su un cluster dedicato né ribilanciamento tra stamp.
- **Sospensione e purge.** Un solo commit chiude entrambe le parti, senza un ordine: il chart del prodotto porta ogni workload a zero, e il chart del tenant chiude il login o mette a dormire il server premium. Il login può chiudersi per primo; il prodotto allora registra errori per un momento. Una sospensione conta come applicata solo quando è applicata in entrambe. Il writer non fa avanzare un tenant che non è attivo; dopo una ripresa, o una volta risolto un rifiuto, fa avanzare il tenant una release alla volta, e da una build ritirata torna prima alla `previous` di quella release. Un'istanza premium gestita risponde ancora a chiunque possieda una credenziale. Una purge è registrata con un commit solo dopo che una sospensione è stata applicata **e non resta alcun Pod nel namespace del tenant**, perché un namespace che termina toglie le sue network policy senza aspettare i Pod. Non c'è modo di aggirarlo: una persona termina il Pod. Dopo 30 minuti il servizio segnala la purge in attesa.
- **Da una build ai suoi digest.** Il chart di una versione è la registrazione di quella build: contiene il commit e i digest delle immagini. Il file di release ripete versione, commit e digest del chart, e il writer rifiuta una mancata corrispondenza. Nomina anche la release precedente e i login da conservare, quattro al massimo, a partire dai quali il chart del tenant crea i login applicativi; dopo un passaggio in avanti concluso bene un commit successivo lascia solo i due di quel passaggio. Un tenant rifiutato riottiene l'ultimo file la cui esecuzione è terminata con 0, e nessuna release è registrata con un commit durante un cambio di livello. Ogni chart di prodotto a cui un tenant può tornare accetta questi campi una release prima. Per le immagini il writer costruito qui confronta un solo digest, quello dell'applicazione: con diverse immagini le altre non sono né confrontate né segnalate, e il controllo va prima esteso.
- **Primo file, ultimo file e file perso.** Un tenant diventa ready senza un file di release, con il segnaposto nella sua seconda Application; il writer aggiunge poi il primo, mai mentre il file del tenant ha `productWaits` o un cambio di livello, e rimuove l'ultimo solo dopo il commit firmato di un offboarding completato. **Un file di release di un'altra generazione o di un altro ambiente rimuove il prodotto di un tenant in esecuzione** (visto nell'esperimento), quindi il writer rifiuta di scriverne uno. Un file del tenant perso porta via entrambe le Application. La negazione della rete, la quota, i limiti e l'account del prodotto restano finché non se ne va il namespace, così che un Pod che sta ancora terminando non abbia rete invece di averne una aperta; i database rimangono. La Application del prodotto se ne va solo dopo che una sync in corso, e i tentativi di una fallita, sono terminati. Il chart del prodotto non può contenere un volume claim, che il pruning cancellerebbe.
- **Promozione.** Una persona approva ogni passo nell'environment protetto della pipeline: TEST, PREPROD e quattro passi in produzione, sei approvazioni in tutto (O1). Una modifica della sola configurazione richiede gli stessi passi; come venga trasportata per una build già in rollout non è progettato. Il job deve mostrare a chi approva la differenza e le evidenze prima dell'approvazione; questo non è costruito, e il writer elenca i suoi file solo dopo. Chi approva non ha avviato la promozione, non ha tagliato la release e non ha scritto commit in essa. Il writer poi verifica la firma e la provenienza del chart e di ogni immagine, e il risultato della scansione di ogni immagine ([ADR 0013](/adr/0013-pipelines-and-software-supply-chain.md); non ancora costruito nel writer), controlla le evidenze per quel digest, lo copia sui tenant attivi dell'ondata, al massimo 10 per commit e senza ulteriori commit dopo un fallimento, e firma ogni commit, che nomina chi ha approvato e, quando quel controllo esisterà, l'indirizzo e l'hash dell'indice delle evidenze. Una pull request è possibile solo con [un commit di sigillo firmato](https://argo-cd.readthedocs.io/en/stable/user-guide/source-integrity-git-gpg/) dopo il merge, perché [è il forge a scrivere il commit finale](https://learn.microsoft.com/azure/devops/repos/git/branch-policies?view=azure-devops); non è scelta.
- **DEV.** Ogni merge manda uno snapshot in DEV senza una persona; il writer lo accetta solo lì.
- **Stato degli hub.** Un job in sola lettura su un runner di pipeline all'interno di ogni cluster di gestione dice al writer quando un passo è sincronizzato e sano. Un sito disconnesso ha bisogno di un writer proprio.
- **Correzione critica.** Come nell'ADR 0009, un operatore nominativo la rilascia subito, con registrazione, ed è approvata dopo, entro la fine del giorno lavorativo successivo. Con la pipeline fuori servizio lo script gira offline con una chiave di emergenza che si apre solo con due persone. La chiave di emergenza ha un uso in più: il rifiuto di uno spostamento la cui destinazione è perduta (ADR 0018).
- **Ripristino.** Dopo un commit non firmato in un repository di **release** due persone aggiungono un sigillo con la chiave di emergenza. Dopo un sigillo o un rilascio offline il writer rifiuta di lavorare finché una persona non esegue `adopt`, che vi mette sopra un commit del writer. Argo CD non riprende subito: vedi "Che cosa è stato eseguito". In un repository dei **tenant** un sigillo funziona solo con la nuova chiave propria del servizio, quando quella chiave viene sostituita: Argo CD l'ha accettato, due persone hanno confermato la nuova head, e la sospensione in attesa è stata applicata (2026-12-25, F3 in `reference/platform-recovery/RESULTS.md`; la prova che l'ha preceduta è [nel capitolo](/04-business-continuity/platform-recovery.mdx#le-chiavi-dopo-un-furto)). La chiave di emergenza non apre quel repository. Con la chiave del servizio invariata il commit estraneo si rimuove, come dice l'ADR 0011, riportando indietro il branch a mano, e non è scritta alcuna procedura in merito.
- **Dopo un furto, e a una ricostruzione** ([ADR 0017](/adr/0017-recovery-of-the-platform.md)). *Una chiave del servizio rubata*: il suo id esce subito da entrambi i progetti Argo CD e la sua credenziale di push è ritirata; due persone leggono la storia e annullano le modifiche del ladro; solo allora il sigillo con la nuova chiave. Sul cluster un commit con la vecchia chiave è stato rifiutato **dopo** l'uscita del suo id; che cosa fa un commit prima di allora, e il ritiro della credenziale, non sono stati provati. *Un allarme* sulla condizione `ComparisonError` di Argo CD, durante la quale `Synced` e `Healthy` restano accesi, accanto a quello sull'ApplicationSet (deciso, non costruito). *Un hub ricostruito parte con la sync spenta per tutto*, e la sync si accende solo dopo il confronto firmato (visto, P2 e P3, con una sola Application). Ora il sync è spento in entrambi i progetti; `tenants` si apre per primo, e la finestra di un prodotto se ne va quando il suo tenant è sincronizzato. *Il repository della piattaforma è firmato e richiede due revisori* (deciso, non costruito).
- **Topologia.** Un hub per target, con la produzione su un proprio cluster di gestione. Pareggia a 365 con un motore per cluster, la regola del pareggio non risolve, ed è scelta perché l'ADR 0006 esegue già il motore e `tenant-manager` su un cluster di gestione per target. Verso RKE2 l'hub conserva un token memorizzato; il Connect gateway lo eviterebbe e non è scelto, per le ragioni indicate tra le opzioni.
- **Segreti.** External Secrets che legge OpenBao, come nell'ADR 0003. Nessun segreto è conservato in Git, cifrato o no.
- **Rollout all'interno di un tenant.** Un rolling update. Argo Rollouts è per i servizi con abbastanza traffico da misurare; il suo rollback [non tocca Git](https://argo-rollouts.readthedocs.io/en/stable/FAQ/).

**Come si leggono i punteggi.**

- Packaging: Helm 380, Kustomize 290, Helm con patch successive 260, Helm espanso da Kustomize 250. La falla critica di dicembre riguarda sia Helm sia Kustomize. Dopo l'aggiornamento che la corregge, fatto sul banco di prova il 2026-12-22, i due hanno 410 e 350; nella lettura peggiore per Helm 380 e 350, un vantaggio che alcuni pesi ribaltano. Helm si regge su un digest per build e un file di valori per tenant.
- Motore: Argo CD 390, Flux 390, ciascuno con l'estensione di Azure 360; Fleet (390) e Config Sync (345) non superano il vincolo sulle firme dei commit.
- Strumento di promozione: release writer 345, Kargo 320, Cloud Deploy 285, Image Updater 225, GitOps Promoter 210. Sui criteri in cui entrambi hanno una fonte Kargo ha 160 e il writer 140, quindi il writer non è ammissibile e **secondo la regola vince Kargo**. Il writer è scelto per due giudizi: Kargo non sostituirebbe il nostro codice per il train, le finestre, il primo e l'ultimo file e la regola su chi approva; e i file restano gli stessi se Kargo arriva in seguito. Neppure il vantaggio di Kargo su Cloud Deploy, 35 punti, è solido.
- Topologia: hub per target 365, motore per cluster 365, hub con agent 315, un solo hub 255.
- Segreti: External Secrets 375, Sealed Secrets 315, SOPS 300.

### Conseguenze

- Positivo, perché una sospensione porta a zero il workload in ogni livello, il che nella dimostrazione ha chiuso le sue sessioni inattive sul database.
- Negativo, perché non termina un'istruzione in esecuzione, e nulla di progettato lo fa: deve farlo un amministratore. In una purge un Job del chart del tenant termina le sessioni del ruolo del tenant, con la credenziale di quel ruolo. `client_connection_check_interval` ha terminato una di queste istruzioni nella dimostrazione, impostato nella sua sessione; impostato sul ruolo di un tenant non è stato provato.
- Positivo, perché il login di un tenant sospeso si chiude senza aspettare la sync del prodotto, migrazione e tentativi compresi.
- Negativo, perché il workload va a zero solo quando quella sync è terminata, senza limite finché la migrazione non ha una scadenza: circa 18 minuti nel caso più lungo della dimostrazione che non coinvolgeva un commit non firmato, con una sola Application. Fino ad allora le sessioni aperte proseguono, scritture comprese: chiudere il login ne rifiuta solo di nuove.
- Negativo, perché un solo commit non firmato tra i file di release ferma la parte del prodotto di ogni tenant che il repository serve, in produzione su tutti e tre i target insieme, finché due persone non lo sigillano e per alcuni minuti dopo. Non esce alcuna release e nessun workload va a zero. La parte della piattaforma prosegue, quindi una sospensione chiude il login o mette a dormire il server premium, ma non conta come applicata, e nessuna purge parte. In un incidente una persona termina a mano i Pod e le sessioni aperte.
- Positivo, perché un solo digest in un commit firmato nomina il chart, e attraverso di esso ogni immagine.
- Positivo, perché un file del tenant perso porta via il workload e lascia le sue protezioni: un'interruzione, non una perdita di isolamento.
- Negativo, perché la finestra di un tenant premium ritarda anche le modifiche proprie del control plane, che passano con una sync manuale registrata (TR-D25): `tenant-manager` può avviarne una in ciascuna Application, solo per una sospensione o una purge (O3), un diritto il cui limite è nel suo codice, anche se una admission policy lo restringe alle revisioni già confrontate, e una sync applica anche una release in attesa.
- Negativo, perché `ready` nell'ADR 0006 ora include il prodotto: un tenant ripreso o ripristinato con un prodotto guasto diventa `failed`, e nulla distingue la salute del prodotto da quella del tenant.
- Negativo, perché una finestra deve trattenere entrambe le Application per nome, `tenant-<id>` in `tenants` e `tenant-<id>--product` in `products`. Se differiscono, una release può raggiungere il prodotto fuori dalla sua finestra, e il servizio si limita ad avvisare.
- Negativo, perché un tenant con un prodotto non può cambiare livello finché non è costruito un passo successivo. Per un prodotto che nomina il proprio server come costante, come l'esempio qui, il cambio terminava senza un database mentre il tenant mostrava `ready`. Un'installazione il cui prodotto rilegge il Secret montato poteva cambiare livello prima, e deve aspettare.
- Negativo, perché il confine tra un prodotto e la piattaforma poggia su una funzionalità che Argo CD chiama beta. Spenta o guasta, si chiude: la sync del prodotto fallisce o è rifiutata. L'unico buco è la cancellazione in un progetto che non nomina alcun account.
- Negativo, perché le Application sono il doppio, e quanto costino in memoria e tempo non è misurato; e perché ogni apertura di un tenant richiede un commit firmato in più.
- Neutro, perché `tenant-manager` e il chart del tenant supportano i file di release dal 2026-12-23 e le due Application dal 2026-12-26, fuori dal pezzo eseguibile di questo registro: il campo ambiente, il controllo di una sospensione prima di una purge, lo stato di trattenuto, il rifiuto di una modifica di `cluster` e il digest del prodotto. Lo stato di trattenuto è stato eseguito sul cluster il 2026-12-24.
- Negativo, perché il chart del tenant della piattaforma è ancora letto da `main`, non firmato, per tutti i tenant: una sua modifica raggiunge ogni tenant di un hub insieme e salta i ring. La firma e due revisori sono decisi e non costruiti (ADR 0017).
- Negativo, perché la regola sui file sta in ciascun forge e non è stata provata su nessuno. UNVERIFIED: che un forge possa consentire solo un elenco di percorsi, e che l'identità stessa del writer non possa aggirare la regola; dove può, chi possiede la credenziale e la chiave del writer può far applicare qualsiasi oggetto che il progetto consenta.
- Positivo, perché il chart di un prodotto non può creare, modificare né cancellare un oggetto della piattaforma o di un altro tenant, qualunque cosa il release writer abbia lasciato passare: il progetto, il diritto del suo account e `product-fence` lo rifiutano ciascuno.
- Negativo, perché tutti i tenant di un hub condividono un solo repo-server: in [una falla critica corretta nella v3.6.7](https://github.com/argoproj/argo-cd/security/advisories/GHSA-32j2-vqvw-hj3m) l'accesso in push a un repository osservato bastava per eseguire comandi al suo interno, vincendo una race. Chiunque possa fare push di un file di release è considerato affidabile dall'intero hub.
- Negativo, perché il writer ha bisogno di un runner in ogni cluster di gestione per leggere lo stato dei suoi tenant, il tipo di accesso che il pull era stato scelto per evitare, anche se solo in lettura.
- Negativo, perché Argo CD avverte che [50 o più applicazioni su un solo repository](https://argo-cd.readthedocs.io/en/stable/operator-manual/high_availability/) possono rallentarlo, e centinaia di tenant, con due Application ciascuno, la superano.
- Negativo, perché il release writer è codice sul percorso di ogni release, e chi controlla esso o il suo runner può rilasciare senza approvazione.
- Negativo, perché parti del contratto dell'ADR 0009 non sono soddisfatte: un arresto automatico all'interno di un'ondata, l'approvazione di un tenant con una scadenza, un vincolo su un sito disconnesso privo di un proprio writer, e lo stesso comportamento dimostrato su ogni target.
- Negativo, perché una migrazione fallita non può essere rieseguita per ogni tenant: `promote --again` rifiuta un tenant premium, e qualsiasi tenant una volta che è partita una build successiva. Un tenant così mantiene la sua vecchia build finché non lo raggiunge una più recente.
- Negativo, perché l'approvazione scaduta di un'emergenza ferma il passo normale successivo ma non un'altra emergenza, quindi una build può superare ogni passo senza approvazione.
- Negativo, perché se Git è fuori servizio mentre il motore è in esecuzione, non esiste un modo dimostrato per modificare un tenant.
- Negativo, perché Argo CD autogestito è [fuori dal supporto di Azure](https://learn.microsoft.com/azure/aks/integrations), e SUSE elenca [un pacchetto](https://apps.rancher.io/applications/argo-cd) senza dichiarare condizioni di supporto.
- Negativo, perché Argo CD richiede aggiornamenti tempestivi: la v3.6.4, su cui sono girate le prime dimostrazioni, ha la falla citata sopra; il banco di prova è passato alla v3.6.7 il 2026-12-22.
- Negativo, perché un commit non firmato nel repository dei tenant blocca ancora tutto, in entrambe le Application, come nell'ADR 0006.
- Neutro, perché l'ADR 0006 ora dice come un hub trova i suoi tenant e il loro cluster, e uno spostamento verso un altro hub è nell'ADR 0018.

### Conferma

- `task ref:gitops-promotion`, sulla macchina `cad`, exit 0 il 2026-12-23. Il suo primo controllo, G1: due tenant eseguono due digest di chart, una modifica firmata a un file di release sposta solo quel tenant, e un tenant senza file di release riceve il segnaposto. Controlli negativi: con il digest fisso nel template la stessa modifica del file non sposta nessuno, e una modifica del template li sposta entrambi; una modifica non firmata non sposta nessuno e non manda nessuno sul segnaposto.
- Lo stesso task, da G2 a G11: gli stessi digest in due ambienti; una sospensione dietro un commit non firmato, il sigillo, `adopt` e la promozione successiva del writer; una sospensione con 20 sessioni; una migrazione fallita; una purge e un identificatore che ritorna; un file del tenant perso; una finestra chiusa con una sync manuale; un evento per deployment; una modifica a mano e un cluster non consentito; il rifiuto di `.argocd-source.yaml` e di ogni altro file estraneo.
- `task release-files:check` (senza cluster), exit 0 il 2026-12-23, 56 test, e 80 quella sera con quelli aggiunti da allora: il formato di un file di release, la corrispondenza tra file e chart, una promozione con digest identici e la firma giusta, i rifiuti del writer, tra cui un file di un'altra generazione o di un altro ambiente, il percorso di emergenza con la sua scadenza, lo snapshot limitato a DEV, e ogni workload a zero nel chart di un tenant sospeso. Fa parte di `task verify` (PG-D8).
- `task ref:control-plane`, sulla macchina `cad`, exit 0 il 2026-12-24 e il 2026-12-25 (commit `edcf920`): la disposizione con una sola Application, con il vero `tenant-manager` e il vero chart del tenant, un prodotto promosso dal release writer, la sua sospensione e il suo ritorno, e una purge solo dopo una sospensione applicata.
- `task ref:control-plane-failures`, i casi lenti e di errore da C1 a C6, con una sola Application: tutti e sei superati in una sola esecuzione il 2026-12-24 e in un'altra il 2026-12-25 (commit `edcf920`, exit 0). Prima di ciò, il 2026-12-24, erano stati superati in due esecuzioni. La prima ha superato da C1 a C3 e si è fermata a C4 con exit 201, per un errore dello script di controllo; la seconda, `check-failures.sh C4` con lo script corretto, ha superato da C4 a C6 con exit 0.
- Per la disposizione con due Application, senza cluster e parte di `task verify`: `task release-files:check` (ogni set con il suo progetto, le sue sorgenti e i suoi nomi; ogni progetto nomina un account per ciascuna delle sue destinazioni; il diritto dell'account del prodotto è l'elenco dei tipi del release writer, non di più; il plan del passaggio), `task charts:check` (entrambe le policy contro i chart, renderizzati in ogni stato) e `task services:test` (una parte pending, per ogni regola che le chiede entrambe).
- Per la disposizione con due Application, sulla macchina `cad`:
  - TODO-RUN: task ref:gitops-bootstrap
  - TODO-RUN: task ref:control-plane
  - TODO-RUN: task ref:control-plane-failures
  - TODO-RUN: task ref:product-application
  - TODO-RUN: task ref:product-changeover
- Revisione di ogni modifica agli ApplicationSet: i progetti sono fissi; il generatore fornisce solo l'ambiente, l'identificatore, la generazione, il cluster e il digest del chart.
- `task content:lint` passa su questo ADR e sul capitolo.

## Pro e contro delle opzioni

### Chart Helm come artefatto OCI

- Positivo, perché ha una versione e un digest, e lo conservano [ACR](https://learn.microsoft.com/azure/container-registry/container-registry-helm-repos), [Artifact Registry](https://docs.cloud.google.com/artifact-registry/docs/helm) e [Harbor](https://goharbor.io/docs/main/working-with-projects/working-with-oci/working-with-helm-oci-charts/).
- Negativo, perché i template vanno renderizzati per essere rivisti, [Config Sync](https://docs.cloud.google.com/kubernetes-engine/config-sync/docs/how-to/sync-helm-charts-from-artifact-registry) non supporta l'intero ciclo di vita di Helm, e Helm 3 è [fuori supporto](https://helm.sh/blog/helm-4-released), quindi serve Helm 4.

### Kustomize in Git

- Positivo, perché i manifest sono semplici. La falla critica di dicembre ha riguardato anch'esso.
- Negativo, perché una build non ha un unico artefatto, e ogni tenant ha bisogno di un overlay.

### Helm espanso da Kustomize

- Negativo, perché è [un sottoinsieme limitato delle funzioni di Helm](https://kubectl.docs.kubernetes.io/references/kustomize/kustomization/helmcharts/), e in Argo CD richiede il flag citato in [un avviso critico](https://github.com/argoproj/argo-cd/security/advisories/GHSA-43vj-mr2c-f2gw).

### Helm con patch dopo il rendering

- Positivo, perché [Fleet](https://fleet.rancher.io/) combina i due. UNVERIFIED per Flux.
- Negativo, perché lega il pacchetto a un motore del genere e aggiunge un secondo strato da rivedere.

### Argo CD, autogestito

- Positivo, perché verifica l'intera storia ed è uguale su ogni target.
- Negativo, perché una sorgente che non supera la verifica ferma l'intera Application, e perché verifica [solo firme GnuPG](https://argo-cd.readthedocs.io/en/stable/user-guide/source-integrity-git-gpg/).

### Argo CD con l'estensione di Azure su AKS

- Positivo, perché è [generalmente disponibile su AKS](https://learn.microsoft.com/azure/azure-arc/kubernetes/tutorial-use-gitops-argocd) e Microsoft lo supporta.
- Negativo, perché su Arc è in anteprima e il team esegue comunque quello aperto altrove. UNVERIFIED: la versione di Argo CD che distribuisce.

### Flux, autogestito o con l'estensione di Azure

- Positivo, perché verifica ogni sorgente per conto proprio, anche con chiavi SSH, e [verifica artefatti OCI firmati](https://fluxcd.io/flux/components/source/ocirepositories/).
- Negativo, perché non è documentato alcun controllo degli antenati, e qui con esso non è stato dimostrato nulla.

### Rancher Fleet e Config Sync

- Positivo, perché Fleet è incluso in Rancher e Config Sync [in GKE](https://docs.cloud.google.com/kubernetes-engine/config-sync/docs/overview).
- Negativo, perché né il riferimento [di Fleet](https://fleet.rancher.io/reference/ref-crds) né quello [di Config Sync](https://docs.cloud.google.com/kubernetes-engine/config-sync/docs/reference/rootsync-reposync-fields) hanno un campo che verifichi un commit Git.

### Release writer nostro

- Positivo, perché il train, le finestre e la regola su chi approva richiedono comunque codice nostro, e un solo programma scrive allora il repository.
- Negativo, perché la regola dei punteggi non lo sostiene, il team lo scrive, lo testa e lo protegge, e deve leggere dall'esterno lo stato di ogni hub.

### Kargo

- Positivo, perché vince secondo la regola dei punteggi, e documenta stage ordinati, [un tempo di osservazione](https://docs.kargo.io/user-guide/how-to-guides/verification) e commit firmati.
- Negativo, perché la build aperta [non ha backport](https://docs.kargo.io/release-support), e le [finestre di promozione sono una funzione a pagamento](https://docs.kargo.io/user-guide/how-to-guides/promotion-windows).

### Argo CD Image Updater, GitOps Promoter, Cloud Deploy

- Positivo, perché Cloud Deploy è gestito, con approvazioni e log di audit, e gli altri due sono open source.
- Negativo, perché Image Updater reagisce alle nuove immagini e [consiglia di provarlo in ambienti non critici](https://argocd-image-updater.readthedocs.io/en/stable/); GitOps Promoter [lavora su un branch per ambiente](https://gitops-promoter.readthedocs.io/en/latest/); Cloud Deploy scrive in Git solo tramite [un esempio non supportato](https://github.com/GoogleCloudPlatform/cloud-deploy-samples/tree/main/custom-targets/git-ops) ed esiste presso un solo provider.

### Un hub per target, con la produzione a parte

- Positivo, perché si aggiornano pochi motori, e ogni sito disconnesso ha il suo.
- Negativo, perché l'hub detiene l'accesso ai suoi cluster, per impostazione predefinita [come amministratore del cluster](https://argo-cd.readthedocs.io/en/stable/operator-manual/security/), e su RKE2 con un token memorizzato.

### Connect gateway, per i cluster RKE2 di un hub

- Positivo, perché [raggiunge cluster fuori da Google Cloud](https://docs.cloud.google.com/anthos/multicluster-management/gateway), si può collegare [qualunque cluster conforme con nodi x86](https://docs.cloud.google.com/kubernetes-engine/multi-cloud/docs/attached/generic/how-to/attach-cluster), e [un articolo di Google del 2022](https://cloud.google.com/blog/products/containers-kubernetes/connect-gateway-with-argocd/) mostra un Argo CD centrale che lo usa senza token per cluster.
- Negativo, perché l'accesso ai nostri data center dipenderebbe da Google, con un [accesso in uscita](https://docs.cloud.google.com/kubernetes-engine/multi-cloud/docs/attached/generic/reference/cluster-prerequisites) che un sito air-gapped non ha, [10 stream attivi per progetto host della fleet](https://docs.cloud.google.com/kubernetes-engine/enterprise/multicluster-management/gateway/quotas) e [un costo](https://cloud.google.com/kubernetes-engine/pricing). L'articolo è l'unica fonte per Argo CD, e non è stata trovata alcuna affermazione che nomini RKE2.

### Un solo hub, un motore per cluster, un hub con agent

- Positivo, perché un solo hub è il minimo da gestire, e un motore per cluster ha la portata più piccola e nessuna credenziale centrale.
- Negativo, perché un solo hub raggiunge i cluster di tutti i provider; un motore per cluster significa uno in più da aggiornare per ogni tenant premium; gli agent di `argocd-agent` sono [ancora alla versione 0](https://github.com/argoproj-labs/argocd-agent/releases).

### External Secrets con OpenBao, SOPS, Sealed Secrets

- Positivo, perché con External Secrets in Git non c'è nulla di segreto e per autenticarsi [non è memorizzata alcuna credenziale statica](https://openbao.org/docs/auth/kubernetes/).
- Negativo, perché External Secrets [supporta solo la sua versione minor corrente](https://external-secrets.io/latest/introduction/stability-support/); SOPS e [Sealed Secrets](https://github.com/bitnami-labs/sealed-secrets) lasciano una chiave privata da proteggere in ogni cluster.

### Una Application per tenant, con la revisione del chart dal file di release

- Positivo, perché le wave ordinano l'intero tenant, il workload va insieme allo stato del tenant, ed è ciò che il decisore ha scelto il 2026-12-19 e ciò che è stato eseguito fino al 2026-12-25.
- Negativo, perché i due chart sono applicati con un solo account, così che solo controlli sul contenuto tengono il chart di un prodotto lontano dalle credenziali di tutti i tenant; perché una sola sorgente fallita ferma tutto per un tenant, sospensione compresa; e perché un file di release che non corrisponde al suo tenant rimuove il prodotto.

### Una Application con una sola revisione del chart, o con una sorgente di release fissata

- Negativo, perché una sola revisione sposta tutti i tenant insieme e salta i ring, e un riferimento fissato va spostato da qualcuno in un posto verificato.

### Due Application per tenant

- Positivo, perché il prodotto è applicato con un account del proprio namespace; e perché un commit di release non firmato, una migrazione che fallisce o un chart che non si renderizza bloccano solo il prodotto, mentre la parte della piattaforma prosegue.
- Negativo, perché nessuna wave ordina le due parti, quindi un'apertura richiede un secondo commit; perché le protezioni, la purge e le finestre richiedono ciascuna una regola propria; e perché serve l'impersonation, una funzionalità beta. Le prime verifiche del design hanno trovato difetti in ciascuno di questi punti; il design del 2026-12-26 vi risponde.

### Un file di release per tenant, contro uno per ring e stamp

- Positivo, perché un blocco, una correzione urgente e ciò che un tenant esegue si leggono in un solo file, ed è il meccanismo accettato per l'ADR 0009 (TR-D27).
- Negativo, perché qualcuno deve scrivere il primo file e rimuovere l'ultimo. Con un file per ring e stamp nessuno deve farlo, ma il ring e lo stamp devono scegliere il file, e che cosa faccia [un generatore Matrix](https://argo-cd.readthedocs.io/en/stable/operator-manual/applicationset/Generators-Matrix/) con un file mancante non è documentato.

### Approvazione nella pipeline, prima di un commit firmato

- Positivo, perché il commit su `main` è del writer stesso, firmato con una chiave di cui Argo CD si fida.
- Negativo, perché chi approva vede solo ciò che la pipeline mostra, e l'anteprima non è costruita.

### Una pull request, seguita da un commit di sigillo firmato

- Positivo, perché è il [flusso di riferimento di Microsoft](https://learn.microsoft.com/azure/azure-arc/kubernetes/conceptual-gitops-flux2-ci-cd), in cui il revisore legge la modifica con i manifest renderizzati.
- Negativo, perché nella maggior parte dei tipi di merge [è il forge a scrivere il commit finale](https://learn.microsoft.com/azure/devops/repos/git/branch-policies?view=azure-devops), senza una chiave considerata affidabile qui, quindi ogni merge blocca il repository finché non segue il sigillo (inferenza).

## Ulteriori informazioni

- Capitolo: [Packaging, GitOps e promozione tra ambienti](/02-delivery/packaging-gitops.mdx); il design è stato approvato il 2026-12-23.
- Fissato dall'[ADR 0014](/adr/0014-schema-change-and-rollback.md): `retry.refresh: true` nell'ApplicationSet, che il pezzo eseguibile attiva. Aperto per il decisore, dopo la dimostrazione: chi termina le istruzioni in esecuzione di un tenant sospeso, e con quale diritto. Fissato dall'ADR 0014: tornare a una build precedente è un'emergenza, tranne per riportare un tenant rifiutato alla build che esegue e per fare la prova con il tenant sintetico. Il writer qui non conosce ancora le due eccezioni.
- Correlati: [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md), [ADR 0004](/adr/0004-tenancy-model-and-compute-isolation.md), [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md), [ADR 0009](/adr/0009-tenant-release-rings-and-version-policy.md); [ADR 0010](/adr/0010-trunk-based-release-flow.md) (flusso di release), [ADR 0011](/adr/0011-repository-strategy.md) (repository), che lascia a questo registro il posto dei file di release.
- Firma di immagini e chart, SBOM, ammissione e wrapper delle pipeline: [ADR 0013](/adr/0013-pipelines-and-software-supply-chain.md); le migrazioni di database a una fase successiva.
- Da rivedere quando:
  - Argo CD modifica o ritira l'impersonation, oppure l'Argo CD di un provider non la offre (una Application per tenant con il recinto sul contenuto, la cui vecchia disposizione è conservata in `reference/gitops/split/one-application/`);
  - tutti i tenant sono su AKS ed è richiesto il supporto di Microsoft (l'estensione);
  - il decisore segue la regola dei punteggi, un contratto per Kargo è accettabile, o il writer diventa troppo grande per il suo team;
  - un tenant vieta un motore condiviso con accesso al suo cluster (un motore in quel cluster);
  - un test di carico mostra che centinaia di Application su un solo repository sono troppe.
- UNVERIFIED: l'impersonation da un hub verso un altro cluster; quanto costino il doppio delle Application; se Argo CD possa concedere l'avvio di una sync e nient'altro; il generatore con una testa non firmata nel repository dei tenant, o con due file con le stesse chiavi; se una sorgente usata solo per i valori sia verificata dopo la v3.6.4; il self-heal mentre una finestra è chiusa (mentre una sorgente era rifiutata, una riduzione manuale a zero non è stata annullata in 120 secondi); come GitHub firmi i commit di squash e di merge; se Azure Repos possa rifiutare commit non firmati; che cosa succeda ai vecchi oggetti quando cambia una destinazione.
