# Runbook: one tenant moves to another hub

For the people who run a move (ADR 0018). `move.sh <move> <step> [options]` makes one step. **No tenant has moved between two clusters yet, and this script has not run on one**: each half of a move ran on the real hub `cad`, by requests to the services. What ran is in `RESULTS.md`.

The last line says how a step ended:

| Line | Exit | What to do |
|---|---|---|
| `OK` | 0 | The next step |
| `REFUSED` | 1, or 2 when the call leaves something unsaid | Read why. A service, a Job or a person said no; nothing is tried again by itself |
| `NOT YET` | 3 | Nothing was decided, or somebody is missing. The same step again |

Every step can be run again. Each is written into `move.json` in the folder of the move.

## Who runs what

**One run holds the token of one person.** What needs two people is two runs, each on that person's own computer or account.

| Decision | First run | Second run | Who tells them apart |
|---|---|---|---|
| Go | Step 8, whoever says go | Step 9, another operator | The script only, by the subjects of the two tokens at the source |
| Purge of the copy | Step 12 `--ask`, an offboarder of the source | Step 12 `--approve`, another one | The service |
| A tenant that comes back | `agree-return`, an offboarder of the target | The same step, another one | The service |
| A hub that is lost | One person writes the refusal | Another one signs it with the emergency key | **Nobody**: the record names two people, and the service compares the names only |

The names after `--by`, `--and`, `--looked`, `--approver`, `--seen-by` and `--tried-by` are written down, not checked.

## Before the first step

- `MOVE_HUBS`: a file with, for each hub, `api`, `kubectl`, `exec`, `impersonate`, `erasures`, `evidence` and, if it can be asked, `images` (explained at the top of `hub.mjs`). It holds no token.
- `MOVE_ME`: your own file, mode 600: `{"site-a": "<file of your token there>", "site-b": "..."}`. The token files have mode 600 too.
- `MOVE_DIR`: the folder of the moves, the same one for all steps of a move. It holds dumps for a while: an encrypted disk, no backup, no share.
- **The list of erasures** is read by the programs in `erasures`. It holds personal data. Only those who run steps 3, 6 and 7 may read it.
- Somebody other than the tenant's product team looks at the list that step 1 prints. **No program looks for you**: there is no finder for encrypted values that nobody declared inside other texts.
- Settings of database and role (`ALTER DATABASE`, `ALTER ROLE`) and extensions that are not trusted: a person makes them at the target before step 3. A rehearsal shows a missing one.

## The twelve steps

| | Command | What it does |
|---|---|---|
| 1 | `1 --tenant --from --to --accepts "<longest stop>" --columns <schema.table.column,...\|none> --by --and --looked [--build]` | Opens the move. Every encrypted column is named here |
| 2 | `2`, with `--images-seen-by <name>` where the script cannot ask the registry | Before anything is made: are the images of the build at the target, by digest? Then the target makes the key pair and `arrival`; the source gets it. For a tenant that comes back, `agree-return` twice before. **The logins of the releases** go along: the script reads the list of the source and hands it to the target. `NOT YET` if the source is changing it just now |
| 3 | `3` | Rehearsal, while the tenant works. Its three times are the best estimate of the stop. As often as needed |
| 4 | `4 --approver --at <moment with offset>` | The tenant agreed. **A person has the tenant's releases held until step 5**; no service does it |
| 5 | `5 --unsent 0 --seen-by` | **The stop begins.** Before it, somebody sees that no event is unsent, and the script compares the build that the tenant runs with the one that `arrival` names. After a release in between it says `NOT YET`: take the release back, or refuse the arrival at the target and open another move. The same if `owner` has left the logins since. Any other change of the logins does not hold up the stop: the line says `THE LOGINS HAVE CHANGED`, and somebody asks at the target for the missing one after step 10 |
| 6 | `6` | Waits until the tenant has no Pod, 45 minutes at most; closes the login, makes the files, brings them here |
| 7 | `7` | Loads and compares them, and brings the source's erasures into the target's list |
| 8 | `8 --go --by`, or `8 --back --by` | A person decides. `--go` needs two things at the target, else `NOT YET`: **a completed base backup of the tenant's server, begun after the load ended**, and **the signed evidence record of the tenant's build**; the line names who brings it. An installation that backs up otherwise says `--no-backup "<reason>"`, which is written down with the name |
| 9 | `9` | Another person: the source signs the departure |
| 10 | `10` | The target accepts, if step 8 has a backup or a reason for none. **No way back from here** |
| 11 | `11 --url --changed-by` | After the change of the DNS: the first request. The stop ends |
| 12 | `12 --taken --tried-by`, `12 --ask`, `12 --approve` | The source is told; two offboarders fix the day on which its copy goes |

## The logins of the releases (ADR 0014)

- **From step 2 until the tenant is back or gone nobody should change its list at the source.** The service refuses it from the stop on, not before.
- The target makes each login with a password of its own, closed from `arriving` on and opened with the tenant, so this adds nothing to the stop. The files of the move carry no rights: the first run of the migrator at the target gives them.
- **A tenant that comes back to a hub that still has its old copy**: the logins of the life before go with that copy, whatever the new list says, and the key pair is made only when they are gone. If a login does not go, step 2 stands still: `kubectl -n data get databaserole tenant-<id>--r-<a>-<b> -o yaml` says why. If the return is given up, the copy and its logins are gone all the same.
- **Step 2 again, and step 5, ask both hubs for the list.** If `arrival` is there already and the two lists differ, or one hub does not say its list, the step does not go on: refuse the arrival at the target and open another move. After a recovery of the target its list may be gone while `arrival` is still in the store. Then an operator gives the target the same arrival once more, with `encryptedColumns` and `logins` (`POST /tenants/<id>/move/arrival` there, the fields of step 2), and runs step 2 again.

## The way back

`back --by <name>`, at any moment before step 10. During a rehearsal it ends the rehearsal; before step 9 it calls the stop off; after step 9 the target signs `refused` and the source takes the tenant back, suspended. A person resumes it. The target removes first the database that it loaded, then the key pair of the move. While it answers that one of the two is not gone, wait and run `back` again. **What stays at the target**: the Transit key `tenant-<id>` and the empty namespace `tenant-<id>`. The key opens nothing that is left. **Only a comparison lists it**, under `KEYS OF NOBODY` (`reference/platform-recovery`, `read-transit-keys.sh`), and that runs after a disaster. So write the tenant's id down. The next arrival of this tenant takes both over; if there will be none, the platform team deletes them by hand.

`back` first removes the files on this computer and every right that is left, then the lists of erasures in the folders of the runs.

## What stays when something breaks

| What | Until when |
|---|---|
| Files of a run on this computer, after `NOT YET` or a killed step | The same step goes on with them. `REFUSED`, `back` and the end of step 7 or 3 remove them. The next step of the move removes what an ended run has left, also when somebody ended it elsewhere |
| The right to `exec` into one Pod (`Role` and `RoleBinding` `move-exec-<id>--<run>-<number>` in `provisioning`) | It is taken away at the end of the step, also after an error, Ctrl-C, `TERM` and `HUP` |
| The same right **after `kill -9` or a loss of power** | Until the next step of the move. If there is none: until somebody deletes it. It is for one named person and one named Pod, so it is good for nothing once that Pod is gone |

After a `kill -9` with no further step, at both hubs: `kubectl -n provisioning get role,rolebinding -l cad.piece=provider-migration` has to be empty.

If a hub does not answer when a step begins, the script says `NOBODY KNOWS WHETHER A RIGHT ... IS LEFT` and goes on, so that a lost hub does not hold up the way back. The steps that make such rights (3, 6 and 7) stop instead.

## When a Job does not go on

- **`carry` does not end by itself** in practice: the cluster starts the container again when its time is over. It goes with its run.
- **The run `erasures` waits 4 hours** for this hub's list, then fails. Delete that Job, so that Argo CD makes it again, and run step 7 again.
- A Job that refused says why in the last line of the step. A Job that failed without a word: `kubectl -n provisioning logs`.
- **Step 6 seems to stand still**: the Job `out` waits for the tenant's Pods, so that a migration can finish; the login is still open. Every minute it says for how many: `kubectl -n provisioning logs job/move-<id>--out-<stop>`.
- **`still has <n> Pod(s)`** from a Job that ended with 12: the wait ran out, no second try begins, and login and data are as they were. Call the stop off (`back --by`), see to the Pod (`kubectl -n tenant-<id> get pods`), and go on from step 5. The same text with exit code 1: a Pod came back after the wait, and the login is closed. The way is the same: `back` opens it again.
- Never delete `erasures-of-the-source.json` before step 7 is `OK`. If it is gone, the run `in` has to run again.

## A target that is lost

Only when the target cannot answer any more, and only while no `taken` exists. Two people:

1. shut the target out of its record store, by taking its credential away, and note the proof (a ticket);
2. write the `refused` with `shut-out-by`, `shut-out-by-second` and `shut-out-proof`, and sign it with the emergency key, whose holder is not the one who wrote it;
3. an operator hands it to the source: `POST /move-records`, then `POST /tenants/<id>/move/return`.

With a `taken` in the store the source refuses, and the tenant is the target's: recover the target (ADR 0017).
