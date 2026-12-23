# Fix list results

Only facts seen in a run are recorded here.

## Run of 2026-12-22

### Environment

macOS 27.3 arm64, Node v26.15.1, git 2.54.0 (Apple Git-157). No container, cluster or Podman machine.

### `task fix-list:test`

18:17:21 to 18:17:43, exit 0: 34 tests, 34 passed, 0 skipped. No throwaway repository was left behind.
The names in the first column are the histories of the design trials.

| History | Observed in the print |
|---|---|
| L1, X2a, X2b: a fix reverted on `main`, the revert copied to `release/1.5` | The fix, the copied revert and the revert on `main` are rows. The copied revert is shown with the commit of `main` that it names |
| L2: a build whose branch was deleted | Its commit is a row |
| L3, X3: pull requests merged by squash, then with merge commits | Squash: no row. Merge commits: one row in part C for each |
| L4: a merge commit that drops a fix | The merge commit is a row in part C. The print does not say that a fix was lost |
| L5, B7: 1.4.2 opened from `v1.4.0` instead of `v1.4.1` | The lost fix is a row "v1.4.1, not in this build". From `v1.4.1`: "none" |
| L6, L7: builds that a release record names or not; a build cut after the list was drawn up | Every patch tag is printed; those no release record names are on the list, also on the slot list |
| L8: a clone without tags | No patch tag, and the line "No release tag was found before this commit" |
| GT2 to GT7: histories that `git cherry` misreads | Each copy is a row, whatever its text; the merge commit of GT6 is in parts A and C |
| A fix taken out of 1.5 and still active in 1.6 | The revert is a row and question 3 of the short list is printed. Nothing in the print says that 1.6 still has the fix |
| A patch tagged on `main`; a revert of a revert; a revert that names no commit | Each is a row |
| A shallow clone; an unknown commit, tag, release or `main`; a patch build without its earlier tag | No list on standard output, the reason on standard error |

The lists printed in these tests, except in the table-escaping test, were also checked for empty "Looked at" and
"Outcome" cells and for the absence of words that judge (such as "present", "missing", "accepted").

### How it was built

1. The tests were run before the script existed: 32 of 32 failed, `Cannot find module`.
2. With the script: 32 of 32 passed.
3. Two tests were added, each seen failing before its fix: control characters in a commit message
   broke the print, and an indented `Same-fix-as` line was not read.

### The check, broken on purpose

Fourteen faults were put into a copy of the script, one at a time, and the tests were run on each.
At least one test failed for every fault: no "left behind" rows; no merge commits of a build; no
merge commits on `main`; only commits titled `fix`; reverts found by text only; reverts found by
title only; any record counts; versions in text order; a shallow clone accepted; `|` not escaped; a
verdict printed; records looked for in the current folder; the reader's signature setting not
neutralised; unread tags not named. In a first round the signature fault passed unnoticed; the test
now signs its commits.

## Run of 2026-12-23, after a security review of the commit

`task fix-list:test`, 09:02:06 to 09:02:38 CET, exit 0: 42 tests, 42 passed, 0 skipped.

The review found three ways to alter what the signer sees. Eight tests were added, all seen failing on
the script of 2026-12-22, and the script was changed:

| Finding | Now |
|---|---|
| A record named a build by its tag only, so a tag moved after the signature hid new commits | `Covers:` holds the tag and its full commit. A moved tag, or a record without the commit, leaves the build on the list with the reason |
| `--main` could resolve to a tag called `main`, and so to other records | The records are read from a branch only. A name that is both a tag and a branch gives no list, for `--cut` too |
| A title could hold terminal control characters, invisible text or an HTML comment | They are printed as `\u{..}` or escaped |

The faults of 2026-12-22 were not put into the changed script again.

## Not exercised live

- A person who works through a list, and parts D and E: they are not in Git.
- The signing steps and every forge setting: merge queue, up-to-date checks, policies, code owners,
  approvals, bypass.
- Cloud Build, Cloud Deploy, registries, flagd, version tools (GitVersion, git-cliff), preview
  environments, evidence export.
- The workflows that cut a release and copy a fix. They do not exist yet.
- The script on a real product repository, on Linux or in a CI runner, and with other versions of
  Node or Git.
- A `Same-fix-as` line that names an existing but unrelated commit: the script prints it as written.
