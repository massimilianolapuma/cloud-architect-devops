# shellcheck shell=bash
# Versions of reference/operator-access. The CloudNativePG operator and OpenBao are the
# bootstrap's (reference/gitops/bootstrap/versions.sh), shared with the control-plane proof.

# PostgreSQL 17.12, standard operand image: it carries pgaudit (the minimal one does not).
OA_PG_IMAGE="ghcr.io/cloudnative-pg/postgresql:17.12-standard-trixie"
# RustFS, the S3 store of E9 (named in the agnostic-vs-native chapter).
OA_RUSTFS_IMAGE="rustfs/rustfs:1.0.6"
# The workload Pods E7 lists.
OA_PAUSE_IMAGE="registry.k8s.io/pause:3.10"
