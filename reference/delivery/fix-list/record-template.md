# Fix list of <version>

<!--
Copy to release-records/<version>.md for a release or a patch build, or to
release-records/<version>-slot-<date>.md for the slot. Paste the rows that fix-list.mjs prints,
then add parts D and E by hand. The approval of the pull request that adds this file is the
signature: the signer writes the outcomes in a review comment, the person who cuts types them here.
-->

- Commit to be tagged:
- Last record this list starts from:
- Person who cuts:
- Signer (a release approver; neither the person who cuts nor the author of a fix or revert below):

<!-- Every patch build this record covers, as printed: vM.N.P@<full commit id>, separated by
commas, nothing else. Without the full id, or if the tag moves later, the build stays on the next lists.
Only the record of a release (M.N.0) takes a build off the next lists; a patch build needs no line. -->

Covers: <the builds, as printed>

## Rows from Git (parts A, B, C)

| Part | Commit | Title | Shipped in | Names | Looked at | Outcome |
| --- | --- | --- | --- | --- | --- | --- |

## D. Rows still open

Every accepted absence, every port to `main` still owed and every bug opened again by a withdrawn
fix, from the last records. "None" if there is none.

| Fix, ticket | From record | Looked at | Outcome |
| --- | --- | --- | --- |

## E. Production incidents

Every incident fixed since the last list, from the ticket system. "None" if there is none.

| Fix, ticket | Releases that have the bug | Shipped in | On `main` | Looked at | Outcome |
| --- | --- | --- | --- | --- | --- |

## Questions (patch build only)

1. Does it still hold everything the build before it held?
2. For each fix in it: has every newer release under patch that has the bug already a build with the fix?
3. For each withdrawal in it: has every newer release under patch that holds the same fix already a build without it?

Tenants due to move up before this patch is rolled out:

## Outcomes

| Outcome | Meaning | Then |
| --- | --- | --- |
| Present | The same commit, or a copy the signer compared | Nothing |
| Not needed | The bug is not in this release | Write the reason |
| Withdrawn | The fix was harmful and was taken out on purpose, on `main` and in production | Write the reason and the ticket, which is open again |
| Missing | It should be there and is not | Do not sign. Merge the fix to `main`, choose a new commit, check again what changed |
| Accepted absence | It is missing and the release goes out all the same | Write the reason, the tenants and releases concerned, and the release by which it is due. It stays in part D |
