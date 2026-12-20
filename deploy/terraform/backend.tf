terraform {
  backend "s3" {
    bucket              = "outbox-loadtest-state-848474832332-eu-central-1"
    key                 = "lab/terraform.tfstate"
    region              = "eu-central-1"
    allowed_account_ids = ["848474832332"]
    encrypt             = true
    use_lockfile        = true
  }
}
