# The fence around a tenant's Application

`tenant-fence.yaml` is a ValidatingAdmissionPolicy for everything that Argo CD's application controller creates or
changes. A tenant's Application holds two charts, the platform's tenant chart and the product's. The release
writer checks the product chart when it writes a release file; Argo CD renders it again at every later state of the
tenant. So the check at the writer can be passed by a chart that shows something else later, and the AppProject lets
a tenant's Application write in `data` and `provisioning`, where the credentials of all tenants are within reach.

**It checks contents, not only names**: both charts are in one Application, so the tracking id does not say which one
an object is from, and the later one wins if both render it. Whatever has the name of a platform object has to be
what the tenant chart makes. In the tenant's own namespace a product may have its own kinds; the platform's kinds
there only under the platform's names.

| File | Holds |
|---|---|
| `tenant-fence.yaml` | The policy, its binding, and the ConfigMap `argocd/tenant-fence` with the platform's values |
| `fence.check.mjs`, `eval/` | W1 to W4, part of `task charts:check`. The expressions run in the API server's own code (`k8s.io/apiserver` 0.37.0) on what the tenant chart renders in every state, and on the same objects with one thing changed |
| `check-live.sh` | The cases for the cluster, for `reference/gitops/bootstrap/check.sh`. **Not run yet** |

**A change of the tenant chart that the fence would refuse fails `task charts:check`** (W1), not a sync on the cluster.

## Why the tracking id can be trusted

Read in the source of Argo CD v3.6.7, the version of `versions.sh`; not tried on a cluster.

- The repo-server sets the annotation on every rendered object, over what the chart put there (`reposerver/repository/repository.go`, `SetAppInstance` in the loop over the targets; `util/kube/kube.go`, `SetAppInstanceAnnotation`: `annotations[key] = val`). Annotations that it cannot read are an error. Lists are taken apart first.
- The controller sets it again when it fills in or removes a namespace (`controller/state.go`, `NormalizeTargetObjects`), and for hooks before a deletion (`controller/hook.go`).
- Apply, server-side apply, replace and create send that same object (`gitops-engine/pkg/sync/sync_context.go`, `applyObject`). For Roles and RoleBindings `kubectl auth reconcile` runs first and keeps the annotations of the living object: then the id is the older one, and a wrong one is refused.
- A hook with `generateName` gets its name after the tracking id, so the policy compares kind and namespace with the id, not the name.
- **It holds for the method `annotation`**, the default. With `label` there is no annotation and everything is refused. CRDs get none; the AppProject allows none.
- Not covered: `argocd-server`, which acts for a signed-in person with another account; a destination in another cluster, where Argo CD has another name; impersonation, which is off.

## Limits

- *Cost*, in the units of CEL, on the dearest object of the chart (the provisioning Job with the longest id): 29,753 of 10,000,000 for the policy, 27,198 of 1,000,000 for the dearest expression. W4 fails above a tenth of either.
- *The premium tenant's `Cluster`* has a list of what may not be there, because CloudNativePG fills in fields of its own. A server that a recovery made keeps its bootstrap, which is not looked at.
- *`ResourceQuota` and `LimitRange`* are checked by name only: a product chart can still give its own tenant another quota.
- *Extensions* of a database come from the list `extensions` in the ConfigMap. It is empty.
- The volumes and the Pod that will carry the files of a move are not made by the tenant chart yet, and the policy refuses them until they are.
- **Applications of other proofs.** `tenant-gp-*` and `tenant-rec-*` have charts of their own and would be refused. While such a proof runs it names its beginning in the ConfigMap: `kc -n argocd patch configmap tenant-fence --type merge -p '{"data":{"proofs":"tenant-gp-"}}'`, and empties it at the end. An Application whose name does not begin with `tenant-` passes; the AppProject `tenants` has none.
- The later goal is the product as an Application of its own, in a project without `data` and `provisioning`.
