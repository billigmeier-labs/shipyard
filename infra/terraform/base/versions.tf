terraform {
  required_version = ">= 1.10"

  required_providers {
    aws = {
      source  = "hashicorp/aws"
      version = "~> 6.0"
    }
  }

  backend "s3" {
    bucket       = "joshb-terraform-state-983889169993"
    key          = "shipyard/base.tfstate"
    region       = "us-east-1"
    encrypt      = true
    use_lockfile = true
  }
}

provider "aws" {
  region = var.region

  default_tags {
    tags = {
      project = "shipyard"
      # Everything in this layer is kept between demos; `just env down`'s leftover check skips it.
      demo-run = "persistent"
    }
  }
}

data "aws_caller_identity" "current" {}
