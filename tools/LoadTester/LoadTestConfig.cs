namespace Imperial2030.LoadTester;

public sealed class LoadTestConfig
{
    public const string DefaultBaseUrl = "https://dgh6mkpmz81a1.cloudfront.net";
    public const string DefaultModelName = "RL-7";
    public const string DefaultAccountPrefix = "rl-7_Player";
    public const string DefaultEmailDomain = "loadtest.imperial2030.local";
    public const string DefaultPassword = "LoadTest123!";
    public const string DefaultGameNamePrefix = "LT-RL7-";
    public const int DefaultAccountCount = 100;
    public const int DefaultTargetGames = 30;
    public const int DefaultChartEveryGames = 10;
    public const int DefaultMaxActiveGames = 10;
    public const int DefaultWorkerCount = 24;
    public const int DefaultWaitMinSeconds = 30;
    public const int DefaultWaitMaxSeconds = 60;
    public const int DefaultMinGamePlayers = 4;
    public const int DefaultMaxGamePlayers = 6;
    public const int DefaultMinBotEnemies = 3;
    public const string DefaultRequiredBots = "RL-6,RL-5,Default";
    public const int DefaultAuthRequestsPerMinute = 18;
    public const int DefaultFallbackPollMs = 2000;
    public const int DefaultServerSampleIntervalSeconds = 5;
    public const double DefaultRlBotProbability = 0.85;
    public const string DefaultReportDirectory = "tools/LoadTester/reports";
    public const string DefaultTokensFile = "tools/LoadTester/.tokens.json";

    public string BaseUrl { get; set; } = DefaultBaseUrl;
    public string ModelName { get; set; } = DefaultModelName;
    public string AccountPrefix { get; set; } = DefaultAccountPrefix;
    public string Password { get; set; } = DefaultPassword;
    public string GameNamePrefix { get; set; } = DefaultGameNamePrefix;
    public int AccountCount { get; set; } = DefaultAccountCount;
    public int TargetGames { get; set; } = DefaultTargetGames;
    public int ChartEveryGames { get; set; } = DefaultChartEveryGames;
    public int MaxActiveGames { get; set; } = DefaultMaxActiveGames;
    public int WorkerCount { get; set; } = DefaultWorkerCount;
    public int WaitMinSeconds { get; set; } = DefaultWaitMinSeconds;
    public int WaitMaxSeconds { get; set; } = DefaultWaitMaxSeconds;
    public int MinGamePlayers { get; set; } = DefaultMinGamePlayers;
    public int MaxGamePlayers { get; set; } = DefaultMaxGamePlayers;
    public int MinBotEnemies { get; set; } = DefaultMinBotEnemies;
    public List<string> RequiredBots { get; set; } = DefaultRequiredBots.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
    public int AuthRequestsPerMinute { get; set; } = DefaultAuthRequestsPerMinute;
    public int FallbackPollMs { get; set; } = DefaultFallbackPollMs;
    public int ServerSampleIntervalSeconds { get; set; } = DefaultServerSampleIntervalSeconds;
    public double RlBotProbability { get; set; } = DefaultRlBotProbability;
    public string ReportDirectory { get; set; } = DefaultReportDirectory;
    public string TokensFile { get; set; } = DefaultTokensFile;
    public string? SshHost { get; set; }
    public string? SshKeyPath { get; set; }

    public static LoadTestConfig Parse(string[] args)
    {
        var config = new LoadTestConfig();
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Missing value for {arg}");

            switch (arg)
            {
                case "--base-url":
                    config.BaseUrl = Next().TrimEnd('/');
                    break;
                case "--model":
                    config.ModelName = Next();
                    break;
                case "--account-prefix":
                    config.AccountPrefix = Next();
                    break;
                case "--password":
                    config.Password = Next();
                    break;
                case "--game-prefix":
                    config.GameNamePrefix = Next();
                    break;
                case "--accounts":
                    config.AccountCount = int.Parse(Next());
                    break;
                case "--games":
                    config.TargetGames = int.Parse(Next());
                    break;
                case "--chart-every":
                    config.ChartEveryGames = int.Parse(Next());
                    break;
                case "--max-active-games":
                    config.MaxActiveGames = int.Parse(Next());
                    break;
                case "--workers":
                    config.WorkerCount = int.Parse(Next());
                    break;
                case "--wait-min-sec":
                    config.WaitMinSeconds = int.Parse(Next());
                    break;
                case "--wait-max-sec":
                    config.WaitMaxSeconds = int.Parse(Next());
                    break;
                case "--min-players":
                    config.MinGamePlayers = int.Parse(Next());
                    break;
                case "--max-players":
                    config.MaxGamePlayers = int.Parse(Next());
                    break;
                case "--min-bots":
                    config.MinBotEnemies = int.Parse(Next());
                    break;
                case "--required-bots":
                    config.RequiredBots = Next()
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .ToList();
                    break;
                case "--auth-rate-per-min":
                    config.AuthRequestsPerMinute = int.Parse(Next());
                    break;
                case "--poll-ms":
                    config.FallbackPollMs = int.Parse(Next());
                    break;
                case "--ssh-host":
                    config.SshHost = Next();
                    break;
                case "--ssh-key":
                    config.SshKeyPath = ExpandHomePath(Next());
                    break;
                case "--report-dir":
                    config.ReportDirectory = Next();
                    break;
                case "--tokens-file":
                    config.TokensFile = Next();
                    break;
                default:
                    throw new ArgumentException($"Unknown argument: {arg}");
            }
        }

        if (config.WaitMaxSeconds < config.WaitMinSeconds)
        {
            config.WaitMaxSeconds = config.WaitMinSeconds;
        }
        if (config.MinGamePlayers < 2) config.MinGamePlayers = 2;
        if (config.MaxGamePlayers > 6) config.MaxGamePlayers = 6;
        if (config.MinGamePlayers > config.MaxGamePlayers) config.MinGamePlayers = config.MaxGamePlayers;
        config.MinBotEnemies = Math.Clamp(config.MinBotEnemies, 0, config.MaxGamePlayers - 1);
        if (config.ChartEveryGames <= 0) config.ChartEveryGames = config.TargetGames;
        return config;
    }

    public static string ExpandHomePath(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, path[2..]);
        }
        return path;
    }
}
