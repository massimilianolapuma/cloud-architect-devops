# The common output of every target. Nothing after it asks which provider it is on.
output "target" {
  description = "The four fields of target.json."
  value = {
    provider     = var.site
    kube_context = local.facts.kube_context
    api_server = {
      address = local.facts.api_server.address
      port    = local.facts.api_server.port
    }
    storage_provisioner = local.facts.storage_provisioner
  }
  precondition {
    condition     = local.facts.kube_context == var.name
    error_message = "The facts are of the cluster ${local.facts.kube_context}, not of ${var.name}."
  }
}
