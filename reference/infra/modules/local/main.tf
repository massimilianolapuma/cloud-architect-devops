# A cluster on this Mac: a minikube profile on the project's Podman machine. No provider fits, so a script
# makes it, which is OpenTofu's last resort. `destroy` forgets the cluster and does not delete it: that is
# `task testbed:down`.
resource "terraform_data" "cluster" {
  input = {
    name          = var.name
    cpus          = var.cpus
    memory        = var.memory
    pod_cidr      = var.pod_cidr
    service_cidr  = var.service_cidr
    storage_addon = var.storage_addon
    facts_file    = var.facts_file
  }
  # A running profile is never changed: another value is another cluster, and the script says so.
  triggers_replace = [var.name, var.cpus, var.memory, var.pod_cidr, var.service_cidr, var.storage_addon]

  provisioner "local-exec" {
    command = "bash \"$CLUSTER_SCRIPT\""
    environment = {
      CLUSTER_SCRIPT        = coalesce(var.cluster_script, "${path.module}/cluster.sh")
      CLUSTER_NAME          = var.name
      CLUSTER_CPUS          = var.cpus
      CLUSTER_MEMORY        = var.memory
      CLUSTER_POD_CIDR      = var.pod_cidr
      CLUSTER_SERVICE_CIDR  = var.service_cidr
      CLUSTER_STORAGE_ADDON = var.storage_addon
      FACTS_FILE            = var.facts_file
    }
  }
}

locals {
  # Read through the resource's output, so that a first plan waits for the script.
  facts = jsondecode(file(terraform_data.cluster.output.facts_file))
}
