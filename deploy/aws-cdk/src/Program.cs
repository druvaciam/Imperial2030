using Amazon.CDK;

namespace Imperial2030.AwsCdk;

internal static class Program
{
    public static void Main(string[] args)
    {
        var app = new App();

        string account = System.Environment.GetEnvironmentVariable("CDK_DEFAULT_ACCOUNT")
            ?? app.Node.TryGetContext("account")?.ToString()
            ?? "267950237925";
        string region = System.Environment.GetEnvironmentVariable("CDK_DEFAULT_REGION")
            ?? app.Node.TryGetContext("region")?.ToString()
            ?? "eu-central-1";

        bool ephemeral = ParseBoolContext(app, "ephemeral", defaultValue: true);

        var env = new Amazon.CDK.Environment { Account = account, Region = region };

        var dataStack = new DataStack(app, "Imperial2030-Data", new DataStackProps
        {
            Env = env,
            Ephemeral = ephemeral,
            TerminationProtection = !ephemeral,
            Description = "Imperial 2030 stateful data layer: VPC (no NAT), RDS PostgreSQL, ElastiCache Valkey, Secrets"
        });

        var appStack = new AppStack(app, "Imperial2030-App", new AppStackProps
        {
            Env = env,
            Ephemeral = ephemeral,
            Vpc = dataStack.Vpc,
            EcsSecurityGroup = dataStack.EcsSecurityGroup,
            Database = dataStack.Database,
            DatabaseSecret = dataStack.DatabaseSecret,
            ValkeyEndpoint = dataStack.ValkeyEndpoint,
            ValkeyPort = dataStack.ValkeyPort,
            JwtSecret = dataStack.JwtSecret,
            ScaleOutThreshold = ParseIntContext(app, "scaleOutThreshold", 80),
            ScaleInCpuThreshold = ParseIntContext(app, "scaleInCpuThreshold", 10),
            ScaleInMemThreshold = ParseIntContext(app, "scaleInMemThreshold", 50),
            ScaleInMinutes = ParseIntContext(app, "scaleInMinutes", 15),
            MinGameTasks = ParseIntContext(app, "minGameTasks", 1),
            MaxGameTasks = ParseIntContext(app, "maxGameTasks", 8),
            MaxEc2Instances = ParseIntContext(app, "maxEc2Instances", 6),
            BotTurnDelayMs = ParseIntContext(app, "botTurnDelayMs", 5000),
            BotUnitActionDelayMs = ParseIntContext(app, "botUnitActionDelayMs", 2000),
            LobbyDbMaxPoolSize = ParseIntContext(app, "lobbyDbMaxPoolSize", 8),
            GameDbMaxPoolSize = ParseIntContext(app, "gameDbMaxPoolSize", 10),
            NotificationUrl = app.Node.TryGetContext("notificationUrl")?.ToString() ?? string.Empty,
            NotificationKeySecretName = app.Node.TryGetContext("notificationKeySecretName")?.ToString() ?? string.Empty,
            Description = "Imperial 2030 ECS-on-EC2 Graviton cluster: common Lobby + auto-scaling Game service behind ALB"
        });

        appStack.AddStackDependency(dataStack);

        _ = new SmallDeployStack(app, "Imperial2030-SmallDeploy", new SmallDeployStackProps
        {
            Env = env,
            DeployTagKey = app.Node.TryGetContext("smallDeployTagKey")?.ToString() ?? "DeployTarget",
            DeployTagValue = app.Node.TryGetContext("smallDeployTagValue")?.ToString() ?? "imperial2030-small",
            GitHubRepository = app.Node.TryGetContext("githubRepo")?.ToString() ?? "druvaciam/Imperial2030",
            GitHubBranch = app.Node.TryGetContext("githubBranch")?.ToString() ?? "main",
            Description = "Minimal CI/CD plumbing (ECR + GitHub OIDC + SSM + S3 DB backups) for auto-deploying to the small t4g.small EC2"
        });

        app.Synth();
    }

    private static bool ParseBoolContext(App app, string key, bool defaultValue)
    {
        var raw = app.Node.TryGetContext(key);
        if (raw is bool b) return b;
        return raw != null && bool.TryParse(raw.ToString(), out bool parsed) ? parsed : defaultValue;
    }

    private static int ParseIntContext(App app, string key, int defaultValue)
    {
        var raw = app.Node.TryGetContext(key);
        if (raw is int i) return i;
        return raw != null && int.TryParse(raw.ToString(), out int parsed) ? parsed : defaultValue;
    }
}
