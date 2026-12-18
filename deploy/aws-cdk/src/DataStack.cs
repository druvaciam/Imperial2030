using Amazon.CDK;
using Amazon.CDK.AWS.EC2;
using Amazon.CDK.AWS.ElastiCache;
using Amazon.CDK.AWS.RDS;
using Amazon.CDK.AWS.SecretsManager;
using Constructs;

namespace Imperial2030.AwsCdk;

public sealed class DataStackProps : StackProps
{
    public bool Ephemeral { get; set; } = true;
}

public sealed class DataStack : Stack
{
    public const string DatabaseName = "imperial2030";
    public const string DatabaseUsername = "imperial";

    public IVpc Vpc { get; }
    public ISecurityGroup EcsSecurityGroup { get; }
    public IDatabaseInstance Database { get; }
    public ISecret DatabaseSecret { get; }
    public string ValkeyEndpoint { get; }
    public string ValkeyPort { get; }
    public ISecret JwtSecret { get; }

    public DataStack(Construct scope, string id, DataStackProps props) : base(scope, id, props)
    {
        var removalPolicy = props.Ephemeral ? RemovalPolicy.DESTROY : RemovalPolicy.RETAIN;

        // Zero NAT Gateways (~$33/mo saved): ECS EC2 nodes live in public subnets with strict SGs
        // (inbound ONLY from the ALB), while RDS PostgreSQL and ElastiCache Valkey live in isolated subnets.
        Vpc = new Vpc(this, "Vpc", new VpcProps
        {
            MaxAzs = 2,
            NatGateways = 0,
            SubnetConfiguration = new ISubnetConfiguration[]
            {
                new SubnetConfiguration
                {
                    Name = "public",
                    SubnetType = SubnetType.PUBLIC,
                    CidrMask = 24
                },
                new SubnetConfiguration
                {
                    Name = "isolated",
                    SubnetType = SubnetType.PRIVATE_ISOLATED,
                    CidrMask = 24
                }
            }
        });

        EcsSecurityGroup = new SecurityGroup(this, "EcsNodesSg", new SecurityGroupProps
        {
            Vpc = Vpc,
            Description = "Security group for Imperial 2030 ECS Graviton EC2 container instances",
            AllowAllOutbound = true
        });

        var rdsSg = new SecurityGroup(this, "RdsSg", new SecurityGroupProps
        {
            Vpc = Vpc,
            Description = "PostgreSQL RDS access exclusively from ECS instances",
            AllowAllOutbound = false
        });
        rdsSg.AddIngressRule(EcsSecurityGroup, Port.Tcp(5432), "PostgreSQL from ECS");

        var valkeySg = new SecurityGroup(this, "ValkeySg", new SecurityGroupProps
        {
            Vpc = Vpc,
            Description = "ElastiCache Valkey access exclusively from ECS instances",
            AllowAllOutbound = false
        });
        valkeySg.AddIngressRule(EcsSecurityGroup, Port.Tcp(6379), "Valkey from ECS");

        var dbSecret = new DatabaseSecret(this, "PostgresSecret", new DatabaseSecretProps
        {
            Username = DatabaseUsername,
            ExcludeCharacters = "\"@/\\';:&?$%#"
        });
        dbSecret.ApplyRemovalPolicy(removalPolicy);
        DatabaseSecret = dbSecret;

        Database = new DatabaseInstance(this, "Postgres", new DatabaseInstanceProps
        {
            Engine = DatabaseInstanceEngine.Postgres(new PostgresInstanceEngineProps
            {
                Version = PostgresEngineVersion.VER_17
            }),
            InstanceType = Amazon.CDK.AWS.EC2.InstanceType.Of(InstanceClass.BURSTABLE4_GRAVITON, InstanceSize.MICRO),
            Vpc = Vpc,
            VpcSubnets = new SubnetSelection { SubnetType = SubnetType.PRIVATE_ISOLATED },
            SecurityGroups = new ISecurityGroup[] { rdsSg },
            DatabaseName = DatabaseName,
            Credentials = Credentials.FromSecret(dbSecret),
            AllocatedStorage = 20,
            MaxAllocatedStorage = 50,
            StorageType = StorageType.GP3,
            StorageEncrypted = true,
            MultiAz = false,
            PubliclyAccessible = false,
            BackupRetention = props.Ephemeral ? Duration.Days(0) : Duration.Days(7),
            DeleteAutomatedBackups = props.Ephemeral,
            DeletionProtection = !props.Ephemeral,
            RemovalPolicy = removalPolicy
        });

        var valkeySubnets = new CfnSubnetGroup(this, "ValkeySubnetGroup", new CfnSubnetGroupProps
        {
            Description = "Isolated subnets for Imperial 2030 ElastiCache Valkey",
            SubnetIds = Vpc.SelectSubnets(new SubnetSelection { SubnetType = SubnetType.PRIVATE_ISOLATED }).SubnetIds
        });

        // AWS ElastiCache requires CreateReplicationGroup (not CreateCacheCluster) for the Valkey engine,
        // even for a single cache.t4g.micro node.
        var valkeyGroup = new CfnReplicationGroup(this, "Valkey", new CfnReplicationGroupProps
        {
            ReplicationGroupDescription = "Imperial 2030 Valkey backplane for SignalR, distributed locks, and cache invalidation",
            Engine = "valkey",
            EngineVersion = "8.0",
            CacheNodeType = "cache.t4g.micro",
            NumCacheClusters = 1,
            AutomaticFailoverEnabled = false,
            MultiAzEnabled = false,
            TransitEncryptionEnabled = false,
            CacheSubnetGroupName = valkeySubnets.Ref,
            SecurityGroupIds = new[] { valkeySg.SecurityGroupId }
        });
        valkeyGroup.ApplyRemovalPolicy(removalPolicy);

        ValkeyEndpoint = valkeyGroup.AttrPrimaryEndPointAddress;
        ValkeyPort = valkeyGroup.AttrPrimaryEndPointPort;

        JwtSecret = new Secret(this, "JwtSecret", new SecretProps
        {
            Description = "Shared JWT signing key across Imperial 2030 Lobby and Game ECS tasks",
            RemovalPolicy = removalPolicy,
            GenerateSecretString = new SecretStringGenerator
            {
                PasswordLength = 48,
                ExcludePunctuation = true
            }
        });

        _ = new CfnOutput(this, "RdsEndpoint", new CfnOutputProps { Value = Database.DbInstanceEndpointAddress });
        _ = new CfnOutput(this, "ValkeyEndpointOutput", new CfnOutputProps { Value = $"{ValkeyEndpoint}:{ValkeyPort}" });
    }
}
