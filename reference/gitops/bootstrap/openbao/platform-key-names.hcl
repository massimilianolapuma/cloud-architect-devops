# Which keys there are in Transit, by their names, for the comparison after a disaster: a key that belongs to no
# tenant and to no move is then on its list, and a person deletes it. This role reads no key, not even its versions
# (platform-archiver does), uses none and deletes none.
path "transit/keys" { capabilities = ["list"] }
