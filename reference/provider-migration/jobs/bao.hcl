# OpenBao of one hub in K2 to K4: its storage is in memory, and it is not in dev mode. Without TLS, as in the bootstrap (X10).
log_level = "debug" # why a sign-in was refused: the answer does not say it
storage "inmem" {}
listener "tcp" {
  address     = "0.0.0.0:8200"
  tls_disable = true
}
audit "file" "to-file" {
  description = "read by proof.mjs"
  options {
    file_path = "/tmp/audit.log"
  }
}
