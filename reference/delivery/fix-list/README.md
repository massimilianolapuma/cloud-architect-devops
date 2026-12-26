# Fix list: the raw list a person checks at a release cut

`fix-list.mjs` prints, from the Git history of a product repository, the commits a person has to
look at before a release or a patch build is cut. It gives facts and no verdict: whether a release
holds every production fix is decided by the person who checks the list and signs it. Design:
chapter `02-delivery/branching`, "The fix list".

## Files

| File | What |
|---|---|
| `fix-list.mjs` | The script. Node and Git only, no dependencies; it only reads the repository |
| `record-template.md` | The record to copy to `release-records/<version>.md` in the product repository |
| `fix-list.test.mjs` | The tests, on real histories in throwaway repositories |
| `RESULTS.md` | What was run, and what was not |

## Prerequisites

Node and Git, at the versions in `RESULTS.md` or newer (older ones were not tried). No container,
no cluster, no Podman machine. The tests also use `ssh-keygen`, for a throwaway signing key.

## Run the tests

    task fix-list:test

They test the script, never a release.

## Use

In a full clone of the product repository, with its tags fetched (`git fetch --tags`) and `main`
up to date:

    node fix-list.mjs --cut <commit>                   # the list of a release
    node fix-list.mjs --cut <commit> --patch-of 1.4    # the short list of a patch build
    node fix-list.mjs --slot v1.7.0                    # the slot list of a prepared release

- No range is typed. Tags `vM.N.P` give the builds, and the last release is the newest `vM.N.0`
  in the history of the commit. A patch build is left out only if the `Covers:` line of a merged
  `release-records/M.N.0.md` names it **with the full commit its tag is on**: if
  the tag moves after the signature, the build is on the list again and the print says why.
- Records are read from the local `main`, which must be a branch: a tag called `main` gives no list. In a clone without a local `main`, or with another name,
  add `--main <branch>`, for example `--main origin/main`.
- `Names` shows the commit that a `Same-fix-as` line or a revert names, as written in the message.
  The script does not check it.
- Titles and messages are written by anybody. Characters that a terminal or a page does not show
  are printed as `\u{..}`, and Markdown and HTML markup is escaped.
- Parts D (rows still open) and E (production incidents) are not in Git: they are filled by hand.
- On an error it prints `no list printed` and the reason. That is a missing aid, not a refused
  release: write the list by hand. Do not make a pipeline depend on the exit code.

## Limits

It cannot show a tag that was never fetched, a revert that does not call itself one, a fix nobody
copied, or a build that a `Covers:` line names without its rows. The signer compares the tags and
the `Covers:` line with the forge.
