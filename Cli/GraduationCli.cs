using System.Text.Json;
using CitusManager.Services;

namespace CitusManager.Cli;

public static class GraduationCli
{
    public const int Success = 0, NotSatisfied = 7, Usage = 2, InvalidRegistry = 4;
    public static bool IsCommand(string[] args) => args.FirstOrDefault() == "graduation";

    public static async Task<int> RunAsync(string[] args, TextWriter? stdout = null, TextWriter? stderr = null)
    {
        stdout ??= Console.Out; stderr ??= Console.Error;
        if (args.Length < 2 || args.Contains("--help", StringComparer.Ordinal) || args.Contains("-h", StringComparer.Ordinal))
        {
            await stdout.WriteLineAsync("citus-manager graduation check --require <Feature:Maturity> [--registry <file>] [--repository-root <dir>] [--json]\nExits 0 only when every required gate and dependency has reviewed, immutable, SHA-256-bound evidence; otherwise exits 7.");
            return args.Length < 2 ? Usage : Success;
        }
        try
        {
            if (args[1] != "check") throw new ArgumentException("Unknown graduation command.");
            var values = Parse(args[2..]);
            var requirement = Required(values, "require").Split(':', 2);
            if (requirement.Length != 2 || requirement.Any(string.IsNullOrWhiteSpace)) throw new ArgumentException("--require must be Feature:Maturity.");
            var root = Path.GetFullPath(values.GetValueOrDefault("repository-root") ?? Directory.GetCurrentDirectory());
            var path = Path.GetFullPath(values.GetValueOrDefault("registry") ?? Path.Combine(root, "docs", "backup-restore", "graduation-criteria.json"));
            var registry = RecoveryGraduationEvaluator.Load(path);
            var result = RecoveryGraduationEvaluator.Evaluate(registry, requirement[0], requirement[1], root);
            if (values.ContainsKey("json")) await stdout.WriteLineAsync(JsonSerializer.Serialize(result));
            else await stdout.WriteLineAsync(result.Satisfied
                ? $"satisfied: {result.Feature}:{result.Maturity}"
                : $"not-satisfied: {result.Feature}:{result.Maturity}; blockers={string.Join(',', result.BlockingGateIds)}; errors={string.Join('|', result.Errors)}");
            return result.Satisfied ? Success : result.Errors.Count > 0 ? InvalidRegistry : NotSatisfied;
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or ArgumentException)
        {
            await stderr.WriteLineAsync("error[invalid_registry]: " + ex.Message);
            return InvalidRegistry;
        }
    }

    private static Dictionary<string, string?> Parse(string[] args)
    {
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException("Unexpected positional argument.");
            var name = args[i][2..];
            if (name is not ("require" or "registry" or "repository-root" or "json") || !result.TryAdd(name, null)) throw new ArgumentException("Unknown or duplicate option.");
            if (name != "json") result[name] = ++i < args.Length && !args[i].StartsWith("--", StringComparison.Ordinal) ? args[i] : throw new ArgumentException($"--{name} requires a value.");
        }
        return result;
    }
    private static string Required(IReadOnlyDictionary<string, string?> values, string name) =>
        values.GetValueOrDefault(name) ?? throw new ArgumentException($"--{name} is required.");
}
