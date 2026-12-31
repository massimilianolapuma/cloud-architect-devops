# The runs of a move to another hub (provider migration, X1): one policy for all tenants. OpenBao fills in the name
# of the service account that signed in, `tenant-<id>` in the namespace `provisioning`. The endings with a star
# begin with two hyphens, which no id has, so `tenant-acme` gets nothing of `tenant-acme-move`.
path "transit/decrypt/{{identity.entity.aliases.__ACCESSOR__.metadata.service_account_name}}" { capabilities = ["update"] }
path "transit/encrypt/{{identity.entity.aliases.__ACCESSOR__.metadata.service_account_name}}" { capabilities = ["update"] }
# The pair of this move. It can be neither exportable nor imported: the type is the only parameter.
path "transit/keys/{{identity.entity.aliases.__ACCESSOR__.metadata.service_account_name}}--move-*" {
  capabilities = ["create", "read", "update"]
  allowed_parameters = { "type" = ["rsa-4096"] }
}
path "transit/decrypt/{{identity.entity.aliases.__ACCESSOR__.metadata.service_account_name}}--move-*" { capabilities = ["update"] }
# Not `create`: a late run must not make an entry again that the end of the stop has deleted.
path "secret/data/moves/{{identity.entity.aliases.__ACCESSOR__.metadata.service_account_name}}" { capabilities = ["read", "update"] }
