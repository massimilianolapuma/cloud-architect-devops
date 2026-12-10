# Requesters of tenant oa-b, as oa-req-oa-a.hcl.
path "oa-db/creds/oa-b-l1" {
  capabilities = ["read"]
  control_group {
    ttl = "1h"
    factor "approvers" {
      identity {
        group_names = ["oa-approvers"]
        approvals   = 1
      }
    }
  }
}
