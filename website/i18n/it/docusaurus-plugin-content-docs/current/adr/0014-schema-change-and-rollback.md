---
doc_type: adr
title: Modifica dello schema e rollback, con schemi compatibili, strumenti di migrazione nativi dietro un unico contratto e un gate prima della rimozione dei dati
status: proposed
date: 2026-12-23
deciders: Massimiliano La Puma
source_sha256: 61af839ecc40a897e25fdb59d9fbdd72feab409489408e1c63c90376621e337a
---

# ADR 0014: Modifica dello schema e rollback, con schemi compatibili, strumenti di migrazione nativi dietro un unico contratto e un gate prima della rimozione dei dati

## Contesto e problema

Ogni tenant ha un proprio database su PostgreSQL, SQL Server o MongoDB ([ADR 0005](/adr/0005-tenant-data-isolation-model.md)), e una release raggiunge i tenant nell'arco di settimane, così che in produzione possono convivere fino a cinque release ([ADR 0009](/adr/0009-tenant-release-rings-and-version-policy.md)). Una migrazione, cioè la modifica che una release apporta al database di un tenant, è eseguita come semplice Job in una wave prima dell'applicazione ([ADR 0012](/adr/0012-packaging-gitops-and-promotion.md)). Un programma si può ripristinare in fretta; i dati rimossi no. La domanda è quali regole, strumenti e limiti consentano di ritirare una release senza perdere dati, per servizi in .NET, Node.js o TypeScript e Python, e che cosa succeda quando non resta altro che un ripristino.

## Fattori decisionali

- Una release si può ritirare senza perdere dati; una perdita richiede un'approvazione.
- Tenant distanti fra loro di settimane non si frenano a vicenda.
- Le stesse regole su tre motori, su Azure, Google Cloud e on-premises.
- Una migrazione non blocca mai un tenant, né la sua sospensione, senza un limite.
- Poco da gestire per un team piccolo, e una dimostrazione sul banco di prova locale senza costi cloud.
- Per lo strumento: copertura dei motori (25), una via di ritorno nell'edizione gratuita (25), sicurezza con due esecuzioni o con un'esecuzione interrotta (20), apprendimento ed esercizio (15), licenza, manutenzione e uscita (15). Come nell'[ADR 0003](/adr/0003-agnostic-or-native-per-capability.md), un componente deve avere una licenza open source prima di ricevere un punteggio, e una differenza di 15 punti o meno è un pareggio.

## Opzioni considerate

Per lo strumento di migrazione, che ha ricevuto un punteggio:

- Strumenti nativi dietro un unico contratto: EF Core, Alembic, migrate-mongo
- Solo Alembic e migrate-mongo, scelti in base al motore per ogni linguaggio
- Flyway open source per tutto
- Flyway per i motori relazionali e migrate-mongo per MongoDB
- Liquibase Community per tutto: escluso dal gate sulla licenza, valutato solo a titolo informativo

Per le altre parti, confrontate a parole:

- Quando una release può girare su un database: dopo un numero di giorni; dopo il tenant più lento; in base all'evento dell'ultimo deployment; in base a fatti conservati nel database del tenant stesso
- Un cambio di forma: tre release con un flag che sceglie che cosa si legge; quattro release senza flag
- Tenere fuori una vecchia release: un login di database per release; un solo login con un ruolo per release; un registro dei processi vivi
- Uno schema dannoso in produzione: un comando `down`, oppure una migrazione correttiva in una patch build
- Lavoro lungo: un CronJob a fette; un Job nella stessa sync; un worker nell'applicazione; un Job avviato a mano
- Il gate prima di una rimozione: una copia di ciò che viene rimosso; una copia del database del tenant; un controllo della finestra di point-in-time; un backup del server

## Decisione

Opzione scelta: "Strumenti nativi dietro un unico contratto", perché è in testa fra i candidati che superano il gate sulla licenza dell'ADR 0003, e perché ciò che rende sicuro un rollback non sta in nessuno strumento e va scritto attorno a uno qualsiasi di essi. **Senza quel gate vincerebbe Liquibase Community, di 20 punti.**

Una sperimentazione sui tre motori il 2026-12-23 ha mostrato che un registro dei processi vivi non regge per un processo congelato, mentre i diritti del motore sì. Le regole sono poi state trasformate in un programma che ha esplorato ogni sequenza di azioni entro limiti dichiarati; ha trovato altri due modi di perdere dati e tre vicoli ciechi, che questa versione chiude. Il decisore ha approvato in anticipo i design il 2026-12-23, a condizione che si fondino sulle best practice e abbiano senso. Le singole scelte sono state fatte in forza di quell'approvazione mentre si scriveva il design; il decisore può cambiare qualsiasi riga.

Le parti sono state provate una per una il 2026-12-23, in container: PostgreSQL 17.12, SQL Server 2022 e MongoDB 8.3, con EF Core 10, Alembic 1.20.1 e migrate-mongo 14.0.7; ciò che si è visto è [nel capitolo](/03-database-releases/schema-change-and-rollback.mdx#la-prova-preliminare-del-2026-12-23), e gli script non sono nel repository. **Il pezzo eseguibile è stato eseguito il 2026-12-24**: gli stessi casi sui tre motori, e PostgreSQL attraverso Argo CD, lì con lo stack Python, e dal 2026-12-27 anche con quello .NET (`reference/database-releases/RESULTS.md`; i suoi casi vanno da E0 a E7 e da K1 a K3). Queste esecuzioni sul cluster sono di uno stage proprio del pezzo, con un proprio chart del tenant. **Dal 2026-12-27 le regole sono costruite nella piattaforma**: il suo chart del tenant, Job di provisioning, control plane e release writer. Ciò è stato eseguito in test e in container, e dal 2026-12-30 sul cluster, su PostgreSQL ([che cosa è stato eseguito](/03-database-releases/schema-change-and-rollback.mdx#stato-di-verifica)). Non è stato usato alcun servizio gestito. I tempi di attesa di una sospensione sono in `reference/gitops-promotion/RESULTS.md`. Le cifre marcate "proposto" non hanno una fonte.

- **Che cosa è garantito, testato ed esplorato.** *Garantito dal motore*: solo due release possono leggere o scrivere il database di un tenant, la più recente che lo ha migrato e quella precedente. Si è visto su PostgreSQL, SQL Server e MongoDB quando le sessioni della release più vecchia sono state terminate (prova preliminare, E2). Su un SQL Server o un MongoDB condiviso da più tenant una barriera prende il posto della terminazione delle sessioni; ha retto in E1, dove un ordine degli eventi, una scrittura MongoDB che ritenta solo dopo la barriera, non si è verificato. Non vale per la release precedente all'adozione, che lavora come owner finché la password dell'owner non viene cambiata. *Testato dalla pipeline*: l'applicazione torna indietro di **una release**, lo schema resta, e nulla di quanto memorizzato va perso, perché le release vicine lavorano su ciò che l'altra ha scritto. È la regola che Microsoft dà per i database multitenant ([compatibile con almeno una versione precedente](https://learn.microsoft.com/azure/architecture/guide/multitenant/approaches/storage-data)) e l'effetto che [DORA descrive](https://dora.dev/capabilities/database-change-management/). Vale quanto valgono i test. Nessun flag vi partecipa. *Esplorato dal programma*: le regole, per un tenant, un cambio di forma e una riga, con crash, processi congelati, ritorni, sospensione, ritiro di una release, cambio di livello e ripristino. Con le regole di questo record non trova nulla, e gli 11 scenari della modalità completa sono arrivati ciascuno alla fine (`task db-releases:model`, 2026-12-24, exit 0 in 314 s). Non dice nulla sui motori, sul nostro codice, sull'abbandono di un cambio dopo la sua terza release, né su un crash dentro un cambio di livello o nel Job di provisioning.
- **Ordine.** Prima lo schema, poi l'applicazione. [La pratica della stessa Microsoft](https://learn.microsoft.com/devops/operate/achieving-no-downtime-versioned-service-updates) è l'inverso e richiede una proprietà in più, la nuova applicazione sul vecchio schema (inferenza).
- **Un cambio di forma richiede quattro release**: scrivere in entrambe e leggere la vecchia; scrivere in entrambe e leggere la nuova, rifiutata finché un backfill non è completo; scrivere solo la nuova; rimuovere la vecchia. **Fino all'ultima l'applicazione accetta solo valori che entrambe le forme contengono esattamente**, una regola per i suoi autori che nessun motore fa rispettare. Una regola di unicità sulla vecchia colonna viene rimossa nella terza release e messa sulla nuova: una che ignori soltanto i valori vuoti rifiuta, dopo un ritorno, una scrittura della release precedente (E4). È il [parallel change](https://martinfowler.com/bliki/ParallelChange.html) con la fase centrale divisa in due (inferenza). Un nuovo valore di un campo esistente viene letto una release prima di essere scritto. Un'aggiunta richiede una release; una rimozione senza successore ne richiede tre.
- **Un login di database per release.** Il migrator è proprietario del database e dà diritti a due sole release. Prima che uno schema cambi, toglie i diritti di quelle più vecchie e ne termina le sessioni; servono entrambe le cose, perché una transazione aperta può ancora fare commit dopo che i diritti sono spariti. Ogni esecuzione rifà entrambe per ogni login fuori dalla coppia, perché un crash può cadere fra le due. Una release che il passaggio finale di un backfill ha escluso riottiene i diritti solo dal proprio migrator; il passaggio prende il lock del migrator, così che i due non si sovrappongano. I login sono creati dal chart del tenant della piattaforma, da un elenco nel *file del tenant*, quattro al massimo (per lettura, non esplorato). La pipeline di release chiede a `tenant-manager` il login di una release quando quella release viene tagliata, e la release va a un tenant solo quando lì il suo login è stato visto. Un vecchio login se ne va con la richiesta per il successivo, in due passi: un Job vede che non gli restano diritti e gli toglie il diritto di connettersi, e solo allora un secondo file lo elimina. Fino ad allora PostgreSQL rifiuterebbe di eliminarlo. Il proprietario del database è una voce dello stesso elenco, `owner`, finché un prodotto lavora come proprietario. [Come funziona](#come-lelenco-dei-login-arriva-alla-piattaforma). **Perciò il migrator si riprende tutto ciò che ha dato, diritti sugli schemi compresi**: PostgreSQL non elimina un ruolo che ne ha ancora uno. Fino al 2026-12-26 il migrator .NET li lasciava, e un login escluso non si poteva eliminare; trovato, corretto, e visto sui motori e sul cluster (E2, K1). Un cambio di livello termina con un'esecuzione del migrator, che assegna i diritti. L'applicazione può leggere i fatti qui sotto e non scriverne nessuno tranne la propria riga di avvio. Su MongoDB nulla lega quella riga al login che la scrive, quindi un'applicazione potrebbe scrivere l'avvio di un'altra release.
- **Nessun diritto su un intero server condiviso.** Terminare le sessioni richiede `ALTER ANY CONNECTION` su SQL Server e `killAnySession` su MongoDB. Su un server condiviso il migrator usa invece una barriera: su SQL Server un lock con un limite su ogni tabella del tenant, in un'unica transazione con il cambio dei diritti; su MongoDB [`collMod`](https://www.mongodb.com/docs/manual/reference/command/collMod/) con un limite di tempo. Al suo limite SQL Server annulla tutto. MongoDB non migra nulla, ma la coppia e i diritti si sono spostati, e la via di ritorno alla release più vecchia è persa (E1).
- **I fatti nel database del tenant stesso** decidono che cosa può fare una build: la coppia di release, l'elenco delle migrazioni, i backfill, un segno che ogni release scrive quando si avvia, e il segno che nessuno lavora più come owner. Il migrator scrive quel segno da sé su un database vuoto, dove nessuna release ha mai lavorato come owner; su un tenant che esiste lo scrive il Job di provisioning quando l'owner è uscito. Il segno è falso finché `owner` è nell'elenco, o finché non c'è un elenco. Una build va avanti solo se ha ogni migrazione del database, e solo dalla release precedente, una volta che questa si è avviata su questo tenant. Avanti o indietro si giudica dalla coppia registrata, mai dal log. Un database ripristinato riporta con sé i suoi fatti, e l'esecuzione successiva corregge i diritti a partire da essi (E5, con una copia del database fatta prima; non eseguito con un ripristino a un istante).
- **La prima release sotto queste regole non cambia alcuna forma.** Sposta l'applicazione sul proprio login. **Dopo la seconda** un operatore toglie l'owner dall'elenco del tenant, una volta per tutte: l'owner riceve una nuova password, la vecchia è cancellata, le sue sessioni aperte sono terminate e il segno è scritto. La migrazione di una release con un backfill si rifiuta di partire senza il segno, quindi un tenant che esiste riceve il suo primo backfill con la terza release. Una release prima, la via di ritorno dalla prima release con nuovi diritti sarebbe chiusa. Nessuno può rimettere l'owner, e per quel tenant non viene più scritta alcuna build che lavori come owner, neanche in emergenza. Un tenant nuovo non ha un passo così.
- **Le conversioni sono esatte.** Un backfill è completo solo se ogni valore si riconverte nell'originale, gli altri sono messi da parte e risolti da una persona, e la release precedente è rimasta esclusa durante il passaggio finale.
- **Una release ritirata lascia dati.** La successiva è testata su di essi. Abbandonare un cambio dopo la sua terza release è un nuovo cambio nella direzione opposta.
- **Rifiutato non è fallito.** Un rifiuto non cambia alcun dato. In due punti costa comunque la via di ritorno alla release più vecchia, che è stata esclusa prima: al gate, su ogni motore, e alla barriera di un MongoDB condiviso. Il tenant mantiene la sua build e conta come *rifiutato*, non come *trattenuto*, che è la parola per un tenant che attende una finestra chiusa (ADR 0009). Il release writer ridà al tenant la build precedente (`return`), senza bisogno di un'emergenza, e gli altri proseguono. Non offre mai di nuovo da sé la build rifiutata a quel tenant: deve arrivarne una più recente, oppure una persona la rimanda. Un fallimento ferma l'ondata, e lo stesso fa un rifiuto del tenant sintetico o di più di un tenant in un gruppo di 10 (proposto). **Il file restituito viene applicato solo quando la sync della build rifiutata è terminata**: quella sync mantiene il chart della build rifiutata, quindi i suoi tentativi falliscono, anche con `retry.refresh: true`, e una sospensione aspetta dietro di essi. Lasciata a sé stessa ha impiegato circa 16 minuti con dieci tentativi, e 71 secondi con la sync terminata a mano (K2, un'osservazione ciascuno). I prodotti ora hanno cinque tentativi, le cui pause sommano 270 secondi invece di 870 (calcolo aritmetico, non ancora misurato). Solo una persona termina quella sync: un diritto perché lo faccia il control plane è stato lasciato fuori, perché dovrebbe modificare lo stato di una Application.
- **Un tenant sospeso non viene fatto avanzare.** Alla ripresa prende la build che aveva, oppure la `previous` di quella release se è stata ritirata, poi va avanti una release alla volta. Nessuna release viene registrata con un commit mentre è aperto un cambio di livello. L'ultima regola è costruita nel release writer della piattaforma dal 2026-12-26: per un tenant così non scrive nulla.
- **Tre classi**: additiva, trasformativa, distruttiva, con un segno per il lavoro la cui durata dipende dai dati. L'autore dichiara, il revisore conferma, e uno strumento può solo alzare la classe. Per PostgreSQL aiuta [Squawk](https://squawkhq.com/docs/); per SQL Server e MongoDB non è stato trovato alcun linter gratuito, quindi la rete sono pattern nostri; su SQL Server SqlPackage, che [ferma una modifica che potrebbe perdere dati](https://learn.microsoft.com/sql/tools/sqlpackage/sqlpackage-publish?view=sql-server-ver17), può essere un secondo controllo. Allentare una regola è additivo; un indice univoco no. Rimuovere un indice o una regola è distruttivo, a meno che la stessa migrazione non lo sostituisca: eliminare l'indice univoco della vecchia colonna nella terza release e crearne uno sulla nuova colonna è trasformativo, anche se la release precedente scrive ancora la vecchia colonna. Una rinomina, un cambio di tipo e una cancellazione di righe da una tabella in uso non sono ammessi in un solo passo.
- **Quattro livelli di rollback.**

  | Livello | Perde | Deciso da |
  |---|---|---|
  | 1. Il flag viene spento | Nulla | La persona di turno del prodotto |
  | 2. L'applicazione torna indietro di una release, lo schema resta; non due volte di seguito | Nulla di memorizzato | Un operatore nominato; approvato entro la fine del giorno lavorativo successivo |
  | 3. Lo schema viene corretto in avanti, con una migrazione in una patch build | Nulla | Lo stesso, con l'autore della migrazione |
  | 4. Un tenant viene ripristinato a un istante | Tutto ciò che è stato scritto dopo | L'approvatore del tenant e l'approvatore di release, prima dell'atto |

- **Le down migration** sono provate nella pipeline, up, down e up con dati, e non vengono eseguite in produzione. Le fonti sono in disaccordo: la guida DevOps di Microsoft vi vede [poco valore](https://learn.microsoft.com/devops/operate/achieving-no-downtime-versioned-service-updates), un'altra sua guida chiede [uno script di rollback testato per ogni modifica](https://learn.microsoft.com/azure/well-architected/service-guides/azure-horizondb). La documentazione di EF Core indica la via di mezzo adottata qui: una down [solo quando i valori originali si possono ricostruire](https://learn.microsoft.com/ef/core/managing-schemas/migrations/managing), altrimenti un fallimento esplicito.
- **Il migrator.** Per ogni stack un piccolo programma in un'immagine propria, con [un'identità di database distinta da quella dell'applicazione](https://learn.microsoft.com/ef/core/managing-schemas/migrations/applying), chiama lo strumento nativo. Aggiunge un lock per ciascun tenant, limiti, i controlli, i diritti e i codici di uscita. **Quando l'applicazione torna indietro di una release, non chiama lo strumento**, assegna i diritti e termina con successo: Alembic da solo lì si fermava con un errore. La prova preliminare ha anche fissato come si chiamano gli strumenti:
  - ***EF Core: mai `Migrate(target)`***. Con una correzione già applicata, ha eseguito la `Down` di quella correzione e ne ha cancellato i dati, con exit 0. `Migrate()` senza target è corretto;
  - *Alembic*: `upgrade heads`, un elenco nostro delle migrazioni applicate, e i limiti confermati con commit prima di passare la connessione;
  - *migrate-mongo*: un nostro lock, e `maxTimeMS` su ogni operazione, che Firestore con compatibilità MongoDB [può ignorare](https://docs.cloud.google.com/firestore/mongodb-compatibility/docs/behavior-differences): lì resta solo la scadenza del Job;
  - una migrazione presente su due linee di release mantiene il suo primo identificatore; un passo fuori da una transazione controlla prima il proprio risultato, inclusa la validità di un indice.
- **Quale strumento.** EF Core per .NET e Alembic per Python su PostgreSQL e SQL Server; Alembic con SQL semplice per i servizi Node.js su quei due; migrate-mongo per MongoDB in ogni linguaggio, perché [il provider MongoDB di EF Core non ha le migrazioni](https://www.mongodb.com/docs/entity-framework/current/limitations/). Per Alembic e migrate-mongo non è stato trovato alcun percorso di supporto, quindi per l'ADR 0003 passano con un flag: **per i tenant regolamentati si trova un percorso di supporto prima della produzione**.
- **Limiti** (proposti): 5 s per un lock, 120 s per un'istruzione, 600 s per il Job o 1.800 s quando rimuove qualcosa, due tentativi ulteriori per qualsiasi fallimento che non sia una migrazione errata o una condizione non soddisfatta, e [nessun nuovo Pod prima che il vecchio sia terminato](https://kubernetes.io/docs/concepts/workloads/controllers/job/). Si impostano nella sessione del migrator: [PostgreSQL sconsiglia l'impostazione a livello di server](https://www.postgresql.org/docs/17/runtime-config-client.html), e sul flexible server di Azure il controllo del client perso è [di sola lettura a livello di server](https://learn.microsoft.com/azure/postgresql/parameters/parameters-connections-authentication-tcp-settings). SQL Server richiede anche `XACT_ABORT`, perché [un timeout lascia aperta la transazione](https://learn.microsoft.com/sql/relational-databases/errors-events/mssqlserver-3617-database-engine-error?view=sql-server-ver17).
- **Argo CD.** `retry.refresh: true`. Nella dimostrazione dell'ADR 0012 una sospensione dietro una sync fallita ha impiegato 1.089 secondi senza e 100 con. Una migrazione riparata è stata eseguita dopo 42 secondi con, contro 1.186. Una sospensione aspetta allora circa 13 minuti, circa 33 con un gate (calcolo aritmetico, non misurato). Da quando il prodotto ha una Application propria (ADR 0012) questa è l'attesa della parte del prodotto: il login si chiude senza di essa, ma le sessioni aperte proseguono finché il Pod non termina. **Questo non vale dopo un rifiuto**: una volta registrato il file restituito, la sospensione aspetta dietro i tentativi che falliscono, fino a circa 16 minuti secondo l'unica osservazione di K2, fatta con dieci tentativi (inferenza, non provata; con cinque dovrebbe essere un terzo), a meno che qualcuno non termini quella sync. Un accesso da tagliare subito si taglia a mano.
- **Ondate.** Come nell'ADR 0009, in commit di al massimo 10 tenant (proposto), senza un commit successivo dopo un fallimento. **In emergenza si torna indietro per l'intera ondata, al massimo di una release.** Un tenant che non può eseguire la release più vecchia resta dov'è, e il writer lo nomina.
- **Il lavoro lungo** gira in un CronJob del chart del prodotto: fette brevi, una posizione salvata, lotti di 1.000 righe, sotto i 5.000 lock ai quali [SQL Server può bloccare la tabella](https://learn.microsoft.com/en-us/troubleshoot/sql/database-engine/performance/resolve-blocking-problems-caused-lock-escalation). Un backfill confronta i valori e non si limita a riempire i vuoti, perché nel frattempo una release precedente può aver scritto solo la vecchia struttura. Prima del suo passaggio finale esclude la release precedente; un ritorno lo riapre (esplorato; E5).
- **Il gate.** Una rimozione di qualsiasi cosa contenga dati richiede una copia fatta dalla migrazione stessa, dopo che l'ultima release che la scrive è stata esclusa; non esiste una copia precedente. Viene **riletta e confrontata**, in un unico Job e in questo ordine: escludere, copiare, confrontare, rimuovere. Se la copia fallisce non si rimuove nulla, ma la release precedente all'ultima resta esclusa (E6). Confrontata significa che ogni valore ancora presente nell'oggetto vivo è anche nella copia. La copia deve sopravvivere alla perdita del database e del server del tenant, non viene mai sostituita, ed è registrata così che una purge la trovi. Nessuno scrive più l'oggetto, quindi una copia di questo tipo ne contiene tutti i valori (inferenza); non viene tenuta aggiornata dalla terza release in poi. Come ciascun servizio lo soddisfa:

  | Servizio | Copia | Rilettura |
  |---|---|---|
  | PostgreSQL, autogestito e gestito | `pg_dump` delle tabelle | [`pg_restore`](https://www.postgresql.org/docs/17/app-pgrestore.html) in un database di appoggio |
  | SQL Server, autogestito | Backup copy-only | Ripristinato a fianco. [`RESTORE VERIFYONLY`](https://learn.microsoft.com/sql/t-sql/statements/restore-statements-verifyonly-transact-sql?view=sql-server-ver17) da solo non esamina la struttura dei dati |
  | Azure SQL Database | [Una copia su un altro server logico](https://learn.microsoft.com/azure/azure-sql/database/database-copy?view=azuresql) | Letta direttamente |
  | Azure SQL Managed Instance | Backup copy-only, [non possibile con la cifratura gestita dal servizio](https://learn.microsoft.com/azure/azure-sql/managed-instance/transact-sql-tsql-differences-sql-server?view=azuresql); in quel caso, [il ripristino del servizio](https://learn.microsoft.com/azure/azure-sql/managed-instance/point-in-time-restore?view=azuresql) in un'altra istanza | Ripristinato a fianco, o letto lì |
  | Cloud SQL for SQL Server | Esportazione di un database, [una alla volta per istanza](https://docs.cloud.google.com/sql/docs/sqlserver/import-export), con un limite più lungo | Importata con un nuovo nome |
  | MongoDB, autogestito e Atlas; Azure DocumentDB (UNVERIFIED durante le scritture) | `mongodump` delle collection | [`mongorestore`](https://www.mongodb.com/docs/database-tools/mongorestore/) con un altro nome |
  | Cosmos DB for MongoDB (RU) | [Ripristino in un nuovo account](https://learn.microsoft.com/azure/cosmos-db/restore-in-account-continuous-backup-introduction), con backup continuo | Letto lì |
  | Firestore con compatibilità MongoDB | [Esportazione e importazione, oppure un clone](https://docs.cloud.google.com/firestore/mongodb-compatibility/docs/pitr) | Letto nel nuovo database |

  Su Cosmos DB for MongoDB (RU) il backup continuo ha un prezzo: con esso [non si può aggiungere un indice univoco a una collection esistente](https://learn.microsoft.com/azure/cosmos-db/continuous-backup-restore-introduction). Un vecchio campo con una regola di unicità non può allora passare per la terza release; la nuova forma richiede una nuova collection, oppure la rimozione viene saltata (inferenza, non provata).

  Dove un servizio non può soddisfarlo, la rimozione viene registrata come saltata: un oggetto inutilizzato costa solo spazio. Un backup del server non è un gate, perché riporta indietro tutti i tenant; né lo è un database snapshot di SQL Server, che [non è pensato per il media recovery](https://learn.microsoft.com/en-us/sql/t-sql/statements/restore-statements-transact-sql?view=sql-server-ver16).
- **Ripristino di un tenant.** Sempre a fianco dell'originale, mai sopra, con il tenant sospeso e il database danneggiato conservato; poi la release che il log ripristinato nomina, o la sua `previous` se è stata ritirata, e avanti una release alla volta. SQL Server ripristina [un database a un istante](https://learn.microsoft.com/en-us/sql/relational-databases/backup-restore/restore-a-sql-server-database-to-a-point-in-time-full-recovery-model?view=sql-server-ver16). PostgreSQL recupera [solo l'intero cluster](https://www.postgresql.org/docs/17/continuous-archiving.html), quindi un tenant significa un nuovo cluster e una copia. Per MongoDB autogestito, Percona Backup for MongoDB [elimina il database vivo prima di ripristinarlo](https://docs.percona.com/percona-backup-mongodb/usage/restore-selective.html), quindi si usa solo su [un replica set di appoggio](https://docs.percona.com/percona-backup-mongodb/features/restore-new-env.html), e il database si copia da lì (la catena è un'inferenza). **Un ripristino non sostituisce mai uno schema compatibile, perché perde ogni scrittura successiva.** Quanto indietro arriva è un secondo limite: fino a 35 giorni su diversi servizi, 7 per impostazione predefinita sulla maggior parte.
- **Le patch build** portano una migrazione solo per correggerne una, o quando la correzione non può esistere senza, e **non rimuovono nulla che contenga dati**. Possono rimuovere un indice o una regola che la loro stessa release ha creato e che non sostituiva nulla. Una colonna aggiunta per errore resta, inutilizzata, fino a una release normale; una regola più severa viene allentata.

**Come si legge il punteggio.** Fra i candidati che superano il gate: strumenti nativi 350, Alembic con migrate-mongo 315, Flyway con migrate-mongo 255, Flyway 245. Gli strumenti nativi sono in testa anche a pesi uguali, 340 contro 300. Venti dei 35 punti poggiano su un lock che per Alembic non è stato trovato; se ci fosse, i due sarebbero in pareggio, e gli strumenti nativi verrebbero comunque scelti per i linguaggi propri dei team. Liquibase Community, valutato a titolo informativo, ha 370. Dalla 5.0 è sotto la [Functional Source License](https://www.liquibase.com/blog/liquibase-community-for-the-future-fsl), che consente l'uso gratuito in produzione ma non è una licenza open source ai sensi dell'ADR 0003. **Qui decide la regola sulle licenze, non la qualità dello strumento**: se il decisore cambia la regola, questa scelta si riapre.

### Conseguenze

- Positivo, perché ritirare una release non richiede alcuna modifica del database e non perde nulla di quanto memorizzato.
- Positivo, perché un tenant fermo per settimane non viene rotto da una rimozione né può ritardarla per gli altri.
- Positivo, perché ogni team scrive le migrazioni nel linguaggio che già usa, con strumenti gratuiti.
- Positivo, perché il motore, non il nostro codice, tiene una vecchia release lontana dai dati, processo congelato compreso, e l'applicazione non può cambiare i fatti che i controlli leggono, a parte la riga di avvio su MongoDB.
- Negativo, perché un cambio di forma richiede quattro release, al più presto 42 giorni, una release in più delle consuete tre, e il codice scrive in due posti per 28 di quei giorni.
- Negativo, perché ogni tenant ha tre login invece di uno, fino a cinque per un periodo, il Job di provisioning gira a ogni release, ogni release costa fino a due commit in più per ciascun tenant (uno che porta il nuovo login, e uno che toglie quello vecchio), la pipeline dipende dal control plane quando si taglia una nuova release, e SQL Server e MongoDB non hanno un operator che li crei.
- Negativo, perché ogni motore ha il suo modo di escludere una release, e ogni strumento le sue trappole: tre motori e tre strumenti sono molto per un team piccolo.
- Negativo, perché una regola sui valori che un'applicazione accetta vale per tre release, e la sorvegliano solo test e revisioni.
- Negativo, perché il file di un tenant rifiutato non arriva per circa un quarto d'ora, a meno che qualcuno non termini la vecchia sync. Nel frattempo il tenant funziona sulla build che aveva.
- Negativo, perché un secondo passo indietro viene rifiutato anche dove avrebbe potuto funzionare: la correzione è allora una patch build.
- Negativo, perché un tenant riattivato esegue prima una vecchia build, che va conservata, e resta indietro per ore o giorni.
- Negativo, perché lo strumento con il punteggio più alto è escluso da una regola sulle licenze.
- Negativo, perché tre piccoli programmi vanno scritti e mantenuti, e tutto ciò che non sono i diritti del motore poggia su di essi.
- Negativo, perché uno strumento non può vedere che il codice costruisce un comando distruttivo a runtime, né che una vecchia release sostituisce un intero record e così cancella ciò che la nuova aveva memorizzato. Lo può solo il test con la release vicina, per ciò che scrive.
- Negativo, perché l'[ultima release di migrate-mongo](https://registry.npmjs.org/migrate-mongo) ha un anno, e non è documentato alcun percorso di supporto né per esso né per Alembic: nessuno dei due può servire un tenant regolamentato in produzione finché non se ne trova uno.
- Negativo, perché SQL Server Standard [non ha operazioni online sugli indici](https://learn.microsoft.com/en-us/sql/sql-server/editions-and-components-of-sql-server-2022?view=sql-server-ver16): lì un indice grande richiede una finestra, e l'edizione Developer usata nei test lo nasconde.
- Negativo, perché ripristinare un tenant di un cluster PostgreSQL condiviso richiede tempo e disco in proporzione a tutti i suoi tenant, e nessuna fonte dà una cifra.
- Negativo, perché un tenant premium che recupera più release ha bisogno che ogni backfill finisca dentro la sua finestra; se uno non finisce, la release successiva viene rifiutata.
- Negativo, perché la parte del prodotto di una sospensione che incontra una migrazione con un gate può aspettare circa mezz'ora, e una che segue un rifiuto aspetta dietro i tentativi che falliscono, a meno che qualcuno non li termini.
- Negativo, perché una copia che fallisce al gate lascia il tenant senza una release a cui tornare, finché la rimozione non è riuscita.
- Negativo, perché su due servizi gestiti per MongoDB le regole non si applicano per intero: Firestore può ignorare i limiti di tempo e non ha validator, e Cosmos DB (RU) non può avere insieme il gate e un nuovo indice univoco su una collection esistente.
- Negativo, perché l'owner se ne va per sempre: una volta uscito, non c'è via di ritorno a una release di prima di queste regole.
- Neutro, perché ADR 0006, ADR 0009, ADR 0010, ADR 0012, il chart del tenant, il Job di provisioning, il control plane e il release writer dovevano essere completati. I testi esatti, e che cosa è costruito, sono più sotto, in [Modifiche richieste da questa decisione](#modifiche-richieste-da-questa-decisione). Non costruiti: i tenant premium, una purge che copra le copie registrate, il ritiro di una release, i test delle patch build su schemi più recenti.

### Conferma

**Chi cambia una regola di questo record cambia prima il programma**, lo vede passare, e poi cambia il testo e il codice. I risultati del 2026-12-24 sono in `reference/database-releases/RESULTS.md`.

- `reference/database-releases/model/`, il programma che esplora le regole: la sua modalità rapida, qualche secondo, fa parte di `task db-releases:check`; `task db-releases:model`, su richiesta, esegue la modalità completa. Ciascuno dei suoi difetti inseriti di proposito deve essere trovato.
- `task db-releases:check` (offline, parte di `task verify`): una rimozione dichiarata come additiva, una rimozione di ciò che la release precedente usa, `Migrate(target)`, un'operazione MongoDB senza limite, e in una patch build la rimozione di qualsiasi cosa che non sia l'indice o la regola della release stessa sono rifiutate, ciascuna con un controllo che passa; i chart renderizzati hanno i login del file di release, fino a quattro, e senza un file di release renderizzano come oggi; tenant con id che iniziano allo stesso modo non condividono alcun nome; il writer salta un tenant sospeso e restituisce il file a uno rifiutato; il migrator .NET si riprende ogni diritto che dà (L8 di quel controllo). Superato. Dal 2026-12-27 percorre anche la via della dimostrazione sulla piattaforma, con i chart e il release writer propri della piattaforma.
- `task charts:check`, `task services:test` e `task release-files:check` (offline, parte dei controlli della piattaforma): un file del tenant senza elenco renderizza come prima; l'elenco, i suoi limiti e le sue risposte nel control plane; ciò che il writer rifiuta, salta e restituisce.
- `task services:test:db` (PostgreSQL in un container), superato il 2026-12-27 al commit `c9622a8`: 82 test del servizio e 64 del provisioner, tra cui che un login con diritti non se ne va, che le sessioni dell'owner finiscono prima che il segno sia scritto, e che il segno torna falso quando l'owner può essere usato di nuovo.
- `task ref:database-releases` (container, sui tre motori), superato, 134 casi il 2026-12-24 e, il 2026-12-27, 140 (commit `03828ff`, exit 0 in 692 s), 148 (commit `457ee43`, alle 07:17, sul branch della parte della piattaforma, exit 0 in 785 s), 144 (commit `ffb90f9`, alle 16:44, sul branch pubblicato, allora senza quella parte, exit 0 in 832 s) e 152 (commit `24d9df4`, alle 17:55, con quella parte, exit 0 in 754 s), con un login escluso e poi eliminato, e a `457ee43` con una release il cui login manca, e un tenant nuovo che riceve il suo segno: un server con il certificato di un'altra autorità rifiutato; prima la barriera su MongoDB; una vecchia release inattiva, congelata, dentro un'istruzione, dentro una transazione e in riconnessione, esclusa; un secondo passo indietro rifiutato; una migrazione su due linee di release; ogni coppia di vicine con scritture intermedie, una cancellazione e i dati di una release ritirata; un backfill completo, una seconda esecuzione del migrator e una scrittura della release esclusa; un backfill interrotto, da cui si è tornati indietro, e ripristinato a metà; un valore inesatto; una rimozione senza copia confrontata; una migrazione che viene interrotta. Una pipeline che testi le vicine come immagini separate è ancora da costruire.
- `task ref:database-releases-cluster` (PostgreSQL attraverso Argo CD). **Dal 2026-12-27 dimostra le regole sulla piattaforma stessa**, tramite `tenant-manager`, il release writer e l'elenco dei login; in quella forma è passato il 2026-12-30 al commit `4a62be9`, exit 0 con .NET in 2.843 s e con Python in 2.994 s. Ciò che segue è stato eseguito nella forma precedente, uno stage proprio con un chart del tenant e un writer del pezzo: superato in 20 min 18 s, con un secondo tenant il cui id finisce come un numero di release: i login tramite External Secrets, avanti, indietro e di nuovo avanti con file di release firmati, una build rifiutata e il ritorno del suo file, una sospensione durante un backfill, una purge che non lascia alcun login. Di nuovo il 2026-12-26 al commit `a08799e`, exit 0 in 1.178 s, 12 su 12. Fino ad allora solo con l'immagine dello stack Python. **Il 2026-12-27 al commit `6c0b330` con entrambe le immagini**: exit 0 in 2.570 s, 12 su 12 con .NET e 12 su 12 con Python. Una sola prova è stata eseguita solo con Python, un server con un'altra CA o un altro nome; in container Npgsql ha rifiutato un'altra CA. Ancora da eseguire: una purge con copie registrate.
- `task ref:database-releases-cluster-failures`, su richiesta: quanto aspetta un file restituito quando nessuno termina la vecchia sync. Superato il 2026-12-30 al commit `4a62be9`, exit 0 in 1.112 s: 379 s con cinque tentativi.
- I login accanto agli altri atti, 2026-12-30: sospensione, purge e un file del tenant perso (`task ref:control-plane`, 20 asserzioni); un elenco che è rifiutato, fallisce o incontra una sospensione (C12); una ricostruzione della piattaforma (`task ref:platform-recovery`); l'arrivo di uno spostamento, con un sostituto per l'altro hub (`task ref:provider-migration-target`); un login che esce dopo un ripristino (`task ref:tenant-recovery`). Ogni capitolo dice che cosa la sua esecuzione non mostra.
- Né costruito né provato: una migrazione riparata con questi chart, una scadenza che viene raggiunta, una sospensione con un'istruzione lunga, un ripristino a un istante su SQL Server con i diritti riassegnati, un cambio di primary su MongoDB.
- Revisione di ogni pull request con una migrazione: la classe dichiarata, e per una rimozione l'ultima release che usa l'oggetto.
- `task content:lint` passa su questo ADR.

## Pro e contro delle opzioni

### Strumenti nativi dietro un unico contratto

- Positivo, perché tutti e tre hanno una via di ritorno gratuita: una migrazione target in [EF Core](https://learn.microsoft.com/en-us/ef/core/managing-schemas/migrations/applying), un downgrade in [Alembic](https://github.com/sqlalchemy/alembic), `down` in [migrate-mongo](https://github.com/seppevs/migrate-mongo).
- Positivo, perché EF Core prende [un lock sul database](https://learn.microsoft.com/ef/core/managing-schemas/migrations/applying) dalla versione 9.
- Negativo, perché per Alembic non è stato trovato alcun lock, e quello di migrate-mongo è [disattivato per impostazione predefinita](https://github.com/seppevs/migrate-mongo).
- Negativo, perché ci sono tre formati da controllare e tre programmi da mantenere.

### Solo Alembic e migrate-mongo

- Positivo, perché gli strumenti da conoscere sono due, ed entrambi hanno la licenza MIT.
- Negativo, perché i team .NET e Node.js scriverebbero le migrazioni in Python, e nessuno dei due strumenti usa un lock per impostazione predefinita.

### Liquibase Community per tutto

- Positivo, perché un solo strumento copre i tre motori, e il rollback [a un tag, a una data o per numero](https://docs.liquibase.com/community/user-guide-5-0-3/what-is-a-rollback) è gratuito.
- Positivo, perché è attivo, e la sua [estensione MongoDB](https://github.com/liquibase/liquibase-mongodb) è mantenuta.
- Positivo, perché ottiene il punteggio più alto: una [nota di rilascio](https://github.com/liquibase/liquibase-mongodb/releases) aggiunge MongoDB 8, e uno dei suoi otto tipi di modifica esegue qualsiasi comando.
- Negativo, perché la sua licenza dalla 5.0 non supera il gate dell'ADR 0003, che lo esclude.
- Negativo, perché il rollback automatico [non copre i changelog SQL](https://docs.liquibase.com/community/user-guide-5-0-3/what-automatic-rollbacks-does-liquibase-support), e i controlli di policy sono [nell'edizione a pagamento](https://www.liquibase.com/community-vs-secure).

### Flyway open source per tutto

- Positivo, perché il [progetto open source](https://github.com/flyway/flyway) ha la licenza Apache 2.0 ed è attivo.
- Negativo, perché l'undo [non è nell'edizione gratuita](https://documentation.red-gate.com/fd/feature-summary-165740620.html).
- Negativo, perché su MongoDB [la sua storia non può essere bloccata con un lock](https://documentation.red-gate.com/fd/flyway-native-connectors-mongodb-271583122.html).

### Flyway per i motori relazionali e migrate-mongo per MongoDB

- Positivo, perché le migrazioni relazionali sono SQL semplice, per ogni linguaggio.
- Negativo, perché i motori relazionali non hanno l'undo nell'edizione gratuita.

### Quando una release può girare su un database

- *In base a fatti nel database del tenant stesso* (scelta). Positivo, perché sono esatti per ciascun tenant, non sono mai in ritardo, e tornano indietro insieme ai dati in un ripristino. Negativo, perché ogni release deve scrivere una riga quando si avvia, e un report che legge i database di più tenant non viene visto.
- *In base all'evento dell'ultimo deployment*. Negativo, perché un evento può mancare o essere in ritardo, e non nomina ogni processo.
- *Dopo un numero di giorni*, oppure *dopo il tenant più lento*. Negativo, perché nessuna fonte sostiene un numero, e un solo tenant fermo ritarderebbe tutti.

### Un cambio di forma

- *Quattro release senza flag* (scelta). Positivo, perché due vicine qualsiasi funzionano insieme qualunque cosa dica un flag. Negativo, perché richiede una release in più.
- *Tre release con un flag che sceglie che cosa si legge*. Negativo, perché un flag vive fuori dal database: un ripristino, o un cambio al momento sbagliato, fa leggere all'applicazione valori obsoleti o vuoti.

### Tenere fuori una vecchia release

- *Un login per release* (scelta). Positivo, perché lo fa rispettare il motore, provato sui tre motori. Negativo, perché ci sono più login da creare, e le sessioni vanno terminate o attese.
- *Un solo login con un ruolo per release*. Negativo, perché il vecchio codice può chiedere il ruolo più recente, fallisce nel pool .NET su SQL Server, e su MongoDB non esiste.
- *Un registro dei processi vivi*. Negativo, perché un processo congelato fra il proprio controllo e una scrittura l'ha comunque memorizzata sui tre motori, e su MongoDB la scrittura ha fatto ricomparire un campo rimosso.

### Uno schema dannoso in produzione

- *Una migrazione correttiva* (scelta). Positivo, perché l'ADR 0009 la chiede già, e la storia può solo crescere. Negativo, perché richiede una build.
- *Un comando `down`*. Positivo, perché è più rapido. Negativo, perché dopo che l'applicazione è tornata indietro, la sua immagine non contiene la down più recente (inferenza).

### Lavoro lungo

- *Un CronJob a fette* (scelta). Positivo, perché l'interruzione è il suo caso normale, e Argo CD v3.6.7 lo riporta [come sano mentre è in esecuzione](https://github.com/argoproj/argo-cd/blob/v3.6.7/resource_customizations/batch/CronJob/health.lua), quindi la sync termina.
- *Un Job nella stessa sync*. Negativo, perché una sospensione lo aspetta.
- *Un worker nell'applicazione*, oppure *un Job avviato a mano*. Negativo, perché il primo lega un compito una tantum al servizio, e il secondo non lascia traccia in Git.

### Il gate prima di una rimozione

- *Una copia di ciò che viene rimosso* (scelta). Positivo, perché riporta indietro i dati di un solo tenant, ed è piccola dove il motore può copiare tabelle. Negativo, perché SQL Server e alcuni servizi gestiti copiano l'intero database.
- *Una copia del database del tenant*. Positivo, perché è semplice; usata prima di un recupero. Negativo, perché è più grande di quanto serva a una rimozione.
- *Un controllo della finestra di point-in-time*. Positivo, perché costa poco. Negativo, perché il ripristino è lento e su PostgreSQL condiviso riporta indietro tutti i tenant.
- *Un backup del server*. Negativo, perché ripristina tutti i tenant.

## Ulteriori informazioni

- Capitolo: [Modifica dello schema e rollback garantito](/03-database-releases/schema-change-and-rollback.mdx). I contratti e gli eventi fra servizi appartengono a un secondo argomento di quella sezione.
- Correlati: [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md) (gate e punteggi), [ADR 0004](/adr/0004-tenancy-model-and-compute-isolation.md) (il namespace del tenant), [ADR 0005](/adr/0005-tenant-data-isolation-model.md) (un database per tenant), [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) (sospensione e purge), [ADR 0009](/adr/0009-tenant-release-rings-and-version-policy.md) (ring, ritiro di una release, backup prima di un recupero), [ADR 0010](/adr/0010-trunk-based-release-flow.md) (flag e patch build), [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md) (la migrazione come semplice Job).
- Aperto per il decisore: punti decisi secondo la raccomandazione che il decisore può cambiare: un ripristino che perde dati è approvato prima dell'atto dall'approvatore nominato del tenant e dall'approvatore di release, ed è anche una clausola del contratto; il design presume SQL Server Standard, con gli indici grandi nella finestra settimanale, e resta da dire quale edizione è in uso; i punti qui sotto in cui [ciò che è costruito si discosta dal primo testo di questo record](#dove-la-piattaforma-si-discosta-dal-primo-testo); che cosa fare per un tenant regolamentato se non si trova un percorso di supporto per Alembic o migrate-mongo; la regola sulle licenze; quattro release invece di tre per un cambio di forma.
- Da rivedere quando:
  - cambia il gate sulle licenze, oppure Liquibase 5.0 diventa Apache 2.0, due anni dopo il suo rilascio;
  - migrate-mongo non ha release entro la prossima revisione annuale;
  - Argo CD applica un file più recente mentre ritenta un chart più vecchio: la sync di una build rifiutata non va allora terminata a mano;
  - il contratto di un tenant fissa un tempo di ripristino che un cluster PostgreSQL condiviso non può rispettare: quel tenant riceve un'istanza propria;
  - una tabella grande su SQL Server Standard non sta nella finestra;
  - un prodotto usa le tabelle condivise che l'ADR 0005 consente come eccezione: non ci sono allora ondate per tenant.
- UNVERIFIED: una scrittura MongoDB che ritenta solo dopo la barriera; un database ripristinato a un istante i cui diritti vengono riassegnati; le credenziali dei login tramite OpenBao, sul cluster; che l'owner di un tenant premium possa essere adottato come `DatabaseRole` senza cambiarne la password; i login per release su ogni servizio gestito; se una sessione possa impostare il controllo del client perso di PostgreSQL sul flexible server di Azure; i tempi di ripristino su ogni motore; Alembic su SQL Server; come EF Core marca l'SQL grezzo che distrugge dati.

### Modifiche richieste da questa decisione

**Da C1 a C16, i testi dei registri e di un capitolo: fatti il 2026-12-24.** Ogni testo della terza colonna è stato trovato una volta nel suo file e sostituito con quello della quarta. Tutti questi ADR sono ancora `proposed` e il capitolo un `draft`, quindi il decisore può ribaltare qualsiasi riga. **C11 e C16 sono state riformulate il 2026-12-27**, perché l'elenco dei login è nel file del tenant e non nel file di release. C6 e C7 sono state riformulate lo stesso giorno: prima dicevano "held" per un tenant rifiutato, e C6 che un rifiuto "changed nothing". Sono state scritte anche due cose che seguono dalle righe: nell'ADR 0009 un'ondata esce in commit di al massimo 10 tenant (C4), e i capitoli sulle release dei tenant, sul control plane, sul packaging e sul branching dicono lo stesso dei rispettivi ADR. I testi delle ultime due colonne sono riportati in inglese, perché si riferiscono ai file inglesi, che sono quelli canonici.

**Che cosa è costruito, al 2026-12-27.** Da C1 a C5, C7, C11, C12 e C16 sono nei chart, nel control plane e nel release writer della piattaforma. Di questi, manca quanto segue:

- in C2, la prova con il tenant sintetico. Il writer conosce una delle due eccezioni, il ritorno di un tenant rifiutato. Per riportare indietro un tenant sintetico serve un'emergenza, che riporta indietro ogni tenant di quel passo;
- in C3, il CronJob per il lavoro lungo. È cosa del chart di ciascun prodotto, e l'esempio della piattaforma non ne ha;
- in C5, la via di ritorno da una release ritirata;
- in C11, il limite sulle istruzioni, che resta al migrator del prodotto;
- in C11, il controllo di un client perso, che resta lì anch'esso;
- in C12, le copie registrate a una purge.

C6 è costruita nel writer, che ridà a un tenant rifiutato la sua build; il gate che una persona o una pipeline legge no. **Non costruiti**: C9, il tenant sintetico che va avanti, indietro e di nuovo avanti; C10, una pipeline che testa le patch build su schemi più recenti; C15, un test, nella pipeline di un prodotto, su dati che una release ritirata ha scritto. C8, C13 e C14 correggono un'affermazione e non chiedono nulla.

| Id | Dove | Testo di prima | Testo attuale |
|---|---|---|---|
| C1 | [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md) | Open for the decider, after the proof: `retry.refresh: true` in the ApplicationSet, which the evidence supports and the runnable piece leaves off; who ends | Set by ADR 0014: `retry.refresh: true` in the ApplicationSet, which the runnable piece turns on. Open for the decider, after the proof: who ends |
| C2 | [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md) | ; whether going back to an earlier build is always an emergency, as the writer has it. | . Set by ADR 0014: going back to an earlier build is an emergency, except to return a refused tenant to the build it runs and to rehearse with the synthetic tenant. |
| C3 | [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md) | The product's migration is a plain Job in a wave after the tenant's objects (O2). | *Lo stesso, poi:* It has the limits and exit codes of ADR 0014; work whose length depends on the data runs in a CronJob of the product chart. |
| C4 | [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md) | copies it to the tenants of the wave and signs the commit, which names the approver | copies it to the active tenants of the wave, at most 10 in a commit and with no further commit after a failure, and signs each commit, which names the approver |
| C5 | [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md) | before the database steps of ADR 0006. A managed premium instance | before the database steps of ADR 0006. The writer does not advance a tenant that is not active; after a resume, or once a refusal is cleared, it takes the tenant forward one release at a time, and from a withdrawn build it first goes back to that release's `previous`. A managed premium instance |
| C6 | [ADR 0009](/adr/0009-tenant-release-rings-and-version-policy.md) | every migration Job succeeded; | every migration Job succeeded, or the tenant is refused: its migration was refused, its data is unchanged, it runs its earlier build, and a named person has until the next slot to clear the cause (a refusal at the copy before a removal, or at the barrier of a shared MongoDB, also costs the way back to the release before that one); |
| C7 | [ADR 0009](/adr/0009-tenant-release-rings-and-version-policy.md) | each runs the current release, or the candidate once its wave is promoted. | each runs the current release, or the candidate once its wave is promoted. A tenant that was suspended or is refused is behind, is reported and is not counted in the skew; it then goes forward one release at a time. |
| C8 | [ADR 0009](/adr/0009-tenant-release-rings-and-version-policy.md) | as soon as the second step's clean-up runs, and from there | as soon as the second step starts, and from there |
| C9 | [ADR 0009](/adr/0009-tenant-release-rings-and-version-policy.md) | one synthetic tenant in every standard stamp) | one synthetic tenant in every standard stamp, which goes forward, back and forward again before the first wait) |
| C10 | [ADR 0010](/adr/0010-trunk-based-release-flow.md) | Patch builds are cut **newest release first**. | Patch builds are cut **newest release first**, and each is tested on the schema of the newer releases in service (ADR 0014; no pipeline does it yet). |
| C11 | [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) | (the `CONNECT` revoke of ADR 0005, key-manager and identity objects) | (the `CONNECT` revoke of ADR 0005, the right to connect of one login for each release in the tenant file and the credentials of these logins and of the owner in the key manager, key-manager and identity objects) |
| C12 | [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) | declares the database absent, | ends the sessions of every login of the tenant, declares the database absent, deletes or dates every registered copy, |
| C13 | [Release dei tenant](/01-multi-tenant/tenant-releases.mdx) | clean-up comes one release later. | clean-up comes only when the release before no longer uses the object. |
| C14 | [Release dei tenant](/01-multi-tenant/tenant-releases.mdx) | as soon as the second step's clean-up runs: from there | as soon as the second step starts: from there |
| C15 | [ADR 0009](/adr/0009-tenant-release-rings-and-version-policy.md) | and its schema stays where its migrations ran. | and its schema stays where its migrations ran. The next release is tested also on data that the withdrawn one has written. |
| C16 | [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md) | The release file repeats version, commit and chart digest, and the writer refuses a mismatch. | *Lo stesso, poi:* It does not name the release before it, which the pipeline's record of the build does, nor the logins, which are in the tenant file. A tenant goes forward one release at a time, and only when the login of that release has been seen. A refused tenant gets back the build before, without an emergency, and no release is committed during a change of tier. |

**Il chart del tenant e il Job di provisioning della piattaforma** (`reference/charts/tenant/`, `reference/control-plane/provisioning/`), **da T1 a T8: fatti il 2026-12-27 per il livello standard.**

| Id | Che cosa | Modifica, come costruita |
|---|---|---|
| T1 | Login di un tenant standard | Per ogni release nell'elenco del file del tenant: una password, l'oggetto che la consegna e un `DatabaseRole`, chiamato `tenant-<id>--r-<release>`, e `tenant_<id>__r_<release>` nel database (un id può finire con cifre ma non ha mai due trattini di fila, quindi nessun altro tenant può avere quel nome). Sono protetti dal pruning finché non se ne vanno. I limiti dell'owner restano quelli di prima |
| T2 | Login di un tenant premium | **Non fatto.** Il control plane rifiuta un elenco per un tenant premium, e oggi nessun tenant premium può eseguire il prodotto di esempio. Arriva con il cambio di livello per i tenant con un prodotto |
| T3 | Secret | Il secret di oggi serve solo al Job di migrazione. Uno in più per ogni release, `db-<release>`, da una voce `logins` del tenant in OpenBao, con una proprietà per ciascuna release |
| T4 | Nome del Job di provisioning | Dipende anche dagli elenchi e dal numero della richiesta, così che giri di nuovo per ogni richiesta |
| T5 | Job di provisioning | Termina le sessioni di ogni login del tenant, riconosciuto dal nome intero. Guarda prima di cambiare qualcosa, e rifiuta di far uscire un login che ha diritti o la cui release è nella coppia registrata. Dà e toglie il diritto di connettersi, scrive la voce in OpenBao, e scrive il segno quando l'owner è uscito |
| T6 | L'owner esce | Una nuova password in un Secret proprio, `tenant-<id>--owner-db`; il vecchio Secret è cancellato. Il Job termina le altre sessioni dell'owner finché non ce n'è più nessuna, e scrive il segno per ultimo |
| T7 | `values.schema.json` | Accetta `logins`, `loginsLeave` e `loginsRequest` nel file del tenant, ciascuno dei quali può mancare |
| T8 | L'autorità di certificazione del server di database | Il suo certificato, senza la chiave privata, arriva nel namespace di ogni tenant con un login di una release, come Secret `db-ca`, così che il prodotto controlli il server |

**Il chart del prodotto e l'evento, P1 e P2: chiusi, non servono.** Avrebbero messo il livello e il passaggio nel nome del Job di migrazione, così che un cambio di livello esegua di nuovo il migrator. Un tenant con un prodotto oggi non può cambiare livello, e il design di quel cambio toglie prima il prodotto, il suo Job compreso ([ADR 0012](/adr/0012-packaging-gitops-and-promotion.md)).

#### Come l'elenco dei login arriva alla piattaforma

Il primo testo di questo record metteva l'elenco nel file di release. Dal 2026-12-26 ogni tenant ha due Application, e la parte della piattaforma non può leggere i repository delle release, così che un commit di release non firmato non possa ritardare una sospensione. **Perciò l'elenco è nel file del tenant, e solo `tenant-manager` lo scrive.** Sono state confrontate altre quattro vie: un file in più per ogni tenant, un elenco per l'intero hub, login creati dalla parte del prodotto, e alla fine il file di release letto dalla parte della piattaforma. Il file del tenant ha vinto perché una sospensione, una riattivazione, uno spostamento e una purge chiudono e aprono allora ogni login con il commit che fanno comunque.

| Campo | Significato |
|---|---|
| `logins` | Chi può accedere al database del tenant: fino a quattro release, la più recente per prima, e `owner` per ultimo finché un prodotto lavora come proprietario. Senza il campo, solo il proprietario, come prima |
| `loginsLeave` | Login in uscita, fino a otto. Il Job di provisioning toglie loro il diritto di connettersi |
| `loginsRequest` | Un numero nuovo a ogni modifica dei due elenchi. È nel nome del Job di provisioning, così che un Job terminato per una richiesta precedente con lo stesso elenco non possa garantire per questa |

- **Chi chiede.** La pipeline di release, con un token di un ruolo proprio, `releaser` ([ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md)). Un operatore corregge un elenco, e solo un operatore toglie `owner` da un tenant con un prodotto.
- **Quando può seguire una release.** Il control plane mostra il login, e nessun elenco è in attesa. Un secondo blocco è nel chart del prodotto: né il suo workload né il suo Job di migrazione partono senza il Secret di quel login.
- **Che cosa costa.** Una release con un numero nuovo ha bisogno del control plane quando viene tagliata. In un'emergenza una patch build della release in esecuzione non richiede un nuovo login; una con un numero nuovo richiede un login che sia stato visto.
- **È spento finché qualcuno non lo accende.** Un'installazione che parte con due Application lo ha acceso fin dall'inizio. Una convertita lo accende come ultimo atto ([ADR 0012](/adr/0012-packaging-gitops-and-promotion.md)).

#### L'ordine per un tenant che esiste

Il primo testo aveva quattro passi per l'intera piattaforma. Ogni tenant ora va per la propria strada, al ritmo delle sue release:

| Passo | `logins` | Esegue | Una release indietro |
|---|---|---|---|
| 1. Una patch build il cui chart accetta i tre campi, e non cambia altro | Nessuno | 1.6, come owner | Come prima |
| 2. Si chiede il login di 1.7 | `1.7`, `owner` | 1.6 | Come prima |
| 3. 1.7, la prima release sotto le regole; non cambia alcuna forma | Lo stesso | 1.7, con il proprio login | 1.6, che lavora come owner |
| 4. Si chiede il login di 1.8, e segue 1.8, senza backfill | `1.8`, `1.7`, `owner` | 1.8 | 1.7 |
| 5. **Un operatore toglie l'owner** | `1.8`, `1.7` | 1.8 | 1.7 |
| 6. Si chiede il login di 1.9, e segue 1.9, **la prima che può portare un backfill** | `1.9`, `1.8`, `1.7` | 1.9 | 1.8 |

#### Dove la piattaforma si discosta dal primo testo

Per il decisore, che può ribaltare ciascuno di questi punti. La promessa resta: un login per ogni release, diritti per due di essi da parte del motore, una release indietro senza perdite.

- L'elenco è nel file del tenant, non nel file di release (C16).
- Un login se ne va con la richiesta successiva e in due passi, non dopo un passo in avanti finito bene con un commit proprio.
- I login sono protetti dal pruning finché non se ne vanno (T1).
- Una sola voce in OpenBao per tutti i login di un tenant, non una per ciascuno (T3).
- L'operator del database applica le password. Il Job non le imposta né accede come ciascuna release (T5).
- L'owner esce dopo la *seconda* release, per mano di una persona, per sempre; non "quando nessuna build in servizio usa l'owner".
- Il Job non chiude i login per un cambio di livello, perché un tenant con un elenco non può ancora cambiare livello (T5).
- Il limite sulle istruzioni e il controllo di un client perso sono del migrator, non del Job (C11).
- I limiti di connessioni dell'owner restano quelli di prima (T1, T6).
- Se manca il login della release *propria*, il migrator termina con 12, "riprova"; il login della release precedente può mancare.
- Il nome del Job di migrazione non porta né il livello né il passaggio (P1, P2).
- I tenant premium ricevono i login più avanti (T2).
- I prodotti hanno cinque tentativi invece di dieci ([ADR 0012](/adr/0012-packaging-gitops-and-promotion.md)).
- Un'emergenza torna indietro di una release al massimo, e mai a una build che lavora come owner una volta che l'owner è uscito (C2).
