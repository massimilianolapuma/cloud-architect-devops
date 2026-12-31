# The common inputs of every target: name, cpus, memory, pod_cidr, service_cidr.

variable "name" {
  description = "Name of the cluster; here the minikube profile, which is its kube context too."
  type        = string
  validation {
    condition     = contains(["cad", "cad-b"], var.name)
    error_message = "The project has the profiles cad and cad-b only. Every other one belongs to somebody else."
  }
}

variable "cpus" {
  description = "CPUs of the node."
  type        = number
}

variable "memory" {
  description = "Memory of the node, as minikube takes it."
  type        = string
  validation {
    condition     = can(regex("^[1-9][0-9]*[gm]$", var.memory))
    error_message = "Memory is a number with g or m, such as 6g."
  }
}

variable "service_cidr" {
  description = "Addresses of the Services."
  type        = string
  validation {
    condition     = can(cidrhost(var.service_cidr, 0)) && can(regex("/", var.service_cidr))
    error_message = "service_cidr is a range such as 10.96.0.0/12."
  }
}

variable "pod_cidr" {
  description = "Addresses of the Pods."
  type        = string
  validation {
    condition     = can(cidrhost(var.pod_cidr, 0)) && can(regex("/", var.pod_cidr))
    error_message = "pod_cidr is a range such as 10.244.0.0/16."
  }
  # Two ranges overlap when the shorter prefix, applied to both, gives the same network.
  validation {
    condition = !can(cidrhost(var.service_cidr, 0)) || !can(cidrhost(var.pod_cidr, 0)) || try(
      cidrhost(format("%s/%s", split("/", var.pod_cidr)[0], min(split("/", var.pod_cidr)[1], split("/", var.service_cidr)[1])), 0)
      != cidrhost(format("%s/%s", split("/", var.service_cidr)[0], min(split("/", var.pod_cidr)[1], split("/", var.service_cidr)[1])), 0),
    true)
    error_message = "pod_cidr and service_cidr overlap."
  }
}

# The module's own inputs. A module for a cloud has others.

variable "site" {
  description = "Output `provider`: the folder of the release files, and the name of the target in the ApplicationSet."
  type        = string
  validation {
    condition     = can(regex("^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$", var.site))
    error_message = "The name is a folder of the release repository: small letters, digits and hyphens."
  }
}

variable "storage_addon" {
  description = "The addon of minikube that makes the volumes."
  type        = string
  validation {
    condition     = contains(["storage-provisioner", "storage-provisioner-rancher"], var.storage_addon)
    error_message = "storage-provisioner or storage-provisioner-rancher."
  }
}

variable "facts_file" {
  description = "Where the script writes what it read from the cluster."
  type        = string
}

variable "cluster_script" {
  description = "Only for the tests: a stand-in for cluster.sh."
  type        = string
  default     = null
}
