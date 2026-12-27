---
doc_type: adr
title: Identità e routing dei tenant, con un solo issuer e un claim del tenant, un host per tenant, il claim verificato al gateway e in ogni servizio, e Traefik Proxy con un validatore scritto dal team all'edge
status: proposed
date: 2026-12-05
deciders: Massimiliano La Puma
source_sha256: f323b7c6fc427bb79ea4d1079dfee6b628e504c12bc70464bcb8c1a555c1f25f
---

# ADR 0007: Identità e routing dei tenant, con un solo issuer e un claim del tenant, un host per tenant, il claim verificato al gateway e in ogni servizio, e Traefik Proxy con un validatore scritto dal team all'edge

## Contesto e problema

Ogni richiesta alla piattaforma deve stabilire chi chiama, per quale tenant e se quel chiamante può raggiungere quel tenant, su AKS, GKE e RKE2 allo stesso modo, per un livello standard condiviso, per tenant premium su cluster dedicati e per unità interne ([ADR 0004](/adr/0004-tenancy-model-and-compute-isolation.md)). Il comportamento da garantire è fissato: un token del tenant `acme` sull'host di `acme` viene servito, lo stesso token sull'host di un altro tenant è rifiutato con `403`, una richiesta senza token riceve `401` e un token che non nomina alcun tenant riceve `403`; quale livello dia ciascuna risposta non è fissato. Restano aperte quattro domande: quale identity provider emette il token e come vi si scrive il tenant; come una richiesta viene legata a un tenant prima che il token sia letto; dove si applica il confine del tenant; e quale implementazione di Gateway API gira all'edge, un pareggio tra Traefik (420) ed Envoy Gateway (405) che [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md) lascia a questo argomento, insieme al rate limiting per tenant che l'ADR 0004 gli lascia.

## Fattori decisionali

Il gateway e l'identity provider sono valutati sui cinque criteri e pesi dell'ADR 0003, invariati (guadagno operativo 25, costo di uscita 30, disponibilità on-prem 15, uno standard aperto equivalente 15, rischio di licenza e supporto 15), con i suoi gate e la sua regola di spareggio. Il design dell'ADR 0003, con questi pesi, è stato approvato dall'utente il 2026-11-20; l'ADR 0003, come l'ADR 0004 e l'ADR 0005, è ancora proposed. [Il capitolo](/01-multi-tenant/identity-routing.mdx) mostra ogni punteggio con la sua fonte.

- I quattro risultati attesi sopra, con i loro codici di stato, e un controllo positivo per ogni rifiuto.
- Un chiamante che raggiunge un servizio senza passare dall'edge deve comunque essere rifiutato: Microsoft chiede alle web API di [validare i token che ricevono](https://learn.microsoft.com/entra/identity-platform/access-tokens#validate-tokens) e di trattare nomi di host, percorsi e header come [suggerimenti di routing non attendibili](https://learn.microsoft.com/azure/architecture/guide/multitenant/service/api-management#api-management-features-that-support-multitenancy); Google osserva che gli utenti che raggiungono direttamente un backend [aggirano il proxy che lo precede](https://docs.cloud.google.com/iap/docs/concepts-overview).
- Rate limiting per tenant all'edge (ADR 0004).
- Costo di uscita: un solo contratto del token e un solo insieme di oggetti di route su ogni target, con ciò che è specifico dell'implementazione tenuto in oggetti separati.
- Disponibilità on-prem: RKE2 include Traefik e [SUSE lo supporta](https://www.suse.com/c/kubecon-eu-2026-rke2-nginx-traefik-support) come ingress controller dalla v1.36.
- Tutto dimostrabile sul test bed locale, con Keycloak nel cluster e senza account cloud.
- Ciò che verifica il token all'edge sta sul percorso di ogni richiesta di ogni tenant: conta chi lo scrive, chi lo gestisce e chi lo sostiene.

## Opzioni considerate

Dove si applica il confine del tenant:

- Gateway e servizio: entrambi validano il token e confrontano il claim del tenant
- Solo servizio: il gateway instrada e limita per host
- Solo gateway: i servizi si fidano di un header impostato dal gateway

Implementazione di Gateway API:

- Envoy Gateway (open source)
- Traefik Proxy (open source) con ForwardAuth verso un validatore
- Traefik Hub (commerciale)
- Istio, installato in proprio, come gateway
- kgateway
- NGINX Gateway Fabric
- Cilium Gateway API
- Il gateway del provider stesso sul cloud e uno aperto on-prem (Application Gateway for Containers o l'implementazione application routing di AKS; il controller GKE Gateway, con o senza Service Extensions)
- Istio nella forma gestita dal provider sul cloud (l'add-on Istio di AKS, Cloud Service Mesh) e Istio installato in proprio on-prem
- Un livello di API management davanti (Azure API Management, Apigee)

Identity provider e suo assetto:

- Keycloak su ogni target, un solo realm per tutti i tenant clienti, un claim `tenant` piatto, un'organization per tenant
- Keycloak con il claim `organization` come claim del tenant
- Keycloak con un realm, o un Keycloak, per tenant
- Autorizzazione basata sull'applicazione: nessun claim del tenant nel token, l'applicazione tiene i registri di chi può raggiungere quale tenant
- Il servizio di identità dei clienti del provider sul cloud (Microsoft Entra External ID; Identity Platform con un tenant per cliente, o con un solo pool e un claim personalizzato) e Keycloak on-prem
- Le directory Entra dei clienti stessi come issuer (applicazione multi-tenant, `tid`)
- Un tenant Entra per cliente

Risoluzione del tenant e routing globale:

- Un sottodominio per tenant, con un record DNS per host del tenant che punta al cluster del tenant
- Sottodomini wildcard basati sullo stamp: il nome del cluster nell'host, un record wildcard e un certificato per cluster
- Un prefisso di percorso per tenant
- Un header di richiesta, una query string o una chiave API
- Solo il claim, su un solo host
- Il livello globale del provider (Azure Front Door, un load balancer Google multi-cluster o tra progetti), un gateway regionale del provider (Application Gateway v2), o k8gb on-prem davanti ai cluster

Passaggio dell'identità del chiamante al servizio successivo:

- Inoltrare il token del chiamante, con una sola audience per la piattaforma
- Un nuovo token a ogni salto tramite token exchange, con una audience per servizio
- L'identità propria del servizio chiamante

## Decisione

Opzione scelta: "Keycloak su ogni target che emette un claim `tenant` piatto da un solo realm, un sottodominio per tenant, il claim del tenant verificato al gateway e in ogni servizio, e Traefik Proxy all'edge con un validatore ForwardAuth scritto dal team; Envoy Gateway è l'alternativa documentata", perché un solo contratto del token che nessun provider possiede nomina allora il tenant su ogni target, ogni servizio lo verifica qualunque cosa lo preceda, e il gateway che lo verifica per primo è quello che RKE2 include e SUSE supporta. Per la regola dell'ADR 0003 il gateway sarebbe Envoy Gateway: Traefik Proxy con il validatore è la scelta del decisore contro il punteggio.

**Come è stata presa la decisione.**

- **Il punto di applicazione e il gateway** sono stati scelti dal decisore il 2026-11-21, tra tre forme che il design ha messo a confronto: gateway e servizio con Envoy Gateway, gateway e servizio con Traefik e un validatore, solo servizio con Traefik. Il decisore ha scelto la seconda e ha tenuto Envoy Gateway come alternativa. In quel giorno il punteggio mostrava un pareggio tra i due gateway e nessuna fonte richiedeva la verifica al gateway.
- **La scelta è stata riproposta al decisore il 2026-12-05, contro il punteggio.** Una ricerca fatta quel giorno ha trovato come si aggancia la policy di rate limit di Envoy Gateway, e il punteggio ha allora dato Envoy Gateway (sotto). Al decisore sono stati mostrati i due confronti, 315 contro 285 sulle sole evidenze e 375 contro 360 su tutti i criteri, e il decisore ha mantenuto Traefik Proxy con il validatore scritto dal team. Il decisore ha poi chiesto che cosa aggiungerebbe Envoy Gateway e quale dei due sia più sicuro all'edge, ha ricevuto il confronto esposto sotto e ha confermato: Traefik per ora, Envoy Gateway come alternativa. Il decisore non ha dato una ragione; le ragioni agli atti sono quelle del design e sono esposte sotto con il loro tipo.
- **I punti restanti** sono stati proposti dal design e accettati dal decisore in blocco il 2026-12-05, non uno per uno: un validatore scritto dal team, non un plugin e non Traefik Hub; la lettura della regola di spareggio dell'ADR 0003 usata qui sotto; Keycloak su ogni target; il claim `tenant`, una sola audience e un solo tenant per account utente; il realm condiviso per i tenant premium; i limiti di rate contati per istanza del gateway; un record DNS per host del tenant; la regola di egress verso Keycloak; l'ambito della dimostrazione. Il decisore può ribaltare ciascuno di essi prima di accettare questo ADR.
- **I punti lasciati aperti sono stati risolti il 2026-12-07.** Con le parole del decisore, la directory del personale del gruppo è di solito Entra ID e altri provider sono possibili. Il decisore detiene la responsabilità del validatore nella prova e ha chiesto di fissare ora il ruolo: è "validator owner", con i compiti che il design aveva proposto. Il rate limit basato sull'header del tenant che il validatore imposta, dopo il validatore, è stato accettato in blocco con le altre raccomandazioni di quel giorno, non una per una. La scala prevista è stata accettata come scritta, non confermata una per una: centinaia di tenant per ambiente, un ordine di grandezza e non una cifra misurata; un tetto provvisorio di 50 tenant standard per stamp finché un test di carico non lo fissa; al massimo 20 tenant con un proprio identity provider per ambiente. Nulla di questa scala è provato sul test bed. Chi decide può ribaltare ciascuno di questi punti prima di accettare questo ADR.

**Per il punteggio il gateway sarebbe Envoy Gateway.** Rivalutati per un gateway che valida anche il token, autorizza sul claim e limita il rate, i totali sono Envoy Gateway 375, Istio 375, Traefik Proxy con un validatore 360, kgateway 360, e il gateway del provider stesso sul cloud con uno aperto on-prem 345 (Traefik on-prem) o 330 (Envoy Gateway on-prem). Envoy Gateway è davanti a Traefik sul costo di uscita, 4 contro 3, e quel punteggio poggia su fonti: la sua `SecurityPolicy` [punta a un Gateway o a una route dall'esterno](https://gateway.envoyproxy.io/docs/concepts/gateway_api_extensions/security-policy/), la sua policy di rate limit [nomina il proprio bersaglio allo stesso modo](https://gateway.envoyproxy.io/docs/concepts/gateway_api_extensions/backend-traffic-policy/), e le route nei suoi [esempi di rate limit](https://gateway.envoyproxy.io/docs/tasks/traffic/local-rate-limit/) non nominano alcuna policy, mentre un middleware di Traefik è nominato da un filtro [scritto dentro ogni regola di HTTPRoute](https://doc.traefik.io/traefik/v3.7/reference/routing-configuration/kubernetes/gateway-api/). È dietro Traefik sulla disponibilità on-prem, 4 contro 5, e quel punteggio di Envoy Gateway è non verificato: nessuna fonte lo mostra in esecuzione su RKE2, la cui documentazione dice ["to leverage Gateway API you must use Traefik"](https://docs.rke2.io/networking/networking_services). Il confronto sulle sole evidenze dell'ADR 0003 scarta un criterio su cui uno dei due punteggi sia non verificato, quindi si fa sugli altri quattro: guadagno operativo 25 x 3, costo di uscita 30 x 4, standard aperto 15 x 5 e licenza e supporto 15 x 3 danno a Envoy Gateway 75 + 120 + 75 + 45 = 315; con costo di uscita 30 x 3, Traefik ha 75 + 90 + 75 + 45 = 285. **Envoy Gateway è avanti di 30 punti, fuori dalla fascia di pareggio di 15.** Su tutti e cinque i criteri ha 375 contro 360, con il punteggio on-prem ancora non verificato.

Che cosa il punteggio dice e che cosa non dice:

- Per la regola dell'ADR 0003 il gateway sarebbe Envoy Gateway. È avanti a Traefik sul confronto sulle sole evidenze ai pesi approvati e a ciascuno degli altri quattro insiemi di pesi dell'ADR 0003 (di 20-40 punti), e senza tenant on-prem è avanti anche ai gateway dei provider (375 contro 350). Istio ha lo stesso totale di Envoy Gateway, ma due dei suoi punteggi sono non verificati e non può guidare su di essi. Il suo punteggio di licenza e supporto è 3 e non il 4 di un progetto Graduated con una sola limitazione, perché ne sono contate due: il suo rate limit passa da una API che ["exposes internal implementation details that may change at any time"](https://istio.io/latest/docs/tasks/policy-enforcement/rate-limit/), e nella ricerca non c'è alcuna fonte di supporto di un fornitore per un Istio installato in proprio. Letto come 4, Istio totalizza 75 + 120 + 60 + 75 + 60 = 390 ed è 15 punti avanti a Envoy Gateway sui criteri che contano tra i due (210 contro 195), che è ancora un pareggio; lo spareggio sul costo di uscita conta solo un punteggio sostenuto da una fonte o da un'inferenza, e quello di Envoy Gateway è l'unico.
- La lettura della regola dell'ADR 0003 è quella che il decisore ha accettato il 2026-12-05: vantaggi e pareggi si giudicano sul confronto sulle sole evidenze, e uno spareggio conta solo tra punteggi sostenuti da una fonte o da un'inferenza. La lettura più rigida, in cui un capofila nominale che non è avanti sulle evidenze viene rimosso, dà lo stesso risultato.
- **Resta una lacuna, e fa girare il risultato in una sola direzione.** UNVERIFIED: se Envoy Gateway gira su RKE2 accanto al Traefik incluso o al suo posto. Se sì, senza una build supportata, mantiene 375 contro 360, un pareggio che vince sul costo di uscita. Se una fonte mostra che non può, il suo punteggio on-prem è 1, i totali sono 330 contro 360 e il punteggio dà Traefik.
- Un candidato è valutato nella configurazione in cui la ricerca documenta la validazione del token all'edge, e un candidato con tre o più punteggi su cinque privi di riscontro non è idoneo. Applicato a tutti, ciò esclude Traefik Hub, NGINX Gateway Fabric con NGINX Plus e Istio gestito, la cui metà Google non è documentata come implementazione di Gateway API all'edge; la [pagina Gateway API](https://docs.cilium.io/en/stable/network/servicemesh/gateway-api/gateway-api/) di Cilium non documenta alcuna validazione del token, quindi non c'è nulla da valutare.
- Su ciò che l'edge deve fare, nessuna fonte esclude un candidato. Envoy Gateway documenta [`401` per un token mancante](https://gateway.envoyproxy.io/docs/tasks/security/jwt-authentication/) e [`403` per un claim che non corrisponde](https://gateway.envoyproxy.io/docs/tasks/security/jwt-claim-authorization/) come comportamento del prodotto. Traefik Proxy non ha validazione JWT fuori dalla sua [edizione commerciale](https://doc.traefik.io/traefik/v3.7/reference/routing-configuration/http/middlewares/jwt/) e soddisfa gli stessi requisiti tramite [ForwardAuth](https://doc.traefik.io/traefik/reference/routing-configuration/http/middlewares/forwardauth/) verso un validatore, le cui risposte restituisce così come sono. Istio risponde [`403`, non `401`](https://istio.io/latest/docs/tasks/security/authorization/authz-jwt/) a una richiesta senza token con una policy allow; UNVERIFIED: se può essere configurato diversamente. Nessuno dei gateway dei due provider autorizza su un claim e su GKE una Service Extension sarebbe codice del team, come lo è un validatore. Il rate limiting, la gestione degli header e l'aggancio delle policy di kgateway non sono stati ricercati.

**Perché Traefik, contro il punteggio.** Le ragioni agli atti non sono nel punteggio. Due sono operative: RKE2 include Traefik e [SUSE lo supporta](https://www.suse.com/c/kubecon-eu-2026-rke2-nginx-traefik-support) come ingress controller, quindi on-prem non si installa nulla accanto al gateway proprio della distribuzione se non il validatore; Envoy Gateway sarebbe installato accanto o al suo posto. La durata del supporto non distingue i due: una minor di [Envoy Gateway](https://gateway.envoyproxy.io/news/releases/) e una minor di [Traefik](https://doc.traefik.io/traefik/deprecation/releases/) sono supportate ciascuna per 6 mesi, quindi su AKS e GKE, dove nessuna distribuzione impacchetta né l'uno né l'altro, su questo punto sono pari. Due riguardano le evidenze. Nessuna fonte mostra Envoy Gateway in esecuzione su RKE2, quindi il suo punteggio on-prem è non verificato. E il design sosteneva che nella ricerca non c'è alcun percorso di supporto per Envoy Gateway, e che quindi per il gate dell'ADR 0003 non potrebbe servire tenant regolamentati in produzione finché non se ne trova uno. Questa seconda ragione è più ristretta di come il design l'ha scritta: la ricerca nomina in effetti un fornitore, Tetrate, il cui Tetrate Enterprise Gateway il [sito del progetto stesso](https://gateway.envoyproxy.io/) elenca come "a 100% upstream distribution of Envoy Gateway"; ciò che manca è un contratto confermato (la versione impacchettata, i target, i termini). Il percorso di supporto di Traefik su AKS e GKE poggia su evidenze dello stesso tipo, la pagina del suo stesso maintainer. La ragione quindi distingue i due gateway solo su RKE2, dove il supporto di SUSE per Traefik è nelle fonti; su AKS e GKE portano entrambi la stessa avvertenza. Il decisore ha mantenuto Traefik il 2026-12-05 con la formulazione del design di questa ragione, e la lettura più ristretta gli è mostrata prima che accetti questo ADR. Ciò a cui la scelta rinuncia è agli atti allo stesso modo: una verifica del token fatta dal prodotto, senza codice scritto dal team sul percorso di una richiesta; policy che si agganciano dall'esterno della route e a un intero Gateway; e il costo di uscita più basso.

**Quanto costa la scelta.** La metà della verifica che spetta al gateway è codice che il team scrive e gestisce sul percorso di ogni richiesta. Traefik fa una sola chiamata a esso per richiesta. Nel codice del suo ramo master risponde [`500` quando non raggiunge il validatore, dopo un solo tentativo](https://raw.githubusercontent.com/traefik/traefik/master/pkg/middlewares/auth/forward.go), che la prova ha osservato alla v3.7.19 con il validatore assente, e nel codice della v3.7 l'attesa è [di 30 secondi fissi](https://raw.githubusercontent.com/traefik/traefik/v3.7/pkg/middlewares/auth/forward.go). Nella v3.7 un middleware si aggancia [solo a una route](https://raw.githubusercontent.com/traefik/traefik/v3.7/docs/content/reference/routing-configuration/kubernetes/gateway-api.md), quindi una route creata senza il filtro del validatore è aperta all'edge e una admission policy deve rifiutarla. Nessun prodotto sta dietro la verifica del token, e la dimostrazione mostra un validatore di esempio, non quello della piattaforma.

**L'applicazione al gateway è una scelta del decisore, non un requisito delle fonti.** Le fonti indicano la verifica nel servizio. Nessuna la richiede al gateway e nessuna mette in graduatoria le due forme. Tre inferenze parlano a favore della verifica anche al gateway: un servizio con un errore resta dietro una verifica di cui è titolare il team di piattaforma; le richieste senza un token valido non raggiungono i Pod di un tenant; e i quattro risultati attesi sono dati in un solo punto, qualunque sia lo stack dietro di esso.

**Il gate dell'ADR 0003, secondo la sua formulazione.** Traefik lo supera: il suo file di licenza è [MIT](https://raw.githubusercontent.com/traefik/traefik/master/LICENSE.md), la sua [minor 3.7 è in supporto attivo](https://doc.traefik.io/traefik/deprecation/releases/), e su RKE2 SUSE impacchetta e supporta una build corrente. Su AKS e GKE il suo percorso di supporto è il suo maintainer, che vende [supporto commerciale per il proxy open source](https://traefik.io/solutions/oss-support): una dichiarazione di un fornitore su se stesso, senza prezzo né tempo di risposta, quindi lì lo supera con un'avvertenza. Envoy Gateway lo supera con un'avvertenza su ogni target: la sua licenza ([Apache-2.0](https://github.com/envoyproxy/gateway), dall'elenco del repository) e le sue release sono nella ricerca, e il suo percorso di supporto è un elenco sul [sito del progetto stesso](https://gateway.envoyproxy.io/), che nomina Tetrate Enterprise Gateway, "a 100% upstream distribution of Envoy Gateway", e altri fornitori di supporto enterprise. Gli elenchi sono autodichiarati e non indicano versione, target, prezzo né termini, e nessuna fonte dice che la CNCF ospiti Envoy Gateway stesso. Il criterio è lo stesso per entrambi: supera senza avvertenza solo una fonte che dice chi impacchetta e supporta una build corrente, il che tra i gateway è il caso di Traefik su RKE2; un superamento che poggia sulla pagina o sull'elenco di un fornitore stesso ha l'avvertenza, e il contratto è confermato prima che tenant regolamentati vadano in produzione. Keycloak lo supera per la licenza ([Apache-2.0](https://github.com/keycloak/keycloak)), le release e la fondazione che lo ospita ([CNCF Incubating](https://www.cncf.io/projects/keycloak/)); una fonte di supporto di un fornitore su AKS, GKE e RKE2 è UNVERIFIED, perché la [build Red Hat](https://access.redhat.com/articles/7033107) copre una minor più vecchia su OpenShift, RHEL e Windows Server. Nella ricerca non c'è alcuna licenza per Redis, ExternalDNS, MetalLB e k8gb, né per il runtime e l'immagine base del validatore; nessuno dei primi quattro è nella base e ciascuno è verificato prima di essere usato.

**L'identity provider è deciso dal punteggio, con i tenant on-prem.** È una capability che l'ADR 0003 non aveva valutato: Keycloak su ogni target 335, la divisione con i servizi nativi sul cloud 275, i soli servizi nativi 305 e non distribuibili con tenant on-prem. Keycloak è l'unico identity provider aperto che è stato ricercato, quindi il verdetto è un identity provider aperto al posto dei servizi nativi, non Keycloak rispetto ad altri aperti.

Le altre scelte (modello di identità, risoluzione del tenant, routing globale, identità passata a valle) non sono capability dell'ADR 0003. Sono proposte del design, con le ragioni date in "Pro e contro delle opzioni".

All'interno di questa opzione:

- **Applicazione.** Ogni servizio valida firma, issuer, audience e scadenza, richiede `tenant`, lo confronta con il proprio tenant e decide da solo ruoli e permessi. Un servizio non autorizza mai su un header. All'edge il validatore fa le stesse verifiche e confronta `tenant` con il tenant dell'host della richiesta.
- **Il validatore.** Un solo servizio per tutti i tenant, scritto e gestito dal team di piattaforma accanto a Traefik. Traefik gli passa l'host della richiesta in `X-Forwarded-Host`, costruito [dalla richiesta stessa e non da un header inviato dal client](https://raw.githubusercontent.com/traefik/traefik/v3.7/pkg/middlewares/auth/forward.go). Due impostazioni lo proteggono, e la prova ha mostrato che alla v3.7.19 ne basta una delle due e che con entrambe rotte un host falsificato passa il validatore: `trustForwardHeader` non impostato a true sul middleware, e un entry point che non si fida degli header inoltrati dai client (nessun `forwardedHeaders.insecure`). Si mantengono entrambe; gli indirizzi attendibili sull'entry point (`forwardedHeaders.trustedIPs`) non sono stati provati. L'host inoltrato porta la porta, che il validatore rimuove. Risponde `401`, `403` oppure `200` con l'header `X-Tenant-Id`, che Traefik [mette al posto di qualunque cosa il client abbia inviato](https://raw.githubusercontent.com/traefik/traefik/v3.7/pkg/middlewares/auth/forward.go). Prende il tenant da un host di esattamente un'etichetta sotto il dominio base, perché un hostname wildcard [corrisponde a più etichette](https://gateway-api.sigs.k8s.io/docs/concepts/hostnames/). Gira con più di una replica: quando è fermo, l'edge risponde `500` a ogni tenant. Il suo responsabile è il ruolo "validator owner", che detiene il suo repository, le sue release e le sue patch, il suo obiettivo di disponibilità (proposta: quello del gateway stesso) e il suo budget di latenza; nella prova lo detiene il decisore.
- **Contratto del token.** `iss` è l'issuer del realm; `aud` è l'audience API della piattaforma; `tenant` è una stringa di primo livello, a valore singolo, uguale all'id del tenant. Un token mancante o non valido è `401`; un `tenant` mancante o diverso è `403`. Per gli utenti locali il claim viene da un attributo utente in lettura e scrittura solo tramite le interfacce di gestione; per i client macchina di un tenant, da un claim fisso su un client che la piattaforma crea. Non deve mai essere copiato dall'identity provider di un cliente; UNVERIFIED: come Keycloak lo imposta per un utente che accede tramite uno di essi.
- **Modello di identità.** Un Keycloak per ambiente e un realm per tutti i tenant clienti, con un'organization per tenant per i membri, i domini e-mail e il collegamento all'identity provider del cliente (OIDC o SAML). I tenant premium restano in quel realm per impostazione predefinita. Le unità interne accedono tramite un secondo realm che fa da broker verso la directory del personale del gruppo: Entra ID per impostazione predefinita, e altri provider OIDC o SAML dove il gruppo li ha, uno per directory. Il realm è pianificato per centinaia di tenant per ambiente, al massimo 20 dei quali con un proprio identity provider; UNVERIFIED: che un solo realm porti così tante organization e identity provider collegati.
- **Keycloak dopo un disastro** ([ADR 0017](/adr/0017-recovery-of-the-platform.md), proposto). C'è un Keycloak per ambiente, non uno su ogni cluster di gestione; su quale cluster giri non è stabilito. Non ha un sigillo né una chiave propria con cui aprirsi: il suo database è ripristinato dai backup, e le sue credenziali vengono da OpenBao, quindi viene dopo di esso. **Si apre ai clienti solo quando è pulito**: prima si applicano gli account chiusi, le persone cancellate e i tenant eliminati dopo il backup. **Un elenco degli account chiusi oggi non esiste**; finché non c'è, ogni tenant conferma i propri utenti prima che l'accesso si apra. Nulla di questo è costruito, e Keycloak non era in nessuna esecuzione della ricostruzione.
- **Routing.** Un host nella forma `<id>.<base domain>` per tenant; sul cluster condiviso un Gateway con un listener wildcard e un certificato wildcard (cert-manager, DNS-01, con il record della challenge delegato a una zona con meno privilegi); in ogni namespace `tenant-<id>` una `HTTPRoute` generata dall'id del tenant, con accanto due oggetti `Middleware` di Traefik, `ForwardAuth` e poi `RateLimit`, che Traefik [risolve nel namespace della route stessa e applica nell'ordine scritto](https://raw.githubusercontent.com/traefik/traefik/v3.7/pkg/provider/kubernetes/gateway/httproute.go); una admission policy che lega l'host di una HTTPRoute al suo namespace e rifiuta una route di tenant senza il filtro `ForwardAuth`. Uno stamp, un cluster condiviso, porta al massimo 50 tenant standard, un tetto provvisorio finché un test di carico non lo fissa; UNVERIFIED: quante route e middleware porta un solo Traefik.
- **DNS e tenant premium.** Un record DNS per host del tenant, che punta al gateway del cluster che serve il tenant; il gateway di un cluster dedicato tiene un certificato solo per l'host del suo tenant, e la chiave del wildcard resta sul cluster condiviso. Ogni zona ha un solo scrittore. Durante uno spostamento verso un altro provider è l'hub che si lascia; la zona passa una volta sola, dopo l'ultimo tenant ([ADR 0018](/adr/0018-moving-between-providers.md)). Un record DNS wildcard per il livello condiviso è adottato solo dopo aver confermato che un record esplicito ha la precedenza su di esso. Nessun livello globale del provider è nella base. I domini personalizzati sono una funzione premium.
- **Rate limiting.** Un `RateLimit` per route di tenant, dopo il validatore e basato sull'header del tenant che questo imposta, non sull'host della richiesta prima di esso, contato [per istanza di Traefik](https://doc.traefik.io/traefik/reference/routing-configuration/http/middlewares/ratelimit/) nella base; contatori condivisi tramite Redis dove un contratto definisce una quota esatta, una volta che Redis ha superato il gate.
- **A valle.** Un servizio chiama un altro servizio dello stesso tenant con il token del chiamante e ciascuno lo valida. Con una sola audience per la piattaforma, qualunque servizio può presentare il token di un chiamante a un altro servizio di quel tenant; una audience per servizio con un token exchange per salto è l'alternativa, non progettata qui. Il lavoro senza chiamante segue l'[ADR 0005](/adr/0005-tenant-data-isolation-model.md).
- **Rete.** I namespace dei tenant mantengono la baseline dell'ADR 0004 e acquisiscono due regole NetworkPolicy: ingress dai Pod di Traefik ed egress verso Keycloak, perché ogni servizio recupera le chiavi dell'issuer attraverso la rete.

### Conseguenze

- Positivo, perché ogni servizio rifiuta da solo un chiamante di un altro tenant, qualunque cosa lo preceda, quindi un chiamante dentro il cluster che salta il gateway è comunque rifiutato.
- Positivo, perché i servizi dipendono da OIDC e da un solo claim neutro: passare a un altro issuer OIDC che pubblica un JWKS ed emette un claim `tenant` di primo livello cambia la configurazione, non il codice, e `tid`, `firebase.tenant` e il claim `organization` di Keycloak restano fuori dal contratto.
- Positivo, perché su RKE2 il gateway è quello che la distribuzione include e che [SUSE supporta come ingress controller](https://www.suse.com/c/kubecon-eu-2026-rke2-nginx-traefik-support), abilitato per Gateway API da un'impostazione che RKE2 documenta, senza nulla da installare accanto se non il validatore.
- Positivo, perché gli stati all'edge sono quelli del contratto per costruzione: li risponde il validatore e Traefik ne restituisce la risposta così com'è.
- Positivo, perché le route sono oggetti `HTTPRoute`, che ogni [implementazione conforme](https://gateway-api.sigs.k8s.io/implementations/) serve, quindi il gateway può cambiare senza toccare il lato identità.
- Positivo, perché un solo certificato wildcard serve il cluster condiviso, il che tiene l'emissione al riparo dal limite di [50 certificati per dominio registrato ogni 7 giorni](https://letsencrypt.org/docs/rate-limits/), e il DNS raggiunge il cluster di un tenant premium senza alcun livello specifico del provider.
- Positivo, perché i due punti che l'ADR 0004 ha lasciato aperti su RKE2 trovano risposta: il `RateLimit` di Traefik può raggruppare per header o per host e i suoi contatori sono [per istanza a meno che Redis sia configurato](https://doc.traefik.io/traefik/reference/routing-configuration/http/middlewares/ratelimit/).
- Negativo, perché la decisione va contro il risultato della regola dell'ADR 0003: per il punteggio il gateway sarebbe Envoy Gateway, 30 punti avanti sul confronto sulle sole evidenze, e la piattaforma gira su Traefik con un validatore scritto dal team per ragioni che il punteggio non contiene. La mappa delle capability dell'ADR 0003 registra allora un verdetto preso contro la propria regola, e quella regola non ha ancora parole per un caso simile.
- Negativo, perché le ragioni della scelta poggiano in parte su ciò che non si sa: UNVERIFIED: se Envoy Gateway gira su RKE2, e un contratto di supporto confermato per esso (un fornitore è elencato; i suoi termini non sono nella ricerca). Una fonte su uno dei due toglie una ragione agli atti, e il decisore allora conferma o cambia la scelta.
- Negativo, perché la metà della verifica che spetta al gateway è codice che il team scrive, aggiorna e mantiene disponibile sul percorso di ogni richiesta; l'edge è disponibile e veloce quanto il validatore, e UNVERIFIED: la sua latenza, la sua capacità e che cosa risponde Traefik quando scade il tempo.
- Negativo, perché Traefik v3.7 non ha un valore predefinito per un intero gateway: una route senza il filtro del validatore è aperta all'edge, e il controllo è una admission policy e la verifica del servizio stesso. Un filtro su un listener esiste solo [dalla v3.8, nel canale Experimental](https://raw.githubusercontent.com/traefik/traefik/v3.8/docs/content/reference/routing-configuration/kubernetes/gateway-api.md), che [i CRD gestiti di AKS non consentono](https://learn.microsoft.com/azure/aks/managed-gateway-api).
- Negativo, perché i middleware sono nominati dall'interno di ogni HTTPRoute e sono oggetti propri di Traefik: l'unico aggancio standard in Gateway API è [Experimental](https://gateway-api.sigs.k8s.io/geps/gep-1494/), e un'uscita modifica ogni route, mentre le policy dell'alternativa stanno fuori dalle route.
- Negativo, perché "su ogni target" è un'intenzione, non una proprietà verificata. UNVERIFIED: se il supporto di SUSE copre il Traefik incluso con il provider Gateway abilitato e valori personalizzati; se Traefik v3.7 gira con i CRD di Gateway API che AKS e GKE gestiscono; su AKS le implementazioni di Gateway API autogestite [non sono supportate da AKS](https://learn.microsoft.com/azure/aks/managed-gateway-api).
- Negativo, perché un ListenerSet, di cui hanno bisogno i domini personalizzati per namespace di tenant, è supportato solo da Traefik v3.8, una release candidate quando è stata fatta la ricerca.
- Negativo, perché il verdetto sull'identità dipende dai tenant on-prem: senza di essi i servizi di identità nativi sono avanti di 15 punti e vincono lo spareggio sul guadagno operativo, dato che il punteggio di costo di uscita di Keycloak poggia su un punteggio privo di riscontro.
- Negativo, perché il team di piattaforma gestisce l'identity provider che contiene ogni utente e credenziale, con il suo database e le sue patch ([Keycloak 26.8.2](https://www.keycloak.org/2026/11/keycloak-2682-released) da solo risolve 33 problemi di sicurezza), anche sul cloud, dove lo gestirebbe un provider.
- Negativo, perché con un solo realm ogni tenant condivide un solo issuer e un solo insieme di chiavi di firma, quindi il claim `tenant` è l'unico separatore tra i tenant; UNVERIFIED: quante organization e identity provider collegati porta un realm, e quindi se porta la scala prevista.
- Negativo, perché il single sign-on enterprise resta fuori da ciò che si può dire verificato finché non si conosce il modo in cui `tenant` è impostato per un utente passato da un broker; il capitolo lo fornisce marcato "non verificato".
- Negativo, perché ogni namespace di tenant riceve una regola di egress verso Keycloak, e un tenant premium che resta nel realm condiviso fa dipendere il suo cluster dedicato da un Keycloak su un altro cluster per le sue chiavi.
- Negativo, perché si scrive un record DNS per ogni tenant all'onboarding, la challenge DNS-01 dà a cert-manager accesso in scrittura a una zona DNS, e il certificato di ogni tenant premium conta contro il limite settimanale dell'emittente sul dominio base.
- Negativo, perché i limiti locali sono per istanza e quindi approssimativi, su RKE2 per nodo, perché il Traefik incluso gira come DaemonSet; i limiti esatti aggiungono Redis, la cui licenza, manutenzione e supporto non sono nella ricerca.
- Neutro, perché l'ADR 0003 elenca ancora il verdetto di Envoy Gateway come condizionato alla sua licenza; la ricerca di questo argomento trova che il repository elenca Apache-2.0, e per la formulazione del gate la sua voce diventa "superato con un'avvertenza"; quella modifica all'ADR 0003 e al suo capitolo è applicata quando questo argomento viene costruito.
- Neutro, perché la dimostrazione copre il livello condiviso su Kubernetes vanilla con Traefik dal suo chart upstream: il Traefik incluso in RKE2, i certificati, il DNS, il cluster di un tenant premium, il brokering verso l'identity provider di un cliente, Envoy Gateway e ogni servizio cloud non sono provati da essa.

### Conferma

- `task ref:identity`, eseguito sulla macchina `cad`, supera ogni controllo di `reference/identity/check.sh`, dopo il suo preflight e tre attese limitate; un fallimento del preflight ferma l'esecuzione come errore di configurazione, non come asserzione fallita. È passato il 2026-12-21 (26 asserzioni su 26) con gli id dei tenant impostati da `IDENTITY_TENANT_A=idr-acme IDENTITY_TENANT_B=idr-globex`; con gli id predefiniti `acme` e `globex` si ferma al preflight ovunque `tenant-acme` e `tenant-globex` appartengano a un altro pezzo, come succede dopo `task ref:control-plane`, Con quegli id è passato il 2026-12-26 al commit `a08799e`, 26 su 26, su un profilo in cui erano liberi. I namespace dei tenant girano con la baseline completa dell'ADR 0004, egress deny incluso. I `401` e `403` all'edge sono le risposte del validatore di esempio, quindi i controlli dimostrano l'esempio e il meccanismo di Traefik alla versione fissata:
  - A1, A1b, A1c: un token utente e un token macchina di un tenant sull'host di quel tenant ricevono `200`, e il servizio riceve il token e l'header del tenant;
  - A2, A2b, A2c: gli stessi token sull'host dell'altro tenant ricevono `403` dal validatore;
  - A3: nessun token riceve `401` dal validatore;
  - A4 con i suoi controlli A4c e A4d: un token valido senza claim `tenant` riceve `403`;
  - A5: un token firmato da un altro realm che porta l'id del tenant dell'host riceve `401`;
  - A6: su una route senza filtro del validatore la richiesta raggiunge il servizio, che la rifiuta da solo;
  - A7: un `X-Tenant-Id` fornito dal client viene sostituito, e un `X-Forwarded-Host` fornito dal client non cambia l'host che il validatore confronta. A7 passa ancora con `trustForwardHeader: true`, perché è il valore predefinito dell'entry point a fermare prima l'header: non dimostra che l'opzione non sia impostata;
  - A8: chiamato direttamente, il servizio stesso risponde `200`, `403`, `401`, `403`, dopo aver recuperato le chiavi dell'issuer sotto l'egress deny;
  - A9 con il suo controllo A0: un chiamante fuori dal namespace del tenant non può raggiungere direttamente il servizio (uscita curl 28);
  - A12 con il suo controllo A0b: da un namespace di tenant, l'indirizzo delle chiavi di Keycloak risponde e qualsiasi altro namespace no;
  - A13, A14, A15 con il loro controllo A13c: un token scaduto, un token per un'altra audience e un token di un altro issuer, ciascuno firmato da una chiave locale attendibile, ricevono `401`;
  - A16 con il suo controllo A1: un token la cui firma è stata cambiata riceve `401`;
  - A10: un tenant oltre il proprio rate limit è rifiutato da Traefik mentre l'altro riceve ancora `200`;
  - A11: un utente non può cambiare il proprio `tenant`;
  - A17: con il validatore ridotto a zero, una richiesta con un token valido riceve `500` e mai un 2XX, nulla raggiunge il servizio, e l'edge serve di nuovo quando il validatore è tornato.
- Il risultato è registrato in `reference/identity/RESULTS.md`, con le versioni come installate, i tentativi che ogni attesa ha richiesto, i tre comportamenti previsti, ciascuno osservato (il `429`, gli header del validatore che raggiungono il client, la route senza filtro), quattro osservazioni che sono registrate e non asserite, e l'esito di `check.sh` contro quattro configurazioni volutamente errate; il tempo che l'edge impiega a rispondere mentre il validatore è assente è tra le osservazioni.
- Revisione di ogni nuovo tenant: l'host della sua `HTTPRoute` e il suo namespace portano lo stesso id del tenant, e la sua route inizia con il filtro `ForwardAuth`.
- Revisione di ogni servizio: valida issuer, audience e scadenza, richiede `tenant` e lo confronta con il proprio tenant.
- Prima dell'adozione: il ruolo di validator owner è assegnato oltre la prova, e si fissano l'obiettivo di disponibilità e il budget di latenza del validatore; un test di carico fissa il numero di tenant standard per stamp, provvisoriamente 50; su RKE2 il provider Gateway è abilitato sul Traefik incluso e si chiede a SUSE se il suo supporto copre quella configurazione; i CRD di Gateway API sono verificati su AKS e GKE; si indica una fonte di supporto per Keycloak (passo P5 della regola dell'ADR 0003); Redis, ExternalDNS, MetalLB e k8gb superano il gate dell'ADR 0003 prima che uno qualsiasi di essi sia usato.
- `task content:lint` passa sul capitolo e su questo ADR.

## Pro e contro delle opzioni

### Applicazione al gateway e al servizio

- Positivo, perché ogni livello copre il guasto dell'altro: un chiamante dentro il cluster che salta il gateway incontra comunque la verifica del servizio, e un servizio con un errore è comunque dietro quella del gateway.
- Positivo, perché le richieste senza un token valido sono rifiutate prima di raggiungere i Pod di un tenant.
- Negativo, perché nessuna fonte richiede la metà del gateway: è una scelta del decisore, ogni servizio porta comunque codice di validazione in tre stack di linguaggi, e la scelta del gateway si restringe a quelli che sanno verificare un token o chiamare qualcosa che lo fa.

### Applicazione solo nel servizio

- Positivo, perché va bene qualunque gateway conforme, compreso quello che ogni piattaforma include; è ciò che descrive la dimostrazione del piano di progetto, ed è la metà a cui puntano le fonti.
- Negativo, perché le richieste senza un token valido raggiungono i Pod di ogni tenant, e un errore in un servizio apre un tenant.

### Applicazione solo al gateway

- Positivo, perché i servizi non hanno bisogno di codice per il token.
- Negativo, perché poggia sul solo percorso di rete: una NetworkPolicy isola solo dove il [plugin di rete la applica](https://kubernetes.io/docs/concepts/services-networking/network-policies/), e Google richiede che il [token firmato sia validato](https://docs.cloud.google.com/iap/docs/signed-headers-howto) perché gli header di identità sono falsificabili quando il proxy è aggirato.

### Envoy Gateway (open source)

- Positivo, perché la ricerca documenta la validazione del token, l'autorizzazione su un claim e un [rate limit per valore di claim](https://gateway.envoyproxy.io/docs/tasks/traffic/global-rate-limit/) nella sua edizione open source, con `401` e `403` per i due rifiuti principali, e nient'altro sta sul percorso di una richiesta.
- Positivo, perché per la regola dell'ADR 0003 è il gateway che il punteggio dà: 30 punti avanti a Traefik sul confronto sulle sole evidenze (315 contro 285).
- Positivo, perché la sua `SecurityPolicy` e la sua policy di rate limit [si agganciano dall'esterno della route](https://gateway.envoyproxy.io/docs/concepts/gateway_api_extensions/backend-traffic-policy/), una policy sul Gateway copre ogni route sotto di esso, e un rate limit impostato lì è [comunque contato per route](https://gateway.envoyproxy.io/docs/tasks/traffic/local-rate-limit/).
- Negativo, perché il suo punteggio on-prem poggia su un fatto non verificato, una minor è [supportata per 6 mesi](https://gateway.envoyproxy.io/news/releases/), la documentazione di RKE2 [nomina solo Traefik](https://docs.rke2.io/networking/networking_services) per Gateway API, il suo percorso di supporto è un elenco autodichiarato di fornitori senza termini nella ricerca, e molti dei suoi rifiuti sono previsioni che nulla ha confermato: la dimostrazione non lo prova.

### Traefik Proxy (open source) con ForwardAuth verso un validatore

- Positivo, perché è il predefinito di RKE2, supportato da SUSE come ingress controller, con licenza MIT e file di licenza letto, e abilitato per Gateway API su RKE2 da un'impostazione documentata.
- Positivo, perché con un validatore scritto dal team i rifiuti sono le risposte del validatore stesso, al validatore viene detto l'host della richiesta e non uno che il client dichiara, e il suo header del tenant sostituisce ciò che il client ha inviato.
- Positivo, perché il suo `RateLimit` raggruppa per header o per host e condivide i contatori tramite Redis nel proxy open source.
- Negativo, perché è 30 punti dietro Envoy Gateway sul confronto sulle sole evidenze dell'ADR 0003: sceglierlo è una scelta contro il punteggio.
- Negativo, perché il proxy non può validare da solo un JWT: ogni richiesta va a un secondo componente che il team scrive e mantiene disponibile, e Traefik risponde `500` quando non lo raggiunge.
- Negativo, perché i middleware sono nominati dall'interno di ogni HTTPRoute e si agganciano solo alle route: ogni route protetta nomina l'implementazione, e la v3.7 non ha un valore predefinito per una route che non ne ha una.
- Negativo, perché i validatori pronti non si adattano: oauth2-proxy [non documenta alcun confronto di un claim con un valore della richiesta](https://oauth2-proxy.github.io/oauth2-proxy/configuration/alpha-config), e i plugin di Traefik sono ["currently experimental"](https://doc.traefik.io/traefik/v3.7/reference/install-configuration/experimental/plugins/).

### Traefik Hub (commerciale)

- Positivo, perché il suo middleware JWT valida i claim con espressioni e li inoltra come header, e ha un rate limit distribuito.
- Negativo, perché è un prodotto commerciale con [nessun prezzo pubblicato](https://traefik.io/pricing), di cui i termini di licenza, la conformità e il supporto su RKE2 sono UNVERIFIED: tre dei suoi cinque punteggi poggerebbero su nessun riscontro, quindi non è idoneo.

### Istio, installato in proprio, come gateway

- Positivo, perché è CNCF Graduated e verifica i claim JWT in open source.
- Negativo, perché con una policy allow una richiesta senza token [riceve `403`, non `401`](https://istio.io/latest/docs/tasks/security/authorization/authz-jwt/), e i rate limit passano da una API che ["exposes internal implementation details that may change at any time"](https://istio.io/latest/docs/tasks/policy-enforcement/rate-limit/); la sua licenza non è nella ricerca.

### kgateway

- Positivo, perché valida i JWT e applica regole CEL ai loro claim, e nessun riscontro parla contro di esso.
- Negativo, perché è un progetto [CNCF Sandbox](https://www.cncf.io/projects/kgateway/), che la scala dell'ADR 0003 colloca un punto sotto un progetto senza livello CNCF e che obbliga a un fallback scritto, e perché il suo rate limiting, la sua gestione degli header e il modo in cui si agganciano le sue policy non sono nella ricerca.

### NGINX Gateway Fabric

- Positivo, perché è conforme e Apache-2.0, con il suo maintainer indicato per il supporto.
- Negativo, perché ["JWT authentication requires NGINX Plus"](https://docs.nginx.com/nginx-gateway-fabric/traffic-security/jwt-authentication/), un data plane commerciale di cui prezzo, termini e verifiche dei claim non sono nella ricerca, quindi non è idoneo per questo uso.

### Cilium Gateway API

- Positivo, perché è CNCF Graduated e supera i test di conformità di base.
- Negativo, perché richiede che Cilium sostituisca kube-proxy, e la sua pagina Gateway API non documenta alcuna validazione JWT, autorizzazione esterna o rate limiting.

### Il gateway del provider stesso sul cloud e uno aperto on-prem

- Positivo, perché il provider lo supporta e lo gestisce sul cloud.
- Negativo, perché il gateway che AKS installa per impostazione predefinita sui nuovi cluster Automatic dalla 1.36, l'implementazione application routing, non ha [alcun supporto ai CRD di Istio, nessun `EnvoyFilter` e nessun rate limiting locale o globale](https://learn.microsoft.com/azure/aks/app-routing-gateway-api#limitations), quindi non può né validare un token né limitare per tenant, il che lascia Application Gateway for Containers come unico candidato su AKS.
- Negativo, perché nessuno dei gateway dei due provider lega un host a un claim: Application Gateway for Containers valida i token [in preview](https://learn.microsoft.com/azure/application-gateway/for-containers/jwt-validation) e lascia l'autorizzazione all'applicazione, il GKE Gateway [non elenca alcuna funzione JWT](https://docs.cloud.google.com/kubernetes-engine/docs/how-to/gatewayclass-capabilities), e le sue [Service Extensions](https://docs.cloud.google.com/kubernetes-engine/docs/how-to/configure-gke-service-extensions) eseguono la verifica del team stesso e sono in Preview.
- Negativo, perché i loro rate limit non possono essere basati su un claim del token e sono contati per edge location o [per regione, in modo approssimativo](https://docs.cloud.google.com/armor/docs/rate-limiting-overview), e la piattaforma porta due implementazioni (345 o 330).

### Istio nella forma gestita dal provider sul cloud e Istio installato in proprio on-prem

- Positivo, perché l'[add-on Istio di AKS](https://learn.microsoft.com/azure/aks/istio-gateway-api#limitations-and-considerations) offre l'ingress Gateway API con gli oggetti di policy di Istio.
- Negativo, perché non è valutato: [Cloud Service Mesh](https://docs.cloud.google.com/service-mesh/docs/overview) è documentato per le sue API Istio, non come gateway Gateway API all'edge, e l'unica GatewayClass legata al mesh per nome è [in Preview](https://docs.cloud.google.com/kubernetes-engine/docs/concepts/gateway-api); condividerebbe il `403` di Istio per un token mancante e i suoi rate limit tramite `EnvoyFilter`, che il supporto Azure non copre.

### Un livello di API management davanti

- Positivo, perché Azure API Management valida i token di qualsiasi issuer OIDC e [limita per una chiave arbitraria](https://learn.microsoft.com/azure/api-management/rate-limit-by-key-policy).
- Negativo, perché è un ulteriore prodotto per provider sopra un gateway, con contatori per gateway, e il suo gateway self-hosted ha bisogno di una connessione ad Azure; per Apigee, la verifica del token e un limite basato su chiave sono UNVERIFIED (le [policy elencate dal suo operatore](https://docs.cloud.google.com/apigee/docs/api-platform/apigee-kubernetes/apigee-apim-operator-add-policies) non includono né l'una né l'altro).

### Keycloak su ogni target, un solo realm, un claim del tenant piatto, un'organization per tenant

- Positivo, perché il gateway e ogni servizio si fidano di un solo issuer e di un solo insieme di chiavi, e un nuovo tenant è un'organization, non un realm.
- Positivo, perché le organization portano l'identity provider del cliente stesso e i suoi domini e-mail.
- Negativo, perché tutti i tenant condividono chiavi di firma e impostazioni del realm, un dominio può appartenere a una sola organization, né il numero di organization che un realm porta né il modo in cui il claim è impostato per un utente passato da un broker sono nella ricerca, e nessun altro identity provider aperto è stato confrontato con esso.

### Keycloak con il claim organization come claim del tenant

- Positivo, perché il claim segue l'appartenenza senza un secondo attributo da mantenere.
- Negativo, perché le fonti lette gli danno due forme (un elenco di nomi, una mappa indicizzata per alias; la prova ha visto un elenco di alias con Keycloak 26.8.2), richiede uno scope che il client deve richiedere ed è il formato proprio di Keycloak in ogni servizio.

### Keycloak con un realm, o un Keycloak, per tenant

- Positivo, perché utenti, chiavi e impostazioni sono isolati per tenant.
- Negativo, perché il gateway e ogni componente condiviso hanno bisogno di un issuer e di un insieme di chiavi per tenant; un Keycloak per tenant aggiunge un database e un aggiornamento per tenant. La sua scala è documentata tanto poco quanto quella del realm singolo: l'unica cifra è una [segnalazione su mailing list del 2019](https://lists.jboss.org/pipermail/keycloak-user/2019-October/019579.html) di degrado oltre circa 100 realm.

### Autorizzazione basata sull'applicazione

- Positivo, perché è l'alternativa a un claim del tenant che la [guida di Microsoft nomina](https://learn.microsoft.com/azure/architecture/guide/multitenant/approaches/identity#authorization), e serve una persona che lavora in più tenant.
- Negativo, perché senza tenant nel token il gateway non può legare nulla e non ha una chiave di tenant per i suoi limiti, quindi l'applicazione del confine ricade sul solo servizio, e ogni servizio ha bisogno dell'archivio dei registri di accesso.

### Il servizio di identità dei clienti del provider sul cloud e Keycloak on-prem

- Positivo, perché il provider gestisce il servizio che contiene utenti e credenziali.
- Negativo, perché il lato dell'emissione è meccanismo del provider da riscrivere all'uscita, Identity Platform [esporta solo hash di password scrypt](https://firebase.google.com/docs/cli/auth), e con tenant on-prem il team gestisce comunque Keycloak (275 contro 335).
- Negativo, perché il contratto non si trasferisce così com'è: su Identity Platform l'audience [deve essere l'ID del progetto](https://firebase.google.com/docs/auth/admin/verify-id-tokens) e le chiavi sono pubblicate come metadati x509, e su Entra External ID un claim di estensione della directory è emesso come [`extn.<attributename>`](https://learn.microsoft.com/entra/identity-platform/optional-claims).
- Negativo, nella forma con un solo pool di Identity Platform e un claim personalizzato, perché i provider di accesso dei clienti sono allora a livello di progetto e non isolati, e i token a livello di progetto riutilizzabili tra servizi sono chiamati ["a security risk"](https://docs.cloud.google.com/iap/docs/external-identities).

### Le directory Entra dei clienti stessi come issuer

- Positivo, perché gli amministratori del cliente mantengono il controllo dell'accesso nella propria directory.
- Negativo, perché copre solo i clienti su Entra, il tenant è un GUID `tid` che la piattaforma deve mappare e inserire in una allow-list, e l'issuer cambia per cliente.

### Un tenant Entra per cliente

- Positivo, perché gli utenti di ogni cliente stanno in una directory propria.
- Negativo, perché esiste solo su Azure, è limitato a [200 tenant per utente creatore](https://learn.microsoft.com/entra/identity/users/directory-service-limits-restrictions#overview), e la ricerca non ha trovato alcuna fonte che lo raccomandi per una piattaforma SaaS.

### Un sottodominio per tenant, con un record DNS per host del tenant

- Positivo, perché il cluster giusto è raggiunto prima che qualsiasi token sia letto, l'indirizzo del tenant resta quando cambia cluster, e nessun passo dipende da come interagiscono un record wildcard e uno esplicito.
- Negativo, perché si scrive un record per tenant, un certificato wildcard richiede la challenge DNS-01 e accesso in scrittura a una zona DNS ([ridotto delegando il record della challenge](https://cert-manager.io/docs/configuration/acme/dns01/)) e copre una sola etichetta, e ogni cluster dedicato ha bisogno di un certificato proprio.

### Sottodomini wildcard basati sullo stamp

- Positivo, perché è il modello che [Microsoft raccomanda per più stamp](https://learn.microsoft.com/azure/architecture/guide/multitenant/service/front-door), con un record wildcard e un certificato wildcard per cluster e nessun lavoro DNS per tenant.
- Negativo, perché il nome del cluster fa parte dell'indirizzo di ogni tenant, che cambia quando il tenant passa a un altro cluster o livello.

### Un prefisso di percorso per tenant

- Positivo, perché un solo host e un solo certificato servono tutti.
- Negativo, perché solo un livello che legge i percorsi può inviare un tenant premium al suo cluster.

### Un header di richiesta, una query string o una chiave API

- Positivo, perché non richiede lavoro su DNS o certificati.
- Negativo, perché gli header personalizzati ["aren't useful where HTTP GET requests are issued from a web browser"](https://learn.microsoft.com/azure/architecture/guide/multitenant/considerations/map-requests), e il valore lo sceglie il client.

### Solo il claim, su un solo host

- Positivo, perché il token è l'unica fonte del tenant.
- Negativo, perché il token deve essere letto prima del routing: la [verifica del token](https://learn.microsoft.com/azure/frontdoor/authentication-policy) di Azure Front Door copre solo gli issuer Entra e non instrada su un claim, e la ricerca non mostra alcun load balancer Google che lo faccia.

### Il livello globale del provider, un gateway regionale del provider, o k8gb davanti ai cluster

- Positivo, perché aggiunge un firewall all'edge e il failover tra regioni o siti, e Application Gateway v2 [instrada per nome di host](https://learn.microsoft.com/azure/application-gateway/multiple-site-overview) verso un pool per cluster.
- Negativo, perché i suoi oggetti e limiti sono specifici del provider (Front Door Premium: [500 domini personalizzati e 200 route per profilo](https://learn.microsoft.com/azure/azure-resource-manager/management/azure-subscription-service-limits#azure-networking-limits); un Gateway multi-cluster Google solo [dentro un progetto e una VPC](https://docs.cloud.google.com/kubernetes-engine/docs/how-to/enabling-multi-cluster-gateways)), la licenza di k8gb non è nominata nella ricerca, e nessuno di essi serve per raggiungere il cluster di un tenant.

### Inoltrare il token del chiamante, con una sola audience per la piattaforma

- Positivo, perché non richiede altri componenti e ogni servizio valida lo stesso token con la stessa configurazione.
- Negativo, perché la regola di Microsoft è che una API accetta solo token che [portano la propria audience](https://learn.microsoft.com/entra/identity-platform/access-tokens#validate-tokens): con una sola audience, qualunque servizio che riceve il token di un chiamante può presentarlo a qualsiasi altro servizio di quel tenant.

### Un nuovo token a ogni salto tramite token exchange, con una audience per servizio

- Positivo, perché un token allora funziona presso un solo servizio: il [flusso On-Behalf-Of](https://learn.microsoft.com/entra/identity-platform/msal-authentication-flows#on-behalf-of-obo) su Entra, lo [standard token exchange](https://www.keycloak.org/2025/04/keycloak-2620-released.html) in Keycloak.
- Negativo, perché ogni salto chiama l'issuer, e come viene configurato per servizio e quanto costa non sono nella ricerca.

### L'identità propria del servizio chiamante

- Positivo, perché non richiede alcun token dell'utente: un client macchina con un claim `tenant` fisso.
- Negativo, perché l'identità dell'utente si perde, e la guida di Microsoft parla contro i permessi dell'applicazione dove una API agisce per conto di un utente.

## Ulteriori informazioni

- Capitolo: [Identità e routing](/01-multi-tenant/identity-routing.mdx), con entrambe le schede di punteggio, il gate per ogni componente, la base di ogni punteggio, il confronto sulle sole evidenze e che cosa darebbe l'unica lacuna di ricerca rimasta.
- Dimostrazione eseguibile: `reference/identity/`, task `ref:identity`; eseguita il 2026-12-21, risultato in `reference/identity/RESULTS.md`.
- Correlati: [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md) (la regola, i suoi criteri e lo spareggio che ha lasciato a questo argomento per il solo routing; questo ADR decide il gateway contro il risultato della regola, e la mappa delle capability acquisisce quel verdetto, marcato come tale, e una riga per l'identity provider, modifiche all'ADR 0003 e al suo capitolo che sono applicate quando questo argomento viene costruito, vedi [il capitolo](/01-multi-tenant/agnostic-vs-native.mdx)); [ADR 0004](/adr/0004-tenancy-model-and-compute-isolation.md) (namespace dei tenant, la baseline NetworkPolicy, il passaggio di consegne del rate limiting, Kyverno); [ADR 0005](/adr/0005-tenant-data-isolation-model.md) (dati dei tenant, e il contesto del tenant dove non c'è un chiamante).
- Rivedere la decisione quando:
  - una fonte o un test mostra Envoy Gateway in esecuzione su RKE2 accanto al Traefik incluso o al suo posto, o si conferma un contratto di supporto per esso (cade una ragione agli atti della scelta, il punteggio dà già Envoy Gateway, e il decisore conferma o cambia la scelta);
  - una fonte mostra che Envoy Gateway non può girare su RKE2 (il punteggio dà allora Traefik, e la scelta non sta più contro di esso);
  - il team non può essere titolare del validatore al livello di servizio dell'edge, o la sua chiamata aggiuntiva non rientra in un budget di latenza (Envoy Gateway; oppure, per tenere il Traefik incluso su RKE2, la verifica del tenant solo nel servizio, o Traefik Hub una volta noti i suoi termini);
  - serve un valore predefinito che chiuda ogni route sul gateway stesso, o i tenant standard hanno bisogno di domini personalizzati prima che Traefik v3.8 sia rilasciato (Envoy Gateway, dopo aver verificato la sua installazione su AKS, GKE e RKE2 e confermato un contratto di supporto);
  - nessun tenant girerà on-prem nell'orizzonte di pianificazione (entrambe le schede sono rivalutate: l'identity provider diventa nativo, e le ragioni operative per Traefik, che riguardano RKE2, non valgono più, mentre Envoy Gateway resta avanti ai gateway dei provider e a Traefik);
  - il servizio di identità del provider è scelto su un cloud (la forma del contratto resta; issuer, audience, formato delle chiavi e forse il nome del claim cambiano, e la configurazione del validatore e dei servizi è riscritta);
  - un cliente richiede la propria directory Entra come issuer (un'applicazione multi-tenant con una allow-list `tid` per quel tenant);
  - il contratto di un tenant premium richiede proprie chiavi di firma, policy o archivio di identità (un realm o un Keycloak proprio);
  - un contratto definisce una quota esatta di richieste (contatori condivisi tramite Redis, dopo che gli è stato applicato il gate);
  - un servizio non deve poter agire come l'utente presso un altro servizio (una audience per servizio, con token exchange);
  - si adotta un service mesh (Istio anche come gateway);
  - un prodotto solo API deve mantenere un solo nome di host (routing sul claim, che tra i candidati la ricerca mostra per Envoy Gateway; su Azure mostra anche [un ingress Istio Gateway API che instrada su un claim](https://learn.microsoft.com/azure/application-network/traffic-management-use-cases#implement-jwt-claim-based-routing), in un prodotto in preview);
  - c'è più di un cluster condiviso per ambiente, o il limite settimanale sui certificati premium conta (sottodomini wildcard basati sullo stamp);
  - servono un firewall all'edge o il failover tra regioni (il livello globale o regionale del provider, o k8gb, come oggetti overlay nel registro del lock-in);
  - una persona deve lavorare in più tenant (autorizzazione basata sull'applicazione per quel prodotto), o i token devono essere revocabili subito;
  - Traefik o Keycloak cambia licenza, manutenzione o supporto, o una lacuna di ricerca qui sotto viene colmata.
- UNVERIFIED: la latenza e la capacità del validatore, e lo stato che Traefik dà quando il validatore va in timeout; se un `X-Forwarded-Host` falsificato passa quando l'entry point si fida degli indirizzi di un load balancer; se il supporto di SUSE copre il Traefik incluso con il provider Gateway abilitato e valori personalizzati, e quale versione di Gateway API serve lì; se Traefik v3.7 gira con i CRD che AKS e GKE gestiscono, e che cosa installano GKE 1.36 e 1.37; qualsiasi limite sulle route e sui middleware in Traefik; che cosa dà un solo indirizzo ai nodi del Traefik incluso in RKE2; il prezzo e i termini del supporto del maintainer; le licenze di Redis, ExternalDNS, MetalLB, k8gb e Istio; se Envoy Gateway gira su RKE2 accanto al Traefik incluso o al suo posto, se gira con i soli CRD del canale Standard e accanto ai CRD gestiti da AKS e da GKE, la definizione del riferimento al bersaglio della sua policy nel suo riferimento API (le pagine di concetto e di task sono state lette, quella definizione no), i suoi rifiuti che nessuna fonte documenta, e i termini del supporto del fornitore che il suo sito elenca; il rate limiting, la gestione degli header e l'aggancio delle policy di kgateway; come è impostato il tenant per un utente che accede tramite l'identity provider di un cliente, quante organization e identity provider porta un realm, quali minor di Keycloak ricevono correzioni e una fonte di supporto di un fornitore sui tre target; qualsiasi identity provider aperto diverso da Keycloak; una regola NetworkPolicy verso un Keycloak su un altro cluster; che un record DNS esplicito abbia la precedenza su un wildcard, e la release di cert-manager per Kubernetes 1.37; un indirizzo delle chiavi in formato JWK per Identity Platform e il nome del claim di un attributo personalizzato in un token Entra External ID. Il capitolo marca ciascuno dove è usato. Chiusi dalla prova del 2026-12-21, a Traefik v3.7.19 e Keycloak 26.8.2: l'host che Traefik inoltra porta la porta; il `500` senza il validatore, il `429` di una richiesta limitata e gli header del validatore che raggiungono il client sono il comportamento della v3.7.19; il claim `organization` era un elenco di alias, presente solo con lo scope.
