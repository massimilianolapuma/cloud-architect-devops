terraform {
  required_version = ">= 1.10.0, < 2.0.0"
}

module "cluster" {
  source         = "../../modules/local"
  site           = "site-a"
  name           = "cad"
  cpus           = 4
  memory         = "6g"
  pod_cidr       = "10.244.0.0/16"
  service_cidr   = "10.96.0.0/12"
  storage_addon  = "storage-provisioner"
  facts_file     = "${abspath(path.root)}/facts.json"
  cluster_script = var.cluster_script
}
