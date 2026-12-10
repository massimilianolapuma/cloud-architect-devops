# Requesters of tenant oa-a: the right to ask, held until one member of the identity group
# oa-approvers authorises the request (control group; self_auth_allowed not set, so
# false: a requester who is also an approver cannot authorise their own request).
path "oa-db/creds/oa-a-l1" {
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
# Observation E12 only: the same database, a role with a three-minute lifetime.
path "oa-db/creds/oa-a-obs" {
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
path "oa-k8s/creds/oa-a-l1" {
  capabilities = ["update"]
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
