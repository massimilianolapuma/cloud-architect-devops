# shellcheck shell=bash
# shellcheck disable=SC2034 # used by the scripts that source this file
# Images of the containers of this piece, by digest. Read on 2026-12-25 from the registries.
PG_IMAGE="docker.io/library/postgres:17.12@sha256:00bac32e99d4924150fa2a55aa5ae7ef0cea493b04f9484af55219ca20152a57"
OPENBAO_IMAGE="docker.io/openbao/openbao:2.7.3@sha256:ba4b133eb9586630024e71a617e66f37f29cc3534cdd46a6233e098ceded8dc9"
NODE_IMAGE="docker.io/library/node:26.15.1-alpine3.25@sha256:5f34ae846dc28d3666d2929d94301a3cf79ca946c36f467525ee869dfb171e33"
# Built here, from Dockerfiles of this repository.
STORE_IMAGE="localhost/cad-pm/record-store:proof"
JOB_IMAGE="localhost/cad-pm/tenant-provisioner:proof"
