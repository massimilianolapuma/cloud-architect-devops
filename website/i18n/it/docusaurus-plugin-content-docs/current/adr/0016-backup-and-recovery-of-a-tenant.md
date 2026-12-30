---
doc_type: adr
title: Backup e ripristino di un tenant, sempre a fianco del database vivo, con backup bloccati e target che un'esercitazione ha misurato
status: proposed
date: 2026-12-24
deciders: Massimiliano La Puma
source_sha256: 050abe7d8acecfa3b15886824aad00ee872e6a9e31be30d87f5bd0916da12410
---

# ADR 0016: Backup e ripristino di un tenant, sempre a fianco del database vivo, con backup bloccati e target che un'esercitazione ha misurato

## Contesto e problema

Un tenant standard ha un database proprio su un server PostgreSQL condiviso, un tenant premium un server proprio ([ADR 0005](/adr/0005-tenant-data-isolation-model.md)). Namespace, configurazione e release si ricostruiscono da Git ([ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md), [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md)); i dati no. L'[ADR 0014](/adr/0014-schema-change-and-rollback.md) tiene il ripristino come ultimo dei quattro livelli di rollback, mai sopra il database vivo, e lascia aperto il modo di farlo. La domanda è come si fa il backup dei dati di un tenant e come li si riporta indietro, che cosa si può promettere al riguardo, chi può cancellare un backup e per quanto tempo un tenant cancellato vi resta.

## Fattori decisionali

- Si può raggiungere qualsiasi istante di una finestra dichiarata, e si perde poco.
- Un tenant torna indietro senza toccare gli altri.
- Né un operatore né qualcuno con i diritti di un operatore può cancellare i backup.
- I dati di un tenant cancellato spariscono entro una data che si può dichiarare e mostrare.
- Non si promette nulla che un'esercitazione non abbia misurato.
- Poco da gestire per un piccolo team, uguale su Azure, Google Cloud e on-premises.
- Per il modo di ripristinare, valutato per un tenant standard e per uno premium: qualsiasi istante, poco perso (30); supportato dall'operator o dal servizio su ogni target (20); tempo e disco per un tenant (20); nient'altro deve cambiare (15); poco da gestire (15). Come nell'[ADR 0003](/adr/0003-agnostic-or-native-per-capability.md), una differenza di 15 punti o meno è un pareggio.

## Opzioni considerate

Come si ripristina un tenant standard, con punteggio:

- Recuperare il server a fianco, ricopiare un database
- Recuperare il server a fianco, importare in un server proprio del tenant
- pgBackRest, ripristinando un database
- Un dump notturno di ogni tenant

Come si ripristina un tenant premium, con punteggio:

- Recuperare su un server nuovo e passarvi con uno switch
- Recuperare a fianco e ricopiare
- Un dump notturno

Confrontate a parole:

- Protezione dei backup: un blocco che nessuno può accorciare; un blocco che un diritto può aggirare; nessun diritto di cancellare, senza blocco
- Luogo dei backup sul cloud: lo storage bloccato del provider in una subscription o un progetto separato; Ceph RGW nel cluster stesso della piattaforma; il prodotto di backup del provider
- Il namespace: ricostruito da Git; Velero o una sua forma gestita
- Snapshot dei volumi come backup di base: offerti, o rifiutati
- Copie degli oggetti dei tenant: complete ogni settimana e nuovi ogni giorno; complete ogni giorno; un mirror

## Decisione

Opzione scelta: "Recuperare il server a fianco, ricopiare un database" per i tenant standard, perché raggiunge qualsiasi istante della finestra e lascia il tenant sul suo server, al suo indirizzo e nella sua fascia; e "Recuperare su un server nuovo e passarvi con uno switch" per un tenant che aveva lo stesso server proprio all'istante e lo ha adesso, perché non richiede copie e non ha vicini da proteggere.

**Il ripristino di un tenant PostgreSQL è costruito ed è stato eseguito sul cluster locale il 2026-12-24** (`reference/tenant-recovery/`; i suoi casi sono marcati "visto", con il loro numero). Due prove preliminari dello stesso giorno l'hanno preceduto, sul blocco e sullo switch; ciò che solo esse hanno mostrato è marcato "visto in una prova preliminare". Il resto non è stato eseguito: lo nomina "Conferma". Il decisore ha approvato in anticipo i design il 2026-12-23, a condizione che poggino sulle buone pratiche e abbiano senso; il decisore può cambiare qualsiasi riga. In base a quell'approvazione il coordinatore ha scelto l'atto per i premium, il luogo del recupero, le copie degli oggetti, l'uso degli snapshot e il file dell'incidente. Le cifre marcate "proposto" non hanno fonte. Il ripristino della piattaforma stessa (host Git, CI, file di state, secret store, registry, un cluster, un sito o un cloud) è il topic di [ADR 0017](/adr/0017-recovery-of-the-platform.md).

- **Target.** Gli obiettivi da cui partire sono proposti: al massimo 15 minuti di dati persi (RPO) per il database in ogni fascia, 24 ore per gli oggetti se il loro store va perso, e un tenant di nuovo disponibile entro 8 ore (standard), 4 ore (premium) o il giorno lavorativo successivo (unità interne). Il NIST [non dà una cifra da copiare](https://nvlpubs.nist.gov/nistpubs/Legacy/SP/nistspecialpublication800-34r1.pdf); li firma il business. **Un obiettivo diventa una promessa solo quando un'esercitazione l'ha misurato**, e il business firma con il tempo misurato accanto, perché Microsoft dice che ciò di cui non si è testato il ripristino [non dovrebbe avere uno SLA garantito](https://learn.microsoft.com/azure/well-architected/reliability/metrics). La promessa è il doppio del tempo più lungo delle ultime due esercitazioni (proposto). Il cronometro non conta l'attesa per l'approvatore del tenant stesso.
- **Di che cosa si fa il backup.** Ogni server CloudNativePG che ospita tenant ha un backup di base giornaliero e un archivio continuo del suo log tramite il [plugin Barman Cloud](https://cloudnative-pg.io/plugin-barman-cloud/docs/object_stores/), poiché il supporto integrato [è rimosso nella 1.32](https://cloudnative-pg.io/docs/1.30/backup/). L'operator dichiara [un RPO di 5 minuti o meno](https://cloudnative-pg.io/docs/1.30/backup/). Una riga scritta ogni minuto in un piccolo database mostra, dopo un recupero, quanto si è davvero perso. Gli oggetti conservano le versioni precedenti per 35 giorni. **Una loro copia completa va nell'account di backup ogni settimana, e quelli nuovi ogni giorno**: con solo quelli nuovi, la copia di un oggetto ancora in uso scadrebbe. Un oggetto più vecchio della prima copia completa era nella seconda e non in quella giornaliera (visto, F4). Sono cinque copie complete alla volta; lo strumento non è scelto. Le password si ricreano. La chiave di cifratura propria di un tenant torna solo con il backup di OpenBao.
- **Due atti, entrambi a fianco del database vivo.** PostgreSQL ripristina [un intero server, non un sottoinsieme](https://www.postgresql.org/docs/17/continuous-archiving.html), e CloudNativePG [sempre in un cluster nuovo](https://cloudnative-pg.io/docs/1.30/recovery/); Microsoft descrive [la copia di ritorno](https://learn.microsoft.com/azure/architecture/guide/multitenant/service/postgresql) per i tenant su un server condiviso, e i servizi gestiti [ripristinano su un server nuovo](https://learn.microsoft.com/azure/postgresql/backup-restore/concepts-backup-restore). Il runbook ha quattordici passi, ciascuno con ciò che la persona vede quando è andata bene. In breve:
  1. Si apre un file dell'incidente, e il custode mette un hold sull'ultimo backup buono perché non scada mentre le persone decidono.
  2. L'istante viene dato con il suo offset e riletto in UTC e in ora locale. **Lo script calcola l'atto** dal server del tenant di allora e di adesso; un tenant che ha cambiato fascia da allora ottiene sempre la copia.
  3. Il server viene recuperato a fianco e controllato, anche con una domanda che è falsa sui dati danneggiati. **Le cancellazioni di persone e i purge fatti dopo l'istante vengono poi applicati su quella copia, prima che se ne faccia il dump e prima che un server nuovo archivi qualcosa.** Sono applicati di nuovo dopo la sospensione, perché fino ad allora il tenant è aperto, e dopo ogni `DELETE` le righe vengono cercate di nuovo (visto, R4, R5). Il recupero legge lo store con un utente proprio, per la sola cartella di quel server, che alla fine viene rimosso (visto, R7). Un `DELETE`, anche con un semplice `VACUUM`, ha lasciato il valore nello store (visto in una prova preliminare; senza la riscrittura R7 e R9 sono falliti). Su un server che archivierà, le tabelle toccate sono perciò riscritte con `VACUUM FULL`, analizzate, anche `pg_statistic` è riscritta, si fa un checkpoint e si chiude il file di log, e solo allora parte l'archivio. I giorni dichiarati reggono solo grazie a questo.
  4. L'approvatore del tenant e l'approvatore di release firmano. Il recupero parte prima che lo facciano; solo ciò che segue perde dati. Il tenant viene sospeso. Se il danno continua, un tenant standard è sospeso subito, uno premium al più presto dopo il passo 2: la sua sospensione mette a dormire il server, e i passi 1 e 2 lo leggono (una sospensione anticipata non è stata eseguita).
  5. *Copia*: il database passa da un file di dump cifrato a un nome nuovo sul server di oggi, chiuso a `PUBLIC` prima di essere caricato, con un login temporaneo che è membro solo del ruolo proprietario del tenant, così il codice del tenant non gira mai in una sessione di amministratore (visto, R5), ed è confrontato per conteggi di righe e checksum. Poi il nome del tenant è dato al database contrassegnato come ripristinato; fatto due volte, o interrotto e ripetuto, finisce allo stesso modo (visto, R5). *Switch*: il campo `databaseServer` del file del tenant è puntato sul server recuperato, e Argo CD lo prende in carico (visto, R7). Il chart del tenant ha il campo; `tenant-manager` non lo conosce, e finché non lo conosce ogni atto in un'installazione è la copia. È impostato solo dopo che il server esiste, è sano e ospita solo questo tenant. Per un server sconosciuto il chart genera un oggetto che CloudNativePG rifiuta, quindi non viene creato un server vuoto (visto, R7); le regole di rete selezionano il nome sbagliato finché il file non è corretto, perciò lo script controlla prima. Il server recuperato deve poi dimenticare lo store da cui viene: finché lo nominava, la rimozione di quello store fermava il lavoro dell'operator sul server, che diceva ancora di essere sano (visto durante la costruzione).
  6. Gli oggetti vengono confrontati con il database, e la lista per ricevente dell'[ADR 0015](/adr/0015-service-contracts-and-events.md) viene prodotta, da ogni database danneggiato che copre il tempo perso, e firmata prima dell'apertura.
  7. Una persona rimette la release che il database ripristinato nomina, come dice l'ADR 0014, e riprende il tenant; il migrator dà i diritti. Prima di ciò, mentre il tenant è sospeso, un operatore chiede al control plane i login delle due release che il database ripristinato nomina; senza di essi il migrator rifiuta, e nulla parte. La release poi torna avanti un passo alla volta. Lo script toglie i diritti dei login delle release dal database danneggiato, perché un login con diritti da qualche parte non si può eliminare, e quel database resta per 30 giorni. Il control plane e il release writer hanno questo dal 2026-12-27. Sul cluster è stata eseguita solo l'ultima parte, il 2026-12-30: con diritti nel database danneggiato un login non si poteva eliminare prima del passo 9, e si poteva dopo di esso. I login richiesti nel control plane dopo un ripristino, e la via in avanti, non sono stati eseguiti. Il database danneggiato è chiuso e conservato 30 giorni (proposto). La via di ritorno ad esso, per una copia, è un comando solo finché il passo 10 non è avviato (visto prima di allora, R5); dopo è lavoro manuale.
- **Un file per incidente** accompagna il ripristino: tenant, istante, atto, nomi dei database, approvazioni, lettori, decisioni firmate, lo stato dopo ogni passo. Ogni passo lo legge, si rifiuta se lo stato non è quello che si aspetta, e si può rieseguire. Una seconda persona prosegue da esso, e un secondo ripristino parte dal primo file. È un file nell'archivio delle evidenze e pochi controlli, non un servizio.
- **Nessuna scorciatoia per poche righe.** Si leggono dalla copia pulita e si inseriscono come una correzione ordinaria rivista, senza un ripristino.
- **Dove gira il recupero.** In un namespace chiuso dello stesso cluster, perché la copia di un server condiviso contiene tutti i suoi tenant. **Per un server con un tenant soggetto a DORA, in un cluster separato**: l'EIOPA legge l'articolo 12(3) come sistemi ["not directly connected with the main one"](https://www.eiopa.europa.eu/qa-regulation/questions-and-answers-database/dora038-2991_en). Un server premium è recuperato accanto al suo workload, e sotto DORA una seconda volta in quel cluster per i controlli. La lettura legale è aperta. La copia nomina i suoi lettori ed è cancellata dopo 72 ore (proposto).
- **Gli snapshot dei volumi** possono servire da base più veloce per un server premium grande, in aggiunta alla copia bloccata: richiedono comunque l'archivio dei log e [non hanno una retention policy](https://cloudnative-pg.io/docs/1.30/backup/). Sono rifiutati sui server condivisi.
- **Se va perso un server condiviso**, viene recuperato all'ultimo istante disponibile, con [un percorso proprio nello store](https://cloudnative-pg.io/docs/1.30/recovery/), **chiuso a ogni tenant**, pulito, sottoposto a backup, e poi aperto tenant per tenant. Un tenant sottoposto a purge e una persona cancellata sono tornati con il server e sono stati rimossi prima che l'archivio partisse (visto, F1, dove la rete è stata aperta per tutti i tenant in una volta).
- **Backup che non si possono cancellare.** Stanno in un account che gli operatori non amministrano: on-premises su un Ceph diverso da quello che contiene i dati dei tenant, sul cloud nello storage del provider, in una [subscription](https://learn.microsoft.com/azure/architecture/security/ransomware-resilient-backup-architecture/) o un [progetto](https://docs.cloud.google.com/backup-disaster-recovery/docs/concepts/best-practices-ransomware) proprio. **L'account è in un'altra regione o in un altro sito rispetto ai dati, e i server vi scrivono direttamente**, senza una copia fatta dal provider; i database propri della piattaforma (registro dei tenant, OpenBao, Keycloak) hanno lì il loro backup nello stesso modo ([ADR 0017](/adr/0017-recovery-of-the-platform.md), deciso). Sul cluster locale registro e OpenBao sono tornati da uno store di questo tipo esterno al cluster (P2c in `reference/platform-recovery/RESULTS.md`); un'altra regione, un altro sito e Keycloak non sono stati provati. Cancella il lifecycle dello store, non il server di database, come [raccomanda](https://cloudnative-pg.io/plugin-barman-cloud/docs/object_stores/) la documentazione del plugin. Un custode dei backup, che non ha alcun ruolo di operatore, amministra l'account, come il custode delle evidenze dell'[ADR 0008](/adr/0008-operator-access-to-tenant-data.md). Il custode legge le versioni precedenti (`s3:GetObjectVersion`) solo dopo un attacco, con una seconda persona, perché chi può scrivere può deporre un file falso sopra uno buono (visto, F3: la versione bloccata resta intera sotto). Un amministratore dell'account può comunque *nascondere* un backup dietro un delete marker, [che il blocco non ferma](https://docs.aws.amazon.com/AmazonS3/latest/userguide/object-lock-managing.html), e non distruggerlo; ciò è stato rifiutato ai server e al lettore (visto, R1), e non provato come amministratore, che può farlo. Ogni file è bloccato per 32 giorni. Il server non riceve alcun diritto di cancellare: con esso può nascondere tutta la propria storia (visto in una prova preliminare).
- **Gli allarmi** guardano l'esito dell'ultimo backup, la condition di archiviazione e l'età dell'ultimo backup buono, mai la fase del cluster o la metrica di fallimento del plugin: entrambe sono rimaste mute mentre i backup fallivano (visto in una prova preliminare). Anche un server senza archivio riporta che l'archiviazione funziona, quindi l'ultimo passo di un ripristino guarda dentro lo store stesso.
- **Il tipo di blocco, per target.** Barman 3.20.1, che il plugin [fissa](https://raw.githubusercontent.com/cloudnative-pg/plugin-barman-cloud/v0.16.0/containers/sidecar-requirements.txt), scrive `backup.info` due volte con lo stesso nome ([il suo sorgente](https://pypi.org/project/barman/3.20.1/); visto, R1). Su RustFS, con un blocco compliance che conserva le versioni, una credenziale che non può cancellare e la nostra chiave, backup e recupero hanno funzionato (visto, R1 e R3); su uno store sostitutivo che vieta la sostituzione, i backup di base sono falliti e un file di log inviato due volte ha fermato l'archivio (visto in una prova preliminare).

  | | On-premises, Ceph RGW | Azure Blob Storage | Google Cloud Storage |
  |---|---|---|---|
  | Blocco | [Compliance mode](https://ceph.io/en/news/blog/2025/rgw-deep-dive-3/), tramite la regola del bucket | [A livello di versione](https://learn.microsoft.com/azure/storage/blobs/immutable-version-level-worm-policies), bloccato; a livello di container è rifiutato | [Una data bloccata su ogni oggetto](https://docs.cloud.google.com/storage/docs/object-lock), impostata da un nostro Job; [Bucket Lock](https://docs.cloud.google.com/storage/docs/bucket-lock) è rifiutato |
  | Credenziale del server | Non può cancellare | Un ruolo nostro che non può cancellare, non [quello della guida di Microsoft](https://learn.microsoft.com/azure/aks/create-postgresql-ha) | Può cancellare finché il nostro Job non è passato; il soft delete copre quel tempo. Il Job blocca un file di log solo dopo che ne è stato archiviato uno successivo; lì non provato |
  | Chiave | Nostra, inviata con ogni richiesta; le copie del custode sono fuori dalla piattaforma | Key Vault; [un backup di chiave si apre solo nella stessa subscription e geografia](https://learn.microsoft.com/azure/key-vault/general/backup) | Cloud KMS; nessuna copia fuori |
  | Un tenant cancellato è sparito dopo | 36 giorni | 36 giorni | 43 giorni, perché il [soft delete](https://docs.cloud.google.com/storage/docs/soft-delete) ne aggiunge 7 |

  **Ciò che solo un account cloud può mostrare non è promesso**: entrambe le colonne cloud.
- **La finestra** è di 30 giorni. I 2 giorni ulteriori del blocco conservano il backup di base che serve all'istante più vecchio. Un file è sparito entro il giorno 35 (proposto), più l'eventuale soft delete di un provider.
- **La finestra non vale a cavallo di uno spostamento verso un altro provider** ([ADR 0018](/adr/0018-moving-between-providers.md), proposto). Ricomincia con il primo backup nella destinazione. I backup nell'origine arrivano a prima dello spostamento, ma nessun modo costruito li ripristina nella destinazione: servirebbero lo store dell'origine, il suo OpenBao con la vecchia chiave del tenant e un cluster lì, e le cancellazioni di persone fatte da allora. Il tenant ne è informato prima di accettare lo spostamento.
- **La chiave.** Se va persa, i backup sono [irrecuperabili per sempre](https://cloudnative-pg.io/plugin-barman-cloud/docs/object_stores/), e un blocco [non protegge da questo](https://docs.aws.amazon.com/AmazonS3/latest/userguide/object-lock-managing.html). On-premises OpenBao la tiene per l'uso quotidiano, il custode la tiene in un account diverso da quello dei backup e in una copia sigillata. Il backup di base e il file di log più recenti sono aperti con quella copia ogni giorno, su un piccolo cluster di recupero che gli operatori non amministrano; i suoi amministratori possono leggere insieme backup e chiave, quindi sono due persone nominate. Il custode può essere uno di loro (proposto): il design richiede allora almeno due persone che non siano operatori (inferenza). Con le buste di ADR 0017 questo finisce: il custode ne tiene una, e un amministratore del cluster di recupero non può tenerne nessuna. Sul cloud, la perdita dell'intera subscription o dell'intero progetto di backup non è coperta. Sul cluster di recupero gira anche il Job che crea l'archivio giornaliero della piattaforma ([ADR 0017](/adr/0017-recovery-of-the-platform.md)): deciso, lì non costruito. Nelle esecuzioni l'archivio è stato fatto dai server vivi.
- **Cancellazione dopo un purge.** La seconda data dell'ADR 0006 è dichiarata per servizio, per il più lento tra quelli usati, e confermata da un elenco di tutto ciò che può ancora contenere il tenant, vecchie versioni, oggetti in soft delete e copie recuperate compresi. Un hold la sposta. Un purge elimina prima i database danneggiati.
- **Cancellazione di una persona su un server vivo.** I giorni si contano dalla riscrittura della tabella, non dal `DELETE`: PostgreSQL [non rimuove subito la vecchia riga](https://www.postgresql.org/docs/17/routine-vacuuming.html), e un semplice `VACUUM` [ne rende solo disponibile lo spazio per il riuso](https://www.postgresql.org/docs/17/sql-vacuum.html). Che il valore poi finisca nei backup è mostrato solo dalla nostra prova preliminare. Un Job settimanale (proposto, non costruito) riscrive le tabelle toccate **in ogni database del tenant su quel server, e prima applica le cancellazioni ai database danneggiati che un ripristino conserva**. Con esso una persona cancellata è sparita al più tardi 43 giorni dopo la cancellazione, 50 su Google Cloud. Senza quella seconda parte chi è cancellato il giorno dopo un ripristino resta nei backup giornalieri del database danneggiato, e sparisce solo circa 66 giorni dopo il ripristino, 73 su Google Cloud (aritmetica); quindi nessuna delle due cifre viene dichiarata ad alcuno prima che il Job giri. La riscrittura chiude la tabella mentre gira e richiede spazio per una seconda copia; una tabella troppo grande per questo viene divisa, o ha una data più lontana nel contratto.
- **I backup e la legge.** Nessuno può accorciare questi periodi. Se siano leciti non è stabilito: il Comitato europeo per la protezione dei dati scrive che modificare i backup ["might not always be advisable"](https://www.edpb.europa.eu/system/files/2026-02/edpb_cef-report_2025_right-to-erasure_en.pdf), a seconda delle impostazioni e dei rischi, e che le cancellazioni devono allora essere tracciate e applicate ai sistemi ripristinati; non dà un numero di giorni, e potranno seguire ulteriori indicazioni. Perciò le cancellazioni, di righe e di oggetti, sono elencate anche fuori dal database del tenant, per 55 giorni: più della copia più longeva. Per lo stesso motivo **non si conserva alcuna copia più vecchia della finestra**. Questo è supporto tecnico, non consulenza legale.
- **Nessun Velero per i tenant.** Salva [oggetti Kubernetes](https://velero.io/docs/main/how-velero-works/) che Git contiene già. Il suo file backup [non è di un solo istante e usa una chiave di cifratura comune e statica](https://velero.io/docs/main/file-system-backup/), e il supporto adeguato dell'object lock è [una richiesta aperta](https://github.com/velero-io/velero/issues/8686). Microsoft suggerisce un backup del cluster [per lo stato che Git non cattura](https://learn.microsoft.com/azure/architecture/reference-architectures/containers/aks/baseline-aks).
- **Esercitazioni.** Un test automatico recupera il backup reale di ogni server condiviso ogni settimana, e di ogni server premium ogni due settimane, sul cluster di recupero, sempre all'ultima ora e una volta su due anche a un istante casuale. Le persone ripristinano un tenant sintetico ogni trimestre, una volta l'anno di notte (proposto; il benchmark di Microsoft suggerisce [ogni trimestre per i sistemi critici](https://learn.microsoft.com/security/benchmark/azure/mcsb-v2-backup-recovery), DORA chiede [almeno un test l'anno](https://eur-lex.europa.eu/legal-content/EN/TXT/?uri=CELEX:32022R2554)). Un test non eseguito è fallito. Un fallimento sospende la promessa.
- **Il runbook** è nel repository, accanto agli script che chiama, e chi è di reperibilità ne tiene una copia offline.

**Che cosa non è promesso.** Un recupero a un istante non cancellabile su un database gestito: sul flexible server di Azure il blocco è [un'anteprima](https://learn.microsoft.com/azure/postgresql/backup-restore/concepts-backup-restore), e se il vault di Cloud SQL copra i log è UNVERIFIED. Ciò che Azure ha oggi è un [backup settimanale in vault](https://learn.microsoft.com/azure/backup/backup-azure-database-postgresql-flex-support-matrix) in [un vault che si può bloccare](https://learn.microsoft.com/azure/backup/backup-azure-immutable-vault-concept): per server fino a 1 TB, solo l'intero server, ripristinato come file. Non è una via di ritorno a un istante, quindi è escluso come atto e può essere aggiunto per un tenant premium che deve avere una copia non cancellabile; la sua [versione 2](https://learn.microsoft.com/azure/backup/backup-azure-postgresql-flex-server-elastic-cluster-v2-overview), giornaliera, è in anteprima. La protezione dagli amministratori dello storage stesso. Un backup pulito quando il danno, o un attaccante, risale a più di 30 giorni. I 30 giorni su Cloud SQL Enterprise, che ne conserva [al massimo 7](https://docs.cloud.google.com/sql/docs/postgres/backup-recovery/configure-pitr), e su Firestore, [anch'esso 7](https://docs.cloud.google.com/firestore/mongodb-compatibility/docs/pitr).

**Come si legge il punteggio.** *Standard*: ricopiare 385, server proprio 365, pgBackRest 335, dump notturno 290. Il vantaggio è di 20 punti, perché l'operator supporta il recupero e non la copia. Se il tempo pesasse 40 e la perdita 10, vincerebbe il dump, 370 a 325. *Premium*: switch 435, ricopiare 355, dump notturno 290; con la stessa variazione 415, 295 e 370, quindi lo switch vince ancora. Pesi e punteggi sono la proposta dell'autore.

### Conseguenze

- Positivo, perché un solo runbook di quattordici passi serve entrambe le fasce, e un passo fallito può essere rieseguito da qualcun altro (visto, R5).
- Positivo, perché l'errore di un operatore, o la credenziale rubata di un operatore, non può cancellare la storia on-premises; sul cloud deve mostrarlo una prova.
- Positivo, perché la data entro cui un tenant cancellato sparisce può essere dichiarata e mostrata.
- Positivo, perché di notte il recupero parte subito, mentre si raggiungono gli approvatori.
- Negativo, perché ripristinare un tenant standard richiede tempo e disco in proporzione a tutti i tenant del suo server.
- Negativo, perché un server recuperato è una seconda copia dei dati di ogni tenant, per un massimo di 72 ore, e il break-glass deve durare 12 ore invece delle quattro dell'ADR 0008.
- Negativo, perché un periodo di blocco sbagliato non si può correggere prima che finisca.
- Negativo, perché un tenant cancellato resta nei backup fino a 36 giorni e una persona cancellata fino a 43, su Google Cloud 43 e 50, e più a lungo sotto un hold; per la persona cancellata solo una volta che il Job settimanale gira, anche sui database danneggiati conservati.
- Negativo, perché le cancellazioni richiedono ogni settimana la riscrittura di tabelle sotto un lock esclusivo; il tempo non è misurato.
- Negativo, perché la separazione richiede un secondo storage e almeno due persone che non siano operatori, il custode e un secondo amministratore del cluster di recupero, che un piccolo team può non avere; senza di loro la protezione da un operatore non è reale.
- Negativo, perché al control plane mancano due cose: la conoscenza del campo che nomina il server di un tenant premium, che il chart del tenant ora ha, e uno stato con il prodotto fermo e il database sveglio, necessario per la lista prima di un'apertura e per un backup ogni 3 settimane in una sospensione lunga.
- Negativo, perché le copie complete settimanali occupano cinque volte lo storage degli oggetti.
- Negativo, perché ogni target richiede un piccolo cluster di recupero, per i test e per i tenant regolamentati.
- Negativo, perché un danno scoperto dopo 30 giorni non ha una copia da cui tornare.
- Negativo, perché il campo `databaseServer` deve essere accettato da ogni chart di prodotto in uso prima che un file di tenant lo riporti: un chart che lo rifiuta ferma la Application del prodotto, che allora non cambia più nulla, e il tenant non diventa `ready`. Il chart di prodotto di esempio lo accetta dal 2026-12-24.
- Negativo, perché lo script del pezzo apre un tenant con un solo commit, la parte della piattaforma e il prodotto insieme (passo 12). Un tenant di `tenant-manager` ha due Application e richiede due commit, prima la piattaforma ([ADR 0012](/adr/0012-packaging-gitops-and-promotion.md)), quindi in un'installazione quel passo spetta al servizio. Nessun ripristino di un tenant così è stato eseguito.
- Neutro, perché questo registro chiede modifiche ad ADR 0003, ADR 0005, ADR 0006, ADR 0008, ADR 0014 e ADR 0015. Solo la riga del custode, X4c, è fatta; i testi sono più sotto, in [Modifiche richieste da questa decisione](#modifiche-richieste-da-questa-decisione).

### Conferma

- Due prove preliminari, eseguite il 2026-12-24 sulla macchina `cad`: il blocco (un ciclo di backup e recupero senza il diritto di cancellare, un file inviato due volte, la seconda copia della chiave) e lo switch (caricamento e ridenominazione interrotti e ripetuti; un server recuperato preso in carico dal chart del tenant, con `kubectl apply` al posto di Argo CD).
- `task tenant-recovery:check` (offline, parte di `task verify`), 2026-12-24, exit 0, 23 test: le regole del file dell'incidente, l'istante, copia o switch, nomi, cancellazioni.
- `task ref:tenant-recovery` (sulla macchina `cad`), 2026-12-24, exit 0 in 18 min 22 s, da R1 a R10: due tenant standard e uno premium; backup bloccati che né la credenziale di un server né l'amministratore dello store possono cancellare o accorciare (nasconderne uno dietro un delete marker non è stato provato come amministratore); danno; entrambi gli atti a un istante, con conteggi e checksum annotati prima; i passi 8 e 9 interrotti e ripresi; lo switch tramite Argo CD; il vicino intatto; il namespace di nuovo da Git; un valore cancellato in nessuno dei nuovi file.
- `task ref:tenant-recovery-failures` (su richiesta), 2026-12-24, exit 0 in 16 min 25 s, da F1 a F4: un server perso con un tenant sottoposto a purge che non è tornato; un secondo ripristino dopo un primo; un falso backup sopra un nome buono; un oggetto che sopravvive alla sua prima copia.
- Entrambi di nuovo il 2026-12-27 al commit `a08799e`, con il chart del tenant della separazione: exit 0 in 1.067 s e in 1.137 s. I tenant del pezzo hanno una sola Application e nessun prodotto.
- **Nessun tempo di queste esecuzioni sostiene un target**: sono osservazioni singole su al massimo 60.000 righe piccole. Lo store era RustFS con un blocco di un giorno.
- `task charts:check`, 2026-12-24, exit 0. Due esecuzioni precedenti dello stesso giorno erano finite con exit 201, perché il chart di prodotto di esempio rifiutava `databaseServer`; ora il suo schema accetta il campo.
- Non costruiti o non eseguiti: Ceph RGW e ogni servizio cloud; l'hold; il cluster di recupero e il test automatico; il confronto degli oggetti, la lista per ricevente e la release come passi dello script; i Job che cancellano copie e database danneggiati; la riscrittura settimanale; la via di ritorno di uno switch; SQL Server e MongoDB; gli snapshot dei volumi; le dimensioni reali.
- In produzione, il test automatico e l'esercitazione trimestrale, con le loro registrazioni nell'archivio delle evidenze dell'[ADR 0013](/adr/0013-pipelines-and-software-supply-chain.md).
- Prima che un bucket sia bloccato: un tentativo di cancellare, sovrascrivere e accorciare su un bucket usa e getta, soprattutto su Ceph RGW.
- `task content:lint` passa su questo ADR.

## Pro e contro delle opzioni

### Recuperare il server a fianco, ricopiare un database

- Positivo, perché raggiunge qualsiasi istante della finestra e non è mai sopra il database vivo.
- Positivo, perché operator e plugin supportano il recupero, e la copia usa gli strumenti propri di PostgreSQL.
- Negativo, perché per un tenant si recupera l'intero server.

### Recuperare il server a fianco, importare in un server proprio del tenant

- Positivo, perché CloudNativePG [importa un database in un cluster nuovo](https://cloudnative-pg.io/docs/1.30/database_import/) in modo dichiarativo.
- Negativo, perché il tenant finisce su un altro server, il che è un cambio di fascia.

### pgBackRest, ripristinando un database

- Positivo, perché gli altri database [sono ripristinati come file vuoti](https://pgbackrest.org/command.html), il che risparmia disco.
- Negativo, perché il plugin Barman è [l'unico ufficialmente supportato per l'archivio dei log](https://cloudnative-pg.io/docs/1.30/wal_archiving/).

### Un dump notturno di ogni tenant

- Positivo, perché il tempo dipende da un solo tenant, e il formato è portabile.
- Negativo, perché si perde fino a un giorno, e CloudNativePG definisce i dump [non adatti alla continuità operativa](https://cloudnative-pg.io/docs/1.30/backup/).

### Recuperare su un server nuovo e passarvi con uno switch

- Positivo, perché è la via nativa dell'operator e dei servizi gestiti, e non richiede copie.
- Positivo, perché il server danneggiato resta intero accanto.
- Negativo, perché l'indirizzo cambia, il control plane non conosce ancora il campo per questo, e su un servizio gestito rete, alta disponibilità e allarmi [vanno impostati di nuovo](https://learn.microsoft.com/azure/postgresql/backup-restore/concepts-backup-restore).

### Recuperare a fianco e ricopiare

- Positivo, perché l'indirizzo resta. È il ripiego finché il control plane non conosce il campo.
- Negativo, perché aggiunge un dump e un caricamento nella fascia con l'obiettivo più breve, e un server ibernato va svegliato.

### Un dump notturno

- Pro e contro come per un tenant standard.

### Protezione dei backup

- *Un blocco che nessuno può accorciare* (scelto). Positivo, perché nessuno può toglierlo tramite l'interfaccia dello storage. Negativo, perché nessuno può nemmeno correggerlo.
- *Un blocco che un diritto può aggirare*. Positivo, perché un errore si può correggere. Negativo, perché [chi ha un certo diritto può aggirarlo](https://ceph.io/en/news/blog/2025/rgw-deep-dive-3/).
- *Nessun diritto di cancellare, senza blocco*. Negativo, perché un amministratore può concedere il diritto (inferenza).

### Luogo dei backup sul cloud

- *Lo storage bloccato del provider, separato* (scelto). Positivo, perché non condivide la sorte della piattaforma, e l'ADR 0013 ha preso la stessa via per le evidenze. Negativo, perché il plugin su un blocco di Azure o di Google Cloud è UNVERIFIED, ed è un'eccezione in più all'ADR 0003.
- *Ceph RGW nel cluster stesso della piattaforma*. Positivo, perché è uguale ovunque. Negativo, perché va perso con il cluster che dovrebbe proteggere.
- *Il prodotto di backup del provider*. Positivo, perché il suo vault si può bloccare. Negativo, perché [su Google Cloud](https://docs.cloud.google.com/backup-disaster-recovery/docs/concepts/backup-dr) PostgreSQL su Kubernetes non è tra i suoi carichi, e su Azure lo stesso è un'inferenza. Per il flexible server di Azure esiste, ma [settimanale e ripristinato come file](https://learn.microsoft.com/azure/backup/backup-azure-database-postgresql-flex-support-matrix): si perde fino a una settimana. Può essere aggiunto per un tenant premium, non prendere il posto del recupero a un istante.

### Il namespace

- *Ricostruito da Git* (scelto). Positivo, perché è il meccanismo di tutti i giorni, quindi è sempre testato. Negativo, perché non riporta indietro alcun dato.
- *Velero o una sua forma gestita*. Positivo, perché copre volumi e oggetti che non sono in Git. Negativo, perché i tenant non dovrebbero avere né gli uni né gli altri.

### Snapshot dei volumi come backup di base

- *Offerti per un server premium grande* (scelto). Positivo, perché la base torna più in fretta. Negativo, perché un Job deve cancellarli.
- *Rifiutati ovunque*. Positivo, perché c'è meno da gestire. Negativo, perché non lascia un rimedio diretto per un server grande e lento.

### Copie degli oggetti dei tenant

- *Complete ogni settimana, nuovi ogni giorno* (scelto). Positivo, perché un oggetto in uso non scade mai e ogni file ha lo stesso blocco. Negativo, perché costa cinque copie complete.
- *Complete ogni giorno*. Negativo, perché occupa sette volte lo storage di quella settimanale.
- *Un mirror i cui file scadono una volta cancellati all'origine*. Positivo, perché è il più economico. Negativo, perché il blocco finisce mentre l'oggetto esiste ancora. È il ripiego per uno store molto grande.

## Ulteriori informazioni

- Capitolo: [Backup e ripristino di un tenant](/04-business-continuity/tenant-recovery.mdx).
- Correlati: [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md) (Ceph RGW, OpenBao), [ADR 0005](/adr/0005-tenant-data-isolation-model.md) (un database per tenant), [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) (sospensione, purge, le due date), [ADR 0008](/adr/0008-operator-access-to-tenant-data.md) (break-glass, custode), [ADR 0009](/adr/0009-tenant-release-rings-and-version-policy.md) (tenant per stamp), [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md) (file di release), [ADR 0013](/adr/0013-pipelines-and-software-supply-chain.md) (l'archivio delle evidenze), [ADR 0014](/adr/0014-schema-change-and-rollback.md) (i livelli di rollback, l'ordine di un ripristino), [ADR 0015](/adr/0015-service-contracts-and-events.md) (la lista per ciascun ricevente).
- Aperto per il decisore: gli obiettivi e la finestra, da far firmare al business; la lettura legale dell'articolo 12(3) di DORA e il costo dei cluster di recupero; una copia offline o terza; se i tenant premium su Azure ricevono in aggiunta il backup settimanale in vault; i giorni di un purge e di una cancellazione di persona, con il responsabile della protezione dei dati; la riga per i ripristini sotto il break-glass dell'ADR 0008; chi è il custode, e chi amministra il cluster di recupero; Enterprise Plus o AlloyDB per i tenant premium su Google Cloud.
- Da rivedere quando:
  - un'esercitazione mostra che un server condiviso non riesce a rispettare l'obiettivo (meno tenant su di esso, o premium);
  - un server premium supera il suo obiettivo (snapshot dei volumi);
  - una copia completa settimanale degli oggetti non finisce più in un giorno (il mirror);
  - il blocco fallisce su Ceph RGW o in un account cloud;
  - un prodotto tiene dati su un volume fuori da un database e dall'object storage (Velero);
  - il blocco per il flexible server diventa generalmente disponibile, o l'EDPB fissa un periodo per i backup.
- UNVERIFIED: il blocco su Ceph RGW, soprattutto contro i suoi stessi amministratori, e su Azure e Google Cloud; la fine di un blocco di 32 giorni e il lifecycle dello store; l'hold; il tempo di una riscrittura, e la cancellazione di persone su altri motori; le copie degli oggetti; i tempi di ripristino a dimensioni reali su ogni motore e servizio; OpenBao ripristinato dal suo backup PostgreSQL fuori dal cluster locale, dove è tornato integro il 2026-12-25 (`reference/platform-recovery/RESULTS.md`); che cosa resta quando un server gestito è cancellato; i backup di SQL Server su un bucket bloccato.

### Modifiche richieste da questa decisione

**Da X1 a X6 sono proposte.** Solo X4c è stata fatta, il 2026-12-25, insieme a ciò che chiede [ADR 0017](/adr/0017-recovery-of-the-platform.md). La colonna "Stato" dice che cosa esiste oggi. Ogni testo della terza colonna è stato trovato una sola volta nel suo file il 2026-12-24. Il decisore può accogliere o lasciare ciascuna riga.

| Id | Dove | Testo attuale | Testo proposto | Stato |
|---|---|---|---|---|
| X1 | [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md) | tranne le evidenze di release di un forge sul cloud, che vanno nello storage bloccato di quel provider | tranne, sul cloud, le evidenze di release di un forge e i backup dei tenant (ADR 0016), che vanno nello storage bloccato di quel provider | Non fatta |
| X2 | [ADR 0005](/adr/0005-tenant-data-isolation-model.md) | un restore di un solo database non è documentato nella ricerca (non verificato), quindi ripristinare un tenant | l'archivio dei log di PostgreSQL ripristina un intero server e non un suo singolo database (ADR 0016), quindi ripristinare un tenant | Non fatta |
| X3a | [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) | più campi nel file del tenant (`generation`, `class`, `cluster`, `lifecycle`, `move`) | più campi nel file del tenant (`generation`, `class`, `cluster`, `lifecycle`, `move`, e `databaseServer`, il server di un tenant premium dopo un recupero, impostato solo quando esiste ed è sano, ADR 0016) | **Fatta nel chart del tenant** (`reference/charts/tenant`), disattivata per impostazione predefinita. Il chart di prodotto di esempio accetta il campo. Non fatta nel registro o in `tenant-manager` |
| X3b | [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) | Una sospensione è un solo commit per entrambe le Application, senza un ordine: il workload va a zero in ogni livello, e il login si chiude senza aspettarlo. (nuova formulazione dal 2026-12-26, [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md)) | *Lo stesso, poi:* Una seconda forma di essa lascia sveglio il database di un tenant premium, per i passi di un ripristino, la lista prima di un'apertura e un backup ogni 3 settimane in una sospensione lunga (ADR 0016). | Non fatta |
| X3c | [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) | e quando scade l'ultimo backup che li contiene, perché | e quando scade l'ultimo backup che li contiene (per il servizio più lento usato; un hold sposta la data, e un elenco la conferma, ADR 0016), perché | Non fatta |
| X3d | [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) | termina le sessioni di ogni login del tenant, dichiara il database assente | termina le sessioni di ogni login del tenant, elimina i database che un ripristino ha conservato come danneggiati, dichiara il database assente | Non fatta |
| X4a | [ADR 0008](/adr/0008-operator-access-to-tenant-data.md) | una finestra di quattro ore per uso, | una finestra di quattro ore per uso (12 per il ripristino di un tenant, come sotto), | Non fatta |
| X4b | [ADR 0008](/adr/0008-operator-access-to-tenant-data.md) | *Nulla: una nuova riga sotto "Break-glass"* | *Ripristino di un tenant (ADR 0016).* Superuser sulla copia recuperata e sul server di oggi, per le persone nominate nel file dell'incidente; il responsabile del prodotto al livello tenant-support. 12 ore, rinnovate una volta dal secondo detentore; termina al passo 14. Il custode e il tenant sono informati subito; ogni altro tenant del server in seguito: che è esistita una copia, per quanto tempo, e chi poteva leggerla | Non fatta |
| X4c | [ADR 0008](/adr/0008-operator-access-to-tenant-data.md) | *Nulla: un nuovo ruolo* | Il custode dei backup amministra l'account di backup, può prolungare un blocco e non accorciarlo, e non ha alcun ruolo di operatore (ADR 0016) | **Fatta nel registro** il 2026-12-25; nessun custode è nominato e nessun account esiste |
| X5 | [ADR 0014](/adr/0014-schema-change-and-rollback.md) | Sempre a fianco dell'originale, mai sopra, con il tenant sospeso e il database danneggiato conservato; | Sempre a fianco dell'originale, mai sopra. Il recupero parte subito; le due approvazioni arrivano prima che si perda qualcosa, e il tenant è sospeso dopo di esse, o subito se il danno continua (un tenant premium solo dopo la scelta dell'istante, finché una sospensione mette a dormire il suo database). Il database danneggiato è conservato 30 giorni (ADR 0016); | Non fatta |
| X6 | [ADR 0015](/adr/0015-service-contracts-and-events.md) | e con la outbox del database danneggiato, che l'ADR 0014 conserva, come seconda fonte. | e con la outbox di ogni database danneggiato del tenant che copre il tempo perso come seconda fonte. Le cancellazioni di persone fatte dopo l'istante vengono prima applicate a tutti, dalla lista dell'ADR 0016. | Non fatta |

Che cosa comportano per la piattaforma, non costruito: bucket e credenziali per i backup all'onboarding, il Job settimanale che applica le cancellazioni ai database danneggiati conservati e riscrive le tabelle con cancellazioni, e i Job che cancellano le copie recuperate e i database danneggiati alla loro data.
