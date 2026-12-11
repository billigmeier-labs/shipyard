locals {
  account_id = data.aws_caller_identity.current.account_id
  partition  = "aws"

  ecr_repositories       = ["orders-api", "orders-console", "orders-loadgen"]
  ecr_preview_repository = "orders-api-preview"

  # ECS task roles created by the env layer are all named shipyard-ecs-*.
  # The deploy role may pass any of them; the preview role only these two (env layer iam.tf),
  # which reach the nonprod database secret, the preview log group and preview AppConfig only.
  ecs_role_prefix        = "shipyard-ecs-"
  preview_execution_role = "preview-execution"
  preview_task_role      = "preview-task"

  cluster_name = "shipyard"

  # Same name in the env layer (main.tf), which grants the console task role access to runs/*.
  metrics_bucket = "shipyard-metrics-${data.aws_caller_identity.current.account_id}"
}
