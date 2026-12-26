# The change-over: from one Argo CD Application per tenant to two

For a hub that runs already, with one Application `tenant-<id>` that holds the platform's objects and the product's. Afterwards the product has an Application of its own, `tenant-<id>--product`, in the project `products`. The Pods stay the same, no migration runs again, and there is a way back.

**How.** Argo CD writes on each object whose it is, in the annotation `argocd.argoproj.io/tracking-id`. The script shuts the hub, makes the second Applications, changes that annotation on exactly the product's objects, waits until Argo CD finds nothing to do, and opens the hub again.

| File | What |
|---|---|
| `changeover.sh` | `plan`, `apply`, `back` |
| `plan.mjs` | The rules: what may begin, which objects, whether Argo CD agrees. Reaches no cluster |
| `plan.test.mjs`, `changeover.test.mjs`, `testkit.mjs` | Tests without a cluster, in `task release-files:check`. `testkit.mjs` is a cluster that is a file |
| `check.sh` | The proof on minikube: `application` (what RBAC, the fence and a refused commit do) and `changeover` (there, back, there again) |
| `one-application/` | The old layout, as test data of `check.sh`. JSON, because `../bootstrap/proofs.test.mjs` counts every file with a line that begins with `kind: ApplicationSet` |

## Beforehand, by ordinary syncs

Nothing of this changes anything for a tenant. `plan` and `apply` refuse while one of the points 1 to 6 is missing, and name it.

1. The tenant chart with the account `product-deployer`, its RoleBinding, and the marks `Prune=false,Delete=false`.
2. The project `products`, and an entry in `destinationServiceAccounts` of **every** project that an Application uses. Then impersonation in `argocd-cm`: `enabled` and `enforced`, both `"true"`.
3. **The new placeholder, version `0.0.1`: in the registry, its digest in the ApplicationSets, and in `observer.placeholderChart` of `tenant-manager`, all three together.** `0.0.0` never fails beside a waiting release. Then one of the two guards of a tier change is missing, and nothing says so.
4. `tenant-manager` with its new chart and image, and `argocd.productsProject` empty.
5. The project `tenants` **keeps** the kinds of a product, the registry and the release repositories. An object of a kind that its project does not have is invisible, not reported.
6. Every tenant `ready` or `suspended` and applied. No move, tier change, purge, rehearsal or opening under way. Every Application `Synced` and `Healthy`, with no operation and no error.
7. Not checked by the script: the policy `product-fence`, and that the release writer stands still. A person says the second with `--writer-stopped`.

## Run it

Non-production first, one hub at a time.

    bash reference/gitops/split/changeover.sh plan  <folder>
    bash reference/gitops/split/changeover.sh apply <folder> --writer-stopped
    bash reference/gitops/split/changeover.sh back  <folder>

- **`plan`** changes nothing. It renders both charts of each Application as Argo CD does and prints each object that gets another mark. An object that does not fit stops it: another kind, another namespace, the mark of another tenant, or an object that nobody renders. **A person reads the list.**
- **`apply`** makes the list again and refuses if it differs, before it shuts anything. When the second Applications are there it compares the list once more, now with Argo CD's own comparison.
- **The folder** holds the list, the old ApplicationSets and the old windows. Keep it: `back` needs it. No secret is in it.

**While the hub is shut nobody can close a tenant**: no API, no commit, no sync. Announce the time. The limit is 30 minutes (`SPLIT_LIMIT_MINUTES`). When it is over, or when a step fails, the script stops, leaves everything shut, and names the command: `back`. It does not run `back` by itself.

*A tenant has to be closed meanwhile*: `back` at once, then the ordinary suspension. If that is too slow, close its login by hand on the database server, by the emergency access of ADR 0008, and write it down.

## The way back

- `back` is refused while a tenant file has `productWaits`: that tenant is being opened. Wait until it is `ready`.
- It takes the marks from what lives now, not from the list: a release may have made objects since.
- `tenant-manager` is stopped first and started last, **with `argocd.productsProject` empty**. With the old value it would wait for Applications that are gone, and no suspension would ever count as applied.
- After an `apply` that stopped halfway, `back` asks only for the tenant files and the project's kinds, because nothing is at rest then.

## Days later

In a commit of its own the kinds that only a product has, the registry and the release repositories leave the project `tenants`, and the rules for a product leave the policy `tenant-fence`. **The files of this repository are at that state already.** So a hub that is still to be changed over keeps its own project `tenants` and its own `tenant-fence` until then: with the new ones Argo CD would refuse every object of a product, or not see it. After that, `back` refuses until the kinds are in the project again; the old policy has to come back with them, which the script does not check.

`check.sh changeover` makes the old layout on a hub of today: the project from `one-application/`, and the fence told to let its own tenants (`tenant-spx-*`) pass. **So that proof does not show the fence beside the old layout.**

## An installation of its own

`SPLIT_SETS` names the command that prints the new ApplicationSets, called with the placeholder's digest; the default is `../applicationsets.sh`. Names of namespaces, projects and Deployments are those of this repository. If the tenants are in another cluster than Argo CD, the script has to read objects and Pods there: it does not do that today.

## State of the proof

`plan.test.mjs` and `changeover.test.mjs` pass. **`check.sh` has not run yet**, neither part: it needs a cluster (`task ref:product-application`, `task ref:product-changeover`; a hub without a living tenant, so after `task testbed:down` and `task controlplane:up`). Its results go into `RESULTS.md` when it has.
