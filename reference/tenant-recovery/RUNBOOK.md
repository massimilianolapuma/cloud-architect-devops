# Runbook: restore one tenant

Two people. One acts, one reads aloud and checks. Print this page.

- One command for each step: `bash restore.sh <incident> <step> --by <your name> ...`
- The step went well if its last line begins with `OK`. **If not, run it again. If it fails twice, call the second name on the sheet.** They go on from the incident file, with the same command.
- `REFUSED` means that the step stopped for a reason. Read why. The live database is as it was, but the step may already have made something. In step 3 ("a switch is for a server with this tenant alone") the recovered server is running, and carries the date to delete it on. In step 8 ("space") an unfinished load may have been dropped.
- Nothing here writes over the live database. Before step 9 the tenant still has what it had.

| | Command, after `restore.sh inc42` | Look for |
|---|---|---|
| **1** Open | `1 --by anna --tenant acme --question-file q.sql` | `is open`. In `q.sql`: one SQL expression, false on the damaged data, true on good data. Ask the custodian for the hold, by voice. If the damage goes on: a standard tenant can be suspended now, a premium one only after step 2, because its suspension puts its server to sleep and steps 1 and 2 read it (an early suspension was not run) |
| **2** Choose the moment | `2 --by anna --moment 2026-12-24T14:30:00+01:00` | The moment in UTC, as given, and how long ago. Read it aloud. Then the same command with `--confirm <the UTC text>`. If it says `moves to another hub` or `accepting`: the move ends first; ask who runs it |
| **3** Recover beside | `3 --by anna` | `1 of 1 ready`. If the recovery Pod says `no target backup found`, the key may be the wrong one |
| **4** Check | `4 --by anna --owner <name>` | `no damage found, the question is true`. First let the product's owner look at the copy. If the question is false, run 2 again with another moment: it removes this copy |
| **5** Clean | `5 --by anna` | `a second run says 0 and 0`. If it says that rows `are still there`, a trigger of the product keeps them: the product's owner erases them on the copy, then run it again |
| **6** Two signatures | `6 --by anna --signed tenant:<name> --signed release:<name>` | Both names. If one says no: `--refused-by <name>`, then go to 14 |
| **7** Suspend | `7 --by anna` | `suspended, 0 sessions`: Argo CD has applied it, also in `tenant-<id>--product`. Up to 13 minutes. During a removal it can take about 33: run it up to three times before you call the second name |
| **8** Bring the data | `8 --by anna` | `all tables equal`, or for a switch `nothing to load`; then how many rows were `erased since step 5`: the script cleans once more, because the tenant was open until step 7 |
| **9** Give the name | `9 --by anna` | `the name opens: restored`, or for a switch `Argo CD runs it` |
| **10** Objects | `10 --by anna --decided-by <name> --decision-file d.txt` | The decision, with a name |
| **11** Events | `11 --by anna --decided-by <name> --decision-file d.txt` | The decision, with a name |
| **12** Open | `12 --by anna` | `ready`. Then the release and its login, by the control plane |
| **13** Try | `13 --by anna --accepted-by <name>` | The tenant says yes; the time |
| **14** Clean up | `14 --by anna` | A base backup and a log file of today, by name |

**The way back**, for a copy, only until step 10 is started: `9 --by anna --back`. Nothing is lost. Be sure of the data before step 10: after that the script refuses it, and opening the damaged database again is work by hand. After step 12 what the tenant wrote since is lost.

**The whole shared server is gone.** `restore.sh` has no steps for it. `failures.sh`, part F1, shows the order: close the network to tenants; recover the server under its name, without an archive; compare the last row of `recovery_check` with the time of the loss; drop the tenants purged since; apply the erasures of every tenant; rewrite the tables; only then the archive, in a folder of its own, and a base backup; then open the network.

**A backup looks wrong or false.** The locked version is underneath. The custodian copies the good versions into a clean bucket (`s3.py rescue`), and the recovery reads from there.
