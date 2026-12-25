variable "cluster_script" {
  description = "Only for the tests: a stand-in for the script that makes the cluster."
  type        = string
  default     = null
}

# Written to target.json by ../../apply.sh.
output "target" {
  value = module.cluster.target
}
