using System.Collections.Generic;
using Amazon.CDK;
using Amazon.CDK.AWS.ECR;
using Amazon.CDK.AWS.IAM;
using S3 = Amazon.CDK.AWS.S3;
using Constructs;

namespace Imperial2030.AwsCdk;

public sealed class SmallDeployStackProps : StackProps
{
    public string DeployTagKey { get; set; } = "DeployTarget";
    public string DeployTagValue { get; set; } = "imperial2030-small";
    public required string GitHubRepository { get; set; }
    public string GitHubBranch { get; set; } = "main";
    public string RepositoryName { get; set; } = "imperial2030-app";
}

/// <summary>
/// Minimal, near-zero-cost CI/CD infrastructure for auto-deploying to the single small t4g.small
/// Docker Compose EC2 instance on push to main. Completely independent of the scalable DataStack
/// and AppStack (no ECS, ALB, RDS, or Valkey).
/// </summary>
public sealed class SmallDeployStack : Stack
{
    private const string GitHubOidcUrl = "https://token.actions.githubusercontent.com";
    private const string GitHubOidcAudience = "sts.amazonaws.com";

    public Repository AppRepository { get; }
    public Role GitHubDeployRole { get; }
    public InstanceProfile Ec2InstanceProfile { get; }
    public S3.Bucket BackupBucket { get; }

    public SmallDeployStack(Construct scope, string id, SmallDeployStackProps props) : base(scope, id, props)
    {
        AppRepository = new Repository(this, "AppRepository", new RepositoryProps
        {
            RepositoryName = props.RepositoryName,
            ImageTagMutability = TagMutability.MUTABLE,
            RemovalPolicy = RemovalPolicy.DESTROY,
            EmptyOnDelete = true,
            LifecycleRules = new ILifecycleRule[]
            {
                new LifecycleRule
                {
                    RulePriority = 1,
                    Description = "Expire untagged images after 1 day",
                    TagStatus = TagStatus.UNTAGGED,
                    MaxImageAge = Duration.Days(1)
                },
                new LifecycleRule
                {
                    RulePriority = 2,
                    Description = "Retain at most 3 recent images (~300 MB total)",
                    TagStatus = TagStatus.ANY,
                    MaxImageCount = 3
                }
            }
        });

        var githubOidcProvider = new OpenIdConnectProvider(this, "GitHubOidcProvider", new OpenIdConnectProviderProps
        {
            Url = GitHubOidcUrl,
            ClientIds = new[] { GitHubOidcAudience }
        });

        // Scope trust strictly to pushes / workflow_dispatch on the configured repo + branch.
        var githubPrincipal = new OpenIdConnectPrincipal(githubOidcProvider, new Dictionary<string, object>
        {
            ["StringEquals"] = new Dictionary<string, object>
            {
                ["token.actions.githubusercontent.com:aud"] = GitHubOidcAudience,
                ["token.actions.githubusercontent.com:sub"] = $"repo:{props.GitHubRepository}:ref:refs/heads/{props.GitHubBranch}"
            }
        });

        GitHubDeployRole = new Role(this, "GitHubSmallDeployRole", new RoleProps
        {
            RoleName = "Imperial2030-GitHubSmallDeployRole",
            Description = $"Assumed by GitHub Actions ({props.GitHubRepository}@{props.GitHubBranch}) via OIDC to push images and deploy via SSM.",
            AssumedBy = githubPrincipal,
            MaxSessionDuration = Duration.Hours(1)
        });

        AppRepository.GrantPullPush(GitHubDeployRole);

        // Allow triggering AWS-RunShellScript ONLY on EC2 instances carrying the deploy tag
        // (avoids hardcoding an EC2 instance ID). Split into two statements because the SSM document
        // resource itself does not carry EC2 instance tags.
        GitHubDeployRole.AddToPolicy(new PolicyStatement(new PolicyStatementProps
        {
            Sid = "AllowSsmSendCommandToTaggedEc2",
            Actions = new[] { "ssm:SendCommand" },
            Resources = new[]
            {
                $"arn:{Aws.PARTITION}:ec2:{Aws.REGION}:{Aws.ACCOUNT_ID}:instance/*"
            },
            Conditions = new Dictionary<string, object>
            {
                ["StringEquals"] = new Dictionary<string, object>
                {
                    [$"ssm:resourceTag/{props.DeployTagKey}"] = props.DeployTagValue
                }
            }
        }));

        GitHubDeployRole.AddToPolicy(new PolicyStatement(new PolicyStatementProps
        {
            Sid = "AllowSsmRunShellScriptDocument",
            Actions = new[] { "ssm:SendCommand" },
            Resources = new[]
            {
                $"arn:{Aws.PARTITION}:ssm:{Aws.REGION}::document/AWS-RunShellScript"
            }
        }));

        // GetCommandInvocation / ListCommandInvocations do not support instance-level ARN scoping in IAM.
        GitHubDeployRole.AddToPolicy(new PolicyStatement(new PolicyStatementProps
        {
            Sid = "AllowSsmReadCommandStatus",
            Actions = new[] { "ssm:GetCommandInvocation", "ssm:ListCommandInvocations" },
            Resources = new[] { "*" }
        }));

        var ec2Role = new Role(this, "SmallEc2Role", new RoleProps
        {
            RoleName = "Imperial2030-SmallEc2Role",
            Description = "Instance role for the small t4g.small Docker Compose EC2 (SSM + read-only ECR pull).",
            AssumedBy = new ServicePrincipal("ec2.amazonaws.com"),
            ManagedPolicies = new[]
            {
                ManagedPolicy.FromAwsManagedPolicyName("AmazonSSMManagedInstanceCore")
            }
        });

        AppRepository.GrantPull(ec2Role);

        BackupBucket = new S3.Bucket(this, "DbBackupBucket", new S3.BucketProps
        {
            BucketName = $"imperial2030-db-backups-{Aws.ACCOUNT_ID}-{Aws.REGION}",
            BlockPublicAccess = S3.BlockPublicAccess.BLOCK_ALL,
            Encryption = S3.BucketEncryption.S3_MANAGED,
            EnforceSSL = true,
            RemovalPolicy = RemovalPolicy.RETAIN,
            LifecycleRules = new S3.ILifecycleRule[]
            {
                new S3.LifecycleRule
                {
                    Id = "ExpireDailyDumpsAfter30Days",
                    Prefix = "daily/",
                    Expiration = Duration.Days(30),
                    AbortIncompleteMultipartUploadAfter = Duration.Days(7)
                }
            }
        });

        // Write-only upload into daily/*: the EC2 instance can create new timestamped backups
        // but cannot list, read, or delete historical backups in S3.
        BackupBucket.GrantPut(ec2Role, "daily/*");

        Ec2InstanceProfile = new InstanceProfile(this, "SmallEc2InstanceProfile", new InstanceProfileProps
        {
            InstanceProfileName = "Imperial2030-SmallEc2Profile",
            Role = ec2Role
        });

        _ = new CfnOutput(this, "EcrRepositoryUri", new CfnOutputProps
        {
            Value = AppRepository.RepositoryUri,
            Description = "ECR repository URI for the small EC2 linux/arm64 app image"
        });

        _ = new CfnOutput(this, "GitHubDeployRoleArn", new CfnOutputProps
        {
            Value = GitHubDeployRole.RoleArn,
            Description = "IAM Role ARN assumed by GitHub Actions via OIDC"
        });

        _ = new CfnOutput(this, "Ec2InstanceProfileName", new CfnOutputProps
        {
            Value = Ec2InstanceProfile.InstanceProfileName,
            Description = "IAM Instance Profile to attach to the existing t4g.small EC2"
        });

        _ = new CfnOutput(this, "BackupBucketName", new CfnOutputProps
        {
            Value = BackupBucket.BucketName,
            Description = "Private S3 bucket for daily compressed PostgreSQL backups (30-day retention)"
        });
    }
}
