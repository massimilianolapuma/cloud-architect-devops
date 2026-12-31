# Policy oa-admin: the run-time administrative path of reference/operator-access (user
# decision OA-D26), held by the Kubernetes-auth role operator-access-admin. Everything that
# can be fixed in advance (the piece's ACL policies, its userpass mount and users with their
# policies, entities, aliases, the approvers' group, the two secrets engines and their audit
# settings, the Kubernetes engine's connection) is created by up.sh with the root token from
# the files of this folder. This policy keeps only what needs run-time values. It writes no
# ACL policy and attaches no policy to anything; no path needs sudo.
# What it still reaches is listed in README.md ("What oa-admin can still reach").

# Database engine: one connection per tenant database (the engine's database user and its
# password exist only once the piece's cluster in oa-data is up), roles, root rotation.
path "oa-db/config/*" {
  capabilities = ["create", "read", "update", "delete", "list"]
}
path "oa-db/roles/*" {
  capabilities = ["create", "read", "update", "delete", "list"]
}
path "oa-db/rotate-root/*" {
  capabilities = ["update"]
}
# Kubernetes engine: roles per tenant and level (the connection is set by the bootstrap).
path "oa-k8s/roles/*" {
  capabilities = ["create", "read", "update", "delete", "list"]
}
path "oa-k8s/config" {
  capabilities = ["read"]
}
# The piece's users: a new password per run, and nothing else about them.
path "auth/oa-userpass/users/+/password" {
  capabilities = ["update"]
  allowed_parameters = {
    "password" = []
  }
}
# Read-only checks of what the bootstrap created.
path "sys/policies/acl/oa-*" {
  capabilities = ["read"]
}
path "sys/mounts/oa-*" {
  capabilities = ["read"]
}
path "identity/entity/name/oa-*" {
  capabilities = ["read"]
}
path "identity/group/name/oa-*" {
  capabilities = ["read"]
}
# HMAC of a value under the key of the file audit device, to show a join through a hash (E8).
path "sys/audit-hash/to-file" {
  capabilities = ["update"]
}
