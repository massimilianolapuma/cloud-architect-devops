---
doc_type: adr
title: Tenant identity and routing, with one issuer and a tenant claim, a host per tenant, the claim checked at the gateway and in every service, and Traefik Proxy with a team-written validator at the edge
status: proposed
date: 2026-12-05
deciders: Massimiliano La Puma
---

# ADR 0007: Tenant identity and routing, with one issuer and a tenant claim, a host per tenant, the claim checked at the gateway and in every service, and Traefik Proxy with a team-written validator at the edge

## Context and Problem Statement

Every request to the platform must establish who is calling, for which tenant, and whether that caller may reach that tenant, on AKS, GKE and RKE2 alike, for a shared standard tier, premium tenants on dedicated clusters and internal units ([ADR 0004](/adr/0004-tenancy-model-and-compute-isolation.md)). The behaviour to guarantee is fixed: a token of tenant `acme` on `acme`'s host is served, the same token on another tenant's host is refused with `403`, a request with no token gets `401`, and a token that names no tenant gets `403`; which layer gives each answer is not fixed. Four questions are open: which identity provider issues the token and how the tenant is written into it; how a request is tied to a tenant before the token is read; where the tenant boundary is enforced; and which Gateway API implementation runs at the edge, a tie between Traefik (420) and Envoy Gateway (405) that [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md) leaves to this topic, together with the per-tenant rate limiting that ADR 0004 leaves to it.

## Decision Drivers

The gateway and the identity provider are scored on the five criteria and weights of ADR 0003, unchanged (operational gain 25, exit cost 30, availability on-prem 15, an equivalent open standard 15, licence and support risk 15), with its gates and its tie rule. The design of ADR 0003, with these weights, was approved by the user on 2026-11-20; ADR 0003, like ADR 0004 and ADR 0005, is still proposed. [The chapter](/01-multi-tenant/identity-routing.mdx) shows every score with its source.

- The four expected results above, with their status codes, and a positive control for each refusal.
- A caller that reaches a service without passing the edge must still be refused: Microsoft tells web APIs to [validate the tokens sent to them](https://learn.microsoft.com/entra/identity-platform/access-tokens#validate-tokens) and to treat host names, paths and headers as [untrusted routing hints](https://learn.microsoft.com/azure/architecture/guide/multitenant/service/api-management#api-management-features-that-support-multitenancy); Google notes that users who can reach a backend directly [bypass the proxy in front of it](https://docs.cloud.google.com/iap/docs/concepts-overview).
- Rate limiting per tenant at the edge (ADR 0004).
- Exit cost: one token contract and one set of route objects on every target, with what is implementation-specific kept in separate objects.
- Availability on-prem: RKE2 bundles Traefik, and [SUSE supports it](https://www.suse.com/c/kubecon-eu-2026-rke2-nginx-traefik-support) as the ingress controller from v1.36.
- Everything provable on the local test bed, with Keycloak in the cluster and no cloud account.
- Whatever checks the token at the edge is on the path of every request of every tenant: who writes it, who runs it and who stands behind it counts.

## Considered Options

Where the tenant boundary is enforced:

- Gateway and service: both validate the token and compare the tenant claim
- Service only: the gateway routes and limits by host
- Gateway only: services trust a header set by the gateway

Gateway API implementation:

- Envoy Gateway (open source)
- Traefik Proxy (open source) with ForwardAuth to a validator
- Traefik Hub (commercial)
- Istio, self-installed, as a gateway
- kgateway
- NGINX Gateway Fabric
- Cilium Gateway API
- The provider's own gateway on cloud and an open one on-prem (Application Gateway for Containers or the AKS application routing implementation; the GKE Gateway controller, with or without Service Extensions)
- Istio in the provider's managed form on cloud (the AKS Istio add-on, Cloud Service Mesh) and self-installed Istio on-prem
- An API-management layer in front (Azure API Management, Apigee)

Identity provider and its layout:

- Keycloak on every target, one realm for all customer tenants, a flat `tenant` claim, one organization per tenant
- Keycloak with the `organization` claim as the tenant claim
- Keycloak with one realm, or one Keycloak, per tenant
- Application-based authorisation: no tenant claim in the token, the application keeps the records of who may reach which tenant
- The provider's customer identity service on cloud (Microsoft Entra External ID; Identity Platform with a tenant per customer, or with one pool and a custom claim) and Keycloak on-prem
- The customers' own Entra directories as issuers (multi-tenant application, `tid`)
- One Entra tenant per customer

Tenant resolution and global routing:

- A subdomain per tenant, with a DNS record per tenant host that points at the tenant's cluster
- Stamp-based wildcard subdomains: the cluster's name in the host, one wildcard record and certificate per cluster
- A path prefix per tenant
- A request header, a query string or an API key
- The claim only, on one host
- The provider's global layer (Azure Front Door, a multi-cluster or cross-project Google load balancer), a regional gateway of the provider (Application Gateway v2), or k8gb on-prem in front of the clusters

Passing the caller's identity to the next service:

- Forward the caller's token, with one audience for the platform
- A new token per hop by token exchange, with an audience per service
- The calling service's own identity

## Decision Outcome

Chosen option: "Keycloak on every target issuing a flat `tenant` claim from one realm, a subdomain per tenant, the tenant claim checked at the gateway and in every service, and Traefik Proxy at the edge with a ForwardAuth validator written by the team; Envoy Gateway is the documented alternative", because one token contract that no provider owns then names the tenant on every target, every service checks it whatever stands in front of it, and the gateway that checks it first is the one RKE2 bundles and SUSE supports. By the rule of ADR 0003 the gateway would be Envoy Gateway: Traefik Proxy with the validator is the decider's choice against the score.

**How the decision was taken.**

- **The enforcement point and the gateway** were chosen by the decider on 2026-11-21, among three forms that the design set side by side: gateway and service with Envoy Gateway, gateway and service with Traefik and a validator, service only with Traefik. The decider chose the second and kept Envoy Gateway as the alternative. On that day the score showed a tie between the two gateways, and no source required the check at the gateway.
- **The choice was put to the decider again on 2026-12-05, against the score.** A lookup made that day found how Envoy Gateway's rate-limit policy attaches, and the score then gave Envoy Gateway (below). The decider was shown the two comparisons, 315 against 285 on evidence and 375 against 360 on all criteria, and kept Traefik Proxy with the team-written validator. The decider then asked what Envoy Gateway would add and which of the two is the safer at the edge, was given the comparison set out below, and confirmed: Traefik for now, Envoy Gateway as the alternative. The decider gave no reason; the reasons on record are the design's, and they are set out below with their kind.
- **The remaining points** were proposed by the design and accepted by the decider as a block on 2026-12-05, not one by one: a validator written by the team, not a plugin and not Traefik Hub; the reading of ADR 0003's tie rule that is used below; Keycloak on every target; the claim `tenant`, one audience and one tenant per user account; the shared realm for premium tenants; rate limits counted per gateway instance; a DNS record per tenant host; the egress rule to Keycloak; the scope of the proof. The decider can overturn any of them before accepting this ADR.
- **The points left open were settled on 2026-12-07.** In the decider's own words, the group's workforce directory is usually Entra ID and other providers are possible. The decider holds the validator's ownership in the proof and asked for the role to be set now: it is "validator owner", with the duties the design proposed. The rate limit keyed on the tenant header that the validator sets, after the validator, was accepted as a block with the other recommendations of that day, not one by one. The planned scale was accepted as written, not confirmed one by one: hundreds of tenants per environment, an order of magnitude and not a measured figure; a provisional cap of 50 standard tenants per stamp until a load test sets it; at most 20 tenants with their own identity provider per environment. Nothing of this scale is proven on the test bed. The decider can overturn any of these points before accepting this ADR.

**By the score the gateway would be Envoy Gateway.** Re-scored for a gateway that also validates the token, authorises on the claim and limits the rate, the totals are Envoy Gateway 375, Istio 375, Traefik Proxy with a validator 360, kgateway 360, and the provider's own gateway on cloud with an open one on-prem 345 (Traefik on-prem) or 330 (Envoy Gateway on-prem). Envoy Gateway is ahead of Traefik on exit cost, 4 against 3, and that score rests on sources: its `SecurityPolicy` [points at a Gateway or route from outside](https://gateway.envoyproxy.io/docs/concepts/gateway_api_extensions/security-policy/), its rate-limit policy [names its target the same way](https://gateway.envoyproxy.io/docs/concepts/gateway_api_extensions/backend-traffic-policy/), and the routes in its [rate-limit examples](https://gateway.envoyproxy.io/docs/tasks/traffic/local-rate-limit/) name no policy, while a Traefik middleware is named by a filter [written inside each HTTPRoute rule](https://doc.traefik.io/traefik/v3.7/reference/routing-configuration/kubernetes/gateway-api/). It is behind Traefik on availability on-prem, 4 against 5, and that score of Envoy Gateway is unverified: no source shows it running on RKE2, whose documentation says ["to leverage Gateway API you must use Traefik"](https://docs.rke2.io/networking/networking_services). The evidence-only comparison of ADR 0003 drops a criterion on which either score is unverified, so it is made on the other four: operational gain 25 x 3, exit cost 30 x 4, open standard 15 x 5 and licence and support 15 x 3 give Envoy Gateway 75 + 120 + 75 + 45 = 315; with exit cost 30 x 3, Traefik has 75 + 90 + 75 + 45 = 285. **Envoy Gateway is 30 points ahead, outside the tie band of 15.** On all five criteria it has 375 against 360, with its on-prem score still unverified.

What the score does and does not say:

- By ADR 0003's rule the gateway would be Envoy Gateway. It is ahead of Traefik on the evidence-only comparison at the approved weights and at each of the other four weight sets of ADR 0003 (by 20 to 40 points), and without on-prem tenants it is ahead of the provider's own gateways too (375 against 350). Istio has the same total as Envoy Gateway, but two of its scores are unverified, and it cannot lead on them. Its licence and support score is 3 and not the 4 of a Graduated project with one limitation, because two limitations are counted: its rate limit goes through an API that ["exposes internal implementation details that may change at any time"](https://istio.io/latest/docs/tasks/policy-enforcement/rate-limit/), and no vendor support source for a self-installed Istio is in the research. Read as 4, Istio totals 75 + 120 + 60 + 75 + 60 = 390 and is 15 points ahead of Envoy Gateway on the criteria that count between the two (210 against 195), which is still a tie; the tie-break on exit cost counts only a score that a source or an inference supports, and Envoy Gateway's is the only one.
- The reading of ADR 0003's rule is the one the decider accepted on 2026-12-05: leads and ties are judged on the evidence-only comparison, and a tie-break counts only between scores that a source or an inference supports. The stricter reading, in which a nominal leader that is not ahead on evidence is removed, gives the same result.
- **One gap is left, and it turns the result only one way.** UNVERIFIED: whether Envoy Gateway runs on RKE2 beside or instead of the bundled Traefik. If it does, with no supported build, it keeps 375 against 360, a tie that it wins on exit cost. If a source shows that it cannot, its on-prem score is 1, the totals are 330 against 360, and the score gives Traefik.
- A candidate is scored in the configuration in which the research documents token validation at the edge, and a candidate with three or more of five scores on no finding is not eligible. Applied to all, that removes Traefik Hub, NGINX Gateway Fabric with NGINX Plus, and managed Istio, whose Google half is not documented as a Gateway API implementation at the edge; Cilium's [Gateway API page](https://docs.cilium.io/en/stable/network/servicemesh/gateway-api/gateway-api/) documents no token validation, so it has nothing to score.
- On what the edge must do, no source sets a candidate aside. Envoy Gateway documents [`401` for a missing token](https://gateway.envoyproxy.io/docs/tasks/security/jwt-authentication/) and [`403` for a claim that does not match](https://gateway.envoyproxy.io/docs/tasks/security/jwt-claim-authorization/) as behaviour of the product. Traefik Proxy has no JWT validation outside its [commercial edition](https://doc.traefik.io/traefik/v3.7/reference/routing-configuration/http/middlewares/jwt/) and meets the same requirements through [ForwardAuth](https://doc.traefik.io/traefik/reference/routing-configuration/http/middlewares/forwardauth/) to a validator, whose answers it returns as they are. Istio answers [`403`, not `401`](https://istio.io/latest/docs/tasks/security/authorization/authz-jwt/) to a request with no token under an allow policy; UNVERIFIED: whether it can be configured otherwise. Neither provider's gateway authorises on a claim, and on GKE a Service Extension would be the team's own code, as a validator is. kgateway's rate limiting, header handling and policy attachment were not researched.

**Why Traefik, against the score.** The reasons on record are not in the score. Two are operational: RKE2 bundles Traefik and [SUSE supports it](https://www.suse.com/c/kubecon-eu-2026-rke2-nginx-traefik-support) as the ingress controller, so on-prem nothing is installed beside the distribution's own gateway but the validator; Envoy Gateway would be installed beside or instead of it. The length of support does not separate the two: a minor of [Envoy Gateway](https://gateway.envoyproxy.io/news/releases/) and a minor of [Traefik](https://doc.traefik.io/traefik/deprecation/releases/) are each supported for 6 months, so on AKS and GKE, where no distribution packages either, they are equal on this point. Two are about evidence. No source shows Envoy Gateway running on RKE2, so its on-prem score is unverified. And the design held that no support path for Envoy Gateway is in the research, so that by the gate of ADR 0003 it could not serve regulated tenants in production until one is found. That second reason is narrower than the design wrote it: the research does name a vendor, Tetrate, whose Tetrate Enterprise Gateway the [project's own site](https://gateway.envoyproxy.io/) lists as "a 100% upstream distribution of Envoy Gateway"; what is missing is a confirmed contract (the version packaged, the targets, the terms). Traefik's support path on AKS and GKE rests on evidence of the same kind, its maintainer's own page. The reason therefore separates the two gateways on RKE2 only, where SUSE's support of Traefik is in sources; on AKS and GKE both carry the same flag. The decider kept Traefik on 2026-12-05 with the design's wording of this reason, and is shown the narrower reading before accepting this ADR. What the choice gives up is on the same record: a token check done by the product, with no team-written code on the path of a request; policies that attach from outside the route and to a whole Gateway; and the lower exit cost.

**What the choice costs.** The gateway's half of the check is code that the team writes and runs on the path of every request. Traefik makes one call to it per request. In the code of its master branch it answers [`500` when it cannot reach the validator, after a single attempt](https://raw.githubusercontent.com/traefik/traefik/master/pkg/middlewares/auth/forward.go), which the proof observed at v3.7.19 with the validator absent, and in the code of v3.7 the wait is [a fixed 30 seconds](https://raw.githubusercontent.com/traefik/traefik/v3.7/pkg/middlewares/auth/forward.go). In v3.7 a middleware attaches [to a route only](https://raw.githubusercontent.com/traefik/traefik/v3.7/docs/content/reference/routing-configuration/kubernetes/gateway-api.md), so a route created without the validator filter is open at the edge and an admission policy has to refuse it. No product stands behind the token check, and the proof shows a sample validator, not the platform's.

**Enforcement at the gateway is the decider's choice, not a requirement of the sources.** The sources point to the check in the service. None requires it at the gateway and none ranks the two forms. Three inferences speak for the check at the gateway too: a service with a mistake stays behind a check the platform team owns; requests with no valid token do not reach a tenant's Pods; and the four expected results are given at one place, whatever the stack behind it.

**The gate of ADR 0003, by its wording.** Traefik passes: its licence file is [MIT](https://raw.githubusercontent.com/traefik/traefik/master/LICENSE.md), its [3.7 minor is in active support](https://doc.traefik.io/traefik/deprecation/releases/), and on RKE2 SUSE packages and supports a current build. On AKS and GKE its support path is its maintainer, which sells [commercial support for the open-source proxy](https://traefik.io/solutions/oss-support): a vendor's statement about itself, with no price and no response time, so there it passes with a flag. Envoy Gateway passes with a flag on every target: its licence ([Apache-2.0](https://github.com/envoyproxy/gateway), from the repository's listing) and its releases are in the research, and its support path is a listing on [the project's own site](https://gateway.envoyproxy.io/), which names Tetrate Enterprise Gateway, "a 100% upstream distribution of Envoy Gateway", and other enterprise support providers. The listings are self-reported and state no version, target, price or terms, and no source says that the CNCF hosts Envoy Gateway itself. The standard is the same for both: only a source that says who packages and supports a current build passes without a flag, which among the gateways is Traefik on RKE2; a pass that rests on a vendor's own page or listing is flagged, and the contract is confirmed before regulated tenants go to production. Keycloak passes on its licence ([Apache-2.0](https://github.com/keycloak/keycloak)), its releases and the foundation that hosts it ([CNCF Incubating](https://www.cncf.io/projects/keycloak/)); a vendor support source on AKS, GKE and RKE2 is UNVERIFIED, because the [Red Hat build](https://access.redhat.com/articles/7033107) covers an older minor on OpenShift, RHEL and Windows Server. No licence is in the research for Redis, ExternalDNS, MetalLB and k8gb, nor for the runtime and base image of the validator; none of the first four is in the base, and each is checked before it is used.

**The identity provider is decided by the score, with on-prem tenants.** It is a capability that ADR 0003 had not scored: Keycloak on every target 335, the split with the native services on cloud 275, the native services alone 305 and not deployable with on-prem tenants. Keycloak is the only open identity provider that was researched, so the verdict is an open identity provider instead of the native services, not Keycloak over other open ones.

The other choices (identity model, tenant resolution, global routing, identity passed downstream) are not capabilities of ADR 0003. They are proposals of the design, with the reasons given under "Pros and Cons of the Options".

Within this option:

- **Enforcement.** Every service validates signature, issuer, audience and expiry, requires `tenant`, compares it with its own tenant, and alone decides roles and permissions. A service never authorises on a header. At the edge the validator makes the same checks and compares `tenant` with the tenant of the request's host.
- **The validator.** One service for all tenants, written and run by the platform team beside Traefik. Traefik gives it the request's host in `X-Forwarded-Host`, built [from the request itself and not from a header the client sent](https://raw.githubusercontent.com/traefik/traefik/v3.7/pkg/middlewares/auth/forward.go). Two settings guard that, and the proof showed that either is enough at v3.7.19 and that with both broken a forged host passes the validator: `trustForwardHeader` not set to true on the middleware, and an entry point that does not trust forwarded headers from clients (no `forwardedHeaders.insecure`). Both are kept; trusted addresses on the entry point (`forwardedHeaders.trustedIPs`) were not tried. The forwarded host carries the port, which the validator removes. It answers `401`, `403`, or `200` with the header `X-Tenant-Id`, which Traefik [puts in place of whatever the client sent](https://raw.githubusercontent.com/traefik/traefik/v3.7/pkg/middlewares/auth/forward.go). It takes the tenant from a host of exactly one label under the base domain, because a wildcard hostname [matches several labels](https://gateway-api.sigs.k8s.io/docs/concepts/hostnames/). It runs with more than one replica: when it is down, the edge answers `500` to every tenant. Its owner is the role "validator owner", which holds its repository, its releases and patches, its availability target (proposed: the gateway's own) and its latency budget; in the proof the decider holds it.
- **Token contract.** `iss` is the realm's issuer; `aud` is the platform's API audience; `tenant` is a top-level, single-valued string equal to the tenant id. A missing or invalid token is `401`; a missing or different `tenant` is `403`. For local users the claim comes from a user attribute that is read-write only through the management interfaces; for a tenant's machine clients, from a hardcoded claim on a client the platform creates. It must never be copied from a customer's identity provider; UNVERIFIED: how Keycloak sets it for a user who signs in through one.
- **Identity model.** One Keycloak per environment and one realm for all customer tenants, with one organization per tenant for members, e-mail domains and the link to the customer's own identity provider (OIDC or SAML). Premium tenants stay in that realm by default. Internal units sign in through a second realm that brokers to the group's workforce directory: Entra ID by default, and further OIDC or SAML providers where the group has them, one per directory. The realm is planned for hundreds of tenants per environment, at most 20 of them with their own identity provider; UNVERIFIED: that one realm carries that many organizations and linked identity providers.
- **Keycloak after a disaster** ([ADR 0017](/adr/0017-recovery-of-the-platform.md), proposed). There is one Keycloak per environment, not one on each management cluster; on which cluster it runs is not settled. It has no seal and no key of its own to open: its database is restored from the backups, and its credentials come from OpenBao, so it comes after it. **It opens to the customers only when it is clean**: accounts closed, persons erased and tenants purged since the backup are applied first. **A list of closed accounts does not exist today**; until it does, each tenant confirms its users before the sign-in opens. Nothing of this is built, and Keycloak was in no run of the rebuild.
- **Routing.** A host of the form `<id>.<base domain>` per tenant; on the shared cluster one Gateway with one wildcard listener and one wildcard certificate (cert-manager, DNS-01, with the challenge record delegated to a less-privileged zone); in each `tenant-<id>` namespace one `HTTPRoute` generated from the tenant id, with two Traefik `Middleware` objects beside it, `ForwardAuth` and then `RateLimit`, which Traefik [resolves in the route's own namespace and applies in the order written](https://raw.githubusercontent.com/traefik/traefik/v3.7/pkg/provider/kubernetes/gateway/httproute.go); an admission policy that ties an HTTPRoute's host to its namespace and refuses a tenant route without the `ForwardAuth` filter. A stamp, one shared cluster, carries at most 50 standard tenants, a provisional cap until a load test sets it; UNVERIFIED: how many routes and middlewares one Traefik carries.
- **DNS and premium tenants.** One DNS record per tenant host, pointing at the gateway of the cluster that serves the tenant; a dedicated cluster's gateway holds a certificate for its tenant's host only, and the wildcard's key stays on the shared cluster. Each zone has one writer. During a move to another provider that is the hub that is left; the zone passes once, after the last tenant ([ADR 0018](/adr/0018-moving-between-providers.md)). A wildcard DNS record for the shared tier is adopted only once it is confirmed that an explicit record takes precedence over it. No provider global layer is in the base. Custom domains are a premium feature.
- **Rate limiting.** One `RateLimit` per tenant route, after the validator and keyed on the tenant header it sets, not on the request host before it, counted [per Traefik instance](https://doc.traefik.io/traefik/reference/routing-configuration/http/middlewares/ratelimit/) in the base; shared counters through Redis where a contract defines an exact quota, once Redis has passed the gate.
- **Downstream.** A service calls another service of the same tenant with the caller's token, and each validates it. With one audience for the platform, any service can present a caller's token to another service of that tenant; an audience per service with a token exchange per hop is the alternative, not designed here. Work with no caller follows [ADR 0005](/adr/0005-tenant-data-isolation-model.md).
- **Network.** The tenant namespaces keep the baseline of ADR 0004 and gain two NetworkPolicy rules: ingress from Traefik's Pods, and egress to Keycloak, because each service fetches the issuer's keys over the network.

### Consequences

- Good, because every service refuses a caller of another tenant on its own, whatever stands in front of it, so a caller inside the cluster that skips the gateway is still refused.
- Good, because the services depend on OIDC and one neutral claim: moving to another OIDC issuer that publishes a JWKS and emits a top-level `tenant` claim changes configuration, not code, and `tid`, `firebase.tenant` and Keycloak's `organization` claim stay out of the contract.
- Good, because on RKE2 the gateway is the one that the distribution bundles and [SUSE supports as the ingress controller](https://www.suse.com/c/kubecon-eu-2026-rke2-nginx-traefik-support), enabled for Gateway API by a setting that RKE2 documents, with nothing to install beside it but the validator.
- Good, because the statuses at the edge are the contract's by construction: the validator answers them, and Traefik returns its answer as it is.
- Good, because the routes are `HTTPRoute` objects, which every [conformant implementation](https://gateway-api.sigs.k8s.io/implementations/) serves, so the gateway can be changed without touching the identity side.
- Good, because one wildcard certificate serves the shared cluster, which keeps issuance clear of the limit of [50 certificates per registered domain every 7 days](https://letsencrypt.org/docs/rate-limits/), and DNS reaches a premium tenant's cluster with no provider-specific layer.
- Good, because the two points ADR 0004 left open on RKE2 are answered: Traefik's `RateLimit` can group by a header or by host, and its counters are [per instance unless Redis is configured](https://doc.traefik.io/traefik/reference/routing-configuration/http/middlewares/ratelimit/).
- Bad, because the decision goes against the result of ADR 0003's rule: by the score the gateway would be Envoy Gateway, 30 points ahead on the evidence-only comparison, and the platform runs Traefik with a team-written validator for reasons that the score does not hold. The capability map of ADR 0003 then records a verdict taken against its own rule, and that rule has no words for one yet.
- Bad, because the reasons for the choice rest partly on what is not known: UNVERIFIED: whether Envoy Gateway runs on RKE2, and a confirmed support contract for it (a vendor is listed; its terms are not in the research). A source on either removes a reason on record, and the decider then confirms or changes the choice.
- Bad, because the gateway's half of the check is code the team writes, patches and keeps available on the path of every request; the edge is as available and as fast as the validator, and UNVERIFIED: its latency, its capacity and what Traefik answers when it times out.
- Bad, because Traefik v3.7 has no default for a whole gateway: a route without the validator filter is open at the edge, and the control is an admission policy and the service's own check. A filter on a listener exists only [from v3.8, in the Experimental channel](https://raw.githubusercontent.com/traefik/traefik/v3.8/docs/content/reference/routing-configuration/kubernetes/gateway-api.md), which [AKS's managed CRDs do not allow](https://learn.microsoft.com/azure/aks/managed-gateway-api).
- Bad, because the middlewares are named from inside each HTTPRoute and are Traefik's own objects: the only standard hook in the Gateway API is [Experimental](https://gateway-api.sigs.k8s.io/geps/gep-1494/), and an exit edits every route, where the alternative's policies sit outside the routes.
- Bad, because "on every target" is an intent, not a verified property. UNVERIFIED: whether SUSE's support covers the bundled Traefik with the Gateway provider enabled and customised values; whether Traefik v3.7 runs with the Gateway API CRDs that AKS and GKE manage; on AKS self-managed Gateway API implementations [are not supported by AKS](https://learn.microsoft.com/azure/aks/managed-gateway-api).
- Bad, because a ListenerSet, which custom domains per tenant namespace need, is supported only from Traefik v3.8, a release candidate when the research was done.
- Bad, because the identity verdict depends on on-prem tenants: without them the native identity services lead by 15 points and win the tie on operational gain, since Keycloak's exit-cost score rests on no finding.
- Bad, because the platform team runs the identity provider that holds every user and credential, with its database and its patches ([Keycloak 26.8.2](https://www.keycloak.org/2026/11/keycloak-2682-released) alone resolves 33 security issues), on cloud too, where a provider would run one.
- Bad, because with one realm every tenant shares one issuer and one set of signing keys, so the `tenant` claim is the only separator between tenants; UNVERIFIED: how many organizations and linked identity providers one realm carries, and so whether it carries the planned scale.
- Bad, because enterprise single sign-on is outside what can be called verified until the way `tenant` is set for a brokered user is known; the chapter ships it marked "not verified".
- Bad, because every tenant namespace gets an egress rule to Keycloak, and a premium tenant that stays in the shared realm makes its dedicated cluster depend on a Keycloak on another cluster for its keys.
- Bad, because a DNS record is written for every tenant at onboarding, the DNS-01 challenge gives cert-manager write access to a DNS zone, and each premium tenant's certificate counts against the issuer's weekly limit on the base domain.
- Bad, because local limits are per instance and therefore approximate, on RKE2 per node, because the bundled Traefik runs as a DaemonSet; exact limits add Redis, whose licence, maintenance and support are not in the research.
- Neutral, because ADR 0003 still lists Envoy Gateway's verdict as conditional on its licence; this topic's research finds that the repository lists Apache-2.0, and by the gate's wording its entry becomes "passed with a flag"; that edit to ADR 0003 and its chapter is applied when this topic is built.
- Neutral, because the proof covers the shared tier on vanilla Kubernetes with Traefik from its upstream chart: RKE2's bundled Traefik, certificates, DNS, a premium tenant's cluster, brokering to a customer's identity provider, Envoy Gateway and every cloud service are not exercised by it.

### Confirmation

- `task ref:identity`, run on the machine `cad`, passes every check of `reference/identity/check.sh`, after its preflight and three bounded waits; a preflight failure stops the run as a setup error, not as a failed assertion. It passed on 2026-12-21 (26 of 26 assertions) with the tenant ids set by `IDENTITY_TENANT_A=idr-acme IDENTITY_TENANT_B=idr-globex`; with the default ids `acme` and `globex` it stops at the preflight wherever `tenant-acme` and `tenant-globex` belong to another piece, as they do after `task ref:control-plane`. With those ids it passed on 2026-12-26 at commit `a08799e`, 26 of 26, on a profile where they were free. The tenant namespaces run under the full baseline of ADR 0004, egress deny included. The `401` and `403` at the edge are the sample validator's answers, so the checks prove the sample and Traefik's mechanism at the pinned version:
  - A1, A1b, A1c: a user token and a machine token of a tenant on that tenant's host get `200`, and the service receives the token and the tenant header;
  - A2, A2b, A2c: the same tokens on the other tenant's host get `403` from the validator;
  - A3: no token gets `401` from the validator;
  - A4 with its controls A4c and A4d: a valid token with no `tenant` claim gets `403`;
  - A5: a token signed by another realm that carries the id of the host's tenant gets `401`;
  - A6: on a route with no validator filter the request reaches the service, which refuses it on its own;
  - A7: a client-supplied `X-Tenant-Id` is replaced, and a client-supplied `X-Forwarded-Host` does not change the host the validator compares. A7 still passes with `trustForwardHeader: true`, because the entry point's default stops the header first: it does not show that the option is unset;
  - A8: called directly, the service itself answers `200`, `403`, `401`, `403`, after fetching the issuer's keys under the egress deny;
  - A9 with its control A0: a caller outside the tenant's namespace cannot reach the service directly (curl exit 28);
  - A12 with its control A0b: from a tenant's namespace, Keycloak's key address answers and any other namespace does not;
  - A13, A14, A15 with their control A13c: an expired token, a token for another audience and a token of another issuer, each signed by a trusted local key, get `401`;
  - A16 with its control A1: a token whose signature was changed gets `401`;
  - A10: one tenant over its rate limit is refused by Traefik while the other still gets `200`;
  - A11: a user cannot change their own `tenant`;
  - A17: with the validator scaled to zero, a request with a valid token gets `500` and never a 2XX, nothing reaches the service, and the edge serves again once the validator is back.
- The result is recorded in `reference/identity/RESULTS.md`, with the versions as installed, the tries each wait needed, the three predicted behaviours, each observed (the `429`, the validator's headers reaching the client, the route without a filter), four observations that are recorded and not asserted, and the outcome of `check.sh` against four deliberate misconfigurations; the time the edge takes to answer while the validator is absent is among the observations.
- Review of every new tenant: its `HTTPRoute` host and its namespace carry the same tenant id, and its route starts with the `ForwardAuth` filter.
- Review of every service: it validates issuer, audience and expiry, requires `tenant`, and compares it with its own tenant.
- Before adoption: the role of validator owner is assigned beyond the proof, and the validator's availability target and latency budget are set; a load test sets the number of standard tenants per stamp, provisionally 50; on RKE2 the Gateway provider is enabled on the bundled Traefik and SUSE is asked whether its support covers that configuration; the Gateway API CRDs are checked on AKS and GKE; a support source is named for Keycloak (rule step P5 of ADR 0003); Redis, ExternalDNS, MetalLB and k8gb pass the gate of ADR 0003 before any of them is used.
- `task content:lint` passes on the chapter and this ADR.

## Pros and Cons of the Options

### Gateway and service enforcement

- Good, because each layer covers the other's failure: a caller inside the cluster that skips the gateway still meets the service's check, and a service with a mistake is still behind the gateway's.
- Good, because requests with no valid token are refused before they reach a tenant's Pods.
- Bad, because no source requires the gateway's half: it is the decider's choice, every service still carries validation code in three language stacks, and the choice of gateway narrows to those that can check a token or call something that does.

### Service-only enforcement

- Good, because any conformant gateway will do, including the one each platform bundles; it is what the project plan's proof describes, and it is the half the sources point to.
- Bad, because requests without a valid token reach every tenant's Pods, and one mistake in one service opens one tenant.

### Gateway-only enforcement

- Good, because services need no token code.
- Bad, because it rests on the network path alone: a NetworkPolicy isolates only where the [network plugin enforces it](https://kubernetes.io/docs/concepts/services-networking/network-policies/), and Google requires the [signed token to be validated](https://docs.cloud.google.com/iap/docs/signed-headers-howto) because identity headers are forgeable when the proxy is bypassed.

### Envoy Gateway (open source)

- Good, because the research documents token validation, authorisation on a claim and a [rate limit per claim value](https://gateway.envoyproxy.io/docs/tasks/traffic/global-rate-limit/) in its open-source edition, with `401` and `403` for the two main refusals, and nothing else sits on the path of a request.
- Good, because by ADR 0003's rule it is the gateway the score gives: 30 points ahead of Traefik on the evidence-only comparison (315 against 285).
- Good, because its `SecurityPolicy` and its rate-limit policy [attach from outside the route](https://gateway.envoyproxy.io/docs/concepts/gateway_api_extensions/backend-traffic-policy/), a policy on the Gateway covers every route under it, and a rate limit set there is [still counted per route](https://gateway.envoyproxy.io/docs/tasks/traffic/local-rate-limit/).
- Bad, because its on-prem score rests on an unverified fact, a minor is [supported for 6 months](https://gateway.envoyproxy.io/news/releases/), RKE2's documentation [names only Traefik](https://docs.rke2.io/networking/networking_services) for Gateway API, its support path is a self-reported vendor listing with no terms in the research, and several of its refusals are predictions that nothing has confirmed: the proof does not exercise it.

### Traefik Proxy (open source) with ForwardAuth to a validator

- Good, because it is the RKE2 default, supported by SUSE as the ingress controller, MIT-licensed with the licence file read, and enabled for Gateway API on RKE2 by a documented setting.
- Good, because with a validator the team writes, the refusals are the validator's own answers, the validator is told the request's host and not one the client claims, and its tenant header replaces what the client sent.
- Good, because its `RateLimit` groups by a header or by host and shares counters through Redis in the open-source proxy.
- Bad, because it is 30 points behind Envoy Gateway on the evidence-only comparison of ADR 0003: choosing it is a choice against the score.
- Bad, because the proxy cannot validate a JWT itself: every request goes to a second component that the team writes and keeps available, and Traefik answers `500` when it cannot reach it.
- Bad, because middlewares are named from inside each HTTPRoute and attach to routes only: every protected route names the implementation, and v3.7 has no default for a route without one.
- Bad, because the ready-made validators do not fit: oauth2-proxy [documents no comparison of a claim with a value of the request](https://oauth2-proxy.github.io/oauth2-proxy/configuration/alpha-config), and Traefik plugins are ["currently experimental"](https://doc.traefik.io/traefik/v3.7/reference/install-configuration/experimental/plugins/).

### Traefik Hub (commercial)

- Good, because its JWT middleware validates claims with expressions and forwards them as headers, and it has a distributed rate limit.
- Bad, because it is a commercial product with [no published price](https://traefik.io/pricing), whose licence terms, conformance and support on RKE2 are UNVERIFIED: three of its five scores would rest on no finding, so it is not eligible.

### Istio, self-installed, as a gateway

- Good, because it is CNCF Graduated and checks JWT claims in open source.
- Bad, because under an allow policy a request with no token [gets `403`, not `401`](https://istio.io/latest/docs/tasks/security/authorization/authz-jwt/), and rate limits go through an API that ["exposes internal implementation details that may change at any time"](https://istio.io/latest/docs/tasks/policy-enforcement/rate-limit/); its licence is not in the research.

### kgateway

- Good, because it validates JWTs and applies CEL rules to their claims, and no finding speaks against it.
- Bad, because it is a [CNCF Sandbox](https://www.cncf.io/projects/kgateway/) project, which the scale of ADR 0003 places one point below a project with no CNCF level and which obliges a written fallback, and because its rate limiting, its header handling and the way its policies attach are not in the research.

### NGINX Gateway Fabric

- Good, because it is conformant and Apache-2.0, with its maintainer linked for support.
- Bad, because ["JWT authentication requires NGINX Plus"](https://docs.nginx.com/nginx-gateway-fabric/traffic-security/jwt-authentication/), a commercial data plane whose price, terms and claim checks are not in the research, so it is not eligible for this use.

### Cilium Gateway API

- Good, because it is CNCF Graduated and passes the core conformance tests.
- Bad, because it needs Cilium to replace kube-proxy, and its Gateway API page documents no JWT validation, external authorisation or rate limiting.

### The provider's own gateway on cloud and an open one on-prem

- Good, because the provider supports and operates it on cloud.
- Bad, because the gateway that AKS installs by default on new Automatic clusters from 1.36, the application routing implementation, has [no Istio CRD support, no `EnvoyFilter` and no local or global rate limiting](https://learn.microsoft.com/azure/aks/app-routing-gateway-api#limitations), so it can neither validate a token nor limit per tenant, which leaves Application Gateway for Containers as the only AKS candidate.
- Bad, because neither provider's gateway binds a host to a claim: Application Gateway for Containers validates tokens [in preview](https://learn.microsoft.com/azure/application-gateway/for-containers/jwt-validation) and leaves authorisation to the application, the GKE Gateway [lists no JWT feature](https://docs.cloud.google.com/kubernetes-engine/docs/how-to/gatewayclass-capabilities), and its [Service Extensions](https://docs.cloud.google.com/kubernetes-engine/docs/how-to/configure-gke-service-extensions) run the team's own check and are in Preview.
- Bad, because their rate limits cannot be keyed on a token claim and are counted per edge location or [per region, approximately](https://docs.cloud.google.com/armor/docs/rate-limiting-overview), and the platform carries two implementations (345 or 330).

### Istio in the provider's managed form on cloud and self-installed Istio on-prem

- Good, because the [AKS Istio add-on](https://learn.microsoft.com/azure/aks/istio-gateway-api#limitations-and-considerations) offers Gateway API ingress with Istio's policy objects.
- Bad, because it is not scored: [Cloud Service Mesh](https://docs.cloud.google.com/service-mesh/docs/overview) is documented for its Istio APIs, not as a Gateway API gateway at the edge, and the one GatewayClass tied to the mesh by name is [in Preview](https://docs.cloud.google.com/kubernetes-engine/docs/concepts/gateway-api); it would share Istio's `403` for a missing token and its rate limits through `EnvoyFilter`, which Azure support does not cover.

### An API-management layer in front

- Good, because Azure API Management validates tokens of any OIDC issuer and [limits by an arbitrary key](https://learn.microsoft.com/azure/api-management/rate-limit-by-key-policy).
- Bad, because it is a further product per provider on top of a gateway, with counters per gateway, and its self-hosted gateway needs a connection to Azure; for Apigee, token verification and a keyed limit are UNVERIFIED (the [policies its operator lists](https://docs.cloud.google.com/apigee/docs/api-platform/apigee-kubernetes/apigee-apim-operator-add-policies) include neither).

### Keycloak on every target, one realm, a flat tenant claim, one organization per tenant

- Good, because the gateway and every service trust one issuer and one key set, and a new tenant is an organization, not a realm.
- Good, because organizations carry the customer's own identity provider and its e-mail domains.
- Bad, because all tenants share signing keys and realm settings, a domain can belong to one organization only, neither the number of organizations a realm carries nor the way the claim is set for a brokered user is in the research, and no other open identity provider was compared with it.

### Keycloak with the organization claim as the tenant claim

- Good, because the claim follows the membership with no second attribute to maintain.
- Bad, because the sources read give it two shapes (a list of names, a map keyed by alias; the proof saw a list of aliases with Keycloak 26.8.2), it needs a scope the client must request, and it is Keycloak's own format in every service.

### Keycloak with one realm, or one Keycloak, per tenant

- Good, because users, keys and settings are isolated per tenant.
- Bad, because the gateway and every shared component need one issuer and one key set per tenant; one Keycloak per tenant adds a database and an upgrade per tenant. Its scale is as undocumented as the single realm's: the only figure is a [2019 mailing-list report](https://lists.jboss.org/pipermail/keycloak-user/2019-October/019579.html) of degradation beyond about 100 realms.

### Application-based authorisation

- Good, because it is the alternative to a tenant claim that [Microsoft's guidance names](https://learn.microsoft.com/azure/architecture/guide/multitenant/approaches/identity#authorization), and it serves a person who works in several tenants.
- Bad, because with no tenant in the token the gateway can bind nothing and has no tenant key for its limits, so enforcement falls to the service alone, and every service needs the store of access records.

### The provider's customer identity service on cloud and Keycloak on-prem

- Good, because the provider runs the service that holds users and credentials.
- Bad, because the issuance side is provider machinery to rewrite on exit, Identity Platform [exports only scrypt password hashes](https://firebase.google.com/docs/cli/auth), and with on-prem tenants the team runs Keycloak anyway (275 against 335).
- Bad, because the contract does not carry over as it is: on Identity Platform the audience [must be the project ID](https://firebase.google.com/docs/auth/admin/verify-id-tokens) and the keys are published as x509 metadata, and on Entra External ID a directory-extension claim is emitted as [`extn.<attributename>`](https://learn.microsoft.com/entra/identity-platform/optional-claims).
- Bad, in the form with one Identity Platform pool and a custom claim, because the customers' sign-on providers are then project-level and not isolated, and project-level tokens reusable across services are called ["a security risk"](https://docs.cloud.google.com/iap/docs/external-identities).

### The customers' own Entra directories as issuers

- Good, because the customer's administrators keep control of sign-in in their own directory.
- Bad, because it covers only customers on Entra, the tenant is a `tid` GUID the platform must map and allow-list, and the issuer differs per customer.

### One Entra tenant per customer

- Good, because each customer's users sit in a directory of their own.
- Bad, because it exists on Azure only, is bounded by [200 tenants per creating user](https://learn.microsoft.com/entra/identity/users/directory-service-limits-restrictions#overview), and the research found no source that recommends it for a SaaS platform.

### A subdomain per tenant, with a DNS record per tenant host

- Good, because the right cluster is reached before any token is read, the tenant's address stays when it changes cluster, and no step depends on how a wildcard record and an explicit record interact.
- Bad, because a record is written per tenant, a wildcard certificate needs the DNS-01 challenge and write access to a DNS zone ([narrowed by delegating the challenge record](https://cert-manager.io/docs/configuration/acme/dns01/)) and covers one label only, and each dedicated cluster needs a certificate of its own.

### Stamp-based wildcard subdomains

- Good, because it is the pattern [Microsoft recommends for several stamps](https://learn.microsoft.com/azure/architecture/guide/multitenant/service/front-door), with one wildcard record and one wildcard certificate per cluster and no per-tenant DNS work.
- Bad, because the cluster's name is part of every tenant's address, which changes when the tenant moves to another cluster or tier.

### A path prefix per tenant

- Good, because one host and one certificate serve everyone.
- Bad, because only a layer that reads paths can send a premium tenant to its own cluster.

### A request header, a query string or an API key

- Good, because it needs no DNS or certificate work.
- Bad, because custom headers ["aren't useful where HTTP GET requests are issued from a web browser"](https://learn.microsoft.com/azure/architecture/guide/multitenant/considerations/map-requests), and the client chooses the value.

### The claim only, on one host

- Good, because the token is the only source of the tenant.
- Bad, because the token must be read before routing: Azure Front Door's [token check](https://learn.microsoft.com/azure/frontdoor/authentication-policy) covers Entra issuers only and does not route on a claim, and the research shows no Google load balancer that does.

### The provider's global layer, a regional gateway of the provider, or k8gb in front of the clusters

- Good, because it adds an edge firewall and failover between regions or sites, and Application Gateway v2 [routes by host name](https://learn.microsoft.com/azure/application-gateway/multiple-site-overview) to a pool per cluster.
- Bad, because its objects and limits are provider-specific (Front Door Premium: [500 custom domains and 200 routes per profile](https://learn.microsoft.com/azure/azure-resource-manager/management/azure-subscription-service-limits#azure-networking-limits); a Google multi-cluster Gateway only [within one project and one VPC](https://docs.cloud.google.com/kubernetes-engine/docs/how-to/enabling-multi-cluster-gateways)), k8gb's licence is not named in the research, and none of them is needed to reach a tenant's cluster.

### Forward the caller's token, with one audience for the platform

- Good, because it needs no further component and each service validates the same token with the same configuration.
- Bad, because Microsoft's rule is that an API accepts only tokens that [carry its own audience](https://learn.microsoft.com/entra/identity-platform/access-tokens#validate-tokens): with one audience, any service that receives a caller's token can present it to any other service of that tenant.

### A new token per hop by token exchange, with an audience per service

- Good, because a token then works at one service only: the [On-Behalf-Of flow](https://learn.microsoft.com/entra/identity-platform/msal-authentication-flows#on-behalf-of-obo) on Entra, the [standard token exchange](https://www.keycloak.org/2025/04/keycloak-2620-released.html) in Keycloak.
- Bad, because every hop calls the issuer, and how it is configured per service and what it costs are not in the research.

### The calling service's own identity

- Good, because it needs no token of the user: a machine client with a hardcoded `tenant` claim.
- Bad, because the user's identity is lost, and Microsoft's guidance speaks against application permissions where an API acts for a user.

## More Information

- Chapter: [Identity and routing](/01-multi-tenant/identity-routing.mdx), with both score sheets, the gate for every component, the basis of every score, the evidence-only comparison and what the one research gap left would give.
- Runnable proof: `reference/identity/`, task `ref:identity`; run on 2026-12-21, result in `reference/identity/RESULTS.md`.
- Related: [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md) (the rule, its criteria and the tie it left to this topic for routing alone; this ADR decides the gateway against the rule's result, and the capability map gains that verdict, marked as such, and a row for the identity provider, edits to ADR 0003 and its chapter that are applied when this topic is built, see [the chapter](/01-multi-tenant/agnostic-vs-native.mdx)); [ADR 0004](/adr/0004-tenancy-model-and-compute-isolation.md) (tenant namespaces, the NetworkPolicy baseline, the rate-limiting hand-off, Kyverno); [ADR 0005](/adr/0005-tenant-data-isolation-model.md) (tenant data, and the tenant context where there is no caller).
- Revisit the decision when:
  - a source or a test shows Envoy Gateway running on RKE2 beside or instead of the bundled Traefik, or a support contract for it is confirmed (a reason on record for the choice falls, the score already gives Envoy Gateway, and the decider confirms or changes the choice);
  - a source shows that Envoy Gateway cannot run on RKE2 (the score then gives Traefik, and the choice no longer stands against it);
  - the team cannot own the validator at the service level of the edge, or its extra call does not fit a latency budget (Envoy Gateway; or, to keep the bundled Traefik on RKE2, the tenant check in the service only, or Traefik Hub once its terms are known);
  - a default that closes every route is required at the gateway itself, or standard tenants need custom domains before Traefik v3.8 is shipped (Envoy Gateway, after its installation is checked on AKS, GKE and RKE2 and a support contract is confirmed);
  - no tenant will run on-prem in the planning horizon (both sheets are re-scored: the identity provider turns native, and the operational reasons for Traefik, which are about RKE2, no longer apply, while Envoy Gateway stays ahead of the provider's own gateways and of Traefik);
  - the provider's identity service is chosen on a cloud (the shape of the contract stays; issuer, audience, key format and possibly the claim's name change, and the configuration of the validator and of the services is rewritten);
  - a customer requires its own Entra directory as the issuer (a multi-tenant application with a `tid` allow-list for that tenant);
  - a premium tenant's contract requires its own signing keys, policies or identity store (a realm or a Keycloak of its own);
  - a contract defines an exact request quota (shared counters through Redis, after the gate is applied to it);
  - a service must not be able to act as the user at another service (an audience per service, with token exchange);
  - a service mesh is adopted (Istio as the gateway too);
  - an API-only product must keep one host name (routing on the claim, which among the candidates the research shows for Envoy Gateway; on Azure it also shows [an Istio Gateway API ingress that routes on a claim](https://learn.microsoft.com/azure/application-network/traffic-management-use-cases#implement-jwt-claim-based-routing), in a product in preview);
  - there is more than one shared cluster per environment, or the weekly bound on premium certificates matters (stamp-based wildcard subdomains);
  - an edge firewall or failover between regions is required (the provider's global or regional layer, or k8gb, as overlay objects in the lock-in register);
  - a person must work in several tenants (application-based authorisation for that product), or tokens must be revocable at once;
  - Traefik or Keycloak changes licence, maintenance or support, or a research gap below is closed.
- UNVERIFIED: the validator's latency and capacity, and the status Traefik gives when the validator times out; whether a forged `X-Forwarded-Host` passes when the entry point trusts a load balancer's addresses; whether SUSE's support covers the bundled Traefik with the Gateway provider enabled and customised values, and which Gateway API version it serves there; whether Traefik v3.7 runs with the CRDs that AKS and GKE manage, and what GKE 1.36 and 1.37 install; any limit on routes and middlewares in Traefik; what gives the nodes of RKE2's bundled Traefik one address; the price and terms of the maintainer's support; the licences of Redis, ExternalDNS, MetalLB, k8gb and Istio; whether Envoy Gateway runs on RKE2 beside or instead of the bundled Traefik, whether it runs with Standard-channel CRDs only and beside AKS-managed and GKE-managed CRDs, the definition of its policy target reference in its API reference (the concept and task pages were read, that definition was not), its refusals that no source documents, and the terms of the vendor support its site lists; kgateway's rate limiting, header handling and policy attachment; how the tenant is set for a user who signs in through a customer's identity provider, how many organizations and identity providers one realm carries, which Keycloak minors receive fixes and a vendor support source on the three targets; any open identity provider other than Keycloak; a NetworkPolicy rule to a Keycloak on another cluster; that an explicit DNS record takes precedence over a wildcard, and the cert-manager release for Kubernetes 1.37; a JWK-format key address for Identity Platform and the claim name of a custom attribute in an Entra External ID token. The chapter marks each where it is used. Closed by the proof of 2026-12-21, at Traefik v3.7.19 and Keycloak 26.8.2: the host Traefik forwards carries the port; the `500` without the validator, the `429` of a limited request and the validator's headers reaching the client are the behaviour of v3.7.19; the `organization` claim was a list of aliases, present only with the scope.
