# The change-over: from one Argo CD Application per tenant to two

For a hub that runs already, with one Application `tenant-<id>` that holds the platform's objects and the product's. Afterwards the product has an Application of its own, `tenant-<id>--product`, in the project `products`. The Pods stay the same, no migration runs again, and there is a way back.

**How.** Argo CD writes on each object whose it is, in the annotation `argocd.argoproj.io/tracking-id`. The script shuts the hub, makes the second Applications, changes that annotation on exactly the product's objects, waits until Argo CD finds nothing to do, and opens the hub again.

| File | What |
|---|---|
| `changeover.sh` | `plan`, `apply`, `logins`, `back` |
| `plan.mjs` | The rules: what may begin, which objects, whether Argo CD agrees. Reaches no cluster |
| `plan.test.mjs`, `changeover.test.mjs`, `testkit.mjs` | Tests without a cluster, in `task release-files:check`. `testkit.mjs` is a cluster that is a file |
| `check.sh` | The proof on minikube: `application` (what RBAC, the fence and a refused commit do) and `changeover` (there, back, there again) |
| `one-application/tenant-fence.yaml` | **The fence of a hub that is being changed over: step 0 below** |
| `one-application/` | Beside it the old layout, as test data: ApplicationSets and project for `check.sh`, the older tenant chart (`tenant-chart/`) for W9 of `../fence/fence.check.mjs`. JSON, because `../bootstrap/proofs.test.mjs` counts every file with a line that begins with `kind: ApplicationSet` |

## Beforehand, by ordinary syncs

Nothing of this changes anything for a tenant. `plan` and `apply` refuse while one of the points 0 to 8 is missing, and name it.

0. **Before everything else, the fence of the change-over**, on the cluster of the tenants. The hub's own fence refuses the new tenant chart (point 1), and the one in `../fence/tenant-fence.yaml` refuses the product in the tenant's Application. This one lets both tenant charts pass, with the product beside them, and still refuses a bad object of a product. The ConfigMap `argocd/tenant-fence` stays as it is: it has this cluster's values.

       yq 'select(.kind != "ConfigMap")' reference/gitops/split/one-application/tenant-fence.yaml | kubectl --context <hub> apply -f -
       kubectl --context <hub> apply -f reference/gitops/fence/product-fence.yaml

1. The tenant chart with the account `product-deployer`, its RoleBinding, and the marks `Prune=false,Delete=false`. It reaches OpenBao with TLS only: a hub whose OpenBao has none yet gets both at once, `../bootstrap/README.md`, "From OpenBao without TLS".
2. The project `products`, and an entry in `destinationServiceAccounts` of **every** project that an Application uses. Then impersonation in `argocd-cm`: `enabled` and `enforced`, both `"true"`.
3. **The new placeholder, version `0.0.1`: in the registry, its digest in the ApplicationSets, and in `observer.placeholderChart` of `tenant-manager`, all three together.** `0.0.0` never fails beside a waiting release. Then one of the two guards of a tier change is missing, and nothing says so.
4. `tenant-manager` with its new chart and image, `argocd.productsProject` empty and `logins.enabled` off, as the chart has it. `plan` and `apply` refuse a hub where it is on, or where the values do not say.
5. The project `tenants` **keeps** the kinds of a product, the registry and the release repositories. An object of a kind that its project does not have is invisible, not reported.
6. **The sync windows of `tenants` in the project `products` too.** A window by name does not hold the second Application, which has another name: beside `tenant-<id>` in `tenants` there has to be the same window for `tenant-<id>--product` in `products`, with the same kind, schedule, duration, time zone and `manualSync`. Otherwise a release would reach the product outside its window. `plan` names the window that is missing. It looks at the tenants that are there: a window for one that comes later is a person's to write twice.
7. Every tenant `ready` or `suspended` and applied. No move, tier change, purge, rehearsal or opening under way, and no commit of `tenant-manager` still to be written. Every Application `Synced` and `Healthy`, with no operation and no error.
8. **No tenant has a list of logins** (`logins`, `loginsLeave`; ADR 0014), in its file or in its row, for the same reason as on the way back. `plan` and `apply` refuse, `apply` once more after `tenant-manager` has stopped. With `logins.enabled` off `tenant-manager` answers every new list with 409, before, during and after the change-over, until its last act ("Days later").
9. Not checked by the script: that the release writer stands still. A person says it with `--writer-stopped`.

## Run it

Non-production first, one hub at a time.

    bash reference/gitops/split/changeover.sh plan  <folder>
    bash reference/gitops/split/changeover.sh apply <folder> --writer-stopped
    bash reference/gitops/split/changeover.sh logins <folder>    # days later, the last act
    bash reference/gitops/split/changeover.sh back  <folder>

- **`plan`** changes nothing. It renders both charts of each Application as Argo CD does and prints each object that gets another mark. An object that does not fit stops it: another kind, another namespace, the mark of another tenant, or an object that nobody renders. **A person reads the list.**
- **`apply`** makes the list again and refuses if it differs, before it shuts anything. When the second Applications are there it compares the list once more, now with Argo CD's own comparison.
- **The folder** holds the list, the old ApplicationSets and the old windows. Keep it: `back` needs it. No secret is in it.

**While the hub is shut nobody can close a tenant**: no API, no commit, no sync. Announce the time. The limit is 30 minutes (`SPLIT_LIMIT_MINUTES`). When it is over, or when a step fails, the script stops, leaves everything shut, and names the command: `back`. It does not run `back` by itself.

*A tenant has to be closed meanwhile*: `back` at once, then the ordinary suspension. If that is too slow, close its login by hand on the database server, by the emergency access of ADR 0008, and write it down.

## The way back

- `back` is refused while a tenant file or a row of the registry has `productWaits`: that tenant is being opened, and with the old setting `tenant-manager` would not start. Wait until it is `ready`.
- **`back` turns `logins.enabled` off before anything else**, while the hub is still open, so nobody gets a list from there on. Only if a tenant has a list already does it stop before that, with nothing changed. If it is refused later, for another reason, the setting stays off and `back` says so; `changeover.sh logins` turns it on again.
- `back` is refused while a tenant has `logins` or `loginsLeave`, in its file or in its row (ADR 0014): the old tenant chart renders no file with them, not even one that closes the tenant, and the fence of the change-over refuses the objects of a login. No list goes back to none, so a hub on which a release has a login of its own stays with two Applications.
- `apply` and `back` look at the tenants again after `tenant-manager` has stopped. If one began something in between, they open the hub as it was, and nothing was changed.
- It takes the marks from what lives now, not from the list: a release may have made objects since.
- `tenant-manager` is stopped first and started last, **with `argocd.productsProject` empty**. With the old value it would wait for Applications that are gone, and no suspension would ever count as applied.
- After an `apply` that stopped halfway, `back` asks only for the tenants that wait, the fence and the project's kinds, because nothing is at rest then.

## Days later

In a commit of its own the kinds that only a product has, the registry and the release repositories leave the project `tenants`, and `../fence/tenant-fence.yaml` takes the place of the fence of step 0. **`../bootstrap/manifests/appproject.yaml` and `../fence/tenant-fence.yaml` are at that state already.** So a hub that is still to be changed over keeps its own project `tenants`, and the fence of step 0, until then: with the new ones Argo CD would not see the objects of a product, or refuse them.

**The last act: `changeover.sh logins <folder>`** (ADR 0014). It turns `logins.enabled` on, and from then on `tenant-manager` takes lists of logins. It refuses before the change-over is done, without `argocd.productsProject`, and while `tenant-fence` on the hub is not the one of the end: the fence of step 0 refuses the objects of a login, and a tenant with a list could not be closed. The policies of OpenBao and the tenant chart that know the logins have to be there too; the script does not look at them.

After the change of project and fence, `back` refuses until the kinds are in the project and the fence of step 0 is on the hub again.

`check.sh changeover` makes the old layout on a hub of today, with the project and the fence from `one-application/`. It begins with the present tenant chart: the older one under this fence is shown offline only (W9).

## An installation of its own

`SPLIT_SETS` names the command that prints the new ApplicationSets, called with the placeholder's digest; the default is `../applicationsets.sh`. Names of namespaces, projects and Deployments are those of this repository. If the tenants are in another cluster than Argo CD, the script has to read objects and Pods there: it does not do that today.

## State of the proof

Both parts of `check.sh` passed on 2026-12-26 (`RESULTS.md`, with what was not exercised). They need a hub without a living tenant: `task testbed:down` and `task controlplane:up`, then `task ref:product-application` or `task ref:product-changeover`.

**New in `changeover` and not run on a cluster yet**, since a hub takes lists of logins (ADR 0014) by a setting:

- The old layout is made with `logins.enabled` off, because the chart refuses it with one Application for each tenant.
- X2: a list is refused with 409. The last act is refused under the fence of step 0, and turns the setting on under that of the end. There `back` cannot go on, which shows its first change by itself: the setting is off again, by one revision of the Helm release, and windows, sets, Applications and controllers are as they were. Then a whole way back from a hub that takes lists while no tenant has one (the control).
- X3, after the second change-over: the same request is refused before the last act and taken after it, and its tenant can be closed. With that list `back` stops, and nothing has changed, the setting neither.
- A run that fails while the setting is off says so at its end. It does not turn it on, because it cannot know which layout the hub is in.

**New in O6 and not run on a cluster yet**: the tenant has the login of its next release beside the owner's (ADR 0014). Under the unsigned release commit both sign in; the suspension closes both, although no release file is read; after the seal and the resume both sign in again with the same passwords.
