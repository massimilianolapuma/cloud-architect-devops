---
doc_type: adr
title: Modello di tenancy e isolamento del calcolo, con un pool di namespace per i tenant condivisi e un cluster dedicato per ogni tenant premium
status: proposed
date: 2026-11-18
deciders: Massimiliano La Puma
source_sha256: 35d650854cd4abbc4d8efc5a7ee6e54a0e1a84c08c1129bae155e0ed98767128
---

# ADR 0004: Modello di tenancy e isolamento del calcolo, con un pool di namespace per i tenant condivisi e un cluster dedicato per ogni tenant premium

## Contesto e problema

La piattaforma serve tre classi di tenant: un livello standard condiviso da molti clienti, un livello premium venduto con risorse dedicate e le unità interne dello stesso gruppo. Gira su Kubernetes su AKS, GKE e RKE2 con Rancher, per clienti della finanza e delle assicurazioni, delle infrastrutture e della pubblica amministrazione, e della sanità, e ogni guardrail deve essere dimostrabile su un cluster locale. Kubernetes offre diverse unità di isolamento, dal namespace al cluster dedicato, ciascuna con un costo, un carico operativo e una forza di isolamento diversi. La domanda è quale unità spetti a ogni classe di tenant e quali controlli debba avere ogni unità condivisa contro l'accesso tra tenant e contro i vicini rumorosi.

## Fattori decisionali

I pesi sono una proposta dell'autore e sommano a 100; attendono la conferma di chi decide. Ogni criterio ha una sola regola di punteggio applicata a ogni opzione. Il capitolo `website/docs/01-multi-tenant/tenancy-models.mdx` mostrerà le regole, i punteggi e l'aritmetica.

- Isolamento abbastanza forte per i tenant premium e regolamentati (30): Azure associa un cluster dedicato ai tenant non fidati e ai confini normativi rigidi, Kubernetes lo riserva ai "casi più estremi" e Google lo colloca al primo posto per isolamento e per costo.
- Costo e densità (20): misurati da ciò che ogni tenant premium aggiunge al pool di namespace, sulla scala namespace, nodo, cluster, dove il costo aumenta a ogni gradino.
- Carico operativo (15): ogni cluster o runtime in più va aggiornato, patchato e monitorato per conto suo.
- Portabilità delle unità di isolamento tra AKS, GKE e RKE2 con componenti open e supportati (15): le linee guida puntano a spostare un workload su un altro provider con il minimo sforzo. Il motore di admission è lo stesso in ogni opzione, quindi le sue lacune di supporto sono dichiarate nelle conseguenze anziché valutate.
- Dimostrabilità in locale su minikube con Calico (10): ogni guardrail è dimostrato sul test bed locale prima di qualsiasi spesa cloud.
- Mobilità tra livelli (10): un tenant deve poter passare da una classe all'altra su tutte e tre le piattaforme.

## Opzioni considerate

- Pool ovunque: un namespace per tenant su cluster condivisi, tenant premium su node pool dedicati dello stesso cluster
- Bridge: un namespace per tenant su cluster condivisi per il livello standard e le unità interne, un cluster dedicato per ogni tenant premium
- Bridge con cluster virtuali: un namespace per tenant per il livello standard e le unità interne, un vCluster per ogni tenant premium su un cluster host condiviso
- Silo ovunque: un cluster dedicato per ogni tenant
- Bridge con premium in sandbox: un namespace per tenant per ogni classe, Pod premium in una pod sandbox (Kata su AKS, GKE Sandbox) sul cluster condiviso

## Decisione

Opzione scelta: "Bridge: un namespace per tenant su cluster condivisi per il livello standard e le unità interne, un cluster dedicato per ogni tenant premium", perché è l'unica opzione che dà ai tenant premium e regolamentati l'isolamento forte di un control plane separato senza farlo pagare a ogni tenant, mentre ogni guardrail dentro un namespace condiviso resta Kubernetes upstream, che gira allo stesso modo su AKS, GKE e RKE2 e può essere dimostrato in locale.

Con i pesi proposti i totali sono 390 per questa opzione, 355 per pool ovunque, 350 per i cluster virtuali, 325 per il premium in sandbox e 320 per silo ovunque. Spostando il peso un criterio alla volta, pool ovunque la supera se l'isolamento pesa 21 o meno con la differenza data a costo o carico operativo, oppure 22 o meno con la differenza data alla mobilità tra livelli (23 è un pareggio); i cluster virtuali la superano se la portabilità pesa 4 o meno con la differenza data al costo (5 è un pareggio). Gli spostamenti che combinano entrambi arrivano prima al pareggio: isolamento 25, costo 30 e portabilità 10 portano questa opzione in pareggio con i cluster virtuali a 370.

Dentro questa opzione:

- **Livello standard**: un namespace per tenant, `tenant-<id>`, con etichetta `tenant.cad/id=<id>`, senza accesso del tenant all'API di Kubernetes e senza workload del tenant nel namespace `default`. I nomi dei namespace sono unici in tutta la flotta, così un tenant può passare a un cluster dedicato mantenendo lo stesso nome.
- **Unità interne**: namespace su un cluster condiviso con RBAC limitato al namespace e associato a gruppi. La proposta è un cluster condiviso separato dal pool dei clienti; chi decide la conferma.
- **Livello premium**: un cluster dedicato per tenant, costruito dagli stessi template e gestito come flotta (Azure Kubernetes Fleet Manager, flotte GKE, Rancher con Fleet); al suo interno, gli stessi guardrail di namespace.
- **Guardrail in ogni namespace di tenant**:
  - NetworkPolicy standard `networking.k8s.io/v1`: default-deny in ingresso e in uscita, consenso all'interno del namespace e verso il DNS del cluster, namespace selezionati tramite `kubernetes.io/metadata.name`, nessun `ipBlock` per il traffico dei Pod. Le API di policy specifiche del motore (Cilium, Calico `projectcalico.org/v3`) non sono usate, perché legano la policy a un solo data plane e il Calico gestito da AKS accetta solo l'API standard. I tenant non hanno accesso in scrittura alle NetworkPolicy.
  - ResourceQuota su requests, numero di oggetti e storage, senza voci `limits.*`.
  - LimitRange con solo `defaultRequest`: nessun `default`, nessun `max` e nessun `min`, così nessun limite viene iniettato prima che la policy di admission veda il Pod. Anche i generatori della baseline (la policy `add-ns-quota` della libreria Kyverno, i limiti predefiniti dei container dei progetti Rancher) non devono aggiungere limiti `default`.
  - Pod Security Admission `restricted`.
  - Una `ValidatingPolicy` Kyverno chiamata `require-limits` (`policies.kyverno.io/v1`, `Deny`) che rifiuta un Pod i cui container o init container non hanno un limite di CPU o di memoria. Kyverno 1.20 non applica più la `ClusterPolicy` legacy, quindi non viene usata.
- **Motore di admission**: Kyverno, perché un solo motore copre tutte e tre le piattaforme senza connessione al cloud e può anche generare un default per namespace che l'API NetworkPolicy non sa esprimere. GKE Policy Controller è deprecato dal 2026-11-12. Azure Policy copre AKS e, tramite Azure Arc, RKE2, ma ogni cluster on-prem richiede allora una connessione Arc e una sottoscrizione Azure, le versioni RKE2 validate si fermano alla v1.33, l'enforcement è fail-open e non si può dimostrare in locale senza un account cloud. Una `ValidatingPolicy` può autogenerare una ValidatingAdmissionPolicy nativa, che lascia aperta una via d'uscita verso il motore integrato.
- **Varianti gestite**: i cluster tenant condivisi usano la modalità cluster AKS Standard (non Automatic) con il livello di prezzo AKS Standard (non Free), e GKE Standard, perché i Deployment Safeguards di AKS Automatic e GKE Autopilot compilano da soli i limiti mancanti, e allora la regola sui limiti non rifiuta più nulla; il livello di prezzo AKS Standard scala l'API server condiviso con il carico, mentre il livello Free ha un limite di richieste in corso e non è consigliato per la produzione.
- **Vicini rumorosi oltre CPU e memoria**: API Priority and Fairness sugli API server condivisi; node pool dove contano la contesa di rete o a livello di nodo; rate limiting per tenant al perimetro, realizzato per piattaforma e basato sull'identità del tenant; nessuna condivisione di GPU tra tenant non fidati.
- **Tenant regolamentati**: un tenant il cui regolatore o contratto lo richiede ottiene un cluster dedicato, qualunque livello acquisti.

### Conseguenze

- Positivo, perché i tenant premium e regolamentati ottengono un API server separato, che isola sicurezza, rete e consumo di risorse.
- Positivo, perché il livello standard mantiene la densità dei namespace e il costo della dedicazione ricade sul livello che lo paga.
- Positivo, perché i guardrail di namespace sono oggetti upstream, identici su AKS, GKE e RKE2, e `task ref:isolation` è previsto per dimostrarli sul test bed locale.
- Positivo, perché il namespace è l'unità su cui ogni piattaforma sa fatturare e filtrare i log, e un cluster dedicato offre l'allocazione dei costi più semplice per i tenant premium.
- Negativo, perché ogni tenant premium aggiunge un cluster da aggiornare e patchare; gli strumenti di flotta riducono il lavoro ma differiscono per piattaforma.
- Negativo, perché spostare un tenant dal livello standard al premium è una migrazione tra cluster, non una nuova etichetta; la dimostrazione sul control plane ne misura il downtime.
- Negativo, perché Kyverno è software autoinstallato: AKS lo esclude da SLA e supporto, Microsoft trova più semplice il reporting centrale di conformità di Azure Policy, la guida di migrazione di Policy Controller di Google non lo nomina e non è nell'elenco dei partner Autopilot, i cluster GKE privati richiedono una regola firewall in più per il suo webhook, il suo webhook va monitorato perché un webhook non sano può bloccare le richieste all'API, e il suo comportamento su GKE Autopilot e accanto all'add-on Azure Policy è UNVERIFIED.
- Negativo, perché il LimitRange non dà limiti predefiniti: ogni team deve dichiarare i limiti nei propri manifest, e un limite mancante è un deployment rifiutato, non un default silenzioso.
- Negativo, perché AKS Automatic e GKE Autopilot, che Microsoft e Google promuovono, sono una deroga per i cluster tenant condivisi.
- Negativo, perché la dimostrazione locale gira su Calico; Cilium su AKS e GKE Dataplane V2 trattano `ipBlock` in modo diverso e richiedono consensi di egress aggiuntivi (LocalDNS di AKS, metadata server di GKE), che la dimostrazione non esercita.
- Negativo, perché l'API NetworkPolicy non può registrare le connessioni negate; l'audit delle decisioni di rete è un'aggiunta per piattaforma (su GKE solo con Dataplane V2).
- Neutro, perché la guida enterprise di Google raccomanda di avviare i cluster GKE condivisi con GKE Sandbox; questa decisione mantiene la sandbox per singolo workload e come deroga, e lascia a chi decide il suo uso nel livello condiviso GKE.

### Conferma

- `task ref:isolation`, eseguito sulla macchina `cad`, supera ogni controllo di `reference/isolation/check.sh`, in ordine, dopo il suo preflight e due attese limitate (Kyverno in enforcing, NetworkPolicy applicate):
  - A0: prima delle network policy, ogni tenant raggiunge il Service dell'altro tenant per nome e per ClusterIP;
  - A1 e A1b: dopo di esse, ogni tenant raggiunge il proprio Service per nome e per ClusterIP;
  - A2 e A2b: `tenant-a` verso `tenant-b` e `tenant-b` verso `tenant-a` falliscono esattamente con curl exit 28, per ClusterIP e per nome;
  - A3a: il LimitRange memorizzato esiste, ha il `defaultRequest` atteso e non ha `default`, `max` né `min`;
  - A3: un Pod senza limiti è rifiutato con `require-limits:` nel messaggio;
  - A3b: lo stesso Pod con i limiti è ammesso;
  - A4: lo stesso Pod con una request di CPU superiore alla quota è rifiutato con `exceeded quota` e `requests.cpu`;
  - A5: con `tenant-b` alla sua quota di CPU (un ulteriore Pod rifiutato con `exceeded quota` e `requests.cpu`), lo stesso Pod è ammesso in `tenant-a`;
  - A6a e A6b: la spec del Pod privilegiato è accettata dall'API in un namespace di fixture senza restrizioni Pod Security, e il suo gemello conforme è ammesso in `tenant-a`;
  - A6: il Pod privilegiato è rifiutato in `tenant-a` da Pod Security.
- Il risultato è registrato in `reference/isolation/RESULTS.md`, con le versioni, i tentativi necessari a ogni attesa e i messaggi di rifiuto osservati.
- Revisione di ogni nuovo namespace di tenant, condiviso o dedicato: ha le etichette, i quattro oggetti di guardrail, un LimitRange senza `default` né `max` e l'etichetta Pod Security.

## Pro e contro delle opzioni

### Pool ovunque

- Positivo, perché i namespace hanno un costo di risorse trascurabile e un tenant premium aggiunge solo un node pool, non un control plane.
- Positivo, perché spostare un tenant su un node pool dedicato è una modifica di toleration e selettori nello stesso cluster.
- Negativo, perché l'isolamento a livello di namespace è valutato "da basso a medio" e i node pool sono "non un isolamento completo del tenant": API server, CRD, webhook e kubelet restano condivisi, il che non basta per i tenant regolamentati.
- Negativo, perché una modifica al cluster condiviso colpisce l'intera base clienti.

### Bridge: un namespace per tenant su cluster condivisi per il livello standard e le unità interne, un cluster dedicato per ogni tenant premium

- Positivo, perché porta ogni classe all'isolamento che il suo contratto e i suoi dati richiedono, come intende il modello bridge.
- Positivo, perché entrambe le unità esistono su AKS, GKE e RKE2 con soli oggetti upstream.
- Negativo, perché ogni tenant premium aggiunge nodi e un control plane, i cluster premium si aggiornano in modo indipendente e spostare un tenant tra livelli è una migrazione.

### Bridge con cluster virtuali: un namespace per tenant per il livello standard e le unità interne, un vCluster per ogni tenant premium su un cluster host condiviso

- Positivo, perché un control plane virtuale elimina i vicini rumorosi del control plane e i conflitti di CRD e webhook al costo di un Pod per tenant premium, e vCluster OSS non richiede licenza.
- Negativo, perché su nodi condivisi un cluster virtuale non è un confine di sicurezza per i tenant non fidati, e un node pool dedicato delimita il posizionamento, non l'isolamento; la variante a nodi privati completamente isolata richiede una licenza.
- Negativo, perché nessuna documentazione di prodotto Microsoft o Google la copre e, su Rancher, il prodotto integrato (SUSE Virtual Clusters) fa parte di Rancher Prime.

### Silo ovunque

- Positivo, perché ogni tenant ottiene l'isolamento più forte e l'allocazione dei costi più semplice.
- Negativo, perché il costo cresce con il numero di tenant ("100 tenant richiedono probabilmente 100 volte quel costo") e la flotta prolifera.
- Negativo, perché le unità interne e i piccoli tenant standard pagano un isolamento di cui non hanno bisogno.

### Bridge con premium in sandbox: un namespace per tenant per ogni classe, Pod premium in una pod sandbox (Kata su AKS, GKE Sandbox) sul cluster condiviso

- Positivo, perché Microsoft cita il pod sandboxing come alternativa ai cluster o ai node pool dedicati per un livello premium e lo propone per PCI DSS, ISO 27001 e HIPAA, e la guida enterprise di Google raccomanda di avviare i cluster GKE condivisi con GKE Sandbox.
- Positivo, perché i tenant premium condividono i nodi sandbox, senza un node pool o un control plane per tenant.
- Negativo, perché API server, CRD e webhook restano condivisi, e i Pod in sandbox perdono seccomp, AppArmor e l'osservabilità del kernel dell'host (GKE), e non sono valutati da Defender for Containers (Kata su AKS).
- Negativo, perché i runtime e i loro limiti differiscono per piattaforma, e nella ricerca non è stato trovato alcun runtime sandbox su RKE2, quindi su RKE2 un tenant premium non può usare affatto questa unità.

## Ulteriori informazioni

- Capitolo: `website/docs/01-multi-tenant/tenancy-models.mdx` (scritto dopo l'approvazione del design).
- Dimostrazione eseguibile: `reference/isolation/`, task `ref:isolation`.
- Correlati: [ADR 0001](/adr/0001-docs-as-code-with-docusaurus.md) per il contratto dei documenti; gli ADR di `01-multi-tenant/agnostic-vs-native`, `01-multi-tenant/tenant-data` e `01-multi-tenant/control-plane` (creazione dei namespace tramite GitOps, cambi di livello e relativo downtime misurato) sono scritti nella stessa fase.
- Rivedere la decisione quando:
  - il regolatore o il contratto di un tenant del livello standard vieta un control plane condiviso (cluster dedicato per quel tenant);
  - un regolatore accetta un control plane condiviso ma chiede l'isolamento del kernel (pod sandbox su AKS o GKE; non su RKE2 finché non se ne ricerca e dimostra un runtime);
  - i tenant eseguono codice non fidato (aggiungere una pod sandbox su AKS o GKE, oppure un cluster dedicato; su RKE2 un cluster dedicato, perché l'isolamento dei nodi e i cluster virtuali su nodi condivisi non sono un confine di sicurezza per codice non fidato);
  - le unità interne su Rancher hanno bisogno di namespace self-service o di una quota condivisa tra i loro namespace (Capsule Tenants con i Rancher Projects);
  - un tenant fidato ha bisogno di CRD o webhook propri senza un cluster intero (vCluster OSS su nodi condivisi, mai per tenant non fidati);
  - l'hardware on-prem non può ospitare un cluster per ogni tenant premium (nodi privati vCluster o node pool dedicati, una decisione commerciale);
  - un contratto richiede nessun host fisico condiviso (Azure Dedicated Host, che condivide comunque l'infrastruttura di rete e di storage, o i nodi sole-tenant di GKE);
  - il reporting centrale di conformità tramite Azure Policy è obbligatorio su AKS, e eventualmente tramite Arc su RKE2, oppure Kyverno non può girare su GKE Autopilot (ValidatingAdmissionPolicy nativa generata dalla stessa policy);
  - si sceglie AKS Automatic o GKE Autopilot per un cluster tenant condiviso (il defaulting della piattaforma sostituisce il rifiuto sui limiti, e le quote sono dimensionate sui default della piattaforma).
