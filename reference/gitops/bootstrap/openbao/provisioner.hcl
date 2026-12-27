# The provisioning Job: the credential, the logins of the releases (ADR 0014) and the Transit key of a tenant, the entry of a stop, and nothing that
# gives rights. It writes no policy and no role, because their names would limit nothing of what is in them. The
# parameters are the two that it sends: it cannot make a key exportable, nor import one. It deletes the key pairs
# of moves too (`tenant-<id>--move-<generation>`), and makes none.
path "secret/data/tenants/+/db" { capabilities = ["create", "read", "update"] }
path "secret/metadata/tenants/+/db" { capabilities = ["read", "delete"] }
path "secret/data/tenants/+/logins" { capabilities = ["create", "read", "update"] }
path "secret/metadata/tenants/+/logins" { capabilities = ["read", "delete"] }
path "transit/keys/tenant-*" {
  capabilities = ["create", "read", "update", "delete"]
  allowed_parameters = { "type" = ["aes256-gcm96"], "deletion_allowed" = [true] }
}
# A stop for a move: the entry with its number is made here, and deleted here when the stop has ended. The
# password in it is written by the run `out`, with the role `tenant-move`.
path "secret/data/moves/+" { capabilities = ["create", "read"] }
path "secret/metadata/moves/+" { capabilities = ["read", "delete"] }
