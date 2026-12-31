# Runbook: the platform is gone

Two people: one acts, one reads aloud. Every step is `REBUILD_BY=<name> ./rebuild.sh <incident> <step>`; its last line begins with `OK`, or it says `REFUSED` and why. A step that ended without `OK` can be run again; after two failures of one person, somebody else goes on. `./rebuild.sh <incident> show` prints the incident file and what each step took.

**One step runs at a time.** If somebody's step has not ended, ask that person. If it was killed, or its computer is gone: `dead <step> <reason>`, then the next one begins. **`dead` does not stop a computer that still works.** That try looks at the incident file before each act that cannot be taken back, and stops there; the act that it is in, it still ends. So reach the person, or cut that computer off, before the next one begins. An order, a moment or a decision can be given while a step runs; the step then ends with `REFUSED` and runs again on the new file.

**What step 2 opens is in clear on that computer**, OpenBao's key or shares and the key of every archive among it: `$TMPDIR/cad-pr/opened`. A refused step 2 and the end of step 15 remove it. **Whoever hands over halfway runs `./rebuild.sh <incident> close` first**; the next person opens the envelopes with step 2.

**Loss, or attack? If nobody knows, attack.** Then step 1 gets the start of the first intrusion as its last argument, and step 2 refuses every archive from after it, `moment` every moment from after it, and step 14 waits until somebody has said what the tenants' data comes back to: `data latest <reason>` may bring what the intruder wrote, `data <time> <reason>` loses the tenants' work since. OpenBao starts new and empty (**not built: step 9 is refused**), and the keys are replaced first ("Keys after a theft", ADR 0017). This piece covers the plain loss. If an intrusion is found later, open a new incident with its start.

| Step | Do | `OK` says |
|---|---|---|
| 1 | `1 <time of the loss> <minutes of data that may be lost> [<start of the intrusion>]` | The incident is open, in the store |
| 2 | `2`: envelope, then the newest archive. It is never exchanged for an older one in silence. If it is refused, or is older than the minutes of step 1, look with the custodian at what the store holds, then `archive <name> <reason>` and `2` again | Signature good, the archive's name and hour, minutes before the loss |
| 3 | **Not here.** Shut the old hub out: Git, store, secret store, the tenants' clusters | |
| 4 | `4`: a new cluster and its images | A node ready, no tenant on it |
| 5 | **Not here.** The cluster's identity at the provider | |
| 6 | `6`: the repositories, from the bundles | The last commit and its hour; a test push refused |
| 7 | `7`: operators and Argo CD, sync off in both projects (`tenants` and `products`), the ApplicationSet controller at zero | 0 tenants, 0 automatic syncs |
| 8 | `moment <time>`, then `8`: registry and OpenBao to that one moment. Without a moment it says how far each log reaches. A larger gap: `accept <minutes>`, by name | Minutes before the loss; the last row of each |
| 9 | `9`: OpenBao opened, its copy read whole, old tokens and the root token gone, the second listener closed; then `tenant-manager` in recovery mode | Keys listed and read, 0 wrong, how many tenants were purged since the archive; a test change: 503. Every other end stops the OpenBao that this try has taken, also without the store, and leaves another try's alone; if it cannot, it prints the command. **A try that was killed stops nothing**: OpenBao may then be open, with a root token, until the next `9` ends. If keys of a deleted tenant are found, OpenBao is older than the registry, or an earlier recovery left them: only then `leftover <tenant> <generation> <reason>` |
| 10 | `10`: the registry of charts, the ApplicationSets | A chart taken by its digest is that chart |
| 11 | **Ask those who gave orders since the moment**: `order <tenant> <generation> suspend\|purge\|open\|data-there\|no-move\|never-here`, or `settings <registry\|file\|list\|cluster>`. Then `11 --move-records <who> <cluster>=lost`, or `=<file>` from `read-cluster.sh`, for each cluster | The list, to be signed |
| | Two people read the list and sign it, each with a key of their own: `gpg --armor --detach-sign <list>` | |
| 12 | `12 <list> <signature> <signature>` | Rows and files written, 0 differences. **A line `FOR THE OTHER HUB: <file>` before it is work for a person: see below.** **Refused because something moved: back to 11** |
| 13 | **Not here.** Keycloak cleaned, then opened | |
| 14 | `14`: the lost stamp's shared server, then recovery mode off and sync on, once. It names each database `tenant_*` that no living tenant should have there (a purged one, or a premium one after its move), and stops before the sync: look at it, then `extra <name> remove <reason>`, or `extra <name> stay <reason>`, which keeps it without a login. The project `tenants` opens first, and the project `products` behind it, tenant by tenant. **A tenant whose Application does not become Synced holds up nobody else**: its product keeps a window by name, and the step ends without `OK` and names it. Repair it, then `14` again. It is closed meanwhile, as all are | Every tenant and every product Synced, and closed |
| | **Was the archive made before the products had Applications of their own?** Then it brought the old placeholder back, which never fails. After `14` publish the new one, and put its digest into the ApplicationSets and into `observer.placeholderChart`, all three together (`task controlplane:up` does it on the test bed). **Before the first tier change**: with the old one a release that is waiting shows no error | The registry has the version of `reference/gitops-promotion/charts/placeholder`; both settings name its digest |
| | An offboarder looks at each database and records its restore: `POST /data-restorations`. **Somebody else** resumes each tenant, one by one: `DELETE /tenants/<id>/suspension` | `ready` |
| 15 | `15`: backups into new folders, a new archive. Suspend and resume one tenant. Stop the clock | The new archive |

**`KEYS OF NOBODY` on the list.** Step 11 reads the names of the keys in OpenBao (`read-transit-keys.sh`), and the list names at its end each one that belongs to no tenant and to no move under way, with the reason. The writing deletes none. After step 15 the platform team looks at each once more, also at the other hub if the tenant moved, and deletes it by name. `KEYS NOT READ` means that nobody looked: OpenBao refused the names, for example a copy from before the role `platform-key-names`. It does not mean that there are none.

**The logins of the releases (ADR 0014).** Both lists come back with the tenants repository, and every password is made new.

- *On the list of step 11*: `logins 1.8, 1.7; 1.6 leave`. A login that a living cluster has and that neither file nor row names is put into `loginsLeave`, with a note: if it is in use, an operator asks for a list that has it. A note that the owner takes its password from another Secret than the logins lead to: a person looks which is right. `owner` is never added to a list by itself.
- *In step 14*: the login of a release that the tenant's row does not name is a stranger, as a database is. **It has its old password, and nobody would manage it.** `extra tenant_<id>__r_<a>_<b> stay <reason>` closes it; then an operator names it, and later lets it leave. `remove` takes its rights and drops it: only if neither the release that runs nor the one before is meant. It is refused while the login owns something in the tenant's database, because that would be deleted with it.
- *A list counts as applied* once `loginsWait` is `false` again, after the resume. Until then no new release is promoted.
- *A move to another hub* waits for that too. After a recovery every list waits, and only a tenant that is `ready` settles it. So a **suspended** tenant with a list cannot be stopped for a move (`409`) until it was resumed once. Its suspension stays, and an offboarding and its purge go on. This is accepted on purpose.
- *A restore after the service was back at work is a new incident, with a new name*, also if it is for the same loss. The name is part of the mark that ties a list to its Job. Under the old name an old list could get its old mark again, and its old Job would vouch for it although the right to connect is no longer as that Job left it.

**`--move-records` in step 11: has a tenant ever moved from or to another hub?** An empty registry cannot know, so a person says it, and the list that two people sign has it.

| | Say | Before |
|---|---|---|
| This hub has never taken part in a move | `none:<your name>` | It is refused if a row, a file, the list or the settings show one |
| It has, its record store answers, and nothing in it is missing | `store`, without a name | Set the service's settings `Moves__*` in this shell, for steps 11 and 12 |
| Something is missing in its record store: it came back from an older copy | `'store:<name> and <name>'`, two people | First bring every record back from the other hub (`GET /move-records/<id>/<generation>/<record>` there, `recovery add-record <file>` here). The two names say that it is whole again, and that no signed file is on its way with a person |

**A tenant on the list with `DOUBT`** lacks a signed record. It is written closed, nothing of it is deleted, and the list goes on. First ask the other hub for the record that the line names, and bring it with `recovery add-record`. If the other hub has none, **two different people** each give the order, with their own name; one alone, or one twice, changes nothing.

| The other hub says | Order |
|---|---|
| It has no such record, and none is on its way | `order <tenant> <generation> no-move`, twice |
| The missing record is a `departure` of this hub | **First the other hub refuses that arrival**, and its `refused` comes here with `add-record`. Only then `no-move`, twice. In the other order, a late `departure` could open the tenant there while it is opened here |
| It has used or seen the id, but has no `arrival` of this generation; or only a file that cannot be believed speaks of the id | `order <tenant> <generation> never-here`, twice. The generation, or the whole id, is then never used here |

*`FOR THE OTHER HUB: <file>` in step 12*: this hub signed a `taken` again. Carry the file to the other hub, which takes it (`POST /move-records` there). **Never put it back here with `add-record` yourself**: only the file as the other hub gives it back proves that it was taken. If that hub turns it away, it has a `refused`: bring that one here.

**Why the sync stays off until step 14.** Registry, Git and archive can come back together from before a tenant left. Then all three agree that it is `active` here, and its file says so. Argo CD applies a file whatever the service says: the tenant would run at two hubs. So step 7 leaves the ApplicationSet controller at zero and the sync closed. Step 12 writes what the records say, `departed` among it. Only step 14 lets Argo CD read the files. **Do not start that controller by hand before**, not to look at something either.

## A hub that lives, and its Git and registry come back from a snapshot

Nothing is lost here but the last hours of the two: a snapshot of the volumes was put back, by hand or by a provider. **Not a case of `rebuild.sh`, and not tried as a whole.** The danger is Argo CD, which goes on running. If the two are from before a tenant left for another hub, or was closed, its file says `active` again. **Argo CD applies a restored file within half a minute, whatever the service says**: the service compares itself with the records and writes nothing, but it cannot hold back Argo CD. A tenant whose file is missing in the snapshot is deleted.

| | Before or after the restore | Do | Look for |
|---|---|---|---|
| 1 | **Before. The first act of all** | Sync off, in **both** projects: `for p in products tenants; do kubectl --context <hub> -n argocd patch appproject $p --type merge -p '{"spec":{"syncWindows":[{"kind":"deny","schedule":"0 0 * * *","duration":"24h","applications":["*"],"manualSync":false,"timeZone":"UTC"}]}}'; done` | No Application, `tenant-<id>` or `tenant-<id>--product`, has an operation in phase `Running`: a sync that has begun goes on |
| 2 | Before | The ApplicationSet controller at zero: `kubectl --context <hub> -n argocd scale deployment/argocd-applicationset-controller --replicas=0`. A window stops syncs, not the deletion of a tenant whose file is missing | No Pod of it left |
| 3 | Before | `tenant-manager` in recovery mode (`recovery.enabled`, with a contact) | A change through the API: 503 |
| 4 | | Registry and Git come back, both to one moment. If the Git server could not be kept away until now, do 1 and 2 at once, and then look at every tenant that the records call departed: is it running? | |
| 5 | After | The comparison with the record store: `recovery compare` with `--move-records store`, or `'store:<name> and <name>'` if records are missing there too, by two people; each cluster as a new file of `read-cluster.sh`; `--registry-at unknown --openbao-at living`, because OpenBao did not go back with them: two different moments are refused, and `unknown` puts onto the list which keys somebody has to look at. The orders since then come from the people who gave them. The incident file has a name that was never used before ("The logins of the releases") | The list, then two signatures, then `recovery apply` |
| 6 | After | Recovery mode off, the controller at one, `syncWindows` of `tenants` to `null`; look; then that of `products`, in this order. A tenant that does not become `Synced` keeps a window for `tenant-<id>--product` by name; it does not hold up the others | Every tenant and every product `Synced`; one that left stays `departed` |

Do not run `task controlplane:up`, or whatever installs Argo CD here, between 1 and 6: it starts the controller again and takes the windows away. If the snapshot is already in place when you are called, 1 and 2 are still first.

**A clean registry is restored whole.** After any repair of it by hand, before the service starts: `DELETE FROM repository_head;`. Two offboarders then have to confirm the head.

**Why step 9 starts the service, and not step 8**: its signing key is in OpenBao.

**A stamp that lives** (not the case of this piece; the order is shown by `failures.sh`, F2): before it may reach the recovered OpenBao, stop its External Secrets, compare each living Secret, `db-credentials` and the `db-<a>-<b>` of every release's login (ADR 0014), write the value that opens the database back, then start External Secrets again. Otherwise the old password is written over the good one, without an error.
