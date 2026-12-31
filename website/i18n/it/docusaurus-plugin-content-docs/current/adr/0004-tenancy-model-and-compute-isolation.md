---
doc_type: adr
title: Modello di tenancy e isolamento del calcolo, con un pool di namespace per i tenant condivisi e un cluster dedicato per ogni tenant premium
status: proposed
date: 2026-11-18
deciders: Massimiliano La Puma
source_sha256: ab229a60dc7ec4b2a66c51774bb0a0f6cd23f7d54b8e454b8d4f6752893110cf
---

# ADR 0004: Modello di tenancy e isolamento del calcolo, con un pool di namespace per i tenant condivisi e un cluster dedicato per ogni tenant premium

## Contesto e problema

La piattaforma serve tre classi di tenant: un livello standard condiviso da molti clienti, un livello premium venduto con risorse dedicate e le unità interne dello stesso gruppo. Gira su Kubernetes su AKS, GKE e RKE2 con Rancher, per clienti di finanza e assicurazioni, infrastrutture e pubblica amministrazione, e sanità, e ogni guardrail deve essere dimostrabile su un cluster locale. Kubernetes offre diverse unità di isolamento, da un namespace a un cluster dedicato, ciascuna con un diverso costo, carico operativo e forza di isolamento. La domanda è quale unità riceve ogni classe di tenant e quali controlli deve avere ogni unità condivisa contro l'accesso tra tenant e i vicini rumorosi.

## Fattori decisionali

I pesi sommano a 100; sono una scelta del progetto, non un risultato della ricerca. Ogni criterio ha una sola regola di punteggio applicata a ogni opzione. [Il capitolo](/01-multi-tenant/tenancy-models.mdx) mostra le regole, i punteggi e il calcolo.

- Isolamento abbastanza forte per tenant premium e regolamentati (30): Azure lega un cluster dedicato ai tenant non fidati e ai confini normativi rigidi, Kubernetes lo riserva ai "more extreme cases", e Google lo pone al massimo per isolamento e per costo.
- Costo e densità (20): valutato in base a ciò che ogni tenant premium aggiunge sopra il pool di namespace, sulla scala namespace, nodo, cluster, dove il costo aumenta a ogni gradino.
- Carico operativo (15): ogni cluster o runtime in più va aggiornato, corretto e monitorato a sé.
- Portabilità delle unità di isolamento tra AKS, GKE e RKE2 con componenti aperti e supportati (15): le linee guida mirano a spostare un workload su un altro fornitore con sforzo minimo. Il motore di admission è lo stesso in ogni opzione, quindi le sue lacune di supporto sono indicate nelle conseguenze anziché valutate.
- Dimostrabilità in locale su minikube con Calico (10): ogni guardrail è dimostrato sul test bed locale prima di qualunque spesa cloud.
- Mobilità tra livelli (10): un tenant deve poter passare da una classe all'altra su tutte e tre le piattaforme.

## Opzioni considerate

- Pool ovunque: un namespace per tenant su cluster condivisi, tenant premium su node pool dedicati dello stesso cluster
- Bridge: un namespace per tenant su cluster condivisi per il livello standard e le unità interne, un cluster dedicato per ogni tenant premium
- Bridge con cluster virtuali: un namespace per tenant per il livello standard e le unità interne, un vCluster per ogni tenant premium su un cluster host condiviso
- Silo ovunque: un cluster dedicato per ogni tenant
- Bridge con premium in sandbox: un namespace per tenant per ogni classe, Pod premium in una sandbox del pod (Kata su AKS, GKE Sandbox) sul cluster condiviso

## Decisione

Opzione scelta: "Bridge: un namespace per tenant su cluster condivisi per il livello standard e le unità interne, un cluster dedicato per ogni tenant premium", perché è l'unica opzione che dà ai tenant premium e regolamentati l'isolamento rigido di un control plane separato senza far pagare tutti i tenant per esso, mentre ogni oggetto guardrail dentro un namespace condiviso è un'API Kubernetes upstream che AKS, GKE e RKE2 documentano tutte, così che un solo insieme di base di manifest serve le tre piattaforme, con sopra un allow di uscita specifico della piattaforma dove AKS (LocalDNS) o GKE (Workload Identity) ne richiede uno. La base è stata dimostrata sul test bed locale; il suo comportamento su AKS, GKE e RKE2 è un'aspettativa tratta dalla documentazione e non è stato provato.

Con i pesi proposti i totali sono 390 per questa opzione, 355 per pool ovunque, 350 per i cluster virtuali, 325 per il premium in sandbox e 320 per silo ovunque. Spostando il peso un criterio alla volta, pool ovunque la supera se l'isolamento pesa 21 o meno con la differenza data a costo o carico operativo, o 22 o meno con la differenza data alla mobilità tra livelli (23 è un pareggio); i cluster virtuali la superano se la portabilità pesa 4 o meno con la differenza data al costo (5 è un pareggio); silo ovunque la supera se costo e carico operativo insieme pesano 11 o meno con la differenza data alla mobilità tra livelli. Gli spostamenti che combinano isolamento e portabilità raggiungono prima un pareggio: isolamento 25, costo 30 e portabilità 10 pareggiano questa opzione con i cluster virtuali a 370.

Il risultato poggia anche su un punteggio. Pool ovunque ottiene 2 per l'isolamento, benché AKS valuti un node pool per tenant "High (Compute isolated)": il punteggio segue ciò che AKS, GKE e Kubernetes dicono per i tenant che non si fidano l'uno dell'altro ("not ideal for hostile zero-trust tenancy", "should never be used as a primary security boundary", kubelet e API server ancora condivisi). Con 3 questa opzione è ancora in testa, di 5 punti (da 390 a 385); con 4 vince pool ovunque (da 415 a 390). Nessun singolo punteggio spostato di un punto cambia il vincitore.

Dentro questa opzione:

- **Livello standard**: un namespace per tenant, `tenant-<id>`, con la label `tenant.cad/id=<id>`, senza accesso del tenant all'API Kubernetes e senza workload di tenant nel namespace `default`. I nomi dei namespace sono unici in tutta la flotta, quindi un tenant può passare a un cluster dedicato con lo stesso nome.
- **Unità interne**: namespace su un cluster condiviso con RBAC a livello di namespace associato a gruppi. Quel cluster è separato dal pool dei clienti (una scelta del progetto).
- **Livello premium**: un cluster dedicato per tenant, costruito dagli stessi template e gestito come flotta (Azure Kubernetes Fleet Manager, fleet GKE, Rancher con Fleet); al suo interno, gli stessi guardrail di namespace. Aperto: se il personale di un tenant premium ottenga accesso all'API Kubernetes del proprio cluster. Nessun topic del piano della fase 1 se ne occupava il 2026-12-04; qualunque sia la risposta, il tenant non ha accesso in scrittura a NetworkPolicy, ResourceQuota o LimitRange.
- **Guardrail in ogni namespace di tenant**:
  - NetworkPolicy standard `networking.k8s.io/v1`: default-deny in ingresso e in uscita, allow dentro il namespace e verso il DNS del cluster, namespace selezionati con `kubernetes.io/metadata.name`, nessun `ipBlock` per il traffico dei pod. Le API di policy specifiche del motore (Cilium, Calico `projectcalico.org/v3`) non sono usate, perché legano la policy a un solo data plane e Calico gestito da AKS accetta solo l'API standard. I tenant non hanno accesso in scrittura a NetworkPolicy.
  - ResourceQuota su request, conteggio degli oggetti e storage, senza voci `limits.*`.
  - LimitRange con solo `defaultRequest`: nessun `default`, nessun `max` e nessun `min`, così che nessun limite sia iniettato prima che la policy di admission veda il Pod. I generatori della baseline (la policy `add-ns-quota` della libreria Kyverno, i limiti predefiniti dei container per progetto di Rancher) non devono aggiungere nemmeno limiti `default`.
  - Pod Security Admission `restricted`.
  - Una `ValidatingPolicy` Kyverno chiamata `require-limits` (`policies.kyverno.io/v1`, `Deny`) che rifiuta un Pod i cui container o init container non hanno un limite di CPU o di memoria. Corrisponde solo ai Pod; se Kyverno la estenda a Deployment e altri controller è UNVERIFIED. Kyverno 1.20 non applica più la `ClusterPolicy` legacy, quindi non è usata.
  - Una `ImageValidatingPolicy` Kyverno per ogni prodotto ([ADR 0013](/adr/0013-pipelines-and-software-supply-chain.md)): un'immagine del prodotto per digest, con la nostra firma e la provenienza; ogni altra immagine per digest dal mirror approvato. In produzione Kyverno gira con tre repliche.
- **Motore di admission**: Kyverno, una scelta e non una necessità tecnica. La ricerca dà alla ValidatingAdmissionPolicy nativa pari dignità: è stabile da Kubernetes v1.30, gira nell'API server senza un controller aggiuntivo, è il target raccomandato da Google e basterebbe per l'unica regola di questa base (inferenza). Kyverno è scelto perché la specifica di progetto lo nomina per le policy di questo topic, perché un solo motore copre tutte e tre le piattaforme senza una connessione al cloud, perché i suoi altri tipi di policy (mutating, generating, image validating) restano disponibili per i topic successivi benché nessuno sia in questa base, e perché una `ValidatingPolicy` può generare la policy nativa, il che tiene il motore integrato a un'impostazione di distanza. La prova ha esercitato l'enforcement proprio di Kyverno; il percorso nativo non è stato eseguito. Gatekeeper auto-gestito, il terzo target che Google elenca, è un motore a webhook auto-installato come Kyverno e non è supportato su AKS fuori dall'add-on Azure Policy. GKE Policy Controller è deprecato dal 2026-11-12. Azure Policy copre AKS e, tramite Azure Arc, RKE2, ma ogni cluster on-prem richiede allora una connessione Arc e una subscription Azure, le versioni RKE2 validate si fermano a v1.33, l'enforcement è fail-open e non si può dimostrare in locale senza un account cloud.
- **Flavour gestiti**: i cluster di tenant condivisi usano la modalità cluster AKS Standard (non Automatic) sul livello di prezzo AKS Standard (non Free), e GKE Standard. Su AKS Automatic e GKE Autopilot la piattaforma imposta da sé request e limit, e allora non ci si può più affidare alla regola sui limiti per rifiutare un Pod senza limiti. Per AKS Automatic questa è un'inferenza dall'ordine di admission: le Deployment Safeguards impostano request e limit mancanti in modalità `Enforce`, e la mutazione precede la validazione. Per GKE Autopilot è UNVERIFIED: Autopilot imposta limiti solo sui cluster senza burst e solo quando le request sono impostate, e l'ordine tra le sue mutazioni e i webhook validating non è documentato nella ricerca. Nessuno dei due è stato eseguito. Il livello di prezzo AKS Standard scala l'API server condiviso con il carico, mentre il livello Free ha un limite di richieste in volo e non è consigliato per la produzione.
- **Vicini rumorosi oltre CPU e memoria**: API Priority and Fairness sugli API server condivisi; node pool dove contano la contesa di rete o a livello di nodo; rate limiting per tenant al bordo, realizzato per piattaforma e basato sull'identità del tenant; nessuna condivisione di GPU tra tenant non fidati.
- **Tenant regolamentati**: un tenant il cui ente regolatore o contratto richiede un control plane dedicato riceve un cluster dedicato, qualunque livello acquisti. "Tenant regolamentato" in questo ADR indica un tenant in questa posizione, non un qualunque tenant di un settore regolamentato. Il trigger è un requisito scritto: una clausola del contratto, o una norma dell'ente regolatore che si applica a quel tenant; i soli dati regolamentati non lo attivano. La ricerca non contiene un test per stabilire quando un ente regolatore richiede un control plane dedicato. Aperto: chi valuta il requisito per un nuovo tenant e decide su un caso dubbio.

### Conseguenze

- Positivo, perché i tenant premium e regolamentati ottengono un API server separato, che isola sicurezza, rete e consumo di risorse.
- Positivo, perché il livello standard mantiene la densità dei namespace, e il costo della dedicazione ricade sul livello che lo paga.
- Positivo, perché i guardrail di namespace sono oggetti upstream, scritti una volta come base per AKS, GKE e RKE2, e l'esecuzione di `task ref:isolation` registrata il 2026-12-04 in `reference/isolation/RESULTS.md` ha superato ogni verifica sul test bed locale (minikube con Calico, una replica dell'admission controller; un'esecuzione su un cluster riusato da esecuzioni precedenti dello stesso giorno, e una successiva da un cluster inesistente).
- Positivo, perché un cluster dedicato dà l'allocazione dei costi più semplice per i tenant premium, e su GKE i log possono essere instradati per namespace di tenant e, sui cluster Standard, i costi possono essere suddivisi per namespace.
- Neutro, perché la fatturazione per tenant dentro il pool condiviso è supportata dalla ricerca solo su GKE Standard: su AKS mostra dashboard filtrate per namespace e nessuna fatturazione per namespace, l'allocazione dei costi GKE non è supportata su Autopilot, e per RKE2 non contiene risultati.
- Negativo, perché ogni tenant premium aggiunge un cluster da aggiornare e correggere; gli strumenti di flotta riducono il lavoro ma differiscono per piattaforma.
- Negativo, perché spostare un tenant dal livello standard a quello premium è una migrazione tra cluster, non una modifica di label. Il suo downtime non è misurato: il piano della fase 1 misura un cambio di livello solo per il database del tenant.
- Negativo, perché ogni cliente della piattaforma proviene da un settore regolamentato: se i requisiti scritti di un control plane dedicato si rivelassero la norma, il pool standard si svuoterebbe e questa opzione diventerebbe in pratica silo ovunque, che la matrice rifiuta per costo. La ricerca non fornisce una cifra per quella quota.
- Negativo, perché Kyverno è software auto-installato: AKS lo esclude da SLA e supporto, Microsoft trova più facile il reporting di conformità centralizzato di Azure Policy, la guida di migrazione di Policy Controller di Google non lo nomina e non è nell'elenco dei partner Autopilot, i cluster GKE privati richiedono una regola firewall aggiuntiva per il suo webhook, il suo webhook va monitorato perché un webhook non sano può bloccare le richieste API, e il suo comportamento su GKE Autopilot e accanto all'add-on Azure Policy è UNVERIFIED. La maggior parte di questi costi viene con un motore a webhook e non si applicherebbe a una ValidatingAdmissionPolicy nativa (inferenza).
- Negativo, perché il LimitRange non dà limiti predefiniti: ogni team deve dichiarare i limiti nei propri manifest, e un Pod senza limiti è rifiutato, non riempito silenziosamente con un default. Per un Deployment o altro controller il risultato non è stato provato: quello atteso è che l'oggetto sia accettato e i suoi Pod rifiutati dopo, cosa che l'apply non segnala (inferenza).
- Negativo, perché AKS Automatic e GKE Autopilot, che Microsoft e Google promuovono, sono una deroga per i cluster di tenant condivisi.
- Negativo, perché la prova locale gira solo su minikube con Calico. I guardrail non sono stati provati su AKS, su GKE né su RKE2 con Canal; Cilium su AKS e GKE Dataplane V2 trattano `ipBlock` in modo diverso, e con egress default-deny AKS con LocalDNS e GKE con Workload Identity richiedono ciascuno un allow in più in un overlay per piattaforma (l'indirizzo LocalDNS, il metadata server), quindi i manifest non sono identici sulle tre.
- Negativo, perché la prova ha lacune proprie: nessuna verifica mostra che l'allow del DNS in uscita serva, e l'affermazione che un `default` del LimitRange nasconderebbe la regola sui limiti è un'inferenza che nessuna esecuzione ha provato.
- Negativo, perché l'API NetworkPolicy non può registrare le connessioni negate; l'audit delle decisioni di rete è un'aggiunta per piattaforma (su GKE solo con Dataplane V2).
- Neutro, perché la guida enterprise di Google raccomanda di avviare i cluster GKE condivisi con GKE Sandbox; questa decisione tiene la sandbox per workload e come deroga, fuori dalla base portabile (una scelta del progetto).

### Conferma

- `task ref:isolation`, eseguito sulla macchina `cad`, supera ogni verifica di `reference/isolation/check.sh`, in ordine, dopo il suo preflight e due attese limitate (Kyverno in enforcement, NetworkPolicy applicate):
  - A0: prima delle network policy, ogni tenant raggiunge il Service dell'altro tenant per nome e per ClusterIP;
  - A0c: prima di esse, ogni tenant raggiunge anche un Service in un namespace di fixture che non riceve mai una NetworkPolicy;
  - A1 e A1b: dopo di esse, ogni tenant raggiunge il proprio Service per nome e per ClusterIP;
  - A2 e A2b: `tenant-a` verso `tenant-b` e `tenant-b` verso `tenant-a` falliscono con curl exit 28 esattamente, per ClusterIP e per nome;
  - A2c: ogni tenant verso il Service nel namespace di fixture fallisce con curl exit 28 esattamente, per ClusterIP e per nome, mentre un client di quel namespace lo raggiunge: il solo deny in uscita ferma la richiesta;
  - A3a: il LimitRange memorizzato esiste, porta il `defaultRequest` atteso e non porta `default`, `max` né `min`;
  - A3: un Pod senza limiti è rifiutato con `require-limits:` nel messaggio;
  - A3b: lo stesso Pod con i limiti è ammesso;
  - A4: lo stesso Pod con la request e il limite di CPU portati a 600m, sopra la quota di 500m sulle request, è rifiutato con `exceeded quota` e `requests.cpu`;
  - A5: con `tenant-b` alla sua quota di CPU (un altro Pod rifiutato con `exceeded quota` e `requests.cpu`), lo stesso Pod è ammesso in `tenant-a`;
  - A6a e A6b: la spec del Pod privilegiato è accettata dall'API in un namespace di fixture senza restrizioni Pod Security, e il suo gemello conforme è ammesso in `tenant-a`;
  - A6: il Pod privilegiato è rifiutato in `tenant-a` da Pod Security.
- Il risultato è registrato in `reference/isolation/RESULTS.md`, con le versioni, i tentativi che ogni attesa ha richiesto e i messaggi di rifiuto osservati.
- Revisione di ogni nuovo namespace di tenant, condiviso o dedicato: porta le label, i quattro oggetti guardrail, un LimitRange senza `default` né `max`, e la label Pod Security.

## Pro e contro delle opzioni

### Pool ovunque

- Positivo, perché i namespace hanno un costo di risorse trascurabile e un tenant premium aggiunge solo un node pool, non un control plane.
- Positivo, perché spostare un tenant su un node pool dedicato è una modifica di toleration e selector nello stesso cluster.
- Positivo, perché AKS valuta un node pool per tenant "High (Compute isolated)", un gradino sotto "Highest" per un cluster per tenant.
- Negativo, perché la stessa pagina AKS definisce i node pool "not complete tenant isolation" e "not ideal for hostile zero-trust tenancy", la guida ai costi di AKS li classifica come "Soft multitenancy", e GKE dice che la separazione dei workload "should never be used as a primary security boundary": API server, CRD, webhook e kubelet restano condivisi, il che non basta per i clienti premium che non si fidano l'uno dell'altro e per i tenant regolamentati. Il solo isolamento per namespace è valutato "Low to Medium".
- Negativo, perché una modifica al cluster condiviso riguarda l'intera base clienti.

### Bridge: un namespace per tenant su cluster condivisi per il livello standard e le unità interne, un cluster dedicato per ogni tenant premium

- Positivo, perché colloca ogni classe all'isolamento che il suo contratto e i suoi dati richiedono, come intende il modello bridge.
- Positivo, perché entrambe le unità esistono su AKS, GKE e RKE2 con soli oggetti upstream.
- Negativo, perché ogni tenant premium aggiunge nodi e un control plane, i cluster premium si aggiornano in modo indipendente, e spostare un tenant tra livelli è una migrazione.

### Bridge con cluster virtuali: un namespace per tenant per il livello standard e le unità interne, un vCluster per ogni tenant premium su un cluster host condiviso

- Positivo, perché un control plane virtuale elimina i vicini rumorosi del control plane e i conflitti tra CRD e webhook al costo di un Pod per tenant premium, e vCluster OSS non richiede licenza.
- Negativo, perché su nodi condivisi un cluster virtuale non è un confine di sicurezza per tenant non fidati, e un node pool dedicato delimita il posizionamento, non l'isolamento; la variante private-node completamente isolata richiede una licenza.
- Negativo, perché nessuna documentazione di prodotto Microsoft o Google lo copre, e su Rancher il prodotto integrato (SUSE Virtual Clusters) fa parte di Rancher Prime.

### Silo ovunque

- Positivo, perché ogni tenant ottiene l'isolamento più forte e l'allocazione dei costi più semplice.
- Negativo, perché il costo cresce con il numero di tenant ("100 tenants probably require 100 times that cost") e la flotta prolifera.
- Negativo, perché le unità interne e i piccoli tenant standard pagano per un isolamento di cui non hanno bisogno.

### Bridge con premium in sandbox: un namespace per tenant per ogni classe, Pod premium in una sandbox del pod (Kata su AKS, GKE Sandbox) sul cluster condiviso

- Positivo, perché Microsoft indica la sandbox del pod come alternativa a cluster o node pool dedicati per un livello premium e la colloca per PCI DSS, ISO 27001 e HIPAA, e la guida enterprise di Google raccomanda di avviare i cluster GKE condivisi con GKE Sandbox.
- Positivo, perché i tenant premium condividono i nodi con sandbox, senza node pool né control plane per tenant.
- Negativo, perché API server, CRD e webhook restano condivisi, e i Pod in sandbox perdono seccomp, AppArmor e l'osservabilità del kernel host (GKE), e non sono valutati da Defender for Containers (Kata su AKS).
- Negativo, perché i runtime e i loro limiti differiscono per piattaforma, e nella ricerca non è stato trovato alcun runtime di sandbox per RKE2, quindi su RKE2 un tenant premium non può usare affatto questa unità.

## Ulteriori informazioni

- Capitolo: [Modelli di tenancy e isolamento del calcolo](/01-multi-tenant/tenancy-models.mdx).
- Prova eseguibile: `reference/isolation/`, task `ref:isolation`.
- Correlati: l'[ADR 0001](/adr/0001-docs-as-code-with-docusaurus.md) per il contratto dei documenti; l'[ADR 0003](/adr/0003-agnostic-or-native-per-capability.md) per la regola che sceglie un componente aperto o un servizio nativo per ogni capability; l'[ADR 0005](/adr/0005-tenant-data-isolation-model.md) per l'isolamento dei dati dei tenant; l'ADR di `01-multi-tenant/control-plane` (creazione dei namespace tramite GitOps, cambi di livello) è scritto nella stessa fase.
- Rivedere la decisione quando:
  - l'ente regolatore o il contratto di un tenant di livello standard richiede un control plane dedicato (cluster dedicato per quel tenant);
  - i cluster dedicati per i clienti di livello standard smettono di essere l'eccezione (il punteggio di costo dell'opzione scelta presume un livello standard in pool; la soglia non è fissata);
  - un node pool dedicato è accettato come isolamento per clienti premium che non si fidano l'uno dell'altro (pool ovunque vince allora la matrice);
  - serve solo la regola sui limiti e non si vuole un controller in più (ValidatingAdmissionPolicy nativa scritta direttamente, non provata);
  - un ente regolatore accetta un control plane condiviso ma chiede l'isolamento del kernel (sandbox del pod su AKS o GKE; non su RKE2 finché un runtime non vi sia ricercato e dimostrato);
  - i tenant eseguono codice non fidato (aggiungere una sandbox del pod su AKS o GKE, oppure un cluster dedicato; su RKE2 un cluster dedicato, perché l'isolamento dei nodi e i cluster virtuali su nodi condivisi non sono un confine di sicurezza per codice non fidato);
  - le unità interne su Rancher hanno bisogno di namespace in self-service o di una quota condivisa tra i loro namespace (Capsule Tenants con Rancher Projects);
  - un tenant fidato ha bisogno di CRD o webhook propri senza un cluster intero (vCluster OSS su nodi condivisi, mai per tenant non fidati);
  - l'hardware on-prem non può ospitare un cluster per ogni tenant premium (private node di vCluster o node pool dedicati, una decisione commerciale);
  - un contratto non vuole host fisici condivisi (Azure Dedicated Host, che condivide comunque infrastruttura di rete e storage, oppure nodi sole-tenant di GKE);
  - il reporting centrale di conformità tramite Azure Policy è imposto su AKS, e forse tramite Arc su RKE2, oppure Kyverno non può girare su GKE Autopilot (ValidatingAdmissionPolicy nativa generata dalla stessa policy);
  - si sceglie AKS Automatic o GKE Autopilot per un cluster di tenant condiviso (ci si aspetta che il defaulting della piattaforma sostituisca il rifiuto sui limiti, un'inferenza su AKS Automatic e UNVERIFIED su GKE Autopilot; le quote sono dimensionate sui default della piattaforma).
