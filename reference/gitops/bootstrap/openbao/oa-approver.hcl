# Approvers: look up a held request and authorise it. Whether an authorisation counts is
# decided by the factor of the requester's policy (membership of oa-approvers), not here.
path "sys/control-group/authorize" {
  capabilities = ["update"]
}
path "sys/control-group/request" {
  capabilities = ["update"]
}
