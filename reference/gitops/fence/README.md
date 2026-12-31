# The fence around a tenant's Applications

Two policies. `tenant-fence.yaml` looks at what Argo CD's own account writes, `product-fence.yaml` at what it writes as the
account `product-deployer` of a tenant's namespace, for the product's own Application `tenant-<id>--product`. Which account
it is comes from the AppProject (`destinationServiceAccounts`), with Argo CD's impersonation, on and enforced since the split.

`tenant-fence.yaml` is a ValidatingAdmissionPolicy for everything that Argo CD's application controller creates or
changes with its own account: the platform's part of every tenant. That Application writes in `data` and `provisioning`, where the
credentials of all tenants are within reach, and its chart comes from the platform repository, which is not verified. So the policy guards
against a changed platform chart.

**The principle: nothing is listed as forbidden.** Every object has to be what the tenant chart makes, field by field. The kinds that
only a product has are refused like any other: **if impersonation is ever switched off, a product's objects arrive as the controller's, and are refused, not let through.**

| File | Holds |
|---|---|
| `tenant-fence.yaml` | Two policies with their bindings, and the ConfigMap `argocd/tenant-fence` with the platform's values. `tenant-fence` looks at what is made or changed, `tenant-fence-delete` at what is deleted |
| `product-fence.yaml` | One policy with its binding, by hand, for the users `system:serviceaccount:tenant-*:product-deployer`: see "The product's own Application" |
| `generate.mjs` | Writes the middle part of the policy from the tenant chart, rendered in every state: for each object, the whole forms that it may have |
| `lib.mjs`, `cnpg-filled.json` | The schemas of the pinned versions, and the defaults that the API server and CloudNativePG add |
| `fence.check.mjs`, `eval/` | W0 to W9, part of `task charts:check`. The expressions run in the API server's own code (`k8s.io/apiserver` 0.37.0) |
| `fill-cnpg.sh`, `fill-cnpg.mjs` | Make `cnpg-filled.json` again, with the operator's own code at the version of `versions.sh`; `--check` only compares |
| `check-live.sh` | B20 to B24 of `reference/gitops/bootstrap/check.sh`; results in its `RESULTS.md` |

**After a change of the tenant chart**: `node reference/gitops/fence/generate.mjs`. Without it `task charts:check` fails
(W0, W1). The Job in `provisioning` is written by hand, because its arguments are partly free.

**After a new version of CloudNativePG** `task charts:check` fails too, and names the command: `bash reference/gitops/fence/fill-cnpg.sh`, then `generate.mjs`. Read what changed before you commit it: each new field is one that the fence will admit on a premium tenant's server.

**What only the cluster knows** is what the API server writes into an object before admission. On 2026-12-25 it was one field more than the offline objects had, `manualSelector: false` in every Job, and the policy refused them all (`reference/gitops/bootstrap/RESULTS.md`). So after a new version of Kubernetes run B20 before a tenant is synced.

**W6 looks from the other side.** It takes every field that the schema of a kind knows, sets it on the chart's object, changes it or takes it
out, one at a time (39,610 changes, the objects with logins among them), and expects a refusal, but for a short list with the reason beside each.

**OpenBao.** The ConfigMap holds its address, the Secret with its CA and the CA itself (`openbaoAddress`, `openbaoCaSecret`, `openbaoCaBundle`). A tenant's store has exactly this address and this CA, and a Job that signs in names the CA and mounts that Secret. So no chart can send a sign-in elsewhere, or have the check done with another CA.

**A Role that changes under its name.** Before Argo CD applies a Role or a RoleBinding it runs `kubectl auth reconcile` (`gitops-engine/pkg/utils/kube/resource_ops.go`, `ApplyResource`). That adds the new rights to the living object, each as a rule of its own, and takes none away; the apply after it makes the object what the chart says. The policy is asked about both. So for such a Role it does not ask for one form: `secretForm` says which Secrets it may open, and `ownSecrets` that it does nothing else, in however many rules. If the apply fails, the Role keeps the old names beside the new ones until the next sync. In the tenant's namespace these are `provision-tenant-<id>` and `ca-reader-<id>` of a premium tenant, which change when `databaseServer` does. In `data` they are `provision-tenant-<id>`, which changes with every list of logins that names a new one (seen on 2026-12-27: the first list of a living tenant was refused, and its sync ended after ten tries), and `move-tenant-<id>--owner`, which changes only if the owner's Secret does while the account of a move is there. Every other Role has one form, and W1 fails when that is no longer so: it sends what the merge makes from every state of a tenant to every other.

**From the published chart to this one.** `published-chart/` is the tenant chart of commit e7e647c, whole, as test data: W1 takes every object from every state under it to every state under the present one. One RoleBinding loses a subject on that way, `provision-tenant-<id>` in `data`, which also had the account of a move. That passes, because the merge writes only when it has something to add (`ReconcileNone` in `k8s.io/component-helpers`, `auth/rbac/reconciliation`), and the apply sends the one account that stays. So the policy does not know the old form, and refuses it from anybody. **On the way back it is refused**: with the published chart and this fence no tenant gets its second account, so chart and fence go back together. When an installation runs another chart, `published-chart/` becomes that one.

**An upgrade of an installation: chart and fence go together.** The fence admits the objects of one tenant chart.

1. See that no tenant is on the move: none `departing` or `arriving`, no rehearsal, no list of logins that waits. Begin none until step 3 is done.
2. Replace the fence, then the chart, one right after the other. In this order a living tenant's way to the new chart passes (W1). Between the two an onboarding or the account of a move is refused, because the fence does not know the old form.
3. Look at every Application `tenant-<id>` for `tenant-fence:` in its message, and start one sync by hand where a tenant was stopped.

**The way back takes both back**, for the same reason, and also with no move under way. **It is closed once a tenant has a list of logins**: the chart before renders no file with that field, not even one that closes the tenant, and no list goes back to none. So turn `logins.enabled` on only when the new pair is there to stay. These steps are read from the policy and its offline checks; no installation has been upgraded on a cluster.

**After the policy was replaced because it refused something**, a tenant that it had stopped does not go on by itself. Argo CD gives up after ten tries, some 15 minutes, and does not try the same commit again. `tenant-manager` reports a list of logins that waits (`logins-late`). Start one sync of its Application `tenant-<id>` by hand; seen on 2026-12-27, when the policy refused the changed Role of a tenant's logins.

**What outlives an Application.** Six objects of the tenant's namespace carry `Prune=false,Delete=false` and `IgnoreExtraneous`: `default-deny`, the quota, the limits, the account `product-deployer`, and the RoleBindings `product-deployer` and `tenant-manager-pods`. The policy knows them by name and gives the second mark to no other object but the Namespace. At a purge the first three lose both marks; the namespace takes the other three along.

**The logins of the releases** (ADR 0014). Their number is free, so three things are by hand. `releaseNamed` and `release` take the number from the object's own name, only in the form of the tenant file; every other place in the object has to have the same one. `loginNames` holds, of the owner's `inRoles`, those that are a login of this tenant by its whole name; the generated rule asks that the list *is* that one. The Secrets that the provisioner may read are held to the same form by `secretForm`, above. So a login of another tenant, `pg_signal_backend` or `shared-ca` in one of them is refused, and `acme-1-6` is not a release of `acme`. The label `tenant.cad/logins` is eight hex digits, on a Job and on `db-credentials` only, and `tenant.cad/logins-request`, the change that the list is from, on a Job only. In a file at most twelve logins; the cost of that is in W4. **A login that leaves has no mark**, so `tenant-fence-delete` lets Argo CD delete it, and that policy did not change.

**The Job of a stop** (`move-<id>--out-<n>`) first waits until no Pod of the tenant is left. So its deadline is 17,100 s, 14,400 and the longest wait, 2,700; `--pods-wait-seconds` is a whole number from 0 to 2,700, the value of this cluster. And it has one `podFailurePolicy`, exit code 12 ends it. Beside that Kubernetes sets `podReplacementPolicy: Failed`, the only value it then allows, and the policy wants it there and `TerminatingOrFailed` for every other Job.

## The product's own Application

What the account may touch is a right: eight kinds in its own namespace, five verbs (`../bootstrap/manifests/tenant-access.yaml`). Rights know no names and no contents, so `product-fence` says:

1. It makes, changes and deletes only objects with the mark of this tenant's `--product` Application, the living object included. So nothing of the platform, of the database operator or of a person.
2. A Service has the closed list of fields of `tenant-fence`, word for word, and is `ClusterIP`.
3. No Pod has a label of `cnpg.io/`.
4. No owner, finalizer, hook or sync option. No owner and no finalizer in the template of its Pods either, nor in that of the Jobs that a CronJob makes.
5. No Pod runs as `product-deployer`, `tenant-secrets` or `tenant-*`, and no account of the product has such a name.
6. No Pod has a `priorityClassName` or a `priority`: it could push Pods of the platform, or of another tenant, out of a full node. The release writer refuses it too.

It has no ConfigMap and no exception for proofs. Its messages begin with `product-fence:`; look at them on the Application `tenant-<id>--product`, in the way of the next section. **If impersonation is switched off**, the product's objects arrive as the controller's, and `tenant-fence` refuses them, because no Application name may end in `--product` there. *What it does not stop*: a product that harms its own tenant within its own objects, or mounts any Secret of its namespace. B24 asks a cluster for it, `task ref:product-application` with a real sync; both have run (`../bootstrap/RESULTS.md`, `../split/RESULTS.md`).

## When the fence refuses a sync in the night

*What a person sees.* The tenant's Application is `OutOfSync` and its last sync `Failed`. The refusal names the rule, and Argo CD names the object:

    kubectl --context <hub> -n argocd get application tenant-<id> -o json \
      | jq '.status.operationState | .phase, .message, (.syncResult.resources[]? | select(.status == "SyncFailed") | {kind, namespace, name, message})'

Every message of this policy begins with `tenant-fence:`. The same text is in the log of Argo CD's controller (`kubectl --context <hub> -n argocd logs statefulset/argocd-application-controller | grep tenant-fence`). If **all** tenants are refused and the message speaks of a missing parameter, the ConfigMap `argocd/tenant-fence` is gone: the bootstrap's `kc apply` brings it back.

*What it means.* The refused object is as it was, and so is what comes after it in the order of the waves; what comes before it has been applied. The tenant usually goes on running. **But no later change arrives either, a suspension included**, if it needs what is behind the refused object. Look at that first if the tenant has to be closed now. If it does not close, that is a case for the emergency access of ADR 0008, not for this policy.

*What to do*, by the object:

| The object is | Most likely | Do |
|---|---|---|
| A platform object that the tenant chart does not make so, for one tenant | Its tenant file, or somebody who wrote to the platform repository. **Treat it as an attack until somebody has read the commit** | Take the commit back, keep it as evidence. Tell security |
| Of a product (`product-fence:`, on the Application `tenant-<id>--product`) | The product chart of this release. **Treat it as an attack until somebody has read the chart** | Keep the release file and the chart's digest. Bring the tenant back to the build before, as an emergency release (ADR 0009). Tell security |
| Of a product, but refused by `tenant-fence:`, for all tenants at once | Impersonation is off (`argocd-cm`) | Switch it on again; do not touch the policy |
| A premium tenant's `Cluster`, for all of them at once | A new version of the operator, or a changed value of the platform | Take the version or the value back; make the files again by day |
| A platform object, for all tenants at once | The tenant chart was changed without `generate.mjs`, or a value in the ConfigMap is not this cluster's | Take the commit of the platform repository back |

*What not to do.* Do not delete the binding, and do not add the tenant to `proofs`: either opens the way to the credentials of **all** tenants, for every chart, at the very moment when one is doing something odd. **Who may change the ConfigMap and the policies**: the cluster's administrators and the bootstrap, nobody else. A tenant's Application cannot, because the fence refuses it the namespace `argocd`. A change by hand needs a second person and is in the audit log of the API server, if that covers these objects. **`proofs` is empty outside a proof**; B20 of the bootstrap's check (`check-live.sh`) asserts it.

## Why the tracking id can be trusted

Read in the source of Argo CD v3.6.7, the version of `versions.sh`. Of what follows no run has shown more than that the policy takes and refuses objects as B20 asks for them, as the controller's account.

- The repo-server sets the annotation on every rendered object, over what the chart put there (`reposerver/repository/repository.go`, `SetAppInstance` in the loop over the targets; `util/kube/kube.go`, `SetAppInstanceAnnotation`: `annotations[key] = val`). Annotations that it cannot read are an error. Lists are taken apart first.
- The controller sets it again when it fills in or removes a namespace (`controller/state.go`, `NormalizeTargetObjects`), and for hooks before a deletion (`controller/hook.go`).
- Apply, server-side apply, replace and create send that same object (`gitops-engine/pkg/sync/sync_context.go`, `applyObject`). For Roles and RoleBindings `kubectl auth reconcile` runs first and keeps the annotations of the living object: then the id is the older one, and a wrong one is refused.
- A hook with `generateName` gets its name after the tracking id, so the policy compares kind and namespace with the id, not the name.
- **It holds for the method `annotation`**, the default. With `label` there is no annotation and everything is refused. CRDs get none; the AppProject allows none.
- Not covered: `argocd-server`, which acts for a signed-in person with another account; a destination in another cluster, where Argo CD has another name; an AppProject that names another account than the controller's for a tenant's Application (B20 compares it).

## Deletions

A deletion does not say for which Application it is asked. Read in the same source:

- `FailOnSharedResource=true` is set in the ApplicationSets, where no chart can take it away. The comparison looks at the living object of everything that is rendered, hooks included, and the sync fails before its first write if one has **another** Application's tracking id (`controller/state.go`, `controller/sync.go`).
- **It says nothing of an object without a tracking id**, such as the shared database server `data/shared` or the account `provisioner`. With Replace and Force, and for every hook, whose delete policy is `BeforeHookCreation` when it names none, Argo CD deletes the living object first and is then refused the new one. So `tenant-fence-delete` lets it delete only what has a tracking id, and nothing that is marked `Delete=false`, which are the tenants' databases.
- Sync options, hooks and owners on an object of a product are refused by the writer and by `product-fence`. That is a second line: the deletion would come before.
- Every refusal has the reason `Forbidden`. With the default, `Invalid`, `kubectl apply --force` deletes the object and makes it again.

*What is left*: the platform's chart can make Argo CD delete objects of its **own** tenant that are not marked. An object of another tenant could be deleted only if Argo CD's cache did not have it, or its tracking id, at the moment of the comparison.

## Limits

- *Cost*, in the units of CEL, on the dearest object of the chart (a Job of a move with the longest id): 35,500 of 10,000,000 for the policy, 33,400 of 1,000,000 for the dearest expression. W4 fails above a tenth of either.
- **The premium tenant's `Cluster` ties this policy to one version of CloudNativePG.** Its webhook fills in fields before admission. When a Cluster is made, all of it has to be equal to the chart's with exactly those fields (`cnpg-filled.json`, see above). When it is changed, these are only compared with the old object: `bootstrap`, `externalClusters`, `affinity`, `logLevel`, `monitoring`, `probes`, `replicationSlots`, the fields with a default in the CRD, everything under `postgresql` but the chart's own parameters, and `plugins` if they are not the chart's. **A new version of the operator that fills in one field more makes Argo CD's changes of premium servers fail** until the file is made again.
- *A recovered server*: Argo CD can make only the inert form, which CloudNativePG refuses. The recovery makes the server itself, with another account.
- *Extensions* of a database: none, because the chart declares none.
- *The folder of a move*: in `provisioning` exactly two forms are admitted, the claim `move-<id>--<run>-<number>` of the platform's class and size, and the Pod `carry-<id>--<run>-<number>` beside it. A Job mounts only a claim of its own tenant, the provisioning Job read-only. Argo CD may delete claim, Pod and Jobs at the end of a run: they have its tracking id and no `Delete=false` (W5).
- **What it does not stop**: a platform chart that renders, for its **own** tenant, an object of an admitted form at the wrong moment; the deletion of unmarked objects of its own tenant. Deletions of what Argo CD did not make, and of the tenants' data, it does stop.
- **Applications of other proofs.** `tenant-gp-*` and `tenant-rec-*` have charts or servers of their own and would be refused. Their `up.sh` names the beginning in the ConfigMap (`fence_open`, `reference/gitops/bootstrap/lib.sh`), and their `down.sh` empties it, also when it stops halfway. One proof at a time: a second one refuses to start. Between a proof that was killed and its `down.sh` the fence stays open for that beginning. An Application whose name does not begin with `tenant-` passes; the AppProject `tenants` has none.
- **It belongs to a hub with two Applications for each tenant.** On one that is not changed over yet it refuses every product. Until then such a hub has `../split/one-application/tenant-fence.yaml` (`../split/README.md`, step 0; W9).
