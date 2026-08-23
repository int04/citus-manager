using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CitusManager.Data;
using CitusManager.Services;
using CitusManager.Services.BackupArtifacts;
using CitusManager.Services.Manifests;
using CitusManager.Services.BackupStorage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace CitusManager.Cli;

public static class RecoveryCatalogCli
{
    public const int Success = 0, Usage = 2, Integrity = 3, Validation = 4, IoFailure = 5, DatabaseFailure = 6;

    public static bool IsCommand(string[] args) => args.Length > 0 &&
        (string.Equals(args[0], "recovery-catalog", StringComparison.Ordinal) ||
         string.Equals(args[0], "manifest", StringComparison.Ordinal));

    public static async Task<int> RunAsync(string[] args, TextWriter? stdout = null, TextWriter? stderr = null,
        CancellationToken cancellationToken = default)
    {
        stdout ??= Console.Out; stderr ??= Console.Error;
        try
        {
            if (args.Length < 2 || args.Contains("--help", StringComparer.Ordinal) || args.Contains("-h", StringComparer.Ordinal))
            {
                await stdout.WriteLineAsync(Help(args));
                return args.Length < 2 ? Usage : Success;
            }
            var parsed = Arguments.Parse(args[2..]);
            return (args[0], args[1]) switch
            {
                ("recovery-catalog", "export") => await ExportAsync(parsed, stdout, cancellationToken),
                ("recovery-catalog", "import") => await ImportAsync(parsed, stdout, cancellationToken),
                ("manifest", "verify") => await VerifyManifestAsync(parsed, stdout, cancellationToken),
                _ => throw new CliUsageException("Unknown command. Use --help.")
            };
        }
        catch (CliUsageException ex) { await SafeError(stderr, "usage", ex.Message); return Usage; }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { await SafeError(stderr, "cancelled", "Operation cancelled."); return 130; }
        catch (Exception ex) when (ex is ManifestIntegrityException or RecoveryCatalogIntegrityException or BackupArtifactIntegrityException)
        { await SafeError(stderr, "integrity_failed", "Authentication or integrity verification failed."); return Integrity; }
        catch (RecoveryCatalogException)
        { await SafeError(stderr, "validation_failed", "Recovery catalog validation failed."); return Validation; }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or JsonException or ArgumentException)
        { await SafeError(stderr, "validation_failed", "Input validation failed."); return Validation; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { await SafeError(stderr, "io_failed", "Secure file operation failed."); return IoFailure; }
        catch (Exception ex) when (ex is DbUpdateException or Npgsql.NpgsqlException)
        { await SafeError(stderr, "database_failed", "Control database operation failed."); return DatabaseFailure; }
        catch (Exception)
        { await SafeError(stderr, "failed", "Command failed safely."); return Validation; }
    }

    private static async Task<int> ExportAsync(Arguments a, TextWriter output, CancellationToken ct)
    {
        a.EnsureOnly("output", "key-file", "key-env", "key-id", "key-version", "manifest-key-file", "manifest-key-env", "manifest-key-id", "manifest-key-version", "overwrite", "json");
        var path = a.Required("output"); var keyId = a.Required("key-id"); var keyVersion = a.PositiveInt("key-version");
        using var catalogKey = KeyMaterial.Load(a, "key-file", "key-env");
        using var manifestKey = KeyMaterial.LoadOptional(a, "manifest-key-file", "manifest-key-env") ?? catalogKey.Borrow();
        var manifestId = a.Get("manifest-key-id") ?? keyId; var manifestVersion = a.OptionalPositiveInt("manifest-key-version") ?? keyVersion;
        await using var db = CreateDb();
        var service = new RecoveryCatalogService(db);
        var manifestResolver = new ExactCatalogKeyResolver(manifestId, manifestVersion, manifestKey.Bytes);
        var bytes = await service.ExportAsync(keyId, keyVersion, catalogKey.Bytes, manifestResolver, ct);
        await AtomicFile.WriteAsync(path, bytes, a.Flag("overwrite"), ct);
        var proof = service.Verify(bytes, new ExactCatalogKeyResolver(keyId, keyVersion, catalogKey.Bytes));
        await WriteProof(output, proof, a.Flag("json"), "exported"); return Success;
    }

    private static async Task<int> ImportAsync(Arguments a, TextWriter output, CancellationToken ct)
    {
        a.EnsureOnly("input", "key-file", "key-env", "key-id", "key-version", "manifest-key-file", "manifest-key-env", "manifest-key-id", "manifest-key-version", "json", "migrate");
        var path = a.Required("input"); var keyId = a.Required("key-id"); var keyVersion = a.PositiveInt("key-version");
        using var catalogKey = KeyMaterial.Load(a, "key-file", "key-env");
        using var manifestKey = KeyMaterial.LoadOptional(a, "manifest-key-file", "manifest-key-env") ?? catalogKey.Borrow();
        var bytes = await SecurePath.ReadBoundedAsync(path, 32 * 1024 * 1024, ct);
        var catalogResolver = new ExactCatalogKeyResolver(keyId, keyVersion, catalogKey.Bytes);
        var manifestResolver = new ExactCatalogKeyResolver(a.Get("manifest-key-id") ?? keyId, a.OptionalPositiveInt("manifest-key-version") ?? keyVersion, manifestKey.Bytes);
        await using (var validationDb = CreateValidationDb())
            _ = new RecoveryCatalogService(validationDb).VerifyAll(bytes, catalogResolver, manifestResolver);
        await using var db = CreateDb(); var service = new RecoveryCatalogService(db);
        if (a.Flag("migrate")) await db.Database.MigrateAsync(ct);
        var proof = await service.ImportAsync(bytes, catalogResolver, manifestResolver, ct);
        // Prove imported evidence without provider/network calls by deterministic re-export and verification.
        var reexport = await service.ExportAsync(keyId, keyVersion, catalogKey.Bytes, manifestResolver, ct);
        _ = service.Verify(reexport, catalogResolver);
        await WriteProof(output, proof, a.Flag("json"), "imported_reconciliation_required"); return Success;
    }

    private static async Task<int> VerifyManifestAsync(Arguments a, TextWriter output, CancellationToken ct)
    {
        a.EnsureOnly("input", "key-file", "key-env", "key-id", "key-version", "artifact-root", "json");
        var input = a.Required("input"); using var key = KeyMaterial.Load(a, "key-file", "key-env");
        var bytes = await SecurePath.ReadBoundedAsync(input, 8 * 1024 * 1024, ct);
        using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 64 });
        if (!doc.RootElement.TryGetProperty("formatVersion", out var versionElement) || !versionElement.TryGetInt32(out var version))
            throw new ManifestIntegrityException("Manifest version is missing.");
        object proof;
        if (version == 2)
        {
            var id = a.Required("key-id"); var keyVersion = a.PositiveInt("key-version");
            var manifest = new ManifestV2Reader(new ExactCatalogKeyResolver(id, keyVersion, key.Bytes)).Read(bytes);
            if (a.Get("artifact-root") is { } root) await OfflineArtifactVerifier.VerifyV2Async(manifest, root, ct);
            proof = new { format = manifest.Format, version = 2, backupId = manifest.BackupId, manifestKeyId = manifest.Security.ManifestKeyId, manifestKeyVersion = manifest.Security.ManifestKeyVersion, sha256 = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(ManifestCanonicalizer.Canonicalize(doc.RootElement))), artifactsVerified = a.Get("artifact-root") is not null, valid = true };
        }
        else if (version == 1)
        {
            var reader = new OfflineManifestV1ArtifactReader(input, key.Bytes, a.Get("artifact-root"));
            var manifest = await new ManifestV1Reader(reader).ReadAsync("manifest.v1.json", reader, ct);
            proof = new { format = "citus-manager/manifest", version = 1, sha256 = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes)), artifactsVerified = a.Get("artifact-root") is not null, objectCount = manifest.Objects.Count, valid = true };
        }
        else throw new ManifestIntegrityException("Manifest version is unsupported.");
        await output.WriteLineAsync(a.Flag("json") ? JsonSerializer.Serialize(proof) : $"verified manifest v{version}; integrity=valid; artifacts={(a.Get("artifact-root") is null ? "not-requested" : "valid")}");
        return Success;
    }

    private static ControlDbContext CreateDb()
    {
        var config = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory).AddJsonFile("appsettings.json", optional: true).AddEnvironmentVariables().Build();
        var connection = config.GetConnectionString("ControlDatabase") ?? throw new CliUsageException("ConnectionStrings__ControlDatabase is required; connection strings are not accepted on the command line.");
        var options = new DbContextOptionsBuilder<ControlDbContext>().UseNpgsql(connection).Options; return new ControlDbContext(options);
    }
    private static ControlDbContext CreateValidationDb() => new(new DbContextOptionsBuilder<ControlDbContext>()
        .UseNpgsql("Host=validation.invalid;Database=validation;Username=validation").Options);
    private static Task WriteProof(TextWriter w, RecoveryCatalogProof p, bool json, string action) => w.WriteLineAsync(json ? JsonSerializer.Serialize(new { action, p.Format, p.Version, p.Sha256, p.KeyId, p.KeyVersion, p.ClusterCount, p.RecoveryPointCount, p.Authentic, p.DatabaseApplied, reconciliationRequired = action.StartsWith("imported", StringComparison.Ordinal) }) : $"{action}; catalog={p.Sha256}; clusters={p.ClusterCount}; recovery-points={p.RecoveryPointCount}; authentic=yes");
    private static Task SafeError(TextWriter w, string code, string message) => w.WriteLineAsync($"error[{code}]: {message}");
    private static string Help(string[] args) => args.FirstOrDefault() switch
    {
        "manifest" => "citus-manager manifest verify --input <file> (--key-file <file>|--key-env <NAME>) --key-id <id> --key-version <n> [--artifact-root <dir>] [--json]\nKeys are read from files or named environment variables, never command-line values.",
        _ => "citus-manager recovery-catalog export --output <file> --key-id <id> --key-version <n> (--key-file <file>|--key-env <NAME>) [--manifest-key-* ...] [--overwrite] [--json]\ncitus-manager recovery-catalog import --input <file> --key-id <id> --key-version <n> (--key-file <file>|--key-env <NAME>) [--manifest-key-* ...] [--migrate] [--json]\nConnection uses ConnectionStrings__ControlDatabase. Imported clusters remain disabled until operator reconciliation."
    };
}

internal sealed class CliUsageException(string message) : Exception(message);

internal sealed class Arguments
{
    private readonly Dictionary<string, string?> _values = new(StringComparer.Ordinal);
    public static Arguments Parse(string[] args) { var r = new Arguments(); for (var i = 0; i < args.Length; i++) { var token = args[i]; if (!token.StartsWith("--", StringComparison.Ordinal)) throw new CliUsageException("Unexpected positional argument."); var name = token[2..]; if (name.Length == 0 || r._values.ContainsKey(name)) throw new CliUsageException("Duplicate or empty option."); if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) r._values[name] = args[++i]; else r._values[name] = null; } return r; }
    public string Required(string n) => Get(n) ?? throw new CliUsageException($"--{n} is required.");
    public string? Get(string n) => _values.TryGetValue(n, out var v) ? v : null;
    public bool Flag(string n) => _values.TryGetValue(n, out var v) && v is null;
    public int PositiveInt(string n) => OptionalPositiveInt(n) ?? throw new CliUsageException($"--{n} is required.");
    public int? OptionalPositiveInt(string n) { var v = Get(n); if (v is null) return null; if (!int.TryParse(v, out var x) || x < 1) throw new CliUsageException($"--{n} must be a positive integer."); return x; }
    public void EnsureOnly(params string[] names) { var allowed = names.ToHashSet(StringComparer.Ordinal); if (_values.Keys.Any(x => !allowed.Contains(x))) throw new CliUsageException("Unknown option."); foreach (var x in _values.Where(x => x.Value is not null && new[] { "overwrite", "json", "migrate" }.Contains(x.Key))) throw new CliUsageException($"--{x.Key} is a flag and takes no value."); }
}

internal sealed class KeyMaterial : IDisposable
{
    public byte[] Bytes { get; }
    private readonly bool _owns;
    private KeyMaterial(byte[] bytes, bool owns = true) { if (bytes.Length < 32) throw new CliUsageException("Key material must contain at least 32 bytes."); Bytes = bytes; _owns = owns; }
    public static KeyMaterial Load(Arguments a, string file, string env) => LoadOptional(a, file, env) ?? throw new CliUsageException($"Exactly one of --{file} or --{env} is required.");
    public static KeyMaterial? LoadOptional(Arguments a, string file, string env) { var f = a.Get(file); var e = a.Get(env); if ((f is null) == (e is null)) { if (f is null) return null; throw new CliUsageException("Choose exactly one key source."); } byte[] raw; if (f is not null) raw = SecurePath.ReadBounded(f, 64 * 1024); else { var name = e!; if (name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '_'))) throw new CliUsageException("Key environment variable name is invalid."); var value = Environment.GetEnvironmentVariable(name) ?? throw new CliUsageException("Key environment variable is unavailable."); raw = Decode(value); } return new(raw); }
    private static byte[] Decode(string value) { try { if (value.StartsWith("hex:", StringComparison.OrdinalIgnoreCase)) return Convert.FromHexString(value[4..]); if (value.StartsWith("base64:", StringComparison.OrdinalIgnoreCase)) return Convert.FromBase64String(value[7..]); return Convert.FromBase64String(value); } catch (FormatException) { throw new CliUsageException("Environment key must be base64 (or hex:/base64: prefixed)."); } }
    public KeyMaterial Borrow() => new(Bytes, false);
    public void Dispose() { if (_owns) CryptographicOperations.ZeroMemory(Bytes); }
}

internal static class SecurePath
{
    public static byte[] ReadBounded(string path, int max) { var full = ValidateExistingFile(path); using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan); if (fs.Length > max) throw new InvalidDataException("Input exceeds size limit."); var bytes = new byte[fs.Length]; fs.ReadExactly(bytes); return bytes; }
    public static async Task<byte[]> ReadBoundedAsync(string path, int max, CancellationToken ct) { var full = ValidateExistingFile(path); await using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan); if (fs.Length > max) throw new InvalidDataException("Input exceeds size limit."); var bytes = new byte[fs.Length]; await fs.ReadExactlyAsync(bytes, ct); return bytes; }
    public static string ValidateExistingFile(string path) { var full = Path.GetFullPath(path); RejectReparse(full); if (!File.Exists(full)) throw new FileNotFoundException("Input file not found."); return full; }
    public static string ContainedFile(string root, string relative) { ArtifactRelativePath.Validate(relative); var rootFull = Path.GetFullPath(root); RejectReparse(rootFull); var full = Path.GetFullPath(Path.Combine(rootFull, relative.Replace('/', Path.DirectorySeparatorChar))); if (!full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Artifact path escapes root."); RejectReparse(full); return full; }
    public static void RejectReparse(string full) { var current = Path.GetPathRoot(full)!; foreach (var part in full[Path.GetPathRoot(full)!.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)) { current = Path.Combine(current, part); if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Symbolic links/reparse points are not allowed."); } }
}

public static class AtomicFile
{
    public static async Task WriteAsync(string path, byte[] bytes, bool overwrite, CancellationToken ct) { var full = Path.GetFullPath(path); var parent = Path.GetDirectoryName(full) ?? throw new InvalidDataException("Output parent is invalid."); SecurePath.RejectReparse(parent); Directory.CreateDirectory(parent); SecurePath.RejectReparse(parent); if ((File.Exists(full) || Directory.Exists(full))) { SecurePath.RejectReparse(full); if (!overwrite) throw new IOException("Output exists; use --overwrite explicitly."); if (Directory.Exists(full)) throw new IOException("Output is a directory."); } var temp = Path.Combine(parent, $".{Path.GetFileName(full)}.{Guid.NewGuid():N}.tmp"); try { await using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough)) { await fs.WriteAsync(bytes, ct); await fs.FlushAsync(ct); fs.Flush(true); } File.Move(temp, full, overwrite); } finally { if (File.Exists(temp)) File.Delete(temp); } }
}

internal static class OfflineArtifactVerifier
{
    public static async Task VerifyV2Async(ManifestV2 manifest, string root, CancellationToken ct) { foreach (var a in manifest.Artifacts) { var path = SecurePath.ContainedFile(root, a.Path); await VerifyFile(path, a.SizeBytes, a.Sha256, ct); } }
    public static async Task VerifyFile(string path, long length, string sha, CancellationToken ct) { await using var fs = new FileStream(SecurePath.ValidateExistingFile(path), FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan); if (fs.Length != length) throw new BackupArtifactIntegrityException("Artifact length mismatch."); var actual = await SHA256.HashDataAsync(fs, ct); var expected = Convert.FromHexString(sha.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? sha[7..] : sha); if (expected.Length != actual.Length || !CryptographicOperations.FixedTimeEquals(expected, actual)) throw new BackupArtifactIntegrityException("Artifact checksum mismatch."); }
}

/// <summary>Offline storage/reader adapter used through the production ManifestV1Reader compatibility gate.</summary>
internal sealed class OfflineManifestV1ArtifactReader(string manifestPath, byte[] dataKey, string? artifactRoot)
    : IBackupArtifactReader, IBackupStorageProvider
{
    public string ProviderType => "offline-read-only";
    public async Task<BackupArtifactManifest> ReadManifestAsync(string manifestKey, IBackupStorageProvider source, CancellationToken ct)
    {
        var bytes = await SecurePath.ReadBoundedAsync(manifestPath, 8 * 1024 * 1024, ct);
        ScanDuplicateProperties(bytes);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = false, MaxDepth = 64 };
        var manifest = JsonSerializer.Deserialize<BackupArtifactManifest>(bytes, options) ?? throw new ManifestIntegrityException("Manifest is empty.");
        if (manifest.FormatVersion != 1 || manifest.HmacSha256 is null) throw new ManifestIntegrityException("Legacy manifest is invalid.");
        byte[] expected; try { expected = Convert.FromBase64String(manifest.HmacSha256); } catch (FormatException ex) { throw new ManifestIntegrityException("Legacy manifest authentication encoding is invalid.", ex); }
        var unsigned = JsonSerializer.SerializeToUtf8Bytes(manifest with { HmacSha256 = null }, options);
        var actual = HMACSHA256.HashData(dataKey, unsigned);
        if (expected.Length != actual.Length || !CryptographicOperations.FixedTimeEquals(expected, actual)) throw new ManifestIntegrityException("Legacy manifest authentication failed.");
        if (artifactRoot is not null) foreach (var item in manifest.Objects) { BackupStorageKey.Validate(item.Key); await OfflineArtifactVerifier.VerifyFile(SecurePath.ContainedFile(artifactRoot, item.Key), item.StoredLength, item.Sha256, ct); }
        return manifest;
    }
    public Task<BackupArtifactManifest> ReadToAsync(string manifestKey, IBackupStorageProvider source, Stream destination, string? staging, CancellationToken ct) => throw new NotSupportedException();
    public Task<Stream> OpenReadAsync(string key, CancellationToken ct) { if (artifactRoot is null) throw new InvalidOperationException("Artifact root is unavailable."); return Task.FromResult<Stream>(new FileStream(SecurePath.ContainedFile(artifactRoot, key), FileMode.Open, FileAccess.Read, FileShare.Read)); }
    public Task<bool> ExistsAsync(string key, CancellationToken ct) => Task.FromResult(artifactRoot is not null && File.Exists(SecurePath.ContainedFile(artifactRoot, key)));
    public Task WriteAsync(string key, Stream content, long length, string contentType, CancellationToken ct) => throw new NotSupportedException();
    public Task DeleteAsync(string key, CancellationToken ct) => throw new NotSupportedException();
    public Task TestConnectionAsync(CancellationToken ct) => Task.CompletedTask;
    private static void ScanDuplicateProperties(ReadOnlySpan<byte> bytes) { var r = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 64 }); var stack = new Stack<HashSet<string>>(); try { while (r.Read()) { if (r.TokenType == JsonTokenType.StartObject) stack.Push(new(StringComparer.Ordinal)); else if (r.TokenType == JsonTokenType.EndObject) stack.Pop(); else if (r.TokenType == JsonTokenType.PropertyName && !stack.Peek().Add(r.GetString()!)) throw new ManifestIntegrityException("Duplicate manifest JSON property."); } } catch (JsonException ex) { throw new ManifestIntegrityException("Manifest JSON is invalid.", ex); } }
}
