# Imperial 2030 — Scalable AWS Deployment (C# CDK v2)

Deploys a common **Lobby** ECS service and an independently auto-scaling **Game** ECS service on **Graviton ARM64 EC2 (`t4g.small`)** behind an Application Load Balancer, backed by **RDS PostgreSQL 17 (`db.t4g.micro`)** and **ElastiCache Valkey 8 (`cache.t4g.micro`)** with **zero NAT Gateways**.

## Architecture & Scaling
- **Lobby service (`1` task):** `256` CPU / `384–768 MiB` RAM — serves Blazor WASM, `/api/auth/*`, `/api/games/paged`, `/api/games/available-bots`, `/api/games/*/replay/*`.
- **Game service (`1–8` tasks):** `1024` CPU / `768–1536 MiB` RAM — serves `/api/games/*`, `/api/maneuver/*`, `/gamehub*` (with ALB 30-min sticky cookies for SignalR negotiate + WebSocket).
- **Scale out:** CPU `>= 80%` or Memory `>= 80%` for `2` minutes → `+1` task (`+2` at `>= 95%` CPU); ECS Managed Scaling automatically adds `t4g.small` EC2 nodes up to `maxEc2Instances` (`6`).
- **Scale in:** CPU `<= 10%` AND Memory `<= 50%` for `15` minutes → `-1` task down to `1`; ECS drains and terminates extra EC2 nodes automatically.
- **Cost:** ~\$2.15/day idle (`1× t4g.small` + ALB + `db.t4g.micro` + `cache.t4g.micro`, no NAT Gateway).

## Commands

Run from `deploy/aws-cdk/`:

```powershell
# Preview CloudFormation templates & check for errors
cdk synth --strict

# Preview changes before deploying
cdk diff

# Deploy both stacks (builds & pushes linux/arm64 Docker image automatically)
cdk deploy --all

# Optional: deploy with 500ms bot delay for fast load testing
cdk deploy --all -c botTurnDelayMs=500 -c botUnitActionDelayMs=500

# Optional: enable AWS Lambda notifications (store NOTIFICATION_API_KEY in Secrets Manager first)
# aws secretsmanager create-secret --name imperial2030/notification-api-key --secret-string "<key>"
cdk deploy Imperial2030-App `
  -c notificationUrl=https://gdi7i7ciq25w5d3skpcatlhcze0vmcrn.lambda-url.eu-central-1.on.aws `
  -c notificationKeySecretName=imperial2030/notification-api-key

# Tear down everything cleanly (default context ephemeral=true destroys RDS, Valkey, Secrets, Logs)
cdk destroy --all
```

## Small Single-EC2 Auto-Deploy Stack (`Imperial2030-SmallDeploy`)

Independent of `Imperial2030-Data` / `Imperial2030-App` — deploys only the near-zero-cost CI/CD & backup plumbing (~$0.03/month for ECR + S3 backups) so GitHub Actions (`.github/workflows/deploy-aws-small.yml`) auto-deploys pushes to `main` onto any `t4g.small` EC2 carrying tag `DeployTarget=imperial2030-small` via OIDC + ECR + SSM without hardcoded instance IDs, static keys, or opening SSH port 22:

```powershell
cdk diff Imperial2030-SmallDeploy
cdk deploy Imperial2030-SmallDeploy
```
