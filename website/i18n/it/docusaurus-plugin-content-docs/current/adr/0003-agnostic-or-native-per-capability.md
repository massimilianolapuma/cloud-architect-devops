---
doc_type: adr
title: Agnostico o nativo scelto per capability, con prima l'interfaccia aperta e una regola a punteggio
status: proposed
date: 2026-11-18
deciders: Massimiliano La Puma
source_sha256: 647a335bd4e926f310b579b9ba6f724bfeeeaa0604ca381384713f0a2bc53234
---

# ADR 0003: Agnostico o nativo scelto per capability, con prima l'interfaccia aperta e una regola a punteggio

## Contesto e problema

La piattaforma gira su AKS, GKE e RKE2 con Rancher e deve poter passare a un altro provider con il minimo sforzo; non è pensata per girare su più cloud nello stesso momento. I suoi tenant sono in settori regolamentati (finanza e assicurazioni, infrastrutture e pubblica amministrazione, sanità) e sono misti: un livello standard condiviso, un livello premium dedicato e unità interne dello stesso gruppo. Per le entità finanziarie tra loro, una strategia di uscita per i servizi ICT a supporto di funzioni critiche o importanti è un obbligo normativo ai sensi del DORA. Per ogni capability della piattaforma (Kubernetes, registry, telemetria, gateway, segreti, certificati, database, object storage, runtime applicativo, provisioning dell'infrastruttura, gestione on-prem) il team può usare il servizio nativo del provider o far girare un componente aperto allo stesso modo ovunque. La domanda è come si fa questa scelta, capability per capability, e a che cosa si impegna la piattaforma con ciascuna scelta.

## Fattori decisionali

I cinque criteri vengono dal brief; i pesi, i livelli di punteggio e i passi della regola sono esposti in [Criteri e scale](/01-multi-tenant/agnostic-vs-native.mdx#criteri-e-scale) e [La regola](/01-multi-tenant/agnostic-vs-native.mdx#la-regola) del capitolo, sommano a 100 e sono stati confermati da chi decide insieme al progetto il 2026-11-20.

- Guadagno operativo (25): quanto lavoro il candidato toglie al team di piattaforma (un servizio gestito, un add-on supportato, o un componente che il team gestisce, con o senza un operatore o un abbonamento di vendor).
- Costo di uscita (30): il lavoro per spostare la capability, con i suoi dati, su un altro target; l'obiettivo principale della piattaforma. È valutato come il più basso tra due livelli: che cosa succede ai manifest e al codice, e come si sposta lo stato (niente da spostare, una replica o uno switchover documentati nello stesso formato, o un'esportazione logica e ricreazione).
- Disponibilità on-prem (15): se la stessa cosa gira su RKE2 sotto Rancher, con una build supportata.
- Uno standard aperto equivalente (15): se i workload parlano con un'interfaccia neutrale rispetto ai vendor con più implementazioni.
- Rischio di licenza e supporto (15): per un componente aperto la sua maturità CNCF, le sue limitazioni notevoli e le sue fonti di supporto; per un servizio nativo o un prodotto di vendor il suo ciclo di vita e i ritiri. Se una licenza sia aperta lo controlla un gate, non questo punteggio.

## Opzioni considerate

- Prima il nativo: il servizio nativo del provider per ogni capability, e il piano ibrido del provider (Azure Arc, GKE attached clusters) sopra i cluster on-prem, con componenti aperti che colmano i vuoti on-prem
- Agnostico ovunque: Kubernetes gestito su ogni cloud, e sopra di esso gli stessi componenti aperti sui tre target, con Dapr tra il codice applicativo e i servizi di supporto e Crossplane per l'infrastruttura
- Regola per capability: prima un'interfaccia aperta, l'implementazione che ci sta dietro scelta per capability con gate, un test di eleggibilità e un punteggio pesato con soglia, ogni scelta nativa registrata in un registro del lock-in e ogni scelta aperta con una fonte di supporto nominata

## Decisione

Opzione scelta: "Regola per capability", perché i verdetti dipendono da condizioni che una politica generica non può esprimere: con tenant on-prem i verdetti valutati sono componenti aperti nella maggior parte delle capability, senza di essi il backend di telemetria, il secret store e PostgreSQL diventano nativi, e gate, test di eleggibilità e soglia cambiano verdetti che una somma pesata da sola non cambierebbe.

La regola:

1. **Prima l'interfaccia.** Workload e manifest usano l'interfaccia aperta dove esiste: la Kubernetes API conforme, OCI, OTLP e PromQL, il canale standard della Gateway API, PostgreSQL tramite i suoi strumenti standard, ACME e X.509, i Secret di Kubernetes, l'API S3. Gli oggetti solo del provider (nomi di GatewayClass, policy e annotazioni del gateway del provider, parametri di `SecretProviderClass`, binding di workload identity, mirror di registry di RKE2) vivono solo in un overlay per provider e sono elencati nel registro del lock-in.
2. **Gate**, prima del punteggio:
   - un componente aperto è ammissibile solo con una licenza open source (non source-available), una manutenzione attiva e un percorso di supporto che un riscontro nomina (una fondazione che ospita il progetto, o un vendor che ne impacchetta una build corrente); dove la licenza non è confermata, il verdetto è condizionale finché non lo è; dove il percorso di supporto non è documentato, il componente passa con un flag: è utilizzabile, il capitolo dichiara il supporto mancante, e per i tenant regolamentati un percorso di supporto va trovato prima della produzione; un prodotto commerciale è valutato come prodotto di vendor;
   - un controllo che, per un tenant che ne ha bisogno, solo il servizio di un provider dà (per esempio Assured Workloads, Access Transparency, Cloud External Key Manager, la conformità normativa di Azure Policy, una chiave gestita dal cliente per ogni istanza PostgreSQL, che l'ADR 0005 fissa alla creazione) è usato in modo nativo per quel tenant e registrato come controllo da ristabilire all'uscita;
   - una capability senza alternativa agnostica (la workload identity federation) è nativa, e uscire significa ri-collegare le identità.
3. **Punteggio** di ogni candidato distribuibile da 1 a 5 sui cinque fattori con i loro pesi, registrando l'evidenza dietro ogni punteggio; vince il totale più alto. Una differenza di 15 punti o meno è un pareggio, deciso dal costo di uscita più basso, poi dal guadagno operativo più alto, poi dal topic che usa la capability. Con tenant on-prem, un servizio nativo che non ha forma on-prem, o ce l'ha solo sullo stack on-prem del provider stesso, è valutato come split (nativo sul cloud, il componente aperto on-prem), prendendo la disponibilità on-prem del componente aperto e il più basso delle due parti su ogni altro fattore, perché il team gestisce comunque la parte on-prem; un servizio cloud che la ricerca documenta, su entrambi i provider, per l'uso da on-prem (i secret store) resta un candidato a sé. Un primo in classifica il cui vantaggio poggia solo su punteggi che nessun riscontro di ricerca sostiene non può vincere.
4. **Soglia.** Se il miglior totale eleggibile è sotto 300 (una media sotto 3), la capability resta fuori dal substrato comune finché un topic non ne ha bisogno; una capability da cui dipende un altro verdetto viene mantenuta, segnalata e ri-valutata per prima.
5. **Obblighi.** Un vincitore nativo mantiene l'interfaccia aperta, nomina la sua controparte on-prem e ottiene una voce nel registro del lock-in con la sua via d'uscita e l'ultima prova. Un vincitore aperto ha la licenza confermata, è fissato a una minor supportata, è installato da una build supportata dove ne esiste una, è aggiornato secondo un calendario dettato dal componente più lento, nomina la sua fonte di supporto (AKS esclude dal proprio supporto il software che il cliente distribuisce; la posizione di Google è documentata solo per la propria build del Collector), e ha un ripiego scritto quando il suo punteggio di licenza e supporto è 2 o meno.
6. **Ri-valutazione** a un avviso di ritiro o deprecazione, a un cambio di licenza o di distribuzione, a un cambio di maturità CNCF, a un nuovo requisito on-prem o normativo, all'aggiunta o all'abbandono del target on-prem, o a una lacuna di ricerca chiusa, e almeno una volta l'anno.

La regola applicata alle capability della piattaforma, con tenant on-prem (totali su 500; il servizio nativo da solo è ciò che confronterebbe una piattaforma senza tenant on-prem):

| Capability | Nativo da solo | Split | Aperto o vendor | Verdetto |
|---|---|---|---|---|
| Cluster Kubernetes | 410 | 365 | RKE2 su VM cloud: non ricercato | AKS e GKE sul cloud, RKE2 on-prem (il brief fissa RKE2) |
| Registry OCI | 395, non eleggibile (il suo guadagno operativo non poggia su alcun riscontro) | 355 | SUSE Private Registry 355, Harbor 340 | Pareggio: un registry basato su Harbor on-prem in ogni caso; sul cloud nativo o lo stesso registry, deciso dal topic sulla supply chain della sezione delivery |
| Strumentazione e raccolta della telemetria | 325 | 360 | 435 | SDK e Collector OpenTelemetry ovunque |
| Backend di telemetria | 380, non distribuibile da solo (nessun riscontro per Azure Monitor come target da on-prem) | 295 | 325 | Uno stack gestito in proprio ovunque; i backend del provider vincono senza tenant on-prem, e con essi (395) se la ricerca documenta Azure Monitor come target per collector on-prem |
| Implementazione della Gateway API | 325 | 345 | Traefik 420, Envoy Gateway 405 | Un'implementazione aperta; Traefik ed Envoy Gateway pareggiano, decide `01-multi-tenant/identity-routing` |
| Consegna dei segreti nel cluster | 310 | 315 | 375 | External Secrets Operator, che legge OpenBao tramite il suo provider Vault stabile con find by name solo su KV v2, condizionale a una verifica sul test bed delle versioni correnti; il driver CSI del provider come ripiego sul cloud |
| Secret store | 280 | 245 | OpenBao sul suo backend di storage PostgreSQL 290, OpenBao su Raft 265 | OpenBao ovunque sul suo backend di storage PostgreSQL: un pareggio con gli store nativi, vinto sul costo di uscita; sotto 300, mantenuto e segnalato perché la consegna dei segreti ne ha bisogno |
| Certificati | 310 | 345 | 405 | cert-manager ovunque |
| PostgreSQL | 320 | 290 | CloudNativePG 350, AlloyDB Omni 290 | CloudNativePG per il livello standard su ogni target; un'istanza gestita sul cloud per i tenant premium, con chiave propria e con ripristino proprio (gate) |
| Accesso applicativo a servizi di supporto senza interfaccia aperta condivisa | 250, non eleggibile (SDK del provider non ricercati) | 255, non eleggibile | Dapr 345 | Dapr su componenti Stable; interfacce aperte usate direttamente dove esistono |
| Provisioning di risorse cloud da Kubernetes | 210 | nessuno | Crossplane 250 | Fuori dal substrato comune; il topic sul control plane decide se ha bisogno di provisioning in-cluster |
| Piano di gestione per i cluster on-prem | 265 | nessuno | Rancher Prime 305 | Rancher Prime on-prem; i cluster cloud mantengono gli strumenti di fleet del proprio provider |
| Object storage dietro l'API S3 | 290, non distribuibile da solo con tenant on-prem; il suo guadagno operativo non poggia su alcun riscontro, e resta dietro Ceph RGW tramite Rook con o senza quel punteggio | 245 | Ceph RGW tramite Rook 335, RustFS 310, SeaweedFS 305, Zenko CloudServer 280, PGSTY Silo (un fork di MinIO) 280, Garage, Apache Ozone e Versity Gateway 265 | Ceph RGW tramite Rook ovunque; backup dei dati propri della piattaforma tenuti fuori dal dominio di guasto che proteggono; cifratura a riposo tramite SSE-KMS con KMIP o tramite SSE-C |

Per PostgreSQL chi decide ha fissato il livello standard sul cloud a CloudNativePG il 2026-11-18, in linea con la regola; i tenant premium, e i tenant che hanno bisogno di una chiave propria, di una chiave che possiedono o di un proprio ripristino che solo un'istanza dà, mantengono un'istanza gestita sul cloud ([ADR 0005](/adr/0005-tenant-data-isolation-model.md)). La workload identity (nativa per gate), l'admission policy (Kyverno, [ADR 0004](/adr/0004-tenancy-model-and-compute-isolation.md)) e il GitOps (deciso nella sezione delivery) sono mostrati nella mappa delle capability senza punteggio. I componenti aperti la cui licenza la ricerca non ha confermato (Harbor, l'OpenTelemetry Collector, le parti Prometheus dello stack di telemetria in proprio, Envoy Gateway, cert-manager) portano verdetti condizionali; AGPLv3 supera il gate di licenza per scelta di chi decide; HashiCorp Vault, la community edition originale di MinIO e ingress-nginx non superano il gate di licenza e manutenzione; l'esclusione di MinIO non si estende ai suoi fork, quindi PGSTY Silo è un normale candidato per l'object storage, che totalizza 55 punti meno di Ceph RGW tramite Rook. RustFS, SeaweedFS, Zenko CloudServer, Garage e Silo superano il gate con un flag, perché per essi non è documentato alcun percorso di supporto; nessuno vince una riga. Le righe del secret store e dell'object storage sono state ri-valutate e aggiunte il 2026-11-20 a partire da due addendum di ricerca, e chi decide le ha confermate lo stesso giorno: OpenBao sul suo backend di storage PostgreSQL (su CloudNativePG), letto tramite il provider Vault stabile di External Secrets con find by name solo su KV v2, condizionale a una verifica sul test bed delle versioni correnti; Ceph RGW tramite Rook su ogni target, con i backup tenuti fuori dal dominio di guasto che proteggono e la cifratura a riposo tramite SSE-KMS con KMIP o tramite SSE-C. Il test bed locale usa RustFS come store S3, il che prova i client S3, non questo verdetto; eseguire Rook sul test bed è una verifica successiva e separata.

### Conseguenze

- Positivo, perché ogni manifest parla con un'interfaccia aperta e ogni oggetto specifico del provider sta in un solo overlay e in un solo registro, che è l'elenco documentato di dipendenze proprietarie e prove di uscita che le [linee guida di Microsoft sulla sovranità](https://learn.microsoft.com/azure/azure-sovereign-clouds/sovereignty-implementation) chiedono e l'input alla strategia di uscita che l'[articolo 28(8) del DORA](https://learn.microsoft.com/compliance/assurance/assurance-fsi-resilience) richiede alle entità finanziarie.
- Positivo, perché con tenant on-prem lo stesso componente aperto gira su ogni target nella maggior parte delle capability, quindi un'uscita è una ridistribuzione più lo spostamento dei dati, e PostgreSQL esce con uno switchover del replica cluster anziché con una migrazione logica.
- Positivo, perché i controlli normativi che solo un provider offre, compresa la chiave per istanza dei tenant PostgreSQL premium, restano nativi e registrati invece di essere forzati in un sostituto aperto.
- Positivo, perché i wrapper nativi che i provider hanno ritirato, annunciato per il ritiro, superato o deprecato (pod-managed identity, Arc-enabled PostgreSQL, Open Service Mesh, l'estensione Arc Key Vault Secrets Provider, AGIC, [GKE Policy Controller](https://docs.cloud.google.com/kubernetes-engine/docs/deprecations/policy-controller)) innescano una ri-valutazione invece di una migrazione non pianificata.
- Negativo, perché il team gestisce sul cloud store stateful che un provider potrebbe gestire (storage di telemetria, secret store, PostgreSQL del livello standard, object storage), e i criteri non contano le istanze gestite dal provider che uno split risparmierebbe; né contano che i backup richiedono uno store fuori dal dominio di guasto che proteggono.
- Negativo, perché otto verdetti sul cloud (raccolta, backend di telemetria, gateway, consegna dei segreti, secret store, certificati, PostgreSQL, object storage) eseguono componenti aperti che [AKS esclude da SLA e supporto](https://learn.microsoft.com/azure/aks/integrations), e per Dapr Microsoft supporta l'estensione ma manda i problemi del runtime al progetto open source, quindi ciascuno richiede una fonte di supporto propria, che per i tenant regolamentati è una questione contrattuale; la posizione di Google sulla maggior parte di essi non è documentata nella ricerca.
- Negativo, perché i servizi nativi portano evidenze di conformità (audit logging, chiavi gestite dal cliente, definizioni di policy integrate) che un componente aperto sul cloud deve produrre da sé.
- Negativo, perché il secret store totalizza sotto la soglia e vince solo un pareggio contro gli store nativi, che diventano nativi quando il guadagno operativo pesa di più o senza tenant on-prem; OpenBao offre supporto best-effort senza finestra di supporto dichiarata, non ha replica tra cluster, e External Secrets lo raggiunge tramite il suo provider Vault stabile, il cui unico test documentato con OpenBao usava versioni molto più vecchie di quelle di oggi, quindi il percorso on-prem è condizionale a una verifica sul test bed delle versioni correnti, mentre il provider OpenBao dedicato è alpha; External Secrets stesso è un progetto CNCF Sandbox i cui rilasci si sono fermati nel 2025.
- Negativo, perché diversi verdetti sono fragili: il registry e il gateway sono pareggi decisi da un topic, il secret store è un pareggio deciso sul costo di uscita, il backend di telemetria e il piano di gestione on-prem poggiano ciascuno su un solo punteggio, il backend di telemetria anche su una lacuna di ricerca, e senza tenant on-prem il backend di telemetria, il secret store e PostgreSQL diventano nativi.
- Negativo, perché ogni capability richiede una scheda di punteggio con l'evidenza di ogni punteggio e una voce di registro, ed entrambe vanno tenute aggiornate.

### Conferma

- Ogni nuova capability, e ogni evento di ri-valutazione, produce una scheda di punteggio nel formato del capitolo (ogni punteggio con la sua evidenza o marcato come definizione, e il test di eleggibilità) e una pull request che aggiorna la mappa delle capability; il responsabile del capitolo la rivede.
- Revisione di ogni modifica agli overlay per provider: ogni oggetto solo del provider in essi ha una voce nel registro del lock-in.
- Prima che un componente aperto con un verdetto condizionale venga adottato, la sua licenza è confermata e registrata con la scheda di punteggio; prima che un componente che ha superato il gate con un flag serva un tenant regolamentato in produzione, il suo percorso di supporto è trovato e registrato.
- Prima che External Secrets legga OpenBao on-prem, passa una verifica sul test bed del suo provider Vault stabile contro l'attuale rilascio di OpenBao, e gli oggetti `ExternalSecret` sono rivisti per find by name solo su KV v2.
- `task content:lint` passa sul capitolo e su questo ADR.

## Pro e contro delle opzioni

### Prima il nativo

- Positivo, perché sul cloud ogni capability è gestita dal provider, con SLA ed evidenze di audit già pronte dove esistono, per esempio uno SLA del 99,99% e un failover senza perdita di dati su Azure Database for PostgreSQL con HA zone-redundant, pgaudit e definizioni di policy integrate.
- Positivo, perché segue il consiglio degli stessi provider di esplorare i servizi gestiti prima di costruire strumenti, e il principio della landing zone di Azure di evitare la dipendenza da livelli di astrazione.
- Negativo, perché le offerte native aggiungono oggetti solo del provider (GatewayClass e policy di GKE, l'annotazione della certificate map, CRD di Application Gateway for Containers, parametri di `SecretProviderClass` del provider) che vanno riscritti all'uscita, e i database gestiti escono solo con esportazione logica.
- Negativo, perché la maggior parte dei servizi nativi non ha forma on-prem su RKE2 (PostgreSQL gestito, gateway gestiti; l'estensione Arc Secret Store non elenca RKE2), quindi on-prem distribuisce uno split: il team gestisce comunque il componente aperto e porta due implementazioni.
- Negativo, perché totalizza il minimo delle tre politiche con tenant on-prem (3.925 contro 4.540 e 4.555 su tredici capability).

### Agnostico ovunque

- Positivo, perché gli stessi componenti girano su ogni target, quindi l'uscita è una ridistribuzione più lo spostamento dei dati.
- Positivo, perché l'ambiente on-prem è lo stesso di quello cloud, e la sua somma è uguale a quella della regola per capability entro un pareggio.
- Neutro, perché i suoi componenti superano lo stesso gate di licenza e manutenzione dei vincitori della regola per capability e portano le stesse licenze non confermate, lo stesso stack di telemetria AGPLv3 e lo stesso secret store sotto la soglia, quindi nessuno di questi separa le due politiche.
- Negativo, perché adotta Crossplane benché totalizzi sotto la soglia, e mette Dapr tra ogni servizio e i suoi servizi di supporto, compresi quelli che hanno un'interfaccia aperta come PostgreSQL.
- Negativo, perché fissa il registry e il gateway dove la regola per capability lascia due pareggi al topic che usa la capability.
- Negativo, perché non ha posto per i controlli che solo un provider offre, come la chiave per istanza di cui hanno bisogno i tenant PostgreSQL premium, e non può seguire un cambio di condizioni, come l'abbandono del target on-prem, in cui vincono i servizi nativi.

### Regola per capability

- Positivo, perché ogni capability ottiene il candidato che totalizza meglio sui fattori tra quelli che l'evidenza sostiene, e i gate gestiscono licenze, controlli normativi e identità che non hanno forma agnostica.
- Positivo, perché raccoglie entrambe le spinte che la ricerca registra: strategie di uscita, dipendenze proprietarie documentate e uscite provate da un lato, evidenze di conformità native e consiglio dei provider di usare servizi gestiti dall'altro.
- Negativo, perché richiede una disciplina di punteggio, evidenza, registro e fonte di supporto che una politica generica non richiederebbe, e tre dei suoi verdetti sono lasciati ad altri topic (il registry, il gateway e il provisioning in-cluster).

## Ulteriori informazioni

- Capitolo: [Agnostico o nativo: scegliere per capability](/01-multi-tenant/agnostic-vs-native.mdx), con i criteri e i livelli di punteggio, la matrice con la base di ogni punteggio, le prove di sensibilità, la mappa delle capability, la scheda di punteggio e il template del registro del lock-in. Il capitolo cita inline la fonte di ogni punteggio, e marca UNVERIFIED ogni lacuna di ricerca dove viene usata.
- Correlati: [ADR 0004](/adr/0004-tenancy-model-and-compute-isolation.md) (modello di tenancy; Kyverno; strumenti di fleet per piattaforma), [ADR 0005](/adr/0005-tenant-data-isolation-model.md) (dati dei tenant; CloudNativePG per il livello standard, un'istanza con chiave propria per il livello premium), [ADR 0001](/adr/0001-docs-as-code-with-docusaurus.md) (il contratto dei documenti). Gli ADR di `01-multi-tenant/control-plane` (provisioning in-cluster) e `01-multi-tenant/identity-routing` (prodotto del gateway) applicano questa regola.
- Una quarta politica, lo stack on-prem del provider stesso (AKS on Azure Local, Google Distributed Cloud) al posto di RKE2, non è stata valutata, perché il brief fissa Rancher con RKE2 on-prem; è una condizione da rivedere.
- Rivedere la decisione, o il verdetto di una capability, quando:
  - nessun tenant girerà on-prem nell'orizzonte di pianificazione (il backend di telemetria, il secret store e PostgreSQL diventano nativi; la decisione su PostgreSQL viene allora ripresa);
  - la ricerca documenta Azure Monitor come target per collector di telemetria fuori da Azure (il backend di telemetria diventa nativo anche con tenant on-prem, 395 contro 325);
  - i pesi o le letture dei punteggi del secret store cambiano (guadagno operativo pesato 35, il guadagno operativo degli store nativi letto come 5 con il rischio di licenza e supporto di OpenBao letto come 2, o OpenBao tenuto fuori dal suo backend PostgreSQL): il secret store diventa nativo ovunque, con l'on-prem che legge lo store cloud tramite i provider stabili di External Secrets;
  - la verifica sul test bed del provider Vault stabile di External Secrets contro l'OpenBao corrente fallisce;
  - la ricerca mostra come i provider gestiscono i loro registry e object store (il registry nativo diventa eleggibile e il guadagno operativo dell'object store nativo diventa un riscontro; nessuno dei due verdetti cambia finché esistono tenant on-prem);
  - un tenant premium o regolamentato ha bisogno di una chiave gestita dal cliente per istanza (fissata alla creazione, secondo l'ADR 0005), di una chiave che possiede, di un proprio ripristino, di uno SLA di database con garanzia finanziaria o delle evidenze di audit del database del provider (un'istanza PostgreSQL gestita per quel tenant);
  - la normativa di un tenant richiede un controllo che solo un provider offre (quel provider, nativo, registrato come non portabile);
  - l'organizzazione sostituisce Rancher con lo stack on-prem del provider stesso, o un tenant richiede un sito on-prem supportato dal provider senza alcuna connessione al cloud;
  - Rancher dovrebbe gestire anche i cluster AKS, il che richiede che gli account locali di AKS restino abilitati;
  - External Secrets smette di rilasciare di nuovo (driver CSI del provider sul cloud; on-prem non è stato ricercato alcun ripiego);
  - un servizio ha bisogno di una funzione che nessun componente Stable di Dapr offre su un target (l'SDK del provider per quel servizio, registrato);
  - un provider ritira o depreca un servizio che la mappa usa, un componente aperto cambia licenza, distribuzione o maturità CNCF, o una lacuna di ricerca qui sotto viene chiusa.
- UNVERIFIED: come ACR, Artifact Registry, Azure Blob Storage e Google Cloud Storage sono gestiti, e le percentuali di SLA di Key Vault e Secret Manager; le licenze di Harbor, cert-manager, dell'OpenTelemetry Collector upstream, di Prometheus ed Envoy Gateway; l'esecuzione e il supporto di RKE2 su VM di Azure o Google; il ripristino di uno snapshot di OpenBao in un altro cluster, il supporto commerciale per OpenBao, e il provider Vault attuale di External Secrets contro l'OpenBao attuale; un'API S3 su Azure Blob Storage stesso; fonti di supporto per Rook e Ceph, e se un cluster di prova Rook giri sul test bed locale; la posizione di supporto di Google sui componenti aperti auto-installati; una chiave di cifratura per tenant per CloudNativePG fuori dagli operand commerciali di EDB; SQL Server e MongoDB, che questa regola non ha ancora valutato; Terraform e OpenTofu; Azure Monitor come target per collector di telemetria fuori da Azure. Il capitolo marca ciascuno di essi dove viene usato.
