# The provider is mocked, but OpenTofu runs a provisioner also then (seen with 1.13.12). So every run here
# names the stand-in script; check.sh also puts false minikube, kubectl and podman first on the PATH.
mock_provider "terraform" {
  mock_resource "terraform_data" {
    defaults = {
      output = { facts_file = "../../testdata/facts-sample.json" }
    }
  }
}

variables {
  site           = "site-t"
  name           = "cad"
  cpus           = 4
  memory         = "6g"
  pod_cidr       = "10.244.0.0/16"
  service_cidr   = "10.96.0.0/12"
  storage_addon  = "storage-provisioner"
  cluster_script = "../../testdata/stand-in.sh"
  facts_file     = "facts.json"
}

run "the_common_outputs" {
  assert {
    condition     = output.target == { provider = "site-t", kube_context = "cad", api_server = { address = "192.0.2.3", port = 8443 }, storage_provisioner = "example.invalid/disk" }
    error_message = "the output is not the four fields, taken from the facts"
  }
}

run "refuses_the_facts_of_another_cluster" {
  command = plan
  variables { name = "cad-b" }
  expect_failures = [output.target]
}

run "refuses_a_cluster_of_somebody_else" {
  command = plan
  variables { name = "minikube" }
  expect_failures = [var.name]
}

run "refuses_a_range_that_is_no_range" {
  command = plan
  variables { service_cidr = "10.96.0.0" }
  expect_failures = [var.service_cidr]
}

run "refuses_overlapping_ranges" {
  command = plan
  variables { pod_cidr = "10.96.0.0/16" }
  expect_failures = [var.pod_cidr]
}

run "refuses_a_site_that_cannot_be_a_folder" {
  command = plan
  variables { site = "Site A" }
  expect_failures = [var.site]
}
