# OpenBao of one hub in K2 to K4: its storage is in memory, and it is not in dev mode. With TLS only, as in the bootstrap.
log_level = "debug" # why a sign-in was refused: the answer does not say it
storage "inmem" {}
listener "tcp" {
  address       = "0.0.0.0:8200"
  tls_cert_file = "/run/secrets/crt"
  tls_key_file  = "/run/secrets/key"
}
audit "file" "to-file" {
  description = "read by proof.mjs"
  options {
    file_path = "/tmp/audit.log"
  }
}
