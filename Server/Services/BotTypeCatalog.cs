using Imperial2030.Shared.Constants;
using Microsoft.Extensions.Logging.Abstractions;

namespace Imperial2030.Server.Services;

/// <summary>
/// The bot types a game may be given: the built-in strategies, plus <see cref="BestRlBotType"/> and
/// whatever trained versioned RL models (<c>RL-*.onnx</c>) were deployed alongside the server.
///
/// Discovered exactly once. The scan used to run on every call — from `AddBot`, and from the
/// `[AllowAnonymous]` `available-bots` endpoint, which let any anonymous caller drive directory
/// enumeration at will. The models ship with the deployment and do not appear at runtime, so there is
/// nothing to re-check: a new model arrives with a new deployment, which restarts the process anyway.
/// </summary>
public sealed class BotTypeCatalog
{
    /// <summary>Strategies compiled into the server, always offered regardless of what is on disk.</summary>
    public static readonly string[] BuiltInBotTypes = { "Default", "Aggressive", "Friendly", "Greedy", "Random" };

    /// <summary>Alias exposed in the UI and used as the server-side fallback for missing RL models.</summary>
    public const string BestRlBotType = GameConstants.BestRlBotType;

    /// <summary>Underlying model that <see cref="BestRlBotType"/> currently resolves to.</summary>
    public const string BestRlModelTarget = "RL-9";

    private const string VersionedRlPrefix = "RL-";

    private readonly Lazy<IReadOnlyList<string>> _available;

    /// <param name="modelDirectory">
    /// Where to look for `.onnx` models; defaults to the deployment directory. Overridable so the scan
    /// can be exercised against a fixture directory instead of whatever the test host happens to ship.
    /// </param>
    public BotTypeCatalog(ILogger<BotTypeCatalog>? logger = null, string? modelDirectory = null)
    {
        var directory = modelDirectory ?? AppContext.BaseDirectory;
        var log = (ILogger?)logger ?? NullLogger.Instance;

        // ExecutionAndPublication: the scan runs once even if several requests race for it.
        _available = new Lazy<IReadOnlyList<string>>(() => Discover(directory, log),
                                                     LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public IReadOnlyList<string> Available => _available.Value;

    /// <summary>
    /// Resolves the ONNX file backing <see cref="BestRlBotType"/> inside <paramref name="directory"/>:
    /// prefers <see cref="BestRlModelTarget"/> (<c>RL-9.onnx</c>), and if that file is absent, falls back
    /// to the highest-numbered versioned <c>RL-*.onnx</c> model present. Returns <c>null</c> when no RL
    /// ONNX model exists in <paramref name="directory"/>.
    /// </summary>
    public static string? ResolveBestRlModelPath(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return null;
        }

        string preferredPath = Path.Combine(directory, $"{BestRlModelTarget}.onnx");
        if (File.Exists(preferredPath))
        {
            return preferredPath;
        }

        string? fallbackName = DiscoverVersionedRlModelNames(directory).LastOrDefault();
        return fallbackName != null ? Path.Combine(directory, $"{fallbackName}.onnx") : null;
    }

    private static IReadOnlyList<string> Discover(string directory, ILogger logger)
    {
        var botTypes = new List<string>(BuiltInBotTypes);

        try
        {
            var rlModels = DiscoverVersionedRlModelNames(directory);
            if (rlModels.Count > 0)
            {
                botTypes.Add(BestRlBotType);
                botTypes.AddRange(rlModels);
            }
        }
        catch (Exception ex)
        {
            // A missing or unreadable model directory is not fatal: the built-in strategies still work.
            logger.LogError(ex, "Error discovering bot types in {ModelDirectory}", directory);
        }

        return botTypes;
    }

    private static List<string> DiscoverVersionedRlModelNames(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return new List<string>();
        }

        var names = new List<string>();
        foreach (var file in Directory.GetFiles(directory, "*.onnx"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (!name.StartsWith(VersionedRlPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (name.Equals(BestRlBotType, StringComparison.OrdinalIgnoreCase)) continue;

            names.Add(name);
        }

        names.Sort(CompareRlModelNames);
        return names;
    }

    private static int CompareRlModelNames(string a, string b)
    {
        bool aParsed = TryParseGeneration(a, out int aGen);
        bool bParsed = TryParseGeneration(b, out int bGen);
        if (aParsed && bParsed) return aGen.CompareTo(bGen);
        if (aParsed != bParsed) return aParsed ? -1 : 1;
        return StringComparer.OrdinalIgnoreCase.Compare(a, b);
    }

    internal static string ResolveEffectiveBotType(string botType)
        => botType.Equals(BestRlBotType, StringComparison.OrdinalIgnoreCase)
            ? BestRlModelTarget
            : botType;

    internal static bool TryParseGeneration(string name, out int generation)
    {
        generation = 0;
        return name.Length > VersionedRlPrefix.Length
            && int.TryParse(name.AsSpan(VersionedRlPrefix.Length), out generation);
    }
}
