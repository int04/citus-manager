using System.Diagnostics;
using System.Globalization;
using System.Text;
using CitusManager.Domain;
using CitusManager.Security;

namespace CitusManager.Services;

public sealed record PostgresToolResult(long Bytes, string Diagnostic, TimeSpan Duration);
public sealed record PostgresToolchainInfo(int Major, string PgDumpPath, string PgRestorePath,
    string PgDumpVersion, string PgRestoreVersion)
{
    public string PgDumpAllPath { get; init; } = "pg_dumpall";
    public string PsqlPath { get; init; } = "psql";
    public string PgDumpAllVersion { get; init; } = string.Empty;
    public string PsqlVersion { get; init; } = string.Empty;
}
public sealed class PostgresToolException(string tool, int exitCode, string diagnostic)
    : InvalidOperationException($"{tool} failed with exit code {exitCode}: {diagnostic}")
{
    public string Tool { get; } = tool;
    public int ExitCode { get; } = exitCode;
    public string Diagnostic { get; } = diagnostic;
}

public interface IPostgresToolRunner
{
    Task<string> ReadVersionAsync(string tool, CancellationToken cancellationToken);
    Task<PostgresToolchainInfo> ResolveToolchainAsync(int postgresMajor, CancellationToken cancellationToken);
    Task<PostgresToolchainInfo> ResolveGlobalsToolchainAsync(int postgresMajor, CancellationToken cancellationToken);
    Task<PostgresToolResult> DumpAsync(
        ClusterProfile source, int postgresMajor, Stream destination, Func<long, ValueTask>? progress,
        CancellationToken cancellationToken);
    Task<PostgresToolResult> DumpSchemaAsync(
        ClusterProfile source, int postgresMajor, Stream destination, Func<long, ValueTask>? progress,
        CancellationToken cancellationToken);
    Task<PostgresToolResult> DumpDataExcludingTablesAsync(
        ClusterProfile source, int postgresMajor, IReadOnlyList<string> excludedTableData,
        Stream destination, Func<long, ValueTask>? progress, CancellationToken cancellationToken);
    Task<PostgresToolResult> DumpDirectoryAsync(
        ClusterProfile source, int postgresMajor, string directoryPath, int jobs,
        Func<long, ValueTask>? progress, CancellationToken cancellationToken);
    Task<PostgresToolResult> DumpGlobalsAsync(
        ClusterProfile source, int postgresMajor, bool includeRolePasswords, Stream destination,
        Func<long, ValueTask>? progress, CancellationToken cancellationToken);
    Task<PostgresToolResult> RestoreGlobalsAsync(
        ClusterProfile target, int postgresMajor, Stream globalsSql,
        Func<long, ValueTask>? progress, CancellationToken cancellationToken);
    Task<PostgresToolResult> RestoreFileAsync(
        ClusterProfile target, int postgresMajor, string archivePath, string section, bool clean, int jobs,
        string? restoreListPath, Func<long, ValueTask>? progress, CancellationToken cancellationToken);
    Task<PostgresToolResult> RestoreStreamAsync(
        ClusterProfile target, int postgresMajor, Stream archive, string section, bool clean,
        string? restoreListPath, Func<long, ValueTask>? progress, CancellationToken cancellationToken);
    Task<PostgresToolResult> RestoreDirectoryAsync(
        ClusterProfile target, int postgresMajor, string directoryPath, string section, bool clean, int jobs,
        string? restoreListPath, Func<long, ValueTask>? progress, CancellationToken cancellationToken);
    Task<PostgresToolResult> ListAsync(int postgresMajor, string archivePath, CancellationToken cancellationToken);
    Task<PostgresToolResult> ListDirectoryAsync(int postgresMajor, string directoryPath, CancellationToken cancellationToken);
    Task<PostgresToolResult> ListStreamAsync(int postgresMajor, Stream archive, CancellationToken cancellationToken);
    Task<PostgresToolResult> CreateRestoreListAsync(
        int postgresMajor, string archivePath, string restoreListPath, bool preserveCitusExtension,
        CancellationToken cancellationToken);
    Task<PostgresToolResult> CreateRestoreListStreamAsync(
        int postgresMajor, Stream archive, string restoreListPath, bool preserveCitusExtension,
        CancellationToken cancellationToken);
}

public sealed class PostgresToolchainOptions
{
    public string PgDumpPath { get; set; } = "pg_dump";
    public string PgRestorePath { get; set; } = "pg_restore";
    public string PgDumpAllPath { get; set; } = "pg_dumpall";
    public string PsqlPath { get; set; } = "psql";
}

public sealed class PostgresToolOptions
{
    public const string SectionName = "Backup:PostgresTools";
    public string PgDumpPath { get; set; } = "pg_dump";
    public string PgRestorePath { get; set; } = "pg_restore";
    public string PgDumpAllPath { get; set; } = "pg_dumpall";
    public string PsqlPath { get; set; } = "psql";
    public Dictionary<int, PostgresToolchainOptions> Versions { get; set; } = [];
    public string Compression { get; set; } = "gzip:5";
    public int StallMinutes { get; set; } = 30;
    public int DiagnosticLimitCharacters { get; set; } = 32_768;
}

public sealed class PostgresToolRunner(
    IClusterSecretProtector secrets,
    Microsoft.Extensions.Options.IOptions<PostgresToolOptions> configured,
    ILogger<PostgresToolRunner> logger) : IPostgresToolRunner
{
    private readonly PostgresToolOptions _options = configured.Value;

    public async Task<string> ReadVersionAsync(string tool, CancellationToken cancellationToken)
    {
        var executable = tool switch
        {
            "pg_dump" => _options.PgDumpPath,
            "pg_restore" => _options.PgRestorePath,
            "pg_dumpall" => _options.PgDumpAllPath,
            "psql" => _options.PsqlPath,
            _ => tool
        };
        var result = await RunAsync(executable, ["--version"], null, null, null, cancellationToken);
        return result.Diagnostic.Trim();
    }

    public Task<PostgresToolchainInfo> ResolveToolchainAsync(int postgresMajor, CancellationToken cancellationToken) =>
        ResolveToolchainCoreAsync(postgresMajor, requireGlobals: false, cancellationToken);

    public Task<PostgresToolchainInfo> ResolveGlobalsToolchainAsync(int postgresMajor, CancellationToken cancellationToken) =>
        ResolveToolchainCoreAsync(postgresMajor, requireGlobals: true, cancellationToken);

    private async Task<PostgresToolchainInfo> ResolveToolchainCoreAsync(
        int postgresMajor, bool requireGlobals, CancellationToken cancellationToken)
    {
        var candidates = _options.Versions.TryGetValue(postgresMajor, out var versioned)
            ? [versioned]
            : DiscoverToolchains(postgresMajor, requireGlobals).ToList();
        var detected = new List<string>();
        foreach (var selected in candidates)
        {
            try
            {
                var dump = (await RunAsync(selected.PgDumpPath, ["--version"], null, null, null, cancellationToken)).Diagnostic.Trim();
                var restore = (await RunAsync(selected.PgRestorePath, ["--version"], null, null, null, cancellationToken)).Diagnostic.Trim();
                var dumpMajor = ParseMajor(dump);
                var restoreMajor = ParseMajor(restore);
                if (dumpMajor != postgresMajor || restoreMajor != postgresMajor)
                {
                    detected.Add($"{selected.PgDumpPath}={dumpMajor}, {selected.PgRestorePath}={restoreMajor}");
                    continue;
                }
                if (!requireGlobals)
                    return new(postgresMajor, selected.PgDumpPath, selected.PgRestorePath, dump, restore);
                var dumpAll = (await RunAsync(selected.PgDumpAllPath, ["--version"], null, null, null, cancellationToken)).Diagnostic.Trim();
                var psql = (await RunAsync(selected.PsqlPath, ["--version"], null, null, null, cancellationToken)).Diagnostic.Trim();
                var dumpAllMajor = ParseMajor(dumpAll);
                var psqlMajor = ParseMajor(psql);
                detected.Add($"{selected.PgDumpPath}={dumpMajor}, {selected.PgRestorePath}={restoreMajor}, pg_dumpall={dumpAllMajor}, psql={psqlMajor}");
                if (dumpAllMajor == postgresMajor && psqlMajor == postgresMajor)
                    return new(postgresMajor, selected.PgDumpPath, selected.PgRestorePath, dump, restore)
                    { PgDumpAllPath = selected.PgDumpAllPath, PsqlPath = selected.PsqlPath,
                        PgDumpAllVersion = dumpAll, PsqlVersion = psql };
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception exception)
            {
                detected.Add($"{selected.PgDumpPath}/{selected.PgRestorePath} unavailable ({exception.GetType().Name})");
            }
        }
        throw new InvalidOperationException(
            $"PostgreSQL {postgresMajor} backup toolchain is required. Checked: {string.Join("; ", detected)}. " +
            $"Install the PostgreSQL {postgresMajor} client or configure Backup:PostgresTools:Versions:{postgresMajor}.");
    }

    private IEnumerable<PostgresToolchainOptions> DiscoverToolchains(int major, bool requireGlobals)
    {
        yield return new() { PgDumpPath = _options.PgDumpPath, PgRestorePath = _options.PgRestorePath,
            PgDumpAllPath = _options.PgDumpAllPath, PsqlPath = _options.PsqlPath };
        var roots = new[]
        {
            $"/opt/homebrew/opt/postgresql@{major}/bin",
            $"/usr/local/opt/postgresql@{major}/bin",
            $"/usr/lib/postgresql/{major}/bin"
        };
        foreach (var root in roots)
        {
            var dump = Path.Combine(root, "pg_dump");
            var restore = Path.Combine(root, "pg_restore");
            var dumpAll = Path.Combine(root, "pg_dumpall");
            var psql = Path.Combine(root, "psql");
            if (CanUseDiscoveredRoot(root, requireGlobals))
                yield return new() { PgDumpPath = dump, PgRestorePath = restore, PgDumpAllPath = dumpAll, PsqlPath = psql };
        }
    }

    internal static bool CanUseDiscoveredRoot(string root, bool requireGlobals)
    {
        var dump = Path.Combine(root, "pg_dump");
        var restore = Path.Combine(root, "pg_restore");
        if (!File.Exists(dump) || !File.Exists(restore)) return false;
        return !requireGlobals ||
               (File.Exists(Path.Combine(root, "pg_dumpall")) && File.Exists(Path.Combine(root, "psql")));
    }

    internal static int ParseMajor(string version)
    {
        var match = System.Text.RegularExpressions.Regex.Match(version, @"(?<!\d)(\d+)(?:\.\d+)?");
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var major))
            throw new InvalidOperationException($"Cannot parse PostgreSQL tool version: {version}");
        return major;
    }

    public async Task<PostgresToolResult> DumpAsync(
        ClusterProfile source, int postgresMajor, Stream destination, Func<long, ValueTask>? progress,
        CancellationToken cancellationToken)
    {
        var toolchain = await ResolveToolchainAsync(postgresMajor, cancellationToken);
        var args = BuildDumpArguments(source, postgresMajor, _options.Compression);
        return await WithCredentialsAsync(source, (environment, token) =>
            RunAsync(toolchain.PgDumpPath, args, environment, destination, progress, token), cancellationToken);
    }

    public async Task<PostgresToolResult> DumpSchemaAsync(
        ClusterProfile source, int postgresMajor, Stream destination, Func<long, ValueTask>? progress,
        CancellationToken cancellationToken)
    {
        var toolchain = await ResolveToolchainAsync(postgresMajor, cancellationToken);
        var args = BuildSchemaDumpArguments(source, postgresMajor, _options.Compression);
        return await WithCredentialsAsync(source, (environment, token) =>
            RunAsync(toolchain.PgDumpPath, args, BuildCoordinatorDumpEnvironment(environment),
                destination, progress, token), cancellationToken);
    }

    public async Task<PostgresToolResult> DumpDataExcludingTablesAsync(
        ClusterProfile source, int postgresMajor, IReadOnlyList<string> excludedTableData,
        Stream destination, Func<long, ValueTask>? progress, CancellationToken cancellationToken)
    {
        var toolchain = await ResolveToolchainAsync(postgresMajor, cancellationToken);
        var args = BuildDataDumpArguments(source, postgresMajor, _options.Compression, excludedTableData);
        return await WithCredentialsAsync(source, (environment, token) =>
            RunAsync(toolchain.PgDumpPath, args, BuildCoordinatorDumpEnvironment(environment),
                destination, progress, token), cancellationToken);
    }

    public async Task<PostgresToolResult> DumpDirectoryAsync(
        ClusterProfile source, int postgresMajor, string directoryPath, int jobs,
        Func<long, ValueTask>? progress, CancellationToken cancellationToken)
    {
        var outputPath = ValidateNewDirectoryTarget(directoryPath);
        var toolchain = await ResolveToolchainAsync(postgresMajor, cancellationToken);
        var args = BuildDirectoryDumpArguments(source, postgresMajor, _options.Compression, outputPath, jobs);
        try
        {
            var result = await WithCredentialsAsync(source, (environment, token) =>
                RunAsync(toolchain.PgDumpPath, args, environment, null, null, token), cancellationToken);
            if (!Directory.Exists(outputPath) || IsLink(outputPath))
                throw new IOException("pg_dump did not create a safe directory archive.");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(outputPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var bytes = ValidateDirectoryArchive(outputPath);
            await ListDirectoryCoreAsync(toolchain, outputPath, cancellationToken);
            if (progress is not null) await progress(bytes);
            return result with { Bytes = bytes };
        }
        catch
        {
            DeleteGeneratedDirectory(outputPath);
            throw;
        }
    }

    public async Task<PostgresToolResult> DumpGlobalsAsync(
        ClusterProfile source, int postgresMajor, bool includeRolePasswords, Stream destination,
        Func<long, ValueTask>? progress, CancellationToken cancellationToken)
    {
        var toolchain = await ResolveGlobalsToolchainAsync(postgresMajor, cancellationToken);
        var args = BuildGlobalsDumpArguments(source, postgresMajor, includeRolePasswords);
        try
        {
            var result = await WithCredentialsAsync(source, (environment, token) =>
                RunAsync(toolchain.PgDumpAllPath, args, environment, destination, progress, token), cancellationToken);
            return SuppressGlobalsDiagnostic(result);
        }
        catch (PostgresToolException exception)
        {
            // pg_dumpall diagnostics must not expose emitted role DDL or password hashes.
            throw new PostgresToolException("pg_dumpall", exception.ExitCode,
                "Globals dump failed; protected SQL diagnostics were suppressed.");
        }
    }

    public async Task<PostgresToolResult> RestoreGlobalsAsync(
        ClusterProfile target, int postgresMajor, Stream globalsSql,
        Func<long, ValueTask>? progress, CancellationToken cancellationToken)
    {
        var toolchain = await ResolveGlobalsToolchainAsync(postgresMajor, cancellationToken);
        try
        {
            var result = await WithCredentialsAsync(target, (environment, token) =>
                RunAsync(toolchain.PsqlPath, BuildGlobalsRestoreArguments(target), environment, null, progress, token, globalsSql), cancellationToken);
            return SuppressGlobalsDiagnostic(result);
        }
        catch (PostgresToolException exception)
        {
            // psql diagnostics are deliberately discarded: role DDL can contain password hashes.
            throw new PostgresToolException("psql", exception.ExitCode, "Globals restore failed; protected SQL diagnostics were suppressed.");
        }
    }

    internal static List<string> BuildGlobalsDumpArguments(
        ClusterProfile source, int postgresMajor, bool includeRolePasswords)
    {
        if (postgresMajor is < 14 or > 18)
            throw new ArgumentOutOfRangeException(nameof(postgresMajor));
        var args = new List<string>
        {
            "--globals-only", "--no-password",
            "--host", source.Host, "--port", source.Port.ToString(CultureInfo.InvariantCulture),
            "--database", source.Database
        };
        if (!includeRolePasswords) args.Insert(1, "--no-role-passwords");
        if (!string.IsNullOrWhiteSpace(source.Username)) args.AddRange(["--username", source.Username]);
        return args;
    }

    internal static List<string> BuildGlobalsRestoreArguments(ClusterProfile target)
    {
        var args = new List<string>
        {
            "--no-password", "--no-psqlrc", "--quiet", "--set", "ON_ERROR_STOP=1",
            "--set", "VERBOSITY=terse", "--host", target.Host,
            "--port", target.Port.ToString(CultureInfo.InvariantCulture), "--dbname", target.Database
        };
        if (!string.IsNullOrWhiteSpace(target.Username)) args.AddRange(["--username", target.Username]);
        return args;
    }

    internal static PostgresToolResult SuppressGlobalsDiagnostic(PostgresToolResult result) =>
        result with { Diagnostic = string.Empty };

    internal static List<string> BuildDumpArguments(ClusterProfile source, string? compression) =>
        BuildDumpArguments(source, 18, compression);

    internal static List<string> BuildDumpArguments(ClusterProfile source, int postgresMajor, string? compression)
    {
        var selectedCompression = NormalizeDirectoryCompression(postgresMajor, compression);
        var args = new List<string>
        {
            "--format=custom", $"--compress={selectedCompression}",
            "--verbose", "--no-password",
            "--host", source.Host, "--port", source.Port.ToString(CultureInfo.InvariantCulture),
            "--dbname", source.Database
        };
        if (postgresMajor >= 17) args.Insert(2, "--exclude-extension=citus");
        if (!string.IsNullOrWhiteSpace(source.Username)) args.AddRange(["--username", source.Username]);
        return args;
    }

    internal static List<string> BuildSchemaDumpArguments(
        ClusterProfile source, string? compression) => BuildSchemaDumpArguments(source, 18, compression);

    internal static List<string> BuildSchemaDumpArguments(
        ClusterProfile source, int postgresMajor, string? compression)
    {
        var args = BuildDumpArguments(source, postgresMajor, compression);
        args.Insert(args.IndexOf("--verbose"), "--schema-only");
        return args;
    }

    internal static List<string> BuildDataDumpArguments(
        ClusterProfile source, string? compression, IReadOnlyList<string> excludedTableData) =>
        BuildDataDumpArguments(source, 18, compression, excludedTableData);

    internal static List<string> BuildDataDumpArguments(
        ClusterProfile source, int postgresMajor, string? compression, IReadOnlyList<string> excludedTableData)
    {
        var args = BuildDumpArguments(source, postgresMajor, compression);
        var insertAt = args.IndexOf("--verbose");
        args.Insert(insertAt++, "--data-only");
        foreach (var table in excludedTableData.Distinct(StringComparer.Ordinal))
            args.Insert(insertAt++, $"--exclude-table-data={table}");
        return args;
    }

    internal static List<string> BuildDirectoryDumpArguments(
        ClusterProfile source, int postgresMajor, string? compression, string directoryPath, int jobs)
    {
        var selectedCompression = NormalizeDirectoryCompression(postgresMajor, compression);
        var args = new List<string>
        {
            "--format=directory", $"--compress={selectedCompression}",
            "--verbose", "--no-password", "--jobs", ValidateParallelJobs(jobs).ToString(CultureInfo.InvariantCulture),
            "--file", Path.GetFullPath(directoryPath),
            "--host", source.Host, "--port", source.Port.ToString(CultureInfo.InvariantCulture),
            "--dbname", source.Database
        };
        if (postgresMajor >= 17) args.Insert(2, "--exclude-extension=citus");
        if (!string.IsNullOrWhiteSpace(source.Username)) args.AddRange(["--username", source.Username]);
        return args;
    }

    internal static string NormalizeDirectoryCompression(int postgresMajor, string? compression)
    {
        if (postgresMajor is < 14 or > 18)
            throw new ArgumentOutOfRangeException(nameof(postgresMajor), "Directory dump supports PostgreSQL majors 14 through 18.");
        var value = string.IsNullOrWhiteSpace(compression) ? "gzip:5" : compression.Trim();
        if (postgresMajor <= 15)
        {
            if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var numericLevel))
                return ValidateLegacyCompressionLevel(numericLevel);
            var parts = value.Split(':', 2, StringSplitOptions.TrimEntries);
            if (!string.Equals(parts[0], "gzip", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("PostgreSQL 14-15 directory dumps support gzip numeric compression only.", nameof(compression));
            if (parts.Length == 1) return "5";
            if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out numericLevel))
                throw new ArgumentException("PostgreSQL 14-15 directory compression level must be numeric.", nameof(compression));
            return ValidateLegacyCompressionLevel(numericLevel);
        }

        var modern = value.Split(':', 2, StringSplitOptions.TrimEntries);
        var method = modern[0].ToLowerInvariant();
        if (method is not ("gzip" or "lz4" or "zstd" or "none"))
            throw new ArgumentException("PostgreSQL 16-18 directory compression method is unsupported.", nameof(compression));
        if (modern.Length == 2 && (modern[1].Length == 0 || method == "none"))
            throw new ArgumentException("PostgreSQL 16-18 directory compression detail is invalid.", nameof(compression));
        return modern.Length == 1 ? method : $"{method}:{modern[1]}";
    }

    private static string ValidateLegacyCompressionLevel(int level)
    {
        if (level is < 0 or > 9)
            throw new ArgumentOutOfRangeException(nameof(level), "PostgreSQL 14-15 gzip compression level must be between 0 and 9.");
        return level.ToString(CultureInfo.InvariantCulture);
    }

    internal static IReadOnlyDictionary<string, string> BuildCoordinatorDumpEnvironment(
        IReadOnlyDictionary<string, string> environment)
    {
        var result = new Dictionary<string, string>(environment, StringComparer.Ordinal)
        {
            // pg_dump locks every selected relation. Without this session option Citus
            // propagates those locks to metadata nodes, which makes a coordinator-only
            // metadata transfer depend on remote connections that it must not use.
            ["PGOPTIONS"] = "-c citus.enable_ddl_propagation=off"
        };
        return result;
    }

    public async Task<PostgresToolResult> RestoreFileAsync(
        ClusterProfile target, int postgresMajor, string archivePath, string section, bool clean, int jobs,
        string? restoreListPath, Func<long, ValueTask>? progress, CancellationToken cancellationToken)
    {
        var args = BuildRestoreArguments(target, section, clean, jobs, restoreListPath);
        args.Add(archivePath);
        var toolchain = await ResolveToolchainAsync(postgresMajor, cancellationToken);
        return await WithCredentialsAsync(target, (environment, token) =>
            RunAsync(toolchain.PgRestorePath, args, environment, null, progress, token), cancellationToken);
    }

    public async Task<PostgresToolResult> RestoreDirectoryAsync(
        ClusterProfile target, int postgresMajor, string directoryPath, string section, bool clean, int jobs,
        string? restoreListPath, Func<long, ValueTask>? progress, CancellationToken cancellationToken)
    {
        var archivePath = Path.GetFullPath(directoryPath);
        if (!Directory.Exists(archivePath) || IsLink(archivePath))
            throw new DirectoryNotFoundException("Directory archive is missing or unsafe.");
        ValidateDirectoryArchive(archivePath);
        var args = BuildDirectoryRestoreArguments(target, section, clean, jobs, restoreListPath);
        args.Add(archivePath);
        var toolchain = await ResolveToolchainAsync(postgresMajor, cancellationToken);
        return await WithCredentialsAsync(target, (environment, token) =>
            RunAsync(toolchain.PgRestorePath, args, environment, null, progress, token), cancellationToken);
    }

    public async Task<PostgresToolResult> ListAsync(int postgresMajor, string archivePath, CancellationToken cancellationToken)
    {
        var toolchain = await ResolveToolchainAsync(postgresMajor, cancellationToken);
        return await RunAsync(toolchain.PgRestorePath, ["--list", archivePath], null, null, null, cancellationToken);
    }

    public async Task<PostgresToolResult> ListDirectoryAsync(
        int postgresMajor, string directoryPath, CancellationToken cancellationToken)
    {
        var archivePath = Path.GetFullPath(directoryPath);
        ValidateDirectoryArchive(archivePath);
        var toolchain = await ResolveToolchainAsync(postgresMajor, cancellationToken);
        return await ListDirectoryCoreAsync(toolchain, archivePath, cancellationToken);
    }

    private Task<PostgresToolResult> ListDirectoryCoreAsync(
        PostgresToolchainInfo toolchain, string directoryPath, CancellationToken cancellationToken) =>
        RunAsync(toolchain.PgRestorePath, ["--list", directoryPath], null, null, null, cancellationToken);

    public async Task<PostgresToolResult> ListStreamAsync(int postgresMajor, Stream archive, CancellationToken cancellationToken)
    {
        var toolchain = await ResolveToolchainAsync(postgresMajor, cancellationToken);
        return await RunAsync(toolchain.PgRestorePath, ["--list"], null, null, null, cancellationToken, archive,
            drainInputAfterConsumerCloses: true);
    }

    public async Task<PostgresToolResult> CreateRestoreListAsync(
        int postgresMajor, string archivePath, string restoreListPath, bool preserveCitusExtension,
        CancellationToken cancellationToken)
    {
        var toolchain = await ResolveToolchainAsync(postgresMajor, cancellationToken);
        return await CreateRestoreListCoreAsync(
            output => RunAsync(toolchain.PgRestorePath, ["--list", archivePath], null, output, null, cancellationToken),
            restoreListPath, preserveCitusExtension, cancellationToken);
    }

    public async Task<PostgresToolResult> CreateRestoreListStreamAsync(
        int postgresMajor, Stream archive, string restoreListPath, bool preserveCitusExtension,
        CancellationToken cancellationToken)
    {
        var toolchain = await ResolveToolchainAsync(postgresMajor, cancellationToken);
        return await CreateRestoreListCoreAsync(
            output => RunAsync(toolchain.PgRestorePath, ["--list"], null, output, null, cancellationToken,
                archive, drainInputAfterConsumerCloses: true),
            restoreListPath, preserveCitusExtension, cancellationToken);
    }

    public Task<PostgresToolResult> RestoreStreamAsync(
        ClusterProfile target, int postgresMajor, Stream archive, string section, bool clean,
        string? restoreListPath, Func<long, ValueTask>? progress, CancellationToken cancellationToken)
    {
        var args = BuildRestoreArguments(target, section, clean, 1, restoreListPath);
        return RestoreStreamCoreAsync(target, postgresMajor, archive, args, progress, cancellationToken);
    }

    internal static List<string> BuildRestoreArguments(
        ClusterProfile target, string section, bool clean, int jobs, string? restoreListPath)
    {
        if (section is not ("pre-data" or "data" or "post-data"))
            throw new ArgumentException("Restore section must be pre-data, data, or post-data.", nameof(section));
        var args = new List<string>
        {
            "--format=custom", "--exit-on-error", "--verbose", "--no-password",
            "--section", section, "--host", target.Host,
            "--port", target.Port.ToString(CultureInfo.InvariantCulture), "--dbname", target.Database,
            "--jobs", ValidateParallelJobs(jobs).ToString(CultureInfo.InvariantCulture)
        };
        if (clean && section == "pre-data") args.AddRange(["--clean", "--if-exists"]);
        if (!string.IsNullOrWhiteSpace(restoreListPath)) args.AddRange(["--use-list", restoreListPath]);
        if (!string.IsNullOrWhiteSpace(target.Username)) args.AddRange(["--username", target.Username]);
        return args;
    }

    internal static List<string> BuildDirectoryRestoreArguments(
        ClusterProfile target, string section, bool clean, int jobs, string? restoreListPath)
    {
        var args = BuildRestoreArguments(target, section, clean, jobs, restoreListPath);
        args[0] = "--format=directory";
        return args;
    }

    internal static int ValidateParallelJobs(int jobs)
    {
        if (jobs is < 1 or > 32)
            throw new ArgumentOutOfRangeException(nameof(jobs), "Parallel jobs must be between 1 and 32.");
        return jobs;
    }

    private static string ValidateNewDirectoryTarget(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
            throw new ArgumentException("Directory archive path is required.", nameof(directoryPath));
        var target = Path.GetFullPath(directoryPath);
        if (Directory.Exists(target) || File.Exists(target))
            throw new IOException("Directory archive target already exists.");
        var parent = Path.GetDirectoryName(target)
            ?? throw new IOException("Directory archive target requires a parent directory.");
        Directory.CreateDirectory(parent);
        for (var current = parent; current is not null; current = Path.GetDirectoryName(current))
            if (IsLink(current)) throw new IOException("Directory archive parent contains a symbolic link or reparse point.");
        return target;
    }

    internal static long ValidateDirectoryArchive(string root)
    {
        root = Path.GetFullPath(root);
        if (!Directory.Exists(root) || IsLink(root))
            throw new DirectoryNotFoundException("Directory archive is missing or unsafe.");
        var tocPath = Path.Combine(root, "toc.dat");
        if (!File.Exists(tocPath) || IsLink(tocPath))
            throw new InvalidDataException("PostgreSQL directory archive toc.dat is missing or unsafe.");
        long total = 0;
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(pending.Pop()))
            {
                if (IsLink(entry)) throw new IOException("Directory archive contains a symbolic link or reparse point.");
                if (Directory.Exists(entry)) pending.Push(entry);
                else total = checked(total + new FileInfo(entry).Length);
            }
        }
        return total;
    }

    private static void DeleteGeneratedDirectory(string root)
    {
        if (!Directory.Exists(root) || IsLink(root)) return;
        try
        {
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
                foreach (var entry in Directory.EnumerateFileSystemEntries(pending.Pop()))
                {
                    if (IsLink(entry)) return;
                    if (Directory.Exists(entry)) pending.Push(entry);
                }
            Directory.Delete(root, recursive: true);
        }
        catch { }
    }

    private static bool IsLink(string path) =>
        (File.Exists(path) || Directory.Exists(path)) &&
        ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 || new FileInfo(path).LinkTarget is not null);

    private async Task<PostgresToolResult> CreateRestoreListCoreAsync(
        Func<Stream, Task<PostgresToolResult>> writeRawList, string restoreListPath,
        bool preserveCitusExtension, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(restoreListPath))!;
        Directory.CreateDirectory(directory);
        var rawPath = Path.Combine(directory, $".{Path.GetFileName(restoreListPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            PostgresToolResult result;
            await using (var output = new FileStream(rawPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                result = await writeRawList(output);
            var lines = await File.ReadAllLinesAsync(rawPath, cancellationToken);
            await File.WriteAllLinesAsync(
                restoreListPath, FilterRestoreList(lines, preserveCitusExtension), new UTF8Encoding(false), cancellationToken);
            return result;
        }
        finally
        {
            if (File.Exists(rawPath)) File.Delete(rawPath);
        }
    }

    internal static IReadOnlyList<string> FilterRestoreList(
        IReadOnlyList<string> lines, bool preserveCitusExtension) =>
        preserveCitusExtension
            ? lines.Select(line => IsCitusExtensionEntry(line) ? $";{line}" : line).ToList()
            : lines.ToList();

    internal static bool IsCitusExtensionEntry(string line)
    {
        if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith(';')) return false;
        return System.Text.RegularExpressions.Regex.IsMatch(
            line, @"^\d+;\s+\d+\s+\d+\s+EXTENSION\s+-\s+citus\s*$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    }

    private async Task<PostgresToolResult> RestoreStreamCoreAsync(ClusterProfile target, int postgresMajor,
        Stream archive, IReadOnlyList<string> args, Func<long, ValueTask>? progress, CancellationToken cancellationToken)
    {
        var toolchain = await ResolveToolchainAsync(postgresMajor, cancellationToken);
        return await WithCredentialsAsync(target, (environment, token) =>
            RunAsync(toolchain.PgRestorePath, args, environment, null, progress, token, archive), cancellationToken);
    }

    private async Task<T> WithCredentialsAsync<T>(
        ClusterProfile profile,
        Func<IReadOnlyDictionary<string, string>, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken)
    {
        var directory = Path.Combine(Path.GetTempPath(), "citus-manager-pg", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var pgpass = Path.Combine(directory, ".pgpass");
        try
        {
            var password = string.IsNullOrWhiteSpace(profile.ProtectedPassword)
                ? string.Empty : secrets.Unprotect(profile.ProtectedPassword);
            var line = string.Join(':', Escape(profile.Host), profile.Port, Escape(profile.Database),
                Escape(profile.Username ?? "*"), Escape(password));
            await File.WriteAllTextAsync(pgpass, line + Environment.NewLine, new UTF8Encoding(false), cancellationToken);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(pgpass, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var environment = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["PGPASSFILE"] = pgpass,
                ["PGSSLMODE"] = profile.SslMode switch
                {
                    ClusterSslMode.Disable => "disable", ClusterSslMode.Prefer => "prefer",
                    ClusterSslMode.Require => "require", ClusterSslMode.VerifyCa => "verify-ca",
                    ClusterSslMode.VerifyFull => "verify-full", _ => "prefer"
                },
                ["PGCONNECT_TIMEOUT"] = "30", ["PGCLIENTENCODING"] = "UTF8"
            };
            return await action(environment, cancellationToken);
        }
        finally
        {
            try { if (File.Exists(pgpass)) File.Delete(pgpass); Directory.Delete(directory, true); }
            catch (Exception exception) { logger.LogWarning("Failed to remove temporary PostgreSQL credential file ({ErrorType}).", exception.GetType().Name); }
        }
    }

    private async Task<PostgresToolResult> RunAsync(
        string executable, IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? environment,
        Stream? stdoutDestination, Func<long, ValueTask>? progress, CancellationToken cancellationToken)
        => await RunAsync(executable, args, environment, stdoutDestination, progress, cancellationToken, null);

    private async Task<PostgresToolResult> RunAsync(
        string executable, IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? environment,
        Stream? stdoutDestination, Func<long, ValueTask>? progress, CancellationToken cancellationToken,
        Stream? stdinSource, bool drainInputAfterConsumerCloses = false)
    {
        var start = DateTimeOffset.UtcNow;
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = stdinSource is not null,
            CreateNoWindow = true
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        if (environment is not null) foreach (var pair in environment) info.Environment[pair.Key] = pair.Value;
        using var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        if (!process.Start()) throw new InvalidOperationException($"Could not start {Path.GetFileName(executable)}.");
        using var registration = cancellationToken.Register(() => Kill(process));

        long lastActivity = Stopwatch.GetTimestamp();
        void Activity() => Interlocked.Exchange(ref lastActivity, Stopwatch.GetTimestamp());
        var stalled = false;
        using var watchdogCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var watchdog = WatchStallAsync(process, () => Interlocked.Read(ref lastActivity), () => stalled = true,
            TimeSpan.FromMinutes(Math.Max(1, _options.StallMinutes)), watchdogCancellation.Token);
        var stderrTask = ReadBoundedAsync(process.StandardError, _options.DiagnosticLimitCharacters, Activity, cancellationToken);
        Task? stdinTask = null;
        if (stdinSource is not null)
            stdinTask = CopyInputAsync(stdinSource, process.StandardInput.BaseStream, Activity,
                drainInputAfterConsumerCloses, cancellationToken);
        Task<string>? stdoutTextTask = null;
        Task<long>? stdoutCountTask = null;
        Task stdoutTask;
        if (stdoutDestination is null)
        {
            stdoutTextTask = ReadBoundedAsync(process.StandardOutput, _options.DiagnosticLimitCharacters, Activity, cancellationToken);
            stdoutTask = stdoutTextTask;
        }
        else
        {
            stdoutCountTask = CopyProgressAsync(process.StandardOutput.BaseStream, stdoutDestination, progress, Activity, cancellationToken);
            stdoutTask = stdoutCountTask;
        }
        try
        {
            await process.WaitForExitAsync(cancellationToken);
            if (stdinTask is not null) await stdinTask;
            await stdoutTask;
        }
        catch { Kill(process); throw; }
        finally
        {
            watchdogCancellation.Cancel();
            try { await watchdog; } catch (OperationCanceledException) { }
        }
        if (stalled) throw new TimeoutException($"{Path.GetFileName(executable)} produced no bytes or diagnostic heartbeat for {_options.StallMinutes} minute(s).");
        var stderr = await stderrTask;
        var stdoutText = stdoutTextTask is null ? string.Empty : await stdoutTextTask;
        if (process.ExitCode != 0)
            throw new PostgresToolException(Path.GetFileName(executable), process.ExitCode, SafeDiagnostic(stderr));
        var bytes = stdoutCountTask is null ? 0L : await stdoutCountTask;
        return new PostgresToolResult(bytes, string.IsNullOrWhiteSpace(stdoutText) ? stderr : stdoutText,
            DateTimeOffset.UtcNow - start);
    }

    internal static async Task CopyInputAsync(
        Stream source, Stream destination, Action activity, bool drainAfterDestinationCloses, CancellationToken ct)
    {
        var buffer = new byte[1024 * 1024];
        var destinationOpen = true;
        while (true)
        {
            var read = await source.ReadAsync(buffer, ct);
            if (read == 0) break;
            if (destinationOpen)
            {
                try { await destination.WriteAsync(buffer.AsMemory(0, read), ct); }
                catch (IOException) when (drainAfterDestinationCloses) { destinationOpen = false; }
            }
            activity();
        }
        if (destinationOpen) await destination.FlushAsync(ct);
        try { destination.Close(); }
        catch (IOException) when (drainAfterDestinationCloses) { }
    }

    private static async Task<long> CopyProgressAsync(
        Stream source, Stream destination, Func<long, ValueTask>? progress, Action activity, CancellationToken cancellationToken)
    {
        var buffer = new byte[1024 * 1024];
        long total = 0;
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken);
            if (read == 0) break;
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            activity();
            total += read;
            if (progress is not null) await progress(total);
        }
        await destination.FlushAsync(cancellationToken);
        return total;
    }

    private static async Task<string> ReadBoundedAsync(TextReader reader, int limit, Action activity, CancellationToken cancellationToken)
    {
        var buffer = new char[2048];
        var builder = new StringBuilder(Math.Min(limit, 8192));
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read == 0) break;
            activity();
            if (builder.Length + read > limit) builder.Remove(0, Math.Min(builder.Length, builder.Length + read - limit));
            builder.Append(buffer, 0, read);
        }
        return builder.ToString();
    }

    private static async Task WatchStallAsync(Process process, Func<long> lastActivity, Action stalled,
        TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            if (process.HasExited) return;
            if (Stopwatch.GetElapsedTime(lastActivity()) < timeout) continue;
            stalled();
            Kill(process);
            return;
        }
    }

    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(true); } catch { }
    }
    private static string Escape(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace(":", "\\:", StringComparison.Ordinal);
    internal static string SafeDiagnostic(string value)
    {
        var lines = value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToList();
        var important = lines.Where(line =>
                line.Contains("error:", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("fatal:", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("detail:", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("hint:", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var diagnostic = string.Join(' ', important.Count > 0 ? important : lines);
        const int limit = 2000;
        if (diagnostic.Length <= limit) return diagnostic;

        const string omitted = " ... [diagnostic truncated] ... ";
        var available = limit - omitted.Length;
        var head = (available + 1) / 2;
        var tail = available - head;
        return diagnostic[..head] + omitted + diagnostic[^tail..];
    }
}
