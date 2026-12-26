# tenants

One file per tenant, written only by the service `tenant-manager`, with signed commits. This sample
holds no tenant file on purpose.

**Why it is a repository of its own**: ADR 0006. Nobody commits here by hand, not even in an
emergency.

The rules and the format are in `reference/gitops/tenants/` of the guidelines repository, and in
ADR 0006 (`website/docs/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md`).
