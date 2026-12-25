---
doc_type: adr
title: Ripristino della piattaforma, ricostruita da Git con un archivio cifrato e buste sigillate tenuti fuori
status: proposed
date: 2026-12-24
deciders: Massimiliano La Puma
source_sha256: 03e293a4e4e822194120fec2865638585a1e86ea5302167328661eea9c244ec0
---

# ADR 0017: Ripristino della piattaforma, ricostruita da Git con un archivio cifrato e buste sigillate tenuti fuori

## Contesto e problema

La piattaforma è un insieme di parti che hanno bisogno l'una dell'altra: un host Git, le pipeline e le loro chiavi, un registro delle immagini, OpenBao, il registro dei tenant in PostgreSQL ([ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md)), un hub Argo CD per ogni target con la produzione a parte ([ADR 0012](/adr/0012-packaging-gitops-and-promotion.md)), file di stato, DNS, identity provider, un evidence store ([ADR 0013](/adr/0013-pipelines-and-software-supply-chain.md)) e il monitoraggio. Gira su AKS, GKE e RKE2. [ADR 0016](/adr/0016-backup-and-recovery-of-a-tenant.md) (proposto) copre i dati di un tenant e lascia aperta la piattaforma stessa. La domanda è che cosa si ricostruisce, si ripristina o si compra, in quale ordine, che cosa va tenuto fuori perché l'ordine non abbia cerchi, e che cosa si può promettere quando si perde un cluster, una regione, un provider o la fiducia negli amministratori.

## Fattori decisionali

- Ogni cerchio tra le parti è spezzato da qualcosa che esiste fuori di esse, e quel qualcosa è piccolo.
- Nessuno ottiene accesso a un tenant per effetto di un ripristino.
- Nessuna persona da sola può aprire o distruggere ciò che è tenuto fuori per un ripristino.
- Non si promette nulla che un'esercitazione non abbia misurato.
- Poco da gestire, e poche persone nominate, per un team di cinque; lo stesso sui tre target, compreso un sito senza rete.
- Per il modello di un secondo luogo, valutato con pesi per il cluster di gestione, uno stamp standard e un tenant premium: tempo per tornare (15, 25, 40), pochi dati persi (10, 15, 15), costo mentre non succede nulla (35, 30, 15), poco da gestire (30, 20, 20), uguale su ogni target (10, 10, 10).
- Per il modo in cui si apre OpenBao, valutato per il cloud e per l'on-premises: dopo la perdita di una regione o di un sito (15), dopo la perdita di un provider o della chiave (15), nessuno da solo (25), riavvii senza persone (20), uguale su ogni target (10), poco da gestire, persone comprese (15). Per i tenant regolamentati viene prima una soglia: chi apre una copia da solo deve lasciare una traccia fuori dalla sua portata.
- Per il luogo della seconda copia: fuori dalla portata di un amministratore di vertice ostile (35), dopo la perdita del provider (25), costo (10), lavoro (30). Come in [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md), 15 punti o meno sono un pareggio.

## Opzioni considerate

Modello del secondo luogo, con punteggio:

- Backup e ripristino su terreno preparato
- Pilot light
- Warm standby
- Active-active

Come si apre OpenBao, con punteggio:

- Quote di una chiave detenute da persone, tre di cinque o due di tre
- Il servizio chiavi del provider: una chiave creata lì in una regione, una chiave in più regioni, una chiave creata da noi e importata
- Una chiave statica in un Secret di Kubernetes
- Una chiave statica nel secret store del provider
- Un secondo OpenBao

Luogo della seconda copia dei dati della piattaforma, con punteggio:

- Un altro provider
- Supporti offline nella nostra sede
- Lo stesso provider, in un tenant o in un'organizzazione a sé
- Lo stesso provider, in un'altra subscription o un altro progetto

Confrontati a parole:

- Mezzi per riportare indietro un cluster: ricostruzione da Git; ripristino del suo snapshot di etcd; Velero; Backup for GKE
- Dopo un furto: il vecchio OpenBao con una nuova chiave; un OpenBao nuovo e vuoto

## Decisione

Opzione scelta: "Backup e ripristino su terreno preparato" per il cluster di gestione e per gli stamp standard, perché i tenant non dovrebbero fermarsi quando si ferma il cluster di gestione, ed è ciò che costa meno mentre non succede nulla; con "Una chiave statica nel secret store del provider" per OpenBao sul cloud, perché pareggia nel punteggio con cinque quote e non richiede persone a un riavvio, e "Quote di una chiave detenute da persone", due di tre, on-premises, perché lì non è stato trovato uno store del genere; e "Un altro provider" per la seconda copia. Per un tenant premium il punteggio è un pareggio e sceglie il contratto.

**Sul cloud questo indebolisce sei regole di ADR 0008, e l'owner deve confermarlo**: vedi "OpenBao sul cloud" più avanti.

**Questo registro non è ancora approvato. La ricostruzione dopo una semplice perdita è costruita ed è stata eseguita sul banco di prova locale il 2026-12-25** (`reference/platform-recovery/`); un OpenBao nuovo e vuoto dopo un furto non è costruito. Gli appartengono quattro prove del 2026-12-24 e 25: T1, una copia di OpenBao, e T4, una nuova chiave di firma, sono venute prima del pezzo eseguibile; T2, il confronto con tenant vivi, e T3, uno store che sopravvive al cluster, ne fanno parte. Che cosa è stato eseguito e che cosa no è sotto Conferma. Il decisore ha approvato i design in anticipo il 2026-12-23, a condizione che poggino sulle buone pratiche e abbiano senso, e può cambiare qualsiasi riga. Le cifre segnate "proposto" non hanno una fonte.

- **Ricostruire, non riparare.** Un cluster perduto è ricostruito da Git; si ripristinano solo i database. Anche Microsoft [fa il bootstrap dei cluster con GitOps](https://learn.microsoft.com/azure/architecture/reference-architectures/containers/aks/baseline-aks). Dopo una perdita non si usa uno snapshot di etcd: richiede [il vecchio server token](https://docs.rke2.io/datastore/backup_restore) e riporta indietro tutto ciò che un attaccante ha lasciato (inferenza).
- **Due cose sono tenute fuori.**
  1. *L'archivio*: ogni giorno, un file firmato e cifrato presso un altro provider o nella nostra sede, sotto un nuovo nome, in uno store che rifiuta di sostituire o cancellare. Lo crea un Job sul cluster di recupero di ADR 0016, che gli operatori del cluster di gestione non amministrano: ogni repository come [bundle](https://git-scm.com/docs/git-bundle), i dump dei database di OpenBao, del registro dei tenant e di Keycloak, i file di stato con la loro passphrase, la zona DNS, un certificato di amministratore per ogni cluster RKE2, le chiavi pubbliche, le versioni da installare e, on-premises, il backup di Rancher con il suo file di cifratura; accanto, le immagini in uso con le loro firme. Ogni ora, i bundle dei repository dei tenant e delle release e l'ultimo elenco noto dei tenant: generazione, stato, data di purge e release, compresi quelli cancellati. **Gli account chiusi e le cancellazioni di persone oggi non vi sono**: un elenco degli account chiusi non esiste, e le cancellazioni sono elencate a parte, da ADR 0016. Nulla di ciò che contiene viene eseguito prima che la firma sia controllata con la chiave pubblica su carta. Una firma non dice che un file è quello che il suo nome dichiara, quindi l'archivio è legato al suo nome, alla sua ora e all'incidente: nome e ora sono dentro la firma, e il suo checksum è scritto nel file dell'incidente. La credenziale che aggiunge gli archivi può aggiungere una seconda versione sotto un nome e non togliere la prima; è la prima quella che viene letta. Dopo un attacco si prende un archivio di prima della prima intrusione. È la seconda copia: la prima è l'archivio dei log e il backup di base di ADR 0016, estesi ai database della piattaforma. **Una ricostruzione dai soli archivio e buste non è mai stata eseguita**: nelle esecuzioni i database sono venuti dalla prima copia, e nessun passo del pezzo legge i dump. Un certificato fa entrare un amministratore senza il provider di accesso, va rinnovato entro [365 giorni](https://docs.rke2.io/security/certificates) e [non può essere revocato da solo](https://kubernetes.io/docs/concepts/security/hardening-guide/authentication-mechanisms/). Per AKS l'archivio non ne contiene: lì gli account locali restano spenti, e Microsoft chiama il loro certificato [un'opzione backdoor non verificabile con audit](https://learn.microsoft.com/azure/aks/local-accounts).
  2. *Due coppie di buste sigillate*, in luoghi diversi; una coppia basta. La prima di una coppia contiene, cifrati, la chiave privata dell'archivio, le chiavi cloud di OpenBao ciascuna con il suo `current_key_id`, senza il quale la chiave giusta non apre, la chiave di emergenza di ADR 0012 e lo script del runbook, con una quota; la seconda contiene la passphrase e un'altra quota. Ciò che è stato aperto va distrutto alla fine di un ripristino e a ogni rifiuto (visto). Con le buste stanno il runbook stampato, le impronte, i numeri di telefono e un [account di emergenza](https://learn.microsoft.com/entra/identity/role-based-access-control/security-emergency-access) per cloud, host Git e registrar.
- **Chi non può detenere che cosa.** Il custode dei backup, uno del team e uno della sicurezza o della direzione detengono una busta e una quota ciascuno; la quarta busta sta in una cassaforte il cui custode non è nessuno di loro. Nessuno può aprire entrambe le buste di una coppia. Il custode amministra i backup e lo store dell'archivio e non legge né gli uni né l'altro; la sicurezza amministra il secret store; gli amministratori del cluster di recupero non detengono buste. Chi ha l'archivio e una coppia ha tutto ciò che c'è in OpenBao: servono due persone.
- **OpenBao on-premises** è aperto da [due quote su tre](https://openbao.org/docs/commands/operator/init/) a ogni avvio di ogni Pod. Le regole di ADR 0008 valgono.
- **OpenBao sul cloud** si apre da solo, con [una chiave statica](https://openbao.org/docs/configuration/seal/static/) conservata in Key Vault o Secret Manager, in un account che gli operatori del cluster di gestione non amministrano, e [montata](https://learn.microsoft.com/en-us/azure/aks/csi-secrets-store-identity-access) dall'identità propria di OpenBao. Chi controlla il Pod o l'identità di OpenBao, tramite break-glass o facendo merge nel repository della piattaforma, può prendere la chiave e una copia del database e aprire la copia da solo. **Sei regole di ADR 0008 possono allora essere aggirate:**
  1. l'approvazione da parte di una seconda persona (OA-D4): non restituita;
  2. una credenziale per un solo tenant che scade (OA-D5): non restituita;
  3. un quorum per un nuovo root token: non restituito, perché a una copia non ne serve nessuno;
  4. un record per accesso e un avviso al tenant (OA-D25): in parte, perché il log esterno mostra che la chiave è stata letta e non di quali tenant; perciò una lettura senza un avvio di OpenBao viene comunicata a ogni tenant di quel cluster di gestione;
  5. credenziali di emergenza divise tra due detentori con un alert a ogni uso (OA-D5): l'alert è restituito, la divisione no;
  6. nessuna persona conosce la credenziale root di un database (OA-D17): non restituita; viene cambiata dopo un alert.
- **I controlli contro tutto ciò.** *Esistenti*: nessuno. *Decisi*: nessun amministratore permanente su cluster di gestione, nodo o ruolo cloud, in parte solo per procedura (OA-D15); una seconda persona rivede ciò che le automazioni distribuiscono (OA-D17). *Da costruire*, prima che entri un tenant regolamentato: lo store in un account proprio, leggibile solo dall'identità di OpenBao; ogni lettura registrata all'esterno, cosa spenta finché non viene accesa su [Azure](https://learn.microsoft.com/en-us/azure/key-vault/general/logging) e [Google Cloud](https://docs.cloud.google.com/logging/docs/audit); un alert per una lettura senza un avvio, un altro Pod con la chiave, una shell nel namespace o un accesso a un nodo; il repository della piattaforma firmato e con due revisori.
- **Il modo in cui OpenBao si apre è un'impostazione per ogni cluster di gestione**, così si possono costruire entrambe le risposte del decisore. Entrambi i modi hanno aperto una copia recuperata nella prova preliminare.
- **Un root token è rifiutato per impostazione predefinita.** OpenBao [non ne crea uno dalle quote](https://raw.githubusercontent.com/openbao/openbao/main/website/content/community/deprecation/unauthed-generate-root.mdx) dalla 2.5.3; nella prova preliminare ha risposto 405. Quando ne serve uno, un Pod parte con un secondo listener solo su `127.0.0.1`, [con quell'endpoint permesso](https://raw.githubusercontent.com/openbao/openbao/main/website/content/docs/configuration/listener/tcp.mdx); due persone inseriscono le proprie quote; il token è usato e revocato, il listener è rimosso e il Pod riavviato, cosa che on-premises richiede di nuovo due quote. La chiusura è stata vista nella ricostruzione del 2026-12-25, con la chiave statica. Il break-glass di ADR 0008 richiede lo stesso.
- **Dopo una semplice perdita OpenBao torna con ciò che contiene**, compresa la chiave di firma del servizio. Il NIST [chiede di sostituire una chiave di firma recuperata](https://nvlpubs.nist.gov/nistpubs/specialpublications/nist.sp.800-57pt1r5.pdf): entro una settimana (proposto). I token validi al momento del backup sono di nuovo validi, quindi sono tutti revocati per accessor; che una revoca successiva venga annullata è un'inferenza.
- **Una copia è letta per intero prima che qualcuno la usi.** Nella prova preliminare una copia inconsistente si è aperta senza errori. Quattro controlli l'hanno individuata: ogni chiave elencata viene letta, ogni token cercato, le parti di ogni tenant confrontate (la sua chiave e la sua credenziale; una sola policy e un solo ruolo servono tutti i tenant), le versioni conservate confrontate con i metadati. Richiedono OpenBao aperto e il diritto di leggere tutto, quindi girano a ogni ricostruzione e ogni trimestre con una coppia di buste, e non ogni giorno sul cluster di recupero, che terrebbe allora insieme backup e chiave.
- **Chiavi Transit.** Dopo ogni rotazione il log viene visto nello store, e versione e chiave pubblica sono messe fuori, prima che la nuova versione sia usata. Dopo un ripristino le versioni sono confrontate prima che qualcuno ruoti, perché lo stesso numero significherebbe un'altra chiave. Una chiave può mancare solo per un tenant che il registro ripristinato chiama cancellato (deciso; il pezzo si ferma ancora a ogni chiave mancante).
- **Dopo un furto riparte nuovo e vuoto** (deciso, non costruito: lo script rifiuta il passo). Una nuova chiave su quello vecchio non chiude fuori chi lo ha copiato, perché [i valori scritti con le chiavi precedenti restano leggibili](https://raw.githubusercontent.com/openbao/openbao/main/website/content/docs/internals/rotation.mdx). Il costo: policy, accesso e ogni password sono rifatti, e la chiave propria di un tenant, che non è esportabile, richiede di aprire il vecchio OpenBao in un luogo chiuso mentre ogni prodotto cifra di nuovo i propri campi.
- **Chiavi sostituite.** La chiave del servizio entra con un commit di sigillo firmato con essa, dopo che due persone hanno letto la storia; Argo CD [documenta questo uso](https://raw.githubusercontent.com/argoproj/argo-cd/v3.6.7/docs/user-guide/source-integrity-git-gpg.md). ADR 0012 diceva fino al 2026-12-25 che nessun sigillo funziona in un repository dei tenant; nella prova preliminare uno con la nuova chiave propria del servizio ha funzionato, senza interruzioni quando entrambe le chiavi erano fidate durante il cambio. Se la vecchia chiave è nelle mani sbagliate, il suo id esce subito dal progetto Argo CD: fino ad allora un commit firmato con essa è valido e può aprire un tenant (inferenza). Con essa si ritira la sua credenziale di push, perché ogni commit rifiutato blocca il repository, e le sue modifiche sono annullate prima del sigillo, che approva tutto ciò che sta sotto di esso. Fino al sigillo i tenant continuano a funzionare, ma nessuno può essere sospeso. La chiave di chi scrive le release entra con un sigillo della chiave di emergenza. Per la chiave delle immagini i digest in esecuzione sono controllati rispetto all'evidenza bloccata, firmati di nuovo, la nuova chiave pubblica è aggiunta alle policy, e solo allora la vecchia è rimossa, così che un riavvio non trovi mai un'immagine senza una firma valida (inferenza).
- **Nulla di ciò che serve a OpenBao per partire sta in OpenBao.** La password del suo database [viene creata nuova al ripristino](https://raw.githubusercontent.com/cloudnative-pg/cloudnative-pg/release-1.30/docs/src/recovery.md), e la chiave di backup è la copia del custode di ADR 0016.
- **Su che cosa poggia il backup di OpenBao.** La garanzia di PostgreSQL che un dump [è consistente](https://www.postgresql.org/docs/17/app-pgdump.html) e che un recupero [termina in uno stato consistente](https://www.postgresql.org/docs/17/continuous-archiving.html). Nella prova preliminare, con scritture costanti, a due recuperi e 24 dump non mancava nulla e non c'era nulla di scritto a metà. OpenBao [preferisce comunque i backup offline](https://openbao.org/docs/concepts/storage/), quindi se ne fa uno prima di ogni upgrade o rotazione di chiave.
- **L'ordine.** Il file dell'incidente, rispetto al quale si giudica l'archivio; buste e archivio; il vecchio cluster di gestione chiuso fuori da Git, dagli store, dai cluster dei tenant e dalla propria API; rete e cluster; identità; Git, che nessuno può scrivere; Argo CD con il sync spento per tutto, le parti proprie della piattaforma sincronizzate a mano; database; OpenBao, aperto solo per il suo cluster e controllato; il suo accesso Kubernetes è configurato per nome, così che funzioni subito in un nuovo cluster; DNS e certificati, on-premises l'object store e il registro delle immagini; il confronto; i due servizi che scrivono; Keycloak; i tenant; CI e Rancher. `tenant-manager` parte in modalità di ripristino, nella quale non scrive nulla e rifiuta le modifiche, solo dopo OpenBao, perché lì sta la sua chiave di firma. L'elenco di ciò di cui ha bisogno ogni parte è stato corretto, con l'incidente prima dell'archivio, e ordinato con `tsort` il 2026-12-25: nessun cerchio tra le necessità scritte. Uno non sta a noi tagliarlo: su Azure nulla può essere costruito mentre Entra è completamente fermo. Nessun cluster di gestione è creato da Rancher. Il runbook ha quindici passi sul file dell'incidente di ADR 0016. Due regole sono decise e non ancora nel pezzo. Un ordine dato mentre un passo è in esecuzione impedisce a quel passo di concludersi; oggi il passo sovrascrive l'ordine quando termina. Prima del primo sync di uno stamp perso i database sul suo server condiviso sono confrontati con il registro, e uno senza un tenant vivo richiede una decisione per nome; oggi i nomi vengono solo stampati.
- **Nulla si riconcilia prima che il confronto sia firmato.** ADR 0006 fa del registro la verità, e il suo reconciler lo scrive in Git: un registro più vecchio di una sospensione riaprirebbe il tenant, e così farebbe un Git più vecchio tramite Argo CD, perché [una testa firmata più vecchia resta valida](https://ssl.engineering.nyu.edu/papers/torres_toto_usenixsec-2016.pdf). Perciò nessuno chiede quale copia sia più vecchia. Si confrontano cinque voci: il registro, il repository dei tenant, l'ultimo elenco noto (che conserva i tenant cancellati), il file dell'incidente e i cluster vivi, letti prima di qualsiasi sync.
  1. Vince la generazione più alta; al suo interno lo stato più chiuso: cancellato, purge, sospeso, attivo.
  2. Un cluster vivo può solo chiudere un tenant, mai aprirne uno; un tenant che dovrebbe essere attivo e lì è assente è sospeso e se ne chiede conto. Nessun tenant è marcato cancellato finché i suoi oggetti esistono.
  3. Un purge è trattenuto: un segno nella riga del registro con la sua generazione, scritto prima del file, che dice sospeso. La ripresa ordinaria lo rifiuta. È confermato per nome per un tenant e una generazione, mai con un interruttore per tutti, oppure ritirato da due persone. Una conferma non salta il periodo di grazia: il purge gira alla più tarda tra adesso e la data fissata dall'approvazione originaria, che il segno porta con sé, oppure, se è sconosciuta, dopo i giorni di grazia contati da adesso. L'elenco firmato mostra la data. Una conferma è rifiutata mentre è aperto un ritiro per lo stesso tenant e la stessa generazione, e un ritiro aperto ferma un purge già confermato. Un offboarding approvato alla cui data nessuno sa rispondere diventa trattenuto, e un'apertura per nome non lo sblocca. Se il purge aveva già eliminato i dati, l'elenco lo dice. **Ogni tenant di un cluster dichiarato perso ha lo stesso segno, compresi gli attivi, ed è chiuso**, perché il primo sync crea un database vuoto sotto lo stesso nome. Ciò che nessuno può dire conta come perso. Ripresa e apertura sono rifiutate finché un offboarder non ha registrato il ripristino di ADR 0016, per nome e generazione; dopo, solo la ripresa autenticata nel servizio apre il tenant, uno per uno, e rifiuta la persona che ha registrato il ripristino; un'apertura per nome nel file dell'incidente lì non conta, perché il suo autore non può essere verificato. Due limiti: una persona con due account è due persone per il servizio, e un registro ripristinato da prima della registrazione non sa più chi l'ha fatta.
  4. Le aperture e le chiusure per nome sono conservate nel file dell'incidente. Un'apertura batte una sospensione, mai un purge, e una seconda esecuzione la rispetta.
  5. La riga è cambiata solo se è come è stata letta, con il suo evento di lifecycle; una riga o una testa che si è mossa significa confrontare di nuovo, senza un secondo tentativo.
  6. Le chiavi di una generazione precedente, o di un tenant cancellato, che tornano con OpenBao sono elencate e cancellate per nome prima che giri il provisioning, perché i nomi che OpenBao usa per un tenant non portano la generazione. Quelle di un purge trattenuto se ne vanno con il purge.
  7. Mentre gli scrittori sono fermi l'API rifiuta le modifiche. Una sospensione urgente è scritta per nome nel file dell'incidente e fatta a mano sul cluster; il confronto viene poi rieseguito.
  8. Copie in disaccordo su tier, cluster, ambiente o classe, un cambio di tier in corso, o una chiusura che nomina una generazione diversa da quella che si aprirebbe, bloccano l'elenco finché una persona non risponde nel file dell'incidente.
  9. Si interpellano le persone che hanno dato ordini nel distacco. Poi due persone diverse di un elenco fisso firmano i byte esatti, ciascuna con una firma GnuPG separata (detached); la chiave del servizio stesso è rifiutata. L'elenco è rifatto dalle fonti e applicato solo se è identico byte per byte a quello firmato, mentre nessuna istanza normale di `tenant-manager` è in esecuzione.
  10. In modalità normale il servizio scrive solo su una testa del repository dei tenant che il suo registro ha annotato. Qualsiasi altra testa è confermata da due offboarder, oppure annotata quando viene scritto l'elenco firmato. È una rete sotto la modalità di ripristino e non un sostituto: nella prova due persone che hanno confermato una testa senza confrontare hanno aperto un tenant chiuso.
- **Tenant spostati tra hub** ([ADR 0018](/adr/0018-moving-between-providers.md)): i record firmati sono letti per primi, prima di qualsiasi sync, e battono ogni altra voce. Un tenant partito resta chiuso qui, uno arrivato è conosciuto e sospeso se null'altro dice attivo, e ogni tenant che non era attivo, o è in dubbio, è chiuso. Ogni record è conservato nello store dell'archivio di entrambi gli hub prima che il ricevente vi agisca, e non scade. Un hub che era stato chiuso fuori torna ad agire solo attraverso questo ripristino, anche se il suo registro è intero. Il confronto chiede sempre i record (`--move-records`): legge lo store dei record dell'hub, un testimone come il registro, Git e l'ultimo elenco noto, oppure una persona dice con il proprio nome che l'hub non ha partecipato a nessuno spostamento. **Un dubbio chiude quel tenant e non l'hub**: un record mancante è riportato dall'altro hub, oppure due persone dicono che l'altro hub non ne ha e che nessuno è in viaggio; detto falsamente, ciò può aprire il tenant in due hub. Se Git e il registro di un hub vivo tornano da uno snapshot, ferma la sync prima che Git sia ripristinato: Argo CD applica un file ripristinato che dice `active` qualunque cosa dica il servizio, e il tenant può essere al lavoro in un altro hub. Il modello qui sotto non copre questo; quello dell'ADR 0018 sì. Costruito; i test del servizio l'hanno provato, e in container il confronto ha chiamato `DEPARTED` un tenant che era partito (`reference/provider-migration/RESULTS.md`). Non eseguito su un cluster.
- **Necessario perché un purge confermato finisca** (visto nella prova del confronto): un tenant sospeso non riceve alcun `SecretStore`, salvo nella fase di copia di un cambio di tier, e l'observer considera applicata una sospensione quando l'Application è `Synced` e `Healthy` senza alcuna operazione. Senza questo un purge trattenuto su un cluster vivo verrebbe confermato e non partirebbe mai. Resta un limite: fino al suo sync successivo una tale Application non mostra alcun prodotto.
- **Quando è perso solo l'host Git**, il sync si spegne subito, qualunque sia il motivo, e non si riaccende mai senza lo stesso confronto, nemmeno se torna il vecchio host.
- **Che cosa le regole non possono riparare**, perché nessuno dei sopravvissuti lo sa: una sospensione accettata ma non ancora scritta o applicata; perso anche lo stamp, ogni chiusura più recente di tutte le copie, che tiene chiuso il tenant ma non è nota a chi lo riprende; un offboarding approvato più recente delle copie, che nel migliore dei casi è chiuso; un tenant entrato dopo tutte le copie; un secondo uso di un id che nessuno ha registrato.
- **Come lo si sa.** Un modello ha esplorato ogni ordine di eventi sotto queste regole il 2026-12-24: sono rimasti solo quei limiti. Dei 37 difetti inseriti di proposito nelle regole ne ha trovati 27; gli altri dieci richiedono una persona che sbaglia o un evento che il modello non ha, finiscono in un limite già elencato, oppure non fanno differenza, quindi non dice nulla su quelle regole. Una regola aggiunta dopo una revisione, sui tenant che il loro cluster vivo non ha, è stata esplorata allo stesso modo. I suoi confini: un tenant, un disastro, un backup di ogni fonte, persone che non mentono. Non dice nulla di un cluster. Che il reconciler non apra mai un tenant chiuso resta come seconda linea di difesa; il modello non ha mostrato differenze.
- **Gli account chiusi, le persone cancellate e i tenant sottoposti a purge** dopo il backup sono applicati a Keycloak prima che apra. Oggi non esiste alcun elenco degli account chiusi.
- **Password su uno stamp vivo.** Dove una password è cambiata dopo il backup, External Secrets scrive quella vecchia sopra quella buona e riporta un successo (visto nella prova). Perciò, prima che uno stamp del genere possa raggiungere l'OpenBao recuperato, il suo External Secrets viene fermato, i Secret vivi sono confrontati con OpenBao, e i valori più recenti sono riscritti. Il provisioning viene poi rieseguito per ogni tenant. Dopo un furto [prima si cancella il Secret](https://raw.githubusercontent.com/external-secrets/external-secrets/v2.15.0/docs/api/externalsecret.md), così che venga creata una nuova password. L'ordine per uno stamp vivo è stato mostrato solo sui suoi segreti; la sostituzione dopo un furto è da costruire.
- **Alert** su un Pod di OpenBao sigillato, e sulla condizione `ComparisonError` di Argo CD: durante essa `Synced` e `Healthy` restano accesi.
- **Un'altra regione.** L'account di backup di ADR 0016 è posto in una regione o in un sito diverso da quello dei dati, e i server vi scrivono direttamente. Le regole per NIS2 chiedono copie abbastanza lontane ["to escape any damage from a disaster at the main site"](https://eur-lex.europa.eu/legal-content/EN/TXT/?uri=OJ:L_202402690), e alcune regioni, tra cui Italy North, [non hanno una coppia](https://learn.microsoft.com/en-us/azure/reliability/regions-paired).
- **Un tenant premium** è trattato come uno stamp standard a meno che il suo contratto paghi per di più: pilot light su un database gestito, warm standby on-premises. Per il resto il pilot light richiederebbe un database gestito al posto di CloudNativePG; valutato come tale, solo sul cloud, è secondo.
- **Un amministratore ostile.** Nessun operatore della piattaforma è Global Administrator o super administrator. Un Global Administrator può [darsi ogni subscription](https://learn.microsoft.com/en-us/azure/role-based-access-control/elevate-access-global-admin), e su Google chi rimuove un lien [può cancellare il progetto](https://docs.cloud.google.com/backup-disaster-recovery/docs/configuration/project-liens-multi-party-approval), quindi la protezione su cui si conta è l'archivio sotto gli account del custode altrove, non il solo blocco. Un tenant o un'organizzazione a sé presso lo stesso provider è il ripiego dove non c'è un secondo provider, con la perdita del provider dichiarata. Dopo un attacco la piattaforma è costruita nuova e ogni modifica dalla prima intrusione è letta da due persone. L'inizio dell'intrusione limita l'archivio, l'istante di registro e OpenBao, e le loro ultime righe. Per i dati dei tenant una persona nominata sceglie e dice perché: un istante precedente, che deve essere di prima dell'intrusione, oppure il più recente, che riporta anche ciò che è stato scritto dopo di essa. Una data o un numero che non si può leggere è rifiutato. Commit firmati e digest mostrano chi ha firmato e che da allora nulla è cambiato, non che fosse buono.
- **Un host Git che gestiamo noi**, come in un sito senza rete, è lasciato aperto: nessun passo lo ripristina. Argo CD può leggere da un semplice server Git riempito con i bundle; utenti, regole e approvazioni richiedono il backup proprio dell'host, con il segreto e la versione che esso chiede. Il backup di GitLab [lascia fuori il suo file dei segreti e si ripristina solo sulla stessa versione](https://docs.gitlab.com/administration/backup_restore/backup_gitlab/). Uno standby non sostituisce quel backup.
- **Esercitazioni** (proposto). Ogni giorno il Job dell'archivio recupera i database della piattaforma dal backup più recente. Ogni sei mesi delle persone ricostruiscono un cluster di gestione senza produzione dai soli backup, archivio e buste, una volta l'anno nella seconda regione. Ogni trimestre si provano gli account di emergenza, e l'OpenBao dell'archivio più recente è aperto in un luogo chiuso e controllato. Qualcosa preso dalla vecchia piattaforma, o un tenant chiuso trovato aperto in qualsiasi momento, fa fallire l'esercitazione. Il benchmark di Microsoft suggerisce [test trimestrali per i sistemi critici e semestrali per quelli standard](https://learn.microsoft.com/security/benchmark/azure/mcsb-v2-backup-recovery); qui un cluster di gestione conta come standard, perché i tenant funzionano senza. Quattro esperimenti di chaos senza strumenti nuovi: OpenBao, l'host Git, il registro delle immagini e l'identity provider, ciascuno fermato.

**Che cosa non è promesso.** *I dati dei tenant dopo la perdita improvvisa di un provider*: la piattaforma dovrebbe tornare, indietro di al massimo un giorno, dal solo archivio, cosa mai eseguita; i loro dati solo se esiste una copia esterna, il che è aperto. Qualsiasi tempo: l'obiettivo per una regione persa è di due giorni lavorativi per uno stamp standard e 15 minuti di dati (proposto), e un'esercitazione deve misurarlo; per il cluster di gestione ADR 0006 lascia le cifre a ogni installazione. La capacità nella seconda regione senza una prenotazione, perché [la quota non la garantisce](https://learn.microsoft.com/azure/virtual-machines/capacity-reservation-overview). Una via d'ingresso in AKS mentre Entra è completamente fermo. Che ciò che è ripristinato sia pulito.

**Come si leggono i punteggi.** *Cluster di gestione*: backup e ripristino 405, pilot light 335, warm standby 260, active-active 200. *Stamp standard*: 375, 335, 290, 260; se il tempo pesasse 50 e il costo 5, sarebbero 300, 310, 340 e 360: vince l'active-active, e non è preso perché una topologia CloudNativePG ha un solo scrittore, quindi lo sarebbe il warm standby. *Premium*: 330, 320, 320, 320, un pareggio di tutte e quattro. *OpenBao, cloud*: chiave statica in un Secret di Kubernetes 385, rifiutata per i tenant regolamentati perché una sola persona apre una copia da sola e nessuno lo saprebbe; chiave statica nel secret store del provider 375, tre quote di cinque 375, due di tre 365, chiave del provider in più regioni 320, importata 315, in una regione 285, secondo OpenBao 280. *On-premises*: il Secret di Kubernetes 385, rifiutato; tre di cinque 375, due di tre 365, secondo OpenBao 280. I pareggi sono risolti dal numero di persone. La pagina di OpenBao dice che per la maggior parte degli utenti l'apertura automatica [dà un'esperienza migliore](https://openbao.org/docs/concepts/seal/). Se "nessuno da solo" pesasse 40, vincerebbero le quote (415 e 390 contro 330); se pesassero i riavvii, il secret store (405 contro 365). *Seconda copia*: un altro provider 400, supporti offline 360, tenant proprio presso lo stesso provider 305, un'altra subscription 295; se la perdita del provider non contasse, la prima e la terza pareggerebbero a 380. Pesi e punteggi sono la proposta dell'autore.

### Conseguenze

- Positivo, perché ogni cerchio ha un posto nominato in cui è spezzato, e un'esercitazione può mostrarlo.
- Positivo, perché ciò che è tenuto fuori dovrebbe aprire la piattaforma senza il provider che la faceva girare (non ancora eseguito), e OpenBao sul cloud si riavvia senza persone.
- Positivo, perché nelle esecuzioni del confronto nessun tenant sospeso o sottoposto a purge è tornato a causa di un ripristino, entro i limiti dichiarati sopra.
- Negativo, perché sul cloud una sola persona può aprire da sola una copia di OpenBao, contro sei regole di ADR 0008, con la sola traccia esterna.
- Negativo, perché on-premises servono due persone a ogni avvio di un Pod di OpenBao.
- Negativo, perché se ogni copia della chiave è persa OpenBao [non può essere recuperato, nemmeno dai backup](https://openbao.org/docs/concepts/seal/), insieme ai campi che la chiave propria di un tenant ha cifrato; per le quote sotto la soglia vale lo stesso per inferenza.
- Negativo, perché un tenant ripreso poco prima di una perdita, o noto solo al suo cluster, resta chiuso finché una persona non lo apre per nome.
- Negativo, perché l'archivio è un posto in più con dati sensibili, e la sua chiave e quattro buste vanno custodite e provate.
- Negativo, perché la perdita di una regione significa giorni, non minuti, per un tenant standard.
- Negativo, perché il cluster di recupero legge ogni repository e i database della piattaforma.
- Negativo, perché un operatore resta chiuso fuori da AKS durante un'interruzione totale di Entra, il prezzo del non tenere alcun certificato per AKS.
- Negativo, perché i certificati per RKE2 nell'archivio non possono essere revocati uno per uno.
- Negativo, perché dopo un furto la via di ritorno è decisa e non costruita, quindi lì una ricostruzione si ferma a OpenBao.
- Neutro, perché ADR 0003, ADR 0006, ADR 0007, ADR 0008, ADR 0012, ADR 0013 e ADR 0016 sono stati completati il 2026-12-25 con ciò che questo registro chiede. Dicono che cosa è deciso, che cosa è costruito e che cosa è stato visto; l'eccezione ad ADR 0008 attende l'owner (Q6). La modalità di ripristino e il confronto sono costruiti nel servizio di ADR 0006; gran parte del resto non è costruita.

### Conferma

- **La ricostruzione**: `task ref:platform-recovery`, 2026-12-25, commit `5e87465` e `edcf920`, exit 0 entrambe le volte. Il profilo è stato cancellato e ricostruito da uno store esterno. Archivi falsi, riproposti e modificati sono stati rifiutati; registro e OpenBao sono tornati a un solo istante da backup del plugin Barman Cloud, ciascuno in un `Cluster` CloudNativePG; una copia lacerata di OpenBao è stata rifiutata; l'elenco firmato era esattamente quello atteso; due tenant sono tornati con righe uguali, e uno sospeso solo in Git è rimasto chiuso. Nessun tenant di queste esecuzioni si era spostato tra hub.
- **Che cosa va storto quando si abbandona l'ordine**: `task ref:platform-recovery-failures`, su richiesta, 2026-12-25, commit `5e87465` e `edcf920`, exit 0 entrambe le volte. Il confronto saltato, uno stamp vivo fatto entrare troppo presto, e un commit con una chiave rubata **dopo che il suo id era stato tolto dal progetto Argo CD**, che è stato rifiutato. Mentre l'id è ancora fidato nessun commit del genere è stato provato, e la credenziale di push non è stata ritirata.
- **Il confronto con tenant vivi**: `t2.sh`, exit 0 ogni volta: 2026-12-24, commit `65293e7` e `50d017b`; 2026-12-25, commit `16f1508` ed `edcf920`. Un registro più vecchio di Git, Git perso e tornato più vecchio, una sospensione che conosceva solo il cluster, un nome riusato, un'interruzione tra riga e file, purge trattenuti che sono terminati: nessun tenant chiuso è stato visto aperto e nessuno sottoposto a purge è tornato.
- **Entrambi sono stati rieseguiti dopo una revisione di quel giorno**, che aveva trovato difetti nella prima versione: un ordine dato mentre un passo è in esecuzione viene conservato e ferma quel passo; una chiave Transit può mancare solo per un tenant che il registro ripristinato chiama cancellato; i database sono confrontati con il registro prima del primo sync; ciò che è stato aperto viene distrutto.
- *Prove preliminari del 2026-12-24, un nodo.* OpenBao, scritto senza pause, è andato in un secondo API server di Kubernetes dal suo archivio dei log e da dump; si è aperto con una chiave statica e con due quote su tre, e non con una chiave sbagliata o una sola quota. Il sigillo con la nuova chiave del servizio è stato accettato, e i commit successivi della vecchia chiave, il cui id era fuori dal progetto, sono stati rifiutati.
- *Non coperto da alcuna esecuzione*: alcun cloud; una ricostruzione dai soli archivio e buste; un host Git nostro; il vecchio cluster di gestione chiuso fuori; Keycloak; un secondo cluster; un nuovo OpenBao dopo un furto; OpenBao aperto da quote in una ricostruzione, e più Pod di esso; la chiave delle immagini sostituita con un Pod in esecuzione; tenant premium; dimensioni reali. L'archivio è stato creato dai server vivi, e una sola persona ha fatto entrambe le parti. Nessun tempo misurato sostiene un target.
- In produzione, il test settimanale e le esercitazioni, con i loro resoconti nell'evidence store.
- Un elenco mensile di chi detiene i ruoli più alti di ogni cloud, senza alcun operatore della piattaforma.
- `task content:lint` passa su questo ADR.

## Pro e contro delle opzioni

### Backup e ripristino su terreno preparato

- Positivo, perché è il più economico, e uguale su ogni target.
- Negativo, perché è [il più lento](https://learn.microsoft.com/azure/aks/reliability-multi-region-deployment-models), e la capacità può mancare.

### Pilot light

- Positivo, perché i dati sono già lì, [vecchi di minuti al massimo nell'uso tipico](https://learn.microsoft.com/azure/postgresql/backup-restore/concepts-business-continuity).
- Negativo, perché richiede [un database gestito](https://learn.microsoft.com/azure/postgresql/read-replica/concepts-read-replicas-geo), che hanno solo i tenant premium sul cloud.

### Warm standby

- Positivo, perché quando serve manca solo la dimensione.
- Negativo, perché un secondo cluster va pagato, aggiornato e custodito ogni giorno, e uno standby [copia anche i danni](https://docs.gitlab.com/administration/geo/).

### Active-active

- Positivo, perché una perdita si nota appena.
- Negativo, perché richiede [un'infrastruttura completa e la sincronizzazione in entrambi i versi](https://learn.microsoft.com/azure/networking/design-guide/cross-region), mentre una topologia CloudNativePG ha [un solo primario](https://raw.githubusercontent.com/cloudnative-pg/cloudnative-pg/release-1.30/docs/src/architecture.md). Tra cloud diversi resta nel backlog.

### Quote di una chiave detenute da persone, tre di cinque o due di tre

- Positivo, perché non dipende da alcun provider, né da una sola persona.
- Negativo, perché servono persone a ogni avvio di ogni Pod. Tre di cinque richiede più nomi di quanti ne abbia un team di cinque; due di tre è scelto on-premises, e ovunque se l'owner non conferma la scelta per il cloud.

### Il servizio chiavi del provider

- Positivo, perché OpenBao parte da solo e una chiave creata lì non può essere copiata.
- Negativo, perché da OpenBao 2.7.0 richiede [un plugin](https://openbao.org/docs/configuration/seal/), una cosa in più da installare e da tenere fuori.
- Negativo, perché se la chiave sparisce OpenBao [non può essere recuperato, nemmeno dai backup](https://openbao.org/docs/concepts/seal/), e la chiave [non può essere esportata](https://docs.cloud.google.com/kms/docs/locations). Una chiave in più regioni sopravvive a una regione, non al provider; di una chiave importata possiamo tenere una copia, ma che OpenBao si apra con essa presso un altro provider è UNVERIFIED.

### Una chiave statica in un Secret di Kubernetes

- Positivo, perché OpenBao parte da solo su ogni target.
- Negativo, perché una sola persona prende chiave e database dallo stesso cluster e apre una copia, e nessuno lo saprebbe. Rifiutata per i tenant regolamentati.

### Una chiave statica nel secret store del provider

- Positivo, perché OpenBao parte da solo, lo store è la [fonte di fiducia esistente](https://openbao.org/docs/configuration/seal/static/) che esso chiede, ogni lettura può essere registrata e il diritto tolto dall'esterno, e la copia nelle buste sopravvive al provider.
- Negativo, perché non rispetta la regola che nessuno lo apre da solo, ed esiste solo sul cloud.

### Un secondo OpenBao

- Positivo, perché il primo [parte da solo](https://openbao.org/docs/configuration/seal/transit/) su ogni target.
- Negativo, perché anche il secondo va aperto, gestito e recuperato.

### Mezzi per riportare indietro un cluster

- *Ricostruzione da Git* (scelta). Positivo, perché è usata ogni giorno e parte pulita. Negativo, perché non riporta dati né segreti.
- *Ripristino del suo snapshot di etcd*. Positivo, perché oggetti e Secret di Kubernetes tornano insieme. Negativo, perché non contiene volumi, quindi non i database, qui è documentato solo per RKE2 e ripristina anche una compromissione.
- *Velero*. Negativo, perché salva oggetti che Git contiene già.
- *Backup for GKE*. Positivo, perché ripristina oggetti e dischi [in un'altra regione o in un altro progetto](https://docs.cloud.google.com/kubernetes-engine/docs/add-on/backup-for-gke/concepts/backup-for-gke). Negativo, perché è solo su GKE, richiede un cluster che esista, e non salva le impostazioni del cluster.

### Un altro provider

- Positivo, perché non condivide né il destino né gli amministratori con la piattaforma.
- Negativo, perché può essere indietro di un giorno, ed è un servizio di storage in più a meno che la piattaforma non giri già lì.

### Supporti offline nella nostra sede

- Positivo, perché nessun amministratore di un provider li raggiunge. Negativo, perché li trasportano le persone.

### Lo stesso provider, in un tenant o in un'organizzazione a sé

- Positivo, perché l'amministratore più alto del primo non lo raggiunge. Negativo, perché si perde con il provider, per quasi lo stesso lavoro.

### Lo stesso provider, in un'altra subscription o un altro progetto

- Positivo, perché è semplice. Negativo, perché lo stesso amministratore più alto raggiunge entrambi.

### Dopo un furto

- *Un OpenBao nuovo e vuoto* (scelto). Positivo, perché nulla di ciò che il ladro ha copiato lo apre. Negativo, perché tutto ciò che contiene va rifatto.
- *Il vecchio OpenBao con una nuova chiave*. Positivo, perché è rapido. Negativo, perché il ladro conserva le chiavi che contiene.

## Ulteriori informazioni

- Capitolo: [Ripristino della piattaforma](/04-business-continuity/platform-recovery.mdx).
- Correlati: [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md) (OpenBao su PostgreSQL, CloudNativePG), [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) (registro, reconciler), [ADR 0007](/adr/0007-tenant-identity-and-routing.md) (Keycloak), [ADR 0008](/adr/0008-operator-access-to-tenant-data.md) (break-glass), [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md) (hub, sigillo, chiave di emergenza), [ADR 0013](/adr/0013-pipelines-and-software-supply-chain.md) (evidenze, firme), [ADR 0016](/adr/0016-backup-and-recovery-of-a-tenant.md) (backup, custode, cluster di recupero).
- Regole, come supporto tecnico e non consulenza legale: [DORA](https://eur-lex.europa.eu/legal-content/EN/TXT/HTML/?uri=CELEX:32022R2554), articoli 11(6), 12 e 28(8); [Regolamento delegato 2024/1774](https://eur-lex.europa.eu/legal-content/EN/TXT/HTML/?uri=CELEX:32024R1774), articoli 25 e 26; [Regolamento di esecuzione 2024/2690](https://eur-lex.europa.eu/legal-content/EN/TXT/?uri=OJ:L_202402690), allegato 4.1 e 4.2.
- Aperte per il decisore. **Da confermare: che sul cloud una sola persona possa aprire OpenBao, se ciò è registrato**, presa dal coordinatore (l'agente IA che conduce il lavoro di questo repository per conto del decisore) in base all'approvazione anticipata; altrimenti, due quote su tre anche sul cloud. I nomi del custode, della persona della sicurezza e del custode della cassaforte. Proposte da firmare: due giorni lavorativi per una regione persa; una copia dei dati dei tenant fuori dal provider, almeno per i tenant soggetti a DORA; i luoghi dell'archivio e della seconda regione o sito; che nessuno entri in AKS durante un'interruzione totale di Entra, essendo l'altra risposta gli account locali lasciati accesi e il certificato di uno, non verificabile con audit, nell'archivio.
- Da rivedere quando:
  - una regola o un cliente chiede che nessuno possa aprire OpenBao da solo sul cloud (quote, due di tre);
  - ai tenant di ogni tier viene venduto un ripristino in ore (warm standby per gli stamp);
  - un'esercitazione trova aperto un tenant chiuso;
  - un cliente paga per il servizio su due cloud insieme.
- UNVERIFIED: più di un Pod di OpenBao; un nuovo OpenBao dopo un furto; l'ordine per la chiave delle immagini; la chiave montata dallo store di un provider; External Secrets mentre la sua origine è ferma a lungo, letto nel codice e visto per poco tempo; una copia bloccata dopo che la sua subscription o il suo progetto sono cancellati; un nuovo hub che prende in carico tenant in esecuzione; uno store presso un altro provider che rifiuta la sostituzione; il tempo di qualsiasi passo a dimensioni reali.
