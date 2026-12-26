---
doc_type: adr
title: Contratti ed eventi tra servizi, con versioni in cui si legge prima di inviare, una outbox nostra e file di contratto controllati nella pull request
status: proposed
date: 2026-12-24
deciders: Massimiliano La Puma
source_sha256: 3b394d20be1d933429f359fa16c9e1569a2624c8a8e6994a6f3058c35eea442d
---

# ADR 0015: Contratti ed eventi tra servizi, con versioni in cui si legge prima di inviare, una outbox nostra e file di contratto controllati nella pull request

## Contesto e problema

Un prodotto è fatto di diversi servizi in .NET, Node.js o TypeScript e Python, rilasciati tutti insieme da un solo repository ([ADR 0011](/adr/0011-repository-strategy.md)); i prodotti sono rilasciati separatamente l'uno dall'altro. Ogni tenant ha database propri su PostgreSQL, SQL Server o MongoDB ([ADR 0005](/adr/0005-tenant-data-isolation-model.md)), e un tenant può tornare indietro di una release mentre i suoi dati restano ([ADR 0014](/adr/0014-schema-change-and-rollback.md), proposto). I servizi di un prodotto possono stare nello stesso database di un tenant, dove il motore non li separa; i servizi di prodotti diversi sono rilasciati separatamente. Un servizio deve venire a sapere che cosa è cambiato in un altro, e un messaggio inviato non si può ritirare. La domanda è come un servizio avvisa un altro, come i contratti vengono scritti, versionati e controllati, come un evento lascia un database senza andare perso, che cosa vale quando una release torna indietro o un tenant è sospeso, e che cosa si fa quando il database di un tenant viene ripristinato.

## Fattori decisionali

- Tornare indietro di una release resta sicuro con messaggi in viaggio.
- Nessun evento va perso senza che qualcuno venga avvisato, e un duplicato non ha un secondo effetto.
- Nessun messaggio di un tenant raggiunge i dati di un altro tenant.
- Le stesse regole su tre motori, su Azure, Google Cloud e on premises, qualunque prodotto di messaging venga scelto in seguito.
- Poche regole, ciascuna imposta da un motore o verificata da un test, per un team piccolo.
- Per il modo in cui un evento lascia il database: i tre motori (25), poco da far girare (25), ordine per un'entità e duplicati (20), coerenza con l'[ADR 0003](/adr/0003-agnostic-or-native-per-capability.md) e i linguaggi (15), licenza e uscita (15).
- Per il controllo dei contratti: trovare ciò che impedirebbe un ritorno (30), sforzo (30), chiamate ed eventi in tre linguaggi (20), uso tra repository (10), licenza e uscita (10). Una differenza di 15 punti o meno è un pareggio, come nell'ADR 0003.

## Opzioni considerate

Come un evento lascia il database, con punteggio:

- Una tabella outbox nostra con un relay a polling
- La outbox di Dapr
- Lettura del log del motore
- Un framework di messaging

Come si controlla un contratto, con punteggio:

- File di contratto confrontati nella pull request, con messaggi di esempio
- File Pact senza server
- Pact con un broker
- Uno schema registry

Confrontate a parole:

- Una modifica che riguarda due servizi di un prodotto: ciascuno modifica le proprie tabelle e un evento avvisa l'altro; una sola transazione sulle tabelle di entrambi; un solo servizio per entrambi
- Modifica di un evento: prima il lettore, una sola versione inviata; entrambe le versioni inviate per un certo tempo
- Versione di un'API: nel path; in un parametro di query; in un header o media type
- Formato di un evento: JSON Schema; AsyncAPI; Protobuf con `buf`; Avro
- Tenant nel broker: uno spazio per tenant e prodotto; un topic condiviso con il tenant nel messaggio
- Dopo il ripristino di un tenant: una lista e una persona; riallineare automaticamente gli altri servizi
- Saga: orchestrazione nel servizio proprietario; Dapr Workflow; coreografia

## Decisione

Opzione scelta: "Una tabella outbox nostra con un relay a polling", insieme a "File di contratto confrontati nella pull request, con messaggi di esempio", perché sono un pattern pubblicato, funzionano con qualsiasi broker e non aggiungono alcun servizio da far girare. **Vengono adottati prima su PostgreSQL con un solo linguaggio**; un altro motore o linguaggio solo dopo che ha superato la suite di test del pezzo eseguibile, che prima va adattata.

**Che cosa è stato eseguito, e dove.** Il 2026-12-24 un pezzo eseguibile, `reference/service-contracts/`, ha superato i suoi casi su un Mac, con Node.js, PostgreSQL e NATS (vedi "Conferma"). **Nulla è stato eseguito su SQL Server, MongoDB, .NET, Python, Dapr, un cluster o un broker cloud.** Prima di allora le regole erano state esplorate da un piccolo programma entro limiti dichiarati, e due verifiche indipendenti hanno letto le prime due versioni del design, non la terza.

**Come è stata decisa.** Il 2026-12-23 il decisore ha approvato in anticipo i design, a condizione che si fondino sulle best practice e abbiano senso. In forza di quell'approvazione il coordinatore ha ritirato, il 2026-12-24, una promessa precedente di questo record: riallineare automaticamente gli altri servizi dopo un ripristino. Il decisore può cambiare qualsiasi riga. Le cifre marcate "proposto" non hanno una fonte.

- **I contratti sono file.** OpenAPI per le chiamate, JSON Schema per gli eventi, perché un solo linguaggio che una persona può leggere serve a entrambi; il prezzo è un piccolo checker nostro, poiché non è stato trovato uno strumento offline maturo. I file stanno accanto al servizio che li offre, che [ha la responsabilità di non rompere chi lo usa](https://cloud.google.com/resources/rearchitecting-to-cloud-native). Ogni ricevente ha un file con i soli campi che legge. Tra prodotti i file vengono da un repository a parte, come chiede l'ADR 0011 per ciò che usa più di un prodotto: schemi e non classi, perché [una libreria di eventi condivisa accoppia i servizi](https://learn.microsoft.com/dotnet/architecture/microservices/multi-container-microservice-net-applications/integration-event-based-microservice-communications).
- **Un servizio è proprietario delle sue tabelle**, in uno schema proprio nel database del tenant. Il motore non separa i servizi di un prodotto, perché l'ADR 0014 dà un login per release; il controllo è che i test di ogni servizio girino su un database che contiene solo il suo schema (non fatto nel pezzo eseguibile).
- **Eventi anche dentro un prodotto.** Dove due servizi condividono un database, una sola transazione potrebbe modificare le tabelle di entrambi, senza outbox. Non si usa: un servizio dovrebbe conoscere e scrivere le tabelle dell'altro, e [il problema è condividere le tabelle, non condividere un server](https://learn.microsoft.com/azure/architecture/microservices/design/data-considerations). Quelle tabelle sarebbero un contratto che nessun file dichiara e nessun controllo confronta, e i test su un database con un solo schema fallirebbero (deduzione). I dati che devono coincidere in ogni istante appartengono a un solo servizio, con una transazione locale; due servizi che [si scambiano dati di continuo](https://learn.microsoft.com/azure/architecture/microservices/design/data-considerations) possono avere il confine sbagliato.
- **Versioni.** Una sola versione major: nel path di un'API, come fanno [Google](https://google.aip.dev/185) e [Kubernetes](https://kubernetes.io/docs/reference/using-api/), e alla fine del `type` di un evento, in una busta [CloudEvents](https://github.com/cloudevents/spec/blob/v1.0.2/cloudevents/spec.md) con `specversion`, `id`, `source`, `type`, `subject`, `time`, `dataschema`, il tenant e la versione dell'entità. Cambia solo per una modifica incompatibile: [rimozione, cambio di nome, altro tipo, un nuovo campo obbligatorio, altro valore predefinito o altro significato](https://google.aip.dev/180). Un nuovo campo facoltativo è compatibile, salvo dove un ricevente memorizza un messaggio e lo inoltra: quel servizio [deve conservare i campi che non conosce](https://learn.microsoft.com/azure/service-fabric/service-fabric-work-with-reliable-collections). La posizione della versione alla fine di `type` è una proposta, e le fonti sono divise sul path di un'API: i servizi di Azure usano [un parametro di query](https://raw.githubusercontent.com/microsoft/api-guidelines/vNext/azure/Guidelines.md).
- **Prima il lettore.** Ciò che una release invia è capito dalla release precedente, e ciò che hanno inviato le ultime sei release è capito da questa. Una nuova versione, un nuovo valore di un campo noto, un nuovo evento su cui qualcuno deve agire e una nuova operazione sono capiti nella release N e inviati da N+1. È la regola di Kubernetes per le proprie versioni, fatta in modo che gli utenti possano [tornare a una release precedente](https://kubernetes.io/docs/reference/using-api/deprecation-policy/). Le fonti non concordano su un nuovo valore: compatibile per [Microsoft Graph](https://learn.microsoft.com/graph/versioning-and-support), non per [Kubernetes](https://github.com/kubernetes/community/blob/master/contributors/devel/sig-architecture/api_changes.md); si prende la lettura più rigida. Il vecchio lettore resta per altre sei release (proposto), perché dopo un ritiro la flotta può averne sei.
- **I messaggi di N quando un tenant torna a N-1** restano nella coda, nel log o nella outbox, e N-1 li legge. Non vengono ritirati; uno sbagliato è seguito da un nuovo evento. Tra prodotti, una nuova versione major non viene inviata finché il prodotto ricevente di ogni tenant, compreso il più lento, non è una release oltre la prima che la legge; uno script deve controllarlo prima che venga tagliata la release che invia; non è scritto.
- **La outbox.** L'evento viene scritto [nella transazione della modifica](https://microservices.io/patterns/data/transactional-outbox.html). Un relay per ogni servizio e tenant invia le righe marcate come non inviate. Detiene un lease, una riga con un proprietario e una scadenza, e non tiene aperta alcuna transazione mentre invia. Non si basa mai su "l'ultimo numero", perché [una transazione aperta può ancora sottoporre a commit un numero più basso](https://learn.microsoft.com/sql/t-sql/functions/min-active-rowversion-transact-sql?view=sql-server-ver17). Pubblica con il client open del broker, o con Dapr dove l'ADR 0003 mette Dapr. Una riga che il broker rifiuta aspetta di più dopo ogni tentativo e lascia passare le altre; dopo cinque tentativi viene marcata, con un alert. Un evento successivo della stessa entità può allora partire prima, e decide la versione; anche l'età della riga non inviata più vecchia ha un alert. Il lease e la versione presa dall'orologio sono nostri; sono passati su PostgreSQL e non sono provati su SQL Server e MongoDB, dove le transazioni richiedono [un replica set](https://www.mongodb.com/docs/manual/core/transactions-production-consideration/): **nessuna outbox lì prima che i test di crash, duplicato e ordine passino su quel motore.**
- **Il ricevente** si pone cinque domande in una sola transazione. È il mio tenant? Se no, il messaggio è rifiutato e il suo contenuto non viene memorizzato; il suo id va in una tabella a parte, perché tra i messaggi messi da parte conterebbe come avuto. [L'ho già avuto](https://learn.microsoft.com/azure/architecture/patterns/idempotent-consumer)? Risponde una chiave univoca su source, id e ricevente. È per me? Una lista dichiarata elenca i tipi che ignora; nel broker non c'è alcun filtro, perché su Pub/Sub [un filtro non si può modificare e scarta ciò che non corrisponde](https://docs.cloud.google.com/pubsub/docs/subscription-message-filter). Riesco a leggerlo? Se no, va in una tabella set-aside con una chiave propria, con un alert, e viene ritentato a ogni avvio del servizio, quindi anche da ogni nuova release. È più recente della mia copia? Risponde la versione dell'entità, presa dall'orologio del database e mai inferiore all'ultima, perché dopo un ripristino un contatore si ripete e ogni modifica successiva verrebbe rifiutata in silenzio (visto nel caso B6 con un contatore).
- **Tenant.** [Un topic condiviso non è un confine](https://cheatsheetseries.owasp.org/cheatsheets/Multi_Tenant_Security_Cheat_Sheet.html). Ogni tenant ha, per ciascun prodotto, uno spazio e una credenziale propri nel broker, che il broker impone, e il ricevente ricontrolla. Un topic per prodotto, non per tipo di evento, tiene centinaia di tenant dentro i [10.000 topic e subscription per progetto di Pub/Sub](https://docs.cloud.google.com/pubsub/quotas). La robustezza varia da prodotto a prodotto: su Service Bus entità separate sono valutate [medie e un namespace per tenant alto](https://learn.microsoft.com/azure/architecture/guide/multitenant/service/service-bus).
- **Stato completo.** Un evento che alimenta una copia porta [tutto lo stato](https://learn.microsoft.com/azure/architecture/patterns/idempotent-consumer) che la copia conserva, mai solo ciò che è cambiato; altrimenti il controllo della versione scarta una modifica in silenzio. È una regola per gli autori, che il controllo dei contratti aiuta e il test dell'ordine mostra.
- **Una lista per ricevente.** Per ogni ricevente: ogni riga inviata di un tipo che accetta, inviata da quando ha cominciato ad accettarlo, che non è né nella sua inbox né messa da parte. Viene prodotta ogni giorno, con un alert, e prima di ogni apertura di un tenant: una riattivazione dopo qualsiasi sospensione, un cambio di tier, un ripristino. La risposta abituale è inviare di nuovo, il che è innocuo perché i riceventi riconoscono l'id. Anche lo spazio di dead-letter del broker, dove c'è, viene sorvegliato.
- **Conservazione** (proposto). Il contenuto di un evento inviato resta 14 giorni, così che una persona possa agire sulla lista; gli identificativi restano 45 giorni nella outbox ([35, la finestra di ripristino più lunga trovata](https://docs.cloud.google.com/sql/docs/postgres/backup-recovery/configure-pitr), e altri 10) e 100 nella inbox, perché una outbox ripristinata può contenere righe vecchie di 80 giorni e una risposta alla lista può arrivare tardi. Ciò che è non inviato, rifiutato o messo da parte resta finché non viene inviato o il suo responsabile non lo sistema.
- **Ripristino di un tenant: una lista e una persona.** Un ripristino perde ciò che è stato scritto dopo l'istante scelto, per definizione. Nulla nel broker viene eliminato e nulla viene inviato di nuovo automaticamente. Prima che il tenant venga aperto, la stessa lista viene prodotta due volte: sui database come sono, e con la outbox del database danneggiato, che l'ADR 0014 conserva, come seconda fonte. Una persona decide caso per caso o tipo per tipo e firma, e il responsabile del tenant viene informato. Un Job approvato della piattaforma, con il livello di modifica dei dati dell'[ADR 0008](/adr/0008-operator-access-to-tenant-data.md), esegue la decisione. La decisione copre ogni riga della seconda fonte: un evento perso che nessuno rifiuta arriva comunque se è nel broker (visto), e un rifiuto vale per un solo ricevente, quindi viene scritto per ogni ricevente che accetta il tipo. **La lista copre solo gli eventi tra i nostri servizi**: le chiamate sono mostrate nella misura in cui i riceventi le hanno registrate, e pagamenti, mail e altri effetti esterni non sono in nessuna lista. È una riconciliazione a mano: non è stata trovata alcuna fonte per una automatica, e servizi con backup separati non possono essere [insieme disponibili e coerenti](https://design.inf.usi.ch/sites/default/files/biblio/bac-theorem.pdf). È sostenibile grazie agli identificativi, alla inbox e al database danneggiato. Dove il broker tiene un log, una persona può far [rileggere il log](https://learn.microsoft.com/azure/event-hubs/event-hubs-federation-patterns) a un ricevente ripristinato.
- **Sospensione e cambio di tier.** Prima si ferma il relay e i riceventi svuotano lo spazio del tenant per alcuni minuti; poi si ferma il workload, e la lista viene prodotta prima dell'apertura. Le subscription sono impostate perché non scadano mai, perché su Pub/Sub [una inattiva termina dopo 31 giorni per impostazione predefinita](https://docs.cloud.google.com/pubsub/docs/subscription-properties). In un cambio di tier lo spazio vecchio viene eliminato solo quando la lista è vuota.
- **Saga.** Solo quando un atto di business modifica dati di due o più servizi e un passo successivo può essere rifiutato. Orchestrazione, [consigliata tra servizi dove serve un rollback](https://docs.aws.amazon.com/prescriptive-guidance/latest/modernization-integrating-microservices/choosing-approach.html), nel servizio che è proprietario dell'atto, con una riga di stato e la stessa outbox. La coreografia si limita a informare. I passi che [non si possono annullare](https://learn.microsoft.com/azure/architecture/patterns/compensating-transaction) vengono dopo ogni controllo che può rifiutare. Una compensazione è un fatto nuovo e [non riporta lo stato precedente](https://www.cs.cornell.edu/andru/cs711/2002fa/reading/sagas.pdf); una che fallisce passa a una persona. Dopo una sospensione, una scadenza superata fa sì che la saga prima interroghi. Le saghe aperte vengono concluse, oppure elencate e firmate, prima di un offboarding.
- **Controlli.** Nella pull request: ciò che questa release invia è accettato dalla precedente, e ciò che ha inviato ciascuna delle ultime sei release con tag è accettato da questa; [oasdiff](https://github.com/oasdiff/oasdiff/blob/main/docs/BREAKING-CHANGES.md) confronta i file OpenAPI e fallisce anche su ciò che non può confermare; gli esempi scritti dai test del mittente vengono letti da quelli del ricevente. Prima che una release venga tagliata: il test con la release vicina dell'ADR 0014, con messaggi.
- **Un prodotto di messaging**, scelto in un argomento successivo, deve offrire: consegna almeno una volta con conferma; uno spazio con credenziale propria per ogni tenant e prodotto, eliminabile da solo; diritti separati per pubblicare e per leggere; messaggi non letti conservati 7 giorni e subscription che non scadono mai; messaggi di 64 KiB con attributi leggibili senza il contenuto; un client open nei tre linguaggi o un componente Dapr stabile; una forma locale. Ordine, replay, filtri e uno spazio di dead-letter non sono richiesti.
- **Non si fa**: tabelle lette da un altro servizio, [transazioni distribuite](https://learn.microsoft.com/dotnet/architecture/microservices/architect-microservice-container-applications/distributed-data-management), [event sourcing come scelta predefinita](https://learn.microsoft.com/azure/architecture/patterns/event-sourcing), un registry prima che serva, la pubblicazione dopo il commit senza una outbox, [entità del database come eventi](https://learn.microsoft.com/azure/architecture/guide/architecture-styles/microservices), lunghe catene di chiamate, classi di eventi condivise.

**Come si leggono i punteggi.** Outbox: tabella propria 380, log del motore 295, Dapr 290, framework 280. Controlli: file 380, file Pact 330, Pact con un broker 310, registry 270. Il secondo vantaggio scende a 20 quando dieci punti passano dallo sforzo alla capacità di trovare i problemi, e a un pareggio, con Pact avanti di 10, quando ne passano venti. Pesi e punteggi sono una proposta dell'autore.

### Conseguenze

- Positivo, perché un tenant può tornare indietro di una release con messaggi in attesa, e non serve alcuna funzione del broker.
- Positivo, perché il prodotto di messaging può cambiare senza cambiare le regole.
- Positivo, perché una modifica incompatibile si ferma nella pull request e indica il ricevente che si romperebbe.
- Negativo, perché una nuova versione o un nuovo valore richiede una release in più, e i vecchi lettori restano nel codice per mesi.
- Negativo, perché relay, ricevente, lista e controllo degli schemi degli eventi sono codice nostro; tre linguaggi su tre motori ne sarebbero nove forme, ed è per questo che si comincia con una.
- Negativo, perché due servizi che condividono un database hanno comunque bisogno di outbox, inbox e lista per ciò che potrebbe fare una sola transazione, e i loro dati coincidono solo dopo un ritardo.
- Negativo, perché una riga che il broker rifiuta può partire dopo una successiva della stessa entità, quindi un ricevente che somma non deve dipendere dall'ordine.
- Negativo, perché qualcuno deve rispondere alla lista giornaliera: dopo 14 giorni il contenuto è sparito, dopo 45 anche la riga.
- Negativo, perché la outbox contiene dati di business, dati personali compresi, per 14 giorni dopo l'invio, e i messaggi non inviati, rifiutati o messi da parte senza un limite massimo finché qualcuno non li sistema.
- Negativo, perché dopo un ripristino gli altri servizi conservano fatti che il tenant ha perso finché una persona non decide, e la lista di un tenant molto attivo può avere migliaia di righe.
- Negativo, perché un cambio di significato non è visto da nessuno strumento, e un effetto fuori dal database può avvenire due volte se l'altra parte non accetta una chiave.
- Negativo, perché un tipo che un ricevente non accettava ancora quando è stato inviato non è in nessuna lista; solo il controllo nella pull request lo impedisce.
- Negativo, perché un tenant che attraversa più di sei release in un giorno con un vecchio messaggio non letto conserva quel messaggio messo da parte; nulla lo impedisce.
- Neutro, perché questo record chiede modifiche all'ADR 0006, all'ADR 0008, all'ADR 0011, all'ADR 0012, all'ADR 0013 e all'ADR 0014. Nessuna è stata fatta; i testi sono sotto, in [Modifiche che questa decisione richiede](#modifiche-che-questa-decisione-richiede).

### Conferma

- Il programma che ha esplorato le regole per questo design: un mittente con due tipi di evento, uno o due riceventi, release e un ritorno, duplicati, qualsiasi ordine, messaggi scartati dal broker, sospensioni, un cambio di tier e ripristini. Il 2026-12-24 i suoi otto scenari sono terminati senza trovare nulla, e ciascuna di quattordici regole, tolta da sola, ha portato a un fallimento. Non dice nulla su motori, broker o il nostro codice, e non fa parte del pezzo eseguibile. Non si può ripetere da questo repository.
- `task service-contracts:check` (offline, parte di `task verify`), 2026-12-24, exit 0, 27 test superati e **11 saltati**: modifiche di contratti rifiutate e accettate, un vecchio lettore rimosso troppo presto, esempi di una release letti dalla sua vicina, campi sconosciuti conservati da un servizio che inoltra un messaggio. Gli 11 sono i casi con oasdiff, che vi girano solo quando è installato.
- `task ref:service-contracts` (sulla macchina `cad`; Node.js, con PostgreSQL e NATS in container), 2026-12-24, exit 0 in 127 s, 46 casi su 46 e gli 11 con oasdiff: ordine, con due tipi di evento in ordine inverso e due eventi di una stessa transazione; la lista, con due riceventi di cui uno ha il messaggio, un messaggio messo da parte, uno più vecchio della conservazione del broker, uno spazio svuotato e un database rimesso com'era da una copia, non con un ripristino a un istante; un ritorno con messaggi in viaggio, crash attorno all'invio, 150 righe che il broker rifiuta davanti a quelle buone, il messaggio di un altro tenant e una saga. Per le regole principali lo stesso caso è stato eseguito anche con la regola violata, e il fallimento si è visto. La suite è ciò che un altro linguaggio o motore deve superare. Pilota il campione: le sue chiamate, i suoi nomi e le sue tabelle, con punti in cui fermarsi e regole da violare dentro il servizio. Un altro linguaggio deve riscrivere i due servizi del campione; il servizio di un team richiede che la suite gli venga adattata; un altro motore richiede anche query proprie. Nulla di questo è stato fatto, e lo sforzo non è stimato. Risultati e limiti: `reference/service-contracts/RESULTS.md`.
- Non costruiti: il controllo in una vera pull request, il test con la release vicina con messaggi, lo script sul tenant più lento, la pianificazione giornaliera della lista.
- `task content:lint` passa su questo ADR.

## Pro e contro delle opzioni

### Una tabella outbox nostra con un relay a polling

- Positivo, perché [funziona con qualsiasi database SQL](https://microservices.io/patterns/data/polling-publisher.html), e su MongoDB con una transazione.
- Positivo, perché gli identificativi restano nel database del tenant, per la lista dopo un ripristino.
- Negativo, perché il relay va scritto da noi, e l'ordine [è delicato](https://microservices.io/patterns/data/polling-publisher.html).

### La outbox di Dapr

- Positivo, perché non c'è alcun relay da scrivere.
- Negativo, perché copre lo [stato salvato tramite l'API propria di Dapr](https://docs.dapr.io/developing-applications/building-blocks/state-management/howto-outbox/), mentre l'ADR 0003 usa PostgreSQL direttamente.

### Lettura del log del motore

- Positivo, perché l'ordine è quello del log.
- Negativo, perché richiede [il logical decoding e un connector](https://debezium.io/documentation/reference/stable/connectors/postgresql.html), e su Cloud SQL il suo stato [non viene ripristinato](https://docs.cloud.google.com/sql/docs/postgres/replication/configure-logical-replication).

### Un framework di messaging

- Positivo, perché [Microsoft ne consiglia uno](https://learn.microsoft.com/azure/architecture/guide/architecture-styles/microservices) rispetto a logica scritta su misura.
- Negativo, perché quelli che cita sono per .NET, e [MassTransit v9 è commerciale](https://masstransit.massient.com/introduction/v9-announcement).

### File di contratto confrontati nella pull request, con messaggi di esempio

- Positivo, perché in un solo repository i file di tutte le parti sono già insieme, e non serve alcun server.
- Negativo, perché gli strumenti trovati per JSON Schema sono [alpha](https://docs.rs/crate/jsoncompat/0.4.2) o senza data, quindi un piccolo script è nostro, su una parte limitata del linguaggio.

### File Pact senza server

- Positivo, perché provano [ciò che i riceventi usano davvero](https://docs.pact.io/), e si scambiano [con qualsiasi mezzo](https://docs.pact.io/pact_broker).
- Negativo, perché è uno strato in più da imparare, e [non si adatta a riceventi che non si possono identificare](https://docs.pact.io/getting_started/what_is_pact_good_for).

### Pact con un broker

- Positivo, perché risponde [se una versione può essere distribuita](https://docs.pact.io/pact_broker/can_i_deploy).
- Negativo, perché è un servizio con un database, e una registrazione di ogni deployment.

### Uno schema registry

- Positivo, perché è pensato per molti team su un unico log.
- Positivo, perché confronta un nuovo schema con le [versioni precedenti, in modalità che includono la regola "prima il lettore"](https://docs.confluent.io/platform/current/schema-registry/fundamentals/schema-evolution.html).
- Negativo, perché rifiuta a runtime, dopo che la modifica è stata sottoposta a commit (deduzione), non ha le chiamate, e su Azure la compatibilità copre [solo Avro](https://learn.microsoft.com/azure/event-hubs/schema-registry-concepts).

### Una modifica che riguarda due servizi di un prodotto

- *Ciascuno modifica le proprie tabelle, e un evento avvisa l'altro* (scelta). Positivo, perché ogni servizio si può testare e modificare da solo, e lo stesso modo funziona tra prodotti. Negativo, perché l'altro lo viene a sapere più tardi, e lo trasporta codice nostro.
- *Una sola transazione sulle tabelle di entrambi*. Positivo, perché entrambi coincidono subito, e i dati [tenuti in un solo database e salvati insieme nel backup](https://design.inf.usi.ch/sites/default/files/biblio/bac-theorem.pdf) tornano anche insieme dopo un ripristino. Negativo, perché accoppia i due, e funziona solo dove condividono un database.
- *Un solo servizio per entrambi*. Positivo, perché la transazione è locale e nessuna tabella è condivisa. Negativo, perché due parti che hanno poco a che fare l'una con l'altra diventano una (deduzione). È la risposta dove i dati devono coincidere in ogni istante.

### Modifica di un evento

- *Prima il lettore, una sola versione inviata* (scelta). Positivo, perché ogni fatto è un solo messaggio. Negativo, perché il mittente aspetta i suoi riceventi.
- *Entrambe le versioni inviate per un certo tempo*, cosa che [CloudEvents incoraggia](https://github.com/cloudevents/spec/blob/v1.0.2/cloudevents/primer.md). Positivo, perché i riceventi sconosciuti non si rompono. Negativo, perché un ricevente che cambia release tra le due può perdere o ripetere il fatto, a meno che le due condividano una chiave (deduzione).

### Versione di un'API

- *Nel path* (scelta). Positivo, perché un router e un revisore la vedono. Negativo, perché è [ingombrante man mano che le versioni si accumulano](https://learn.microsoft.com/azure/architecture/best-practices/api-design).
- *In un parametro di query*, [come fanno i servizi di Azure](https://raw.githubusercontent.com/microsoft/api-guidelines/vNext/azure/Guidelines.md), oppure *in un header o media type*, che la [linea guida](https://opensource.zalando.com/restful-api-guidelines/) di un'azienda preferisce (ne sono stati letti solo i titoli delle regole). Negativo, perché router e revisori la vedono meno facilmente (deduzione).

### Formato di un evento

- *JSON Schema* (scelta). Positivo, perché una persona può leggere un messaggio senza uno schema. Negativo, perché il controllo va scritto da noi.
- *AsyncAPI*. Positivo, perché descrive [l'intera API dei messaggi](https://www.asyncapi.com/docs/reference/specification/v3.0.0). Negativo, perché aggiunge un documento attorno agli stessi schemi.
- *Protobuf con `buf`*. Positivo, perché [`buf breaking`](https://buf.build/docs/breaking/) funziona offline. Negativo, perché la sua forma JSON [non conserva i campi sconosciuti](https://protobuf.dev/programming-guides/json/), e la sua forma binaria non è leggibile senza lo schema (deduzione).
- *Avro*. Negativo, perché un messaggio ha bisogno dello [schema che lo ha scritto](https://docs.cloud.google.com/pubsub/docs/schemas-valid) per essere letto.

### Tenant nel broker

- *Uno spazio per tenant e prodotto* (scelta). Positivo, perché la credenziale del broker separa i tenant. Negativo, perché il numero di oggetti cresce con i tenant.
- *Un topic condiviso con il tenant nel messaggio*. Positivo, perché richiede meno topic. Negativo, perché solo il nostro ricevente separa i tenant, e i processi di ciascun tenant hanno comunque bisogno di una subscription (deduzione).

### Dopo il ripristino di un tenant

- *Una lista e una persona* (scelta). Positivo, perché dice che cosa è andato perso e non si fonda su nulla di non dimostrato. Negativo, perché richiede il tempo di una persona.
- *Riallineare automaticamente gli altri servizi*. Negativo, perché non è stata trovata alcuna fonte, e una revisione del primo design ha trovato modi in cui perdeva o ripeteva eventi.

### Saga

- *Orchestrazione nel servizio proprietario* (scelta). Positivo, perché una sola tabella mostra a che punto è ogni caso. Negativo, perché è [un punto di guasto](https://learn.microsoft.com/azure/architecture/patterns/saga) e codice nostro.
- *Dapr Workflow*. Positivo, perché è [fatto per questo](https://docs.dapr.io/developing-applications/building-blocks/workflow/workflow-patterns/). Negativo, perché il suo state store va ripristinato insieme al resto (deduzione).
- *Coreografia*. Positivo, perché è semplice per pochi servizi. Negativo, perché è [difficile vedere chi reagisce a che cosa](https://learn.microsoft.com/azure/architecture/patterns/saga).

## Ulteriori informazioni

- Capitolo: [Contratti ed eventi tra servizi](/03-database-releases/service-contracts-and-events.mdx).
- Correlati: [ADR 0014](/adr/0014-schema-change-and-rollback.md) (proposto; le quattro release per i dati memorizzati, il test con la release vicina, il ripristino di un tenant), [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md) (Dapr, punteggi), [ADR 0005](/adr/0005-tenant-data-isolation-model.md) (un database per tenant), [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) (sospensione, cambio di tier e purge), [ADR 0008](/adr/0008-operator-access-to-tenant-data.md) (il Job approvato), [ADR 0007](/adr/0007-tenant-identity-and-routing.md) (il claim del tenant), [ADR 0009](/adr/0009-tenant-release-rings-and-version-policy.md) (release in volo), [ADR 0011](/adr/0011-repository-strategy.md) (un repository a parte per ciò che usano più prodotti), [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md) (file di release), [ADR 0013](/adr/0013-pipelines-and-software-supply-chain.md) (dove girano i controlli).
- Aperto per il decisore: se i prodotti oggi si scambiano eventi, anche con riceventi esterni al gruppo; per quanto tempo i dati personali possono restare nei messaggi; chi decide sulle liste dopo un ripristino, e chi firma le saghe aperte prima di un purge.
- Da rivedere quando:
  - due servizi risultano avere bisogno di dati che coincidono in ogni istante (un solo servizio per entrambi);
  - compaiono riceventi che non si possono elencare (entrambe le versioni di un evento, con una chiave condivisa);
  - una coppia di team in repository diversi ha bisogno di più di un controllo di forma (Pact per quella coppia);
  - più team pubblicano su un unico log, o si usa un formato binario (un registry);
  - il polling costa troppo sul database di un tenant, con misure alla mano;
  - servono molte saghe lunghe con timer (Dapr Workflow).
- UNVERIFIED: il lease e la versione presa dall'orologio su SQL Server e MongoDB; i limiti su identità e account in ciascun prodotto di messaging per centinaia di tenant; come le librerie per Node.js trattano i campi sconosciuti; il costo del polling a vuoto e della lista giornaliera per centinaia di tenant; quanto tempo serve a una persona per la lista di un tenant molto attivo.

### Modifiche che questa decisione richiede

**Da X1 a X5 sono proposte. Nessuna è stata fatta**, e nessun altro record è stato modificato per questa. Ogni testo della terza colonna è stato trovato una volta nel suo file il 2026-12-24. Il decisore può accettare o scartare ciascuna riga.

| Id | Dove | Testo attuale | Testo proposto |
|---|---|---|---|
| X1a | [ADR 0014](/adr/0014-schema-change-and-rollback.md) | and forward one release at a time. SQL Server restores | and forward one release at a time. Before the tenant is opened, the list of ADR 0015 is made twice, a person decides and signs, and one approved Job carries the decision out. SQL Server restores |
| X1b | [ADR 0014](/adr/0014-schema-change-and-rollback.md) | A pipeline that tests the neighbours as separate images is still to be built. | *Lo stesso, poi:* There the neighbours also exchange the messages that each of them sends (ADR 0015). |
| X2a | [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) | A suspension is one commit for both Applications, in no order: the workload goes to zero in every tier, and the login closes without waiting for it. (new wording since 2026-12-26, [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md)) | A suspension first stops the product's relays and gives the receivers at most 10 minutes to empty the tenant's space in the broker, except in an emergency; then it is one commit for both Applications, in no order: the workload goes to zero in every tier, and the login closes without waiting for it. Every opening of a tenant waits for the list of ADR 0015; an empty list needs no person. |
| X2b | [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) | retire the source after a rollback window. | *Lo stesso, poi:* The relays stop first. The new placement gets a new space in the broker, and the old one is deleted only when the list of ADR 0015 is empty and nothing older is unsent. |
| X2c | [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) | their statement limit and check for a lost client, key-manager and identity objects) | their statement limit and check for a lost client, key-manager and identity objects, the tenant's spaces and credentials in the broker) |
| X2d | [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) | `suspended` for a grace period of 30 days; then a purge commit | the open sagas ended, or listed and signed by the second `offboarder`; `suspended` for a grace period of 30 days; then a purge commit |
| X2e | [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) | deletes the tenant's key-manager and identity objects; then removal | deletes the tenant's key-manager and identity objects, its spaces and credentials in the broker, and what other products hold of it; then removal |
| X3a | [ADR 0008](/adr/0008-operator-access-to-tenant-data.md) | Tenant data change: a read-write role on that database. | *Lo stesso, poi:* The platform Job of ADR 0015 works at this level, on a suspended tenant only: it marks events unsent, writes and renews identifiers, and reads no content. Each decision that it carries out is approved; renewing identifiers has a standing approval. |
| X3b | [ADR 0008](/adr/0008-operator-access-to-tenant-data.md) | No level below break-glass reads Kubernetes Secrets. | *Lo stesso, poi:* The daily list of ADR 0015 uses a login of the platform that sees identifiers of messages and no content. |
| X4a | [ADR 0011](/adr/0011-repository-strategy.md) | an automated updater and one supported version at a time: Google | an automated updater and one supported version at a time (messages between products are published as schemas, not as classes, and two major versions of a message can stand side by side, ADR 0015): Google |
| X4b | `reference/multirepo-sample/repos/lib-contracts/README.md` | The message formats that components in different repositories exchange, published as the package `@example/contracts`. | The message formats that components in different repositories exchange, as schemas and lists of what each receiver accepts, not as classes, published as the package `@example/contracts`. |
| X4c | `reference/multirepo-sample/repos/lib-contracts/README.md` | One version is supported at a time. | One version of the package is supported at a time. It can hold two major versions of a message. |
| X5a | [ADR 0013](/adr/0013-pipelines-and-software-supply-chain.md) | - **Build once.** A tag builds the whole product | - **Contracts.** Every pull request compares the contract files with those of the release before and of the last six releases, at their tags, which the pipeline fetches (ADR 0015). A missing tag is a failure. *Poi, come prima:* - **Build once.** A tag builds the whole product |
| X5b | [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md) | The release writer is the only writer, with a key for each repository. | *Lo stesso, poi:* Before a release is cut that sends another product a new major version of a message, a script reads these files: every tenant's receiving product has to be one release past the first that reads it (ADR 0015; not written). |

Che cosa significano per la piattaforma, nulla di ciò costruito: il chart del tenant e `tenant-manager` creano ed eliminano gli spazi nel broker, fermano i relay prima del workload, e trattengono un'apertura finché la lista non è sistemata; la pipeline esegue il controllo dei contratti con oasdiff a una release fissata con il suo checksum; e viene scritto lo script sul tenant più lento.
