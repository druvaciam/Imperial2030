using System.Collections.Generic;
using Amazon.CDK;
using Amazon.CDK.AWS.AutoScaling;
using Amazon.CDK.AWS.CloudWatch;
using Amazon.CDK.AWS.EC2;
using Amazon.CDK.AWS.Ecr.Assets;
using Amazon.CDK.AWS.ECS;
using Amazon.CDK.AWS.ElasticLoadBalancingV2;
using Amazon.CDK.AWS.IAM;
using Amazon.CDK.AWS.Logs;
using Amazon.CDK.AWS.RDS;
using Amazon.CDK.AWS.SecretsManager;
using Constructs;
using AppScaling = Amazon.CDK.AWS.ApplicationAutoScaling;
using EcsNetworkMode = Amazon.CDK.AWS.ECS.NetworkMode;
using Path = System.IO.Path;

namespace Imperial2030.AwsCdk;

public sealed class AppStackProps : StackProps
{
    public bool Ephemeral { get; set; } = true;
    public required IVpc Vpc { get; set; }
    public required ISecurityGroup EcsSecurityGroup { get; set; }
    public required IDatabaseInstance Database { get; set; }
    public required ISecret DatabaseSecret { get; set; }
    public required string ValkeyEndpoint { get; set; }
    public required string ValkeyPort { get; set; }
    public required ISecret JwtSecret { get; set; }
    public int ScaleOutThreshold { get; set; } = 80;
    public int ScaleInCpuThreshold { get; set; } = 10;
    public int ScaleInMemThreshold { get; set; } = 50;
    public int ScaleInMinutes { get; set; } = 15;
    public int MinGameTasks { get; set; } = 1;
    public int MaxGameTasks { get; set; } = 8;
    public int MaxEc2Instances { get; set; } = 6;
    public int BotTurnDelayMs { get; set; } = 5000;
    public int BotUnitActionDelayMs { get; set; } = 2000;
    public int LobbyDbMaxPoolSize { get; set; } = 8;
    public int GameDbMaxPoolSize { get; set; } = 10;
    public string NotificationUrl { get; set; } = string.Empty;
    public string NotificationKeySecretName { get; set; } = string.Empty;
}

public sealed class AppStack : Stack
{
    private const int ContainerPort = 8080;

    public AppStack(Construct scope, string id, AppStackProps props) : base(scope, id, props)
    {
        var removalPolicy = props.Ephemeral ? RemovalPolicy.DESTROY : RemovalPolicy.RETAIN;

        var cluster = new Cluster(this, "Cluster", new ClusterProps
        {
            Vpc = props.Vpc,
            ContainerInsightsV2 = ContainerInsights.ENABLED
        });

        // Cheaper Graviton ARM64 EC2 Auto Scaling Group managed by ECS Capacity Provider.
        // Idle baseline: 1x t4g.small fits both 1 Lobby task + 1 Game task (~$0.40/day);
        // scales up to MaxEc2Instances as Game tasks scale out, and drains idle nodes back to 1.
        var ecsInstanceRole = new Role(this, "EcsInstanceRole", new RoleProps
        {
            AssumedBy = new ServicePrincipal("ec2.amazonaws.com"),
            ManagedPolicies = new[]
            {
                ManagedPolicy.FromAwsManagedPolicyName("AmazonSSMManagedInstanceCore")
            }
        });

        var launchTemplate = new LaunchTemplate(this, "EcsNodeLaunchTemplate", new LaunchTemplateProps
        {
            InstanceType = Amazon.CDK.AWS.EC2.InstanceType.Of(InstanceClass.BURSTABLE4_GRAVITON, InstanceSize.SMALL),
            MachineImage = EcsOptimizedImage.AmazonLinux2023(AmiHardwareType.ARM),
            SecurityGroup = props.EcsSecurityGroup,
            AssociatePublicIpAddress = true,
            Role = ecsInstanceRole,
            UserData = UserData.ForLinux()
        });

        var asg = new AutoScalingGroup(this, "EcsAsg", new AutoScalingGroupProps
        {
            Vpc = props.Vpc,
            VpcSubnets = new SubnetSelection { SubnetType = SubnetType.PUBLIC },
            LaunchTemplate = launchTemplate,
            MinCapacity = 1,
            MaxCapacity = props.MaxEc2Instances
        });

        var capacityProvider = new AsgCapacityProvider(this, "EcsCapacityProvider", new AsgCapacityProviderProps
        {
            AutoScalingGroup = asg,
            EnableManagedScaling = true,
            TargetCapacityPercent = 100,
            MinimumScalingStepSize = 1,
            MaximumScalingStepSize = 2,
            EnableManagedDraining = true,
            EnableManagedTerminationProtection = false
        });
        cluster.AddAsgCapacityProvider(capacityProvider);

        // Build & push linux/arm64 container image once from the existing Postgres Dockerfile;
        // shared by both Lobby and Game ECS services.
        string repoRoot = Path.GetFullPath(Path.Combine(System.AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        if (!System.IO.File.Exists(Path.Combine(repoRoot, "Imperial2030.sln")))
        {
            repoRoot = Path.GetFullPath(Path.Combine(System.Environment.CurrentDirectory, "..", ".."));
        }

        var imageAsset = new DockerImageAsset(this, "AppImage", new DockerImageAssetProps
        {
            Directory = repoRoot,
            File = "deploy/imperial2030-pg/Dockerfile",
            Platform = Platform_.LINUX_ARM64,
            IgnoreMode = IgnoreMode.DOCKER,
            Exclude = new[]
            {
                ".git",
                ".vs",
                ".claude",
                ".agents",
                "python_rl",
                "Tests",
                "TestAuth",
                "VueReplayViewer",
                "tools",
                "Imperial2030.Functions",
                "deploy/aws-cdk",
                "deploy/imperial2030-scale",
                "deploy/imperial2030-sqlserver",
                "**/cdk.out",
                "**/bin",
                "**/obj",
                "**/publish",
                "**/Publish",
                "**/logs",
                "**/*.db",
                "**/*.db-wal",
                "**/*.db-shm",
                "**/*.tar",
                "**/*.pdf",
                "**/*.log",
                "**/*.zip",
                "**/*.user"
            }
        });
        var containerImage = ContainerImage.FromDockerImageAsset(imageAsset);

        var logGroup = new LogGroup(this, "AppLogs", new LogGroupProps
        {
            Retention = RetentionDays.TWO_WEEKS,
            RemovalPolicy = removalPolicy
        });

        // Build shared environment & secrets for both Lobby and Game services.
        string pgHost = props.Database.DbInstanceEndpointAddress;
        string pgPort = props.Database.DbInstanceEndpointPort;
        string redisCs = $"{props.ValkeyEndpoint}:{props.ValkeyPort}";

        Dictionary<string, string> BuildEnv(string serviceRole, int dbMaxPoolSize) => new()
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            // Leave 30% container RAM headroom for ONNX Runtime native weights/buffers inside t4g.small.
            ["DOTNET_GCHeapHardLimitPercent"] = "70",
            ["Database__Provider"] = "Postgres",
            ["Redis__ConnectionString"] = redisCs,
            ["Redis__ChannelPrefix"] = "imperial2030",
            ["BotTiming__TurnDelayMs"] = props.BotTurnDelayMs.ToString(),
            ["BotTiming__UnitActionDelayMs"] = props.BotUnitActionDelayMs.ToString(),
            // Explicitly set (empty string disables webhook calls instead of falling back to appsettings.json's Azure URL).
            ["AzureFunctionNotificationUrl"] = props.NotificationUrl,
            ["ServiceRole"] = serviceRole,
            // Pass non-secret Postgres fields; password injected from Secrets Manager via Npgsql PGPASSWORD env var.
            // Maximum Pool Size keeps total cluster connections (1*Lobby + MaxGameTasks*Game) under db.t4g.micro's ~90 cap.
            ["ConnectionStrings__DefaultConnection"] =
                $"Host={pgHost};Port={pgPort};Database={DataStack.DatabaseName};Username={DataStack.DatabaseUsername};Maximum Pool Size={dbMaxPoolSize};SSL Mode=Require;Trust Server Certificate=true"
        };

        var sharedSecrets = new Dictionary<string, Amazon.CDK.AWS.ECS.Secret>
        {
            ["Jwt__Key"] = Amazon.CDK.AWS.ECS.Secret.FromSecretsManager(props.JwtSecret),
            // Npgsql honors PGPASSWORD automatically when Password is omitted from the connection string.
            ["PGPASSWORD"] = Amazon.CDK.AWS.ECS.Secret.FromSecretsManager(props.DatabaseSecret, "password")
        };
        if (!string.IsNullOrWhiteSpace(props.NotificationKeySecretName))
        {
            var notificationKeySecret = Amazon.CDK.AWS.SecretsManager.Secret.FromSecretNameV2(
                this,
                "NotificationKeySecret",
                props.NotificationKeySecretName);
            sharedSecrets["AzureFunctionNotificationKey"] = Amazon.CDK.AWS.ECS.Secret.FromSecretsManager(notificationKeySecret);
        }

        // --- 1. Common Lobby Service (1-2 lightweight tasks) ---
        var lobbyTaskDef = new Ec2TaskDefinition(this, "LobbyTaskDef", new Ec2TaskDefinitionProps
        {
            NetworkMode = EcsNetworkMode.BRIDGE
        });
        var lobbyContainer = lobbyTaskDef.AddContainer("lobby", new ContainerDefinitionOptions
        {
            Image = containerImage,
            Cpu = 256,
            MemoryReservationMiB = 384,
            MemoryLimitMiB = 768,
            StopTimeout = Duration.Seconds(30),
            Environment = BuildEnv("Lobby", props.LobbyDbMaxPoolSize),
            Secrets = sharedSecrets,
            Logging = LogDrivers.AwsLogs(new AwsLogDriverProps
            {
                LogGroup = logGroup,
                StreamPrefix = "lobby"
            })
        });
        lobbyContainer.AddPortMappings(new PortMapping
        {
            ContainerPort = ContainerPort,
            HostPort = 0, // Dynamic port mapping so multiple tasks share a single t4g.small cleanly.
            Protocol = Amazon.CDK.AWS.ECS.Protocol.TCP
        });

        var lobbyService = new Ec2Service(this, "LobbyService", new Ec2ServiceProps
        {
            Cluster = cluster,
            TaskDefinition = lobbyTaskDef,
            DesiredCount = 1,
            MinHealthyPercent = 50,
            MaxHealthyPercent = 200,
            HealthCheckGracePeriod = Duration.Seconds(60),
            CircuitBreaker = new DeploymentCircuitBreaker { Enable = true, Rollback = true },
            CapacityProviderStrategies = new ICapacityProviderStrategy[]
            {
                new CapacityProviderStrategy { CapacityProvider = capacityProvider.CapacityProviderName, Weight = 1 }
            }
        });

        // --- 2. Auto-Scaling Game Worker Service (1-N tasks) ---
        var gameTaskDef = new Ec2TaskDefinition(this, "GameTaskDef", new Ec2TaskDefinitionProps
        {
            NetworkMode = EcsNetworkMode.BRIDGE
        });
        var gameContainer = gameTaskDef.AddContainer("game", new ContainerDefinitionOptions
        {
            Image = containerImage,
            Cpu = 1024,
            MemoryReservationMiB = 768,
            MemoryLimitMiB = 1536,
            StopTimeout = Duration.Seconds(30), // Matches BotService graceful SIGTERM drain (15s + margin).
            Environment = BuildEnv("Game", props.GameDbMaxPoolSize),
            Secrets = sharedSecrets,
            Logging = LogDrivers.AwsLogs(new AwsLogDriverProps
            {
                LogGroup = logGroup,
                StreamPrefix = "game"
            })
        });
        gameContainer.AddPortMappings(new PortMapping
        {
            ContainerPort = ContainerPort,
            HostPort = 0,
            Protocol = Amazon.CDK.AWS.ECS.Protocol.TCP
        });

        var gameService = new Ec2Service(this, "GameService", new Ec2ServiceProps
        {
            Cluster = cluster,
            TaskDefinition = gameTaskDef,
            DesiredCount = props.MinGameTasks,
            MinHealthyPercent = 50,
            MaxHealthyPercent = 200,
            HealthCheckGracePeriod = Duration.Seconds(60),
            CircuitBreaker = new DeploymentCircuitBreaker { Enable = true, Rollback = true },
            CapacityProviderStrategies = new ICapacityProviderStrategy[]
            {
                new CapacityProviderStrategy { CapacityProvider = capacityProvider.CapacityProviderName, Weight = 1 }
            }
        });

        // --- 3. Application Load Balancer (common Lobby + Game path routing + WebSocket stickiness) ---
        var albSg = new SecurityGroup(this, "AlbSg", new SecurityGroupProps
        {
            Vpc = props.Vpc,
            Description = "Public HTTP access to Imperial 2030 ALB",
            AllowAllOutbound = true
        });
        albSg.AddIngressRule(Peer.AnyIpv4(), Port.Tcp(80), "HTTP from internet");
        // Keep this ingress rule in AppStack so DataStack never takes a reverse dependency on AlbSg.
        _ = new CfnSecurityGroupIngress(this, "EcsFromAlbDynamicPorts", new CfnSecurityGroupIngressProps
        {
            GroupId = props.EcsSecurityGroup.SecurityGroupId,
            SourceSecurityGroupId = albSg.SecurityGroupId,
            IpProtocol = "tcp",
            FromPort = 32768,
            ToPort = 65535,
            Description = "Dynamic container ports from ALB"
        });

        var alb = new ApplicationLoadBalancer(this, "Alb", new ApplicationLoadBalancerProps
        {
            Vpc = props.Vpc,
            VpcSubnets = new SubnetSelection { SubnetType = SubnetType.PUBLIC },
            InternetFacing = true,
            SecurityGroup = albSg,
            IdleTimeout = Duration.Seconds(120)
        });

        var healthCheck = new Amazon.CDK.AWS.ElasticLoadBalancingV2.HealthCheck
        {
            Path = "/health",
            Interval = Duration.Seconds(30),
            Timeout = Duration.Seconds(5),
            HealthyThresholdCount = 2,
            UnhealthyThresholdCount = 3,
            HealthyHttpCodes = "200"
        };

        var lobbyTg = new ApplicationTargetGroup(this, "LobbyTg", new ApplicationTargetGroupProps
        {
            Vpc = props.Vpc,
            Port = 80,
            Protocol = ApplicationProtocol.HTTP,
            TargetType = TargetType.INSTANCE,
            HealthCheck = healthCheck,
            DeregistrationDelay = Duration.Seconds(30),
            StickinessCookieDuration = Duration.Minutes(30)
        });
        lobbyService.AttachToApplicationTargetGroup(lobbyTg);

        var gameTg = new ApplicationTargetGroup(this, "GameTg", new ApplicationTargetGroupProps
        {
            Vpc = props.Vpc,
            Port = 80,
            Protocol = ApplicationProtocol.HTTP,
            TargetType = TargetType.INSTANCE,
            HealthCheck = healthCheck,
            DeregistrationDelay = Duration.Seconds(60),
            // Sticky cookie guarantees SignalR negotiate + WebSocket upgrade hit the same Game task.
            StickinessCookieDuration = Duration.Minutes(30)
        });
        gameService.AttachToApplicationTargetGroup(gameTg);

        var httpListener = alb.AddListener("HttpListener", new BaseApplicationListenerProps
        {
            Port = 80,
            Open = false,
            DefaultTargetGroups = new IApplicationTargetGroup[] { lobbyTg }
        });

        // Higher-priority rules keep Lobby listing, bot catalog, replay, and auth on the Lobby tier.
        // ALB allows at most 5 path patterns per rule, so the session-scoped replay endpoints
        // (/api/games/replay/{sessionId}[/...]) live on Priority 11 alongside Priority 10's
        // /api/games/{gameId}/replay/start — keeping every in-memory ReplaySessionManager call on lobbyTg.
        httpListener.AddTargetGroups("LobbyEndpoints", new AddApplicationTargetGroupsProps
        {
            Priority = 10,
            Conditions = new[]
            {
                ListenerCondition.PathPatterns(new[]
                {
                    "/api/games/paged",
                    "/api/games/available-bots",
                    "/api/games/*/replay/*",
                    "/api/auth/*",
                    "/health"
                })
            },
            TargetGroups = new IApplicationTargetGroup[] { lobbyTg }
        });

        httpListener.AddTargetGroups("LobbyReplayEndpoints", new AddApplicationTargetGroupsProps
        {
            Priority = 11,
            Conditions = new[]
            {
                ListenerCondition.PathPatterns(new[]
                {
                    "/api/games/replay/*"
                })
            },
            TargetGroups = new IApplicationTargetGroup[] { lobbyTg }
        });

        // Game rooms, maneuvers, and live SignalR hubs route to the auto-scaling Game worker tier.
        httpListener.AddTargetGroups("GameEndpoints", new AddApplicationTargetGroupsProps
        {
            Priority = 20,
            Conditions = new[]
            {
                ListenerCondition.PathPatterns(new[]
                {
                    "/gamehub*",
                    "/api/maneuver/*",
                    "/api/games/*"
                })
            },
            TargetGroups = new IApplicationTargetGroup[] { gameTg }
        });

        // --- 4. GameService Auto-Scaling (CPU/RAM >= 80% scale out; CPU <= 10% & RAM <= 50% for 15m scale in) ---
        var scaling = gameService.AutoScaleTaskCount(new AppScaling.EnableScalingProps
        {
            MinCapacity = props.MinGameTasks,
            MaxCapacity = props.MaxGameTasks
        });

        var cpuMetric = gameService.MetricCpuUtilization(new MetricOptions
        {
            Period = Duration.Minutes(1),
            Statistic = "Average"
        });
        var memMetric = gameService.MetricMemoryUtilization(new MetricOptions
        {
            Period = Duration.Minutes(1),
            Statistic = "Average"
        });

        // Scale out on CPU >= ScaleOutThreshold (80% -> +1 task, 95% -> +2 tasks) for 2 consecutive minutes.
        scaling.ScaleOnMetric("GameCpuScaleOutPolicy", new AppScaling.BasicStepScalingPolicyProps
        {
            Metric = cpuMetric,
            ScalingSteps = new AppScaling.IScalingInterval[]
            {
                new AppScaling.ScalingInterval { Upper = props.ScaleOutThreshold, Change = 0 },
                new AppScaling.ScalingInterval { Lower = props.ScaleOutThreshold, Change = 1 },
                new AppScaling.ScalingInterval { Lower = 95, Change = 2 }
            },
            AdjustmentType = AppScaling.AdjustmentType.CHANGE_IN_CAPACITY,
            Cooldown = Duration.Seconds(120),
            EvaluationPeriods = 2,
            DatapointsToAlarm = 2
        });

        // Scale out independently on Memory >= ScaleOutThreshold (80% -> +1 task) for 2 consecutive minutes.
        scaling.ScaleOnMetric("GameMemScaleOutPolicy", new AppScaling.BasicStepScalingPolicyProps
        {
            Metric = memMetric,
            ScalingSteps = new AppScaling.IScalingInterval[]
            {
                new AppScaling.ScalingInterval { Upper = props.ScaleOutThreshold, Change = 0 },
                new AppScaling.ScalingInterval { Lower = props.ScaleOutThreshold, Change = 1 }
            },
            AdjustmentType = AppScaling.AdjustmentType.CHANGE_IN_CAPACITY,
            Cooldown = Duration.Seconds(120),
            EvaluationPeriods = 2,
            DatapointsToAlarm = 2
        });

        // Scale-in only when BOTH CPU <= 10% AND Memory <= 50% continuously for ScaleInMinutes (15m).
        // Uses a CloudWatch Metric Math expression (standard metric alarm, supported natively by
        // Application Auto Scaling, unlike CompositeAlarm): evaluates to 0 when idle, 1 when busy.
        var idleSignalMetric = new MathExpression(new MathExpressionProps
        {
            Expression = $"IF(cpu <= {props.ScaleInCpuThreshold} AND mem <= {props.ScaleInMemThreshold}, 0, 1)",
            UsingMetrics = new Dictionary<string, IMetric>
            {
                ["cpu"] = cpuMetric,
                ["mem"] = memMetric
            },
            Period = Duration.Minutes(1),
            Label = "GameServiceIdleSignal"
        });

        scaling.ScaleOnMetric("GameLowLoadScaleInPolicy", new AppScaling.BasicStepScalingPolicyProps
        {
            Metric = idleSignalMetric,
            ScalingSteps = new AppScaling.IScalingInterval[]
            {
                new AppScaling.ScalingInterval { Upper = 0, Change = -1 },
                new AppScaling.ScalingInterval { Lower = 1, Change = 0 }
            },
            AdjustmentType = AppScaling.AdjustmentType.CHANGE_IN_CAPACITY,
            Cooldown = Duration.Seconds(300),
            EvaluationPeriods = props.ScaleInMinutes,
            DatapointsToAlarm = props.ScaleInMinutes
        });

        _ = new CfnOutput(this, "AlbUrl", new CfnOutputProps { Value = $"http://{alb.LoadBalancerDnsName}" });
        _ = new CfnOutput(this, "EcsClusterName", new CfnOutputProps { Value = cluster.ClusterName });
        _ = new CfnOutput(this, "LobbyServiceName", new CfnOutputProps { Value = lobbyService.ServiceName });
        _ = new CfnOutput(this, "GameServiceName", new CfnOutputProps { Value = gameService.ServiceName });
        _ = new CfnOutput(this, "DestroyCommand", new CfnOutputProps { Value = "cdk destroy --all" });
    }
}
