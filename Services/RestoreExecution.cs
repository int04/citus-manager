using System.Text.Json;
using System.IO.Pipelines;
using System.Buffers;
using System.Security.Cryptography;
using CitusManager.Data;
using CitusManager.Domain;
using CitusManager.Security;
using CitusManager.Services.BackupArtifacts;
using CitusManager.Services.BackupStorage;
using Microsoft.EntityFrameworkCore;

namespace CitusManager.Services;

public interface IRestoreRunExecutor
{
    Task ExecuteAsync(Guid runId, CancellationToken cancellationToken);
}

internal sealed record DirectoryRestoreFile(
    string RelativePath,
    long PlainLength,
    string PlainSha256,
    Func<CancellationToken, ValueTask<Stream>> OpenReadAsync);

public sealed class RestoreRunExecutor(
    ControlDbContext db,
    IBackupArtifactReader artifacts,
    IBackupStorageProviderFactory storageFactory,
    IBackupSecretProtector backupSecrets,
    IClusterSecretProtector clusterSecrets,
    IPostgresToolRunner postgres,
    ICitusBackupMetadataCollector metadata,
    ICitusConnectionFactory connections,
    INotificationSender notifications,
    Microsoft.Extensions.Options.IOptions<BackupExecutionOptions> configured,
    Microsoft.Extensions.Options.IOptions<LogicalBackupOptions> logicalConfigured,
    IServiceScopeFactory scopes,
    IPhysicalRestoreOrchestrator physicalRestore,
    ILogger<RestoreRunExecutor> logger) : IRestoreRunExecutor
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly BackupExecutionOptions _options = configured.Value;
    private readonly LogicalBackupOptions _logical = logicalConfigured.Value;

    public async Task ExecuteAsync(Guid runId, CancellationToken cancellationToken)
    {
        var run = await db.RestoreRuns.Include(x => x.BackupRun).ThenInclude(x => x!.DestinationCopies)
            .Include(x => x.TargetCluster).Include(x => x.Steps).SingleAsync(x => x.Id == runId, cancellationToken);
        if (run.Status != RestoreRunStatus.Queued &&
            !(run.Engine == BackupEngine.PhysicalPitr && run.Status == RestoreRunStatus.Running)) return;
        if (run.Engine == BackupEngine.PhysicalPitr)
        {
            await physicalRestore.ExecuteAsync(runId, cancellationToken);
            return;
        }
        run.Status = RestoreRunStatus.Running; run.StartedAt = DateTimeOffset.UtcNow; run.CurrentPhase = "Preflight"; run.Version++;
        await db.SaveChangesAsync(cancellationToken);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var monitor = MonitorAsync(run.Id, linked);
        var mutated = false;
        string? archive = null;
        string? restoreList = null;
        string? directoryArchive = null;
        try
        {
            var backup = run.BackupRun ?? throw new InvalidOperationException("Backup is unavailable.");
            var policySnapshot = JsonSerializer.Deserialize<BackupPolicySnapshot>(backup.PolicySnapshotJson, JsonOptions)
                ?? throw new InvalidOperationException("Backup policy snapshot is invalid.");
            var directoryMode = policySnapshot.LogicalArtifactMode == LogicalArtifactMode.ParallelDirectory;
            var sourceTopology = JsonSerializer.Deserialize<CitusBackupTopology>(backup.CitusMetadataJson ?? string.Empty, JsonOptions)
                ?? throw new InvalidOperationException("Backup Citus metadata is missing.");
            var toolMajor = sourceTopology.PgDumpMajor
                ?? throw new InvalidOperationException(
                    "This backup does not record its pg_dump major version and cannot be restored safely. Create a new backup with the matching PostgreSQL toolchain.");
            var target = ResolveTarget(run);
            BackupDestinationCopy sourceCopy = null!;
            IBackupStorageProvider sourceProvider = null!;
            BackupArtifactManifest manifest = null!;
            LogicalDirectoryArtifactManifest directoryManifest = null!;
            BackupArtifactManifest? globalsManifest = null;
            var cacheArchive = false;

            await PhaseAsync(run, "Preflight", 1, async () =>
            {
                await postgres.ResolveToolchainAsync(toolMajor, linked.Token);
                if (run.RestoreGlobals)
                    await postgres.ResolveGlobalsToolchainAsync(toolMajor, linked.Token);
                foreach (var candidate in backup.DestinationCopies.Where(x => x.Status == BackupCopyStatus.Succeeded && x.ManifestCommitted))
                {
                    try
                    {
                        var candidateProvider = CreateProvider(candidate);
                        if (directoryMode)
                        {
                            var candidateDirectoryManifest = await ReadDirectoryManifestAsync(
                                candidateProvider, candidate.ObjectPrefix, backup.ArchiveSha256, linked.Token);
                            directoryManifest = candidateDirectoryManifest;
                        }
                        else
                        {
                            var candidateManifest = await artifacts.ReadManifestAsync($"{candidate.ObjectPrefix}/manifest.v1.json", candidateProvider, linked.Token);
                            if (!string.Equals(candidateManifest.ArchiveSha256, backup.ArchiveSha256, StringComparison.OrdinalIgnoreCase)) continue;
                            manifest = candidateManifest;
                        }
                        if (policySnapshot.IncludeGlobals)
                        {
                            var candidateGlobals = await artifacts.ReadManifestAsync(
                                $"{candidate.ObjectPrefix}/globals/manifest.v1.json", candidateProvider, linked.Token);
                            globalsManifest = ValidateGlobalsManifest(candidateGlobals);
                        }
                        sourceCopy = candidate; sourceProvider = candidateProvider; break;
                    }
                    catch (Exception exception) { logger.LogWarning("Backup destination {ProfileId} unavailable for restore ({ErrorType}).", candidate.StorageProfileId, exception.GetType().Name); }
                }
                if (sourceCopy is null) throw new InvalidDataException("No complete backup destination passed manifest verification.");
                ValidateGlobalsRestorePolicy(run.RestoreGlobals, run.IsSameTarget, run.GlobalsConflictPolicy);
                await metadata.ValidateCompatibleTargetAsync(
                    sourceTopology, target, run.IsSameTarget, linked.Token);
                if (!run.IsSameTarget && !await IsEmptyTargetAsync(target, linked.Token))
                    throw new InvalidOperationException("Restore target is not empty. Use a new/empty database or explicit Admin same-target restore.");
                var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(_options.SpoolPath))!);
                if (directoryMode)
                {
                    var required = checked(directoryManifest.TotalBytes + 512L * 1024 * 1024);
                    if (drive.AvailableFreeSpace < required)
                        throw new IOException("Restore spool lacks space to reconstruct directory archive.");
                    cacheArchive = true;
                }
                else
                {
                    if (drive.AvailableFreeSpace < manifest.ObjectSizeBytes + 64L * 1024 * 1024)
                        throw new IOException("Restore spool lacks space for one verified artifact object.");
                    cacheArchive = drive.AvailableFreeSpace >= manifest.ArchivePlaintextLength + 512L * 1024 * 1024;
                }
            }, linked.Token);

            Directory.CreateDirectory(_options.SpoolPath);
            await PhaseAsync(run, "Download/Decrypt", 2, async () =>
            {
                Exception? lastFailure = null;
                var listPath = Path.Combine(_options.SpoolPath, $"restore-{run.Id:N}.list");
                restoreList = listPath;
                var candidates = backup.DestinationCopies.Where(x => x.Status == BackupCopyStatus.Succeeded && x.ManifestCommitted)
                    .OrderByDescending(x => x.Id == sourceCopy.Id).ToList();
                sourceCopy = null!; sourceProvider = null!;
                foreach (var candidate in candidates)
                {
                    try
                    {
                        var candidateProvider = CreateProvider(candidate);
                        if (directoryMode)
                        {
                            var candidateDirectoryManifest = await ReadDirectoryManifestAsync(
                                candidateProvider, candidate.ObjectPrefix, backup.ArchiveSha256, linked.Token);
                            directoryArchive = Path.Combine(_options.SpoolPath, $"restore-{run.Id:N}.directory");
                            var files = candidateDirectoryManifest.Files.Select(file => new DirectoryRestoreFile(
                                file.Path, file.SizeBytes, file.Sha256,
                                token => new ValueTask<Stream>(candidateProvider.OpenReadAsync(
                                    ArtifactRelativePath.Validate($"{candidate.ObjectPrefix}/directory/{file.Path}"), token))));
                            run.ProcessedBytes = await ReconstructDirectoryAsync(
                                directoryArchive, files, _logical.MaxArtifactsPerRun, _logical.MaxArtifactBytes,
                                _logical.MaxArtifactBytes, linked.Token);
                            await postgres.CreateRestoreListAsync(
                                toolMajor, directoryArchive, listPath, run.IsSameTarget, linked.Token);
                            directoryManifest = candidateDirectoryManifest;
                        }
                        else
                        {
                            var candidateManifest = await artifacts.ReadManifestAsync($"{candidate.ObjectPrefix}/manifest.v1.json", candidateProvider, linked.Token);
                            if (!string.Equals(candidateManifest.ArchiveSha256, backup.ArchiveSha256, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidDataException("Archive checksum differs from run metadata.");
                            if (cacheArchive)
                            {
                                archive = Path.Combine(_options.SpoolPath, $"restore-{run.Id:N}.dump");
                                run.ProcessedBytes = await CacheAndValidateArchiveAsync(
                                    archive,
                                    async output => await artifacts.ReadToAsync(
                                        $"{candidate.ObjectPrefix}/manifest.v1.json", candidateProvider, output,
                                        _options.SpoolPath, linked.Token),
                                    path => postgres.CreateRestoreListAsync(
                                        toolMajor, path, listPath, run.IsSameTarget, linked.Token));
                            }
                            else
                            {
                                await StreamArtifactAsync(candidate, candidateProvider,
                                    stream => postgres.CreateRestoreListStreamAsync(
                                        toolMajor, stream, listPath, run.IsSameTarget, linked.Token), linked.Token);
                                run.ProcessedBytes = candidateManifest.ArchivePlaintextLength;
                            }
                            manifest = candidateManifest;
                        }
                        if (policySnapshot.IncludeGlobals)
                        {
                            var candidateGlobals = await artifacts.ReadManifestAsync(
                                $"{candidate.ObjectPrefix}/globals/manifest.v1.json", candidateProvider, linked.Token);
                            globalsManifest = ValidateGlobalsManifest(candidateGlobals);
                        }
                        sourceCopy = candidate; sourceProvider = candidateProvider;
                        break;
                    }
                    catch (Exception exception)
                    {
                        lastFailure = exception;
                        if (archive is not null && File.Exists(archive)) File.Delete(archive);
                        if (restoreList is not null && File.Exists(restoreList)) File.Delete(restoreList);
                        if (directoryArchive is not null)
                        {
                            try { ArtifactFileSystemSafety.DeleteOwnedRunRoot(_options.SpoolPath, directoryArchive); } catch { }
                        }
                        archive = null;
                        directoryArchive = null;
                        sourceCopy = null!;
                        sourceProvider = null!;
                    }
                }
                if (sourceCopy is null) throw new InvalidDataException("Every committed destination failed full archive validation.", lastFailure);
            }, linked.Token);

            if (run.RestoreGlobals)
            await PhaseAsync(run, "Globals", 3, async () =>
            {
                if (globalsManifest is null)
                    throw new InvalidDataException("Required globals artifact is missing.");
                if (run.GlobalsConflictPolicy != GlobalsConflictPolicy.FailOnConflict)
                    throw new InvalidOperationException("Globals restore conflict policy is not executable.");
                mutated = true;
                await StreamEncryptedArtifactAsync(
                    $"{sourceCopy.ObjectPrefix}/globals/manifest.v1.json", sourceProvider,
                    stream => postgres.RestoreGlobalsAsync(target, toolMajor, stream, null, linked.Token), linked.Token);
            }, linked.Token);

            await PhaseAsync(run, "PreData", 4, async () =>
            {
                mutated = true;
                if (run.IsSameTarget)
                    await DropBlockingForeignKeysAsync(target, linked.Token);
                await RestorePhaseAsync(target, toolMajor, archive, directoryArchive, restoreList, sourceCopy, sourceProvider,
                    "pre-data", run.IsSameTarget, 1, linked.Token);
            }, linked.Token);
            await PhaseAsync(run, "CitusTopology", 5,
                () => metadata.ApplyTopologyAsync(sourceTopology, target, run.IsSameTarget, linked.Token), linked.Token);
            await PhaseAsync(run, "Data", 6, async () =>
                await RestorePhaseAsync(target, toolMajor, archive, directoryArchive, restoreList, sourceCopy, sourceProvider,
                    "data", false, PostgresToolRunner.ValidateParallelJobs(run.ParallelJobs), linked.Token), linked.Token);
            await PhaseAsync(run, "PostData", 7, async () =>
                await RestorePhaseAsync(target, toolMajor, archive, directoryArchive, restoreList, sourceCopy, sourceProvider,
                    "post-data", false, PostgresToolRunner.ValidateParallelJobs(run.ParallelJobs), linked.Token), linked.Token);
            await PhaseAsync(run, "Validation", 8, () => metadata.ValidateRestoredTopologyAsync(sourceTopology, target, linked.Token), linked.Token);

            run.Status = RestoreRunStatus.Succeeded; run.CurrentPhase = "Succeeded"; run.CompletedAt = DateTimeOffset.UtcNow;
            run.ProtectedTargetConnectionJson = null; run.TargetCredentialsExpireAt = null; run.Version++;
            await db.SaveChangesAsync(linked.Token);
            await NotifyAsync(run, NotificationEvent.RestoreSucceeded, linked.Token);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            run.Status = mutated ? RestoreRunStatus.RecoveryRequired : RestoreRunStatus.Cancelled;
            run.SafeError = mutated ? "Restore cancelled after target mutation; manual recovery required." : "Cancelled.";
            await FinishAsync(run);
            await ForceTerminalAsync(run.Id, run.Status, run.SafeError);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Restore run {RunId} failed ({ErrorType}).", run.Id, exception.GetType().Name);
            run.Status = mutated ? RestoreRunStatus.RecoveryRequired : RestoreRunStatus.Failed;
            run.SafeError = Safe(exception);
            if (FindPostgresToolFailure(exception) is { } toolFailure)
                run.DiagnosticTail = toolFailure.Diagnostic;
            await FinishAsync(run);
            try { await NotifyAsync(run, NotificationEvent.RestoreFailed, CancellationToken.None); } catch { }
        }
        finally
        {
            linked.Cancel();
            try { await monitor; } catch (OperationCanceledException) { }
            if (archive is not null && File.Exists(archive)) File.Delete(archive);
            if (restoreList is not null && File.Exists(restoreList)) File.Delete(restoreList);
            if (directoryArchive is not null)
            {
                try { ArtifactFileSystemSafety.DeleteOwnedRunRoot(_options.SpoolPath, directoryArchive); } catch { }
            }
        }
    }

    private ClusterProfile ResolveTarget(RestoreRun run)
    {
        if (run.TargetCluster is not null) return run.TargetCluster;
        if (string.IsNullOrWhiteSpace(run.ProtectedTargetConnectionJson)) throw new InvalidOperationException("External target credentials expired.");
        if (run.TargetCredentialsExpireAt is null || run.TargetCredentialsExpireAt <= DateTimeOffset.UtcNow)
            throw new InvalidOperationException("External target credentials expired.");
        var json = backupSecrets.Unprotect(run.ProtectedTargetConnectionJson);
        var target = JsonSerializer.Deserialize<RestoreTargetSnapshot>(json, JsonOptions)
            ?? throw new InvalidOperationException("External target snapshot is invalid.");
        return new ClusterProfile
        {
            Name = "External restore target", Host = target.Host, Port = target.Port, Database = target.Database,
            Username = target.Username, ProtectedPassword = string.IsNullOrEmpty(target.Password) ? null : clusterSecrets.Protect(target.Password),
            SslMode = target.SslMode
        };
    }

    private async Task<bool> IsEmptyTargetAsync(ClusterProfile target, CancellationToken ct)
    {
        await using var connection = connections.Create(target);
        await connection.OpenAsync(ct);
        await using var command = new Npgsql.NpgsqlCommand("""
            SELECT NOT EXISTS (
              SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
              WHERE c.relkind IN ('r','p','v','m','f','S')
                AND n.nspname NOT IN ('pg_catalog','information_schema','citus','columnar')
                AND n.nspname !~ '^pg_toast')
            """, connection);
        return Convert.ToBoolean(await command.ExecuteScalarAsync(ct));
    }

    private async Task DropBlockingForeignKeysAsync(ClusterProfile target, CancellationToken ct)
    {
        await using var connection = connections.Create(target);
        await connection.OpenAsync(ct);
        var statements = new List<string>();
        await using (var list = new Npgsql.NpgsqlCommand("""
            SELECT format('ALTER TABLE %I.%I DROP CONSTRAINT IF EXISTS %I',
              n.nspname, c.relname, con.conname)
            FROM pg_constraint con
            JOIN pg_class c ON c.oid = con.conrelid
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE con.contype = 'f'
              AND con.conparentid = 0
              AND n.nspname NOT IN ('pg_catalog','information_schema','citus','columnar')
              AND n.nspname !~ '^pg_toast'
            ORDER BY n.nspname, c.relname, con.conname
            """, connection))
        await using (var reader = await list.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) statements.Add(reader.GetString(0));

        // Citus rejects multiple distributed-table DDL operations in one transaction.
        // Execute each statement in its own implicit transaction.
        foreach (var statement in statements)
        {
            await using var drop = new Npgsql.NpgsqlCommand(statement, connection);
            await drop.ExecuteNonQueryAsync(ct);
        }
    }

    private Task<PostgresToolResult> RestorePhaseAsync(
        ClusterProfile target, int postgresMajor, string? archive, string? directoryArchive, string? restoreList,
        BackupDestinationCopy copy, IBackupStorageProvider provider, string section, bool clean, int jobs, CancellationToken ct) =>
        archive is not null
            ? postgres.RestoreFileAsync(target, postgresMajor, archive, section, clean, jobs, restoreList, null, ct)
            : directoryArchive is not null
                ? postgres.RestoreDirectoryAsync(target, postgresMajor, directoryArchive, section, clean, jobs, restoreList, null, ct)
            : StreamArtifactAsync(copy, provider,
                stream => postgres.RestoreStreamAsync(
                    target, postgresMajor, stream, section, clean, restoreList, null, ct), ct);

    private async Task<PostgresToolResult> StreamArtifactAsync(
        BackupDestinationCopy copy, IBackupStorageProvider provider,
        Func<Stream, Task<PostgresToolResult>> consumer, CancellationToken ct)
    {
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 16L * 1024 * 1024, resumeWriterThreshold: 8L * 1024 * 1024));
        var producer = Task.Run(async () =>
        {
            try
            {
                await artifacts.ReadToAsync($"{copy.ObjectPrefix}/manifest.v1.json", provider, pipe.Writer.AsStream(), _options.SpoolPath, ct);
                await pipe.Writer.CompleteAsync();
            }
            catch (Exception exception) { await pipe.Writer.CompleteAsync(exception); throw; }
        }, ct);
        try
        {
            var result = await consumer(pipe.Reader.AsStream());
            await producer;
            return result;
        }
        finally { await pipe.Reader.CompleteAsync(); }
    }

    private IBackupStorageProvider CreateProvider(BackupDestinationCopy copy)
    {
        var profile = JsonSerializer.Deserialize<StorageProfileVersion>(backupSecrets.Unprotect(copy.ProtectedStorageSnapshot), JsonOptions)
            ?? throw new InvalidOperationException("Storage snapshot is invalid.");
        return storageFactory.Create(profile);
    }

    internal static BackupArtifactManifest ValidateGlobalsManifest(BackupArtifactManifest? manifest)
    {
        if (manifest is null) throw new InvalidDataException("Required globals artifact is missing.");
        if (!manifest.Encrypted) throw new InvalidDataException("Required globals artifact is not encrypted.");
        return manifest;
    }

    internal static void ValidateGlobalsRestorePolicy(
        bool restoreGlobals, bool sameTarget, GlobalsConflictPolicy conflictPolicy)
    {
        if (!restoreGlobals) return;
        if (sameTarget)
            throw new InvalidOperationException("Same-target restore cannot replay cluster globals; leave globals unchanged.");
        if (conflictPolicy != GlobalsConflictPolicy.FailOnConflict)
            throw new InvalidOperationException("Globals restore requires explicit fail-on-conflict behavior.");
    }

    internal static IReadOnlyList<string> LogicalRestorePhaseOrder(bool restoreGlobals) => restoreGlobals
        ? ["Preflight", "Download/Decrypt", "Globals", "PreData", "CitusTopology", "Data", "PostData", "Validation"]
        : ["Preflight", "Download/Decrypt", "PreData", "CitusTopology", "Data", "PostData", "Validation"];

    private async Task<PostgresToolResult> StreamEncryptedArtifactAsync(
        string manifestKey, IBackupStorageProvider provider,
        Func<Stream, Task<PostgresToolResult>> consumer, CancellationToken ct)
    {
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 8L * 1024 * 1024, resumeWriterThreshold: 4L * 1024 * 1024));
        var producer = Task.Run(async () =>
        {
            try
            {
                await artifacts.ReadToAsync(manifestKey, provider, pipe.Writer.AsStream(), _options.SpoolPath, ct);
                await pipe.Writer.CompleteAsync();
            }
            catch (Exception exception) { await pipe.Writer.CompleteAsync(exception); throw; }
        }, ct);
        try
        {
            var result = await consumer(pipe.Reader.AsStream());
            await producer;
            return result;
        }
        finally { await pipe.Reader.CompleteAsync(); }
    }

    private async Task<LogicalDirectoryArtifactManifest> ReadDirectoryManifestAsync(
        IBackupStorageProvider provider, string? objectPrefix, string? expectedSha256, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(objectPrefix))
            throw new InvalidDataException("Directory artifact object prefix is missing.");
        var manifestKey = ArtifactRelativePath.Validate(
            $"{objectPrefix}/{LogicalDirectoryArtifactProducer.ManifestFileName}");
        await using var source = await provider.OpenReadAsync(manifestKey, ct);
        await using var buffer = new MemoryStream();
        var block = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (true)
            {
                var read = await source.ReadAsync(block, ct);
                if (read == 0) break;
                if (buffer.Length + read > 16L * 1024 * 1024)
                    throw new InvalidDataException("Directory artifact manifest exceeds size limit.");
                await buffer.WriteAsync(block.AsMemory(0, read), ct);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(block, clearArray: true); }
        var bytes = buffer.ToArray();
        var actualSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (string.IsNullOrWhiteSpace(expectedSha256) ||
            !string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Directory artifact manifest checksum differs from run metadata.");
        var manifest = ParseDirectoryManifestJson(bytes);
        ValidateDirectoryManifest(manifest, _logical);
        return manifest;
    }

    internal static LogicalDirectoryArtifactManifest ParseDirectoryManifestJson(byte[] bytes)
    {
        LogicalDirectoryArtifactManifest manifest;
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 64
            });
            RejectDuplicateJsonProperties(document.RootElement);
            manifest = document.RootElement.Deserialize<LogicalDirectoryArtifactManifest>(JsonOptions)
                ?? throw new InvalidDataException("Directory artifact manifest JSON is invalid.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Directory artifact manifest JSON is invalid.", exception);
        }
        return manifest;
    }

    internal static void RejectDuplicateJsonProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new InvalidDataException("Directory artifact manifest JSON contains duplicate properties.");
                RejectDuplicateJsonProperties(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray()) RejectDuplicateJsonProperties(item);
        }
    }

    internal static void ValidateDirectoryManifest(LogicalDirectoryArtifactManifest manifest, LogicalBackupOptions options)
    {
        if (manifest.FormatVersion != 1 || !string.Equals(manifest.ArtifactMode, "ParallelDirectory", StringComparison.Ordinal) ||
            manifest.Files is null || manifest.Files.Count == 0 || manifest.Files.Count > options.MaxArtifactsPerRun ||
            manifest.TotalBytes < 0 || manifest.TotalBytes > options.MaxArtifactBytes)
            throw new InvalidDataException("Directory artifact manifest shape or limits are invalid.");
        PostgresToolRunner.ValidateParallelJobs(manifest.DumpJobs);
        PostgresToolRunner.ValidateParallelJobs(manifest.RestoreJobs);
        long total = 0;
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in manifest.Files)
        {
            if (file is null) throw new InvalidDataException("Directory artifact file metadata is invalid.");
            ArtifactRelativePath.Validate(file.Path);
            if (!paths.Add(file.Path))
                throw new InvalidDataException("Directory artifact manifest contains duplicate or case-colliding paths.");
            if (file.SizeBytes < 0 || file.SizeBytes > options.MaxArtifactBytes ||
                string.IsNullOrWhiteSpace(file.Sha256) || file.Sha256.Length != 64 || !file.Sha256.All(Uri.IsHexDigit))
                throw new InvalidDataException("Directory artifact file metadata is invalid.");
            total = checked(total + file.SizeBytes);
            if (total > options.MaxArtifactBytes)
                throw new InvalidDataException("Directory artifact exceeds configured total size limit.");
        }
        if (total != manifest.TotalBytes)
            throw new InvalidDataException("Directory artifact total size differs from file metadata.");
    }

    internal static async Task<long> CacheAndValidateArchiveAsync(
        string archivePath,
        Func<Stream, Task> writeArchive,
        Func<string, Task> validateArchive)
    {
        long length;
        await using (var output = new FileStream(
                         archivePath, FileMode.Create, FileAccess.Write, FileShare.None,
                         1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            await writeArchive(output);
            length = output.Length;
        }

        await validateArchive(archivePath);
        return length;
    }

    internal static async Task<long> ReconstructDirectoryAsync(
        string directoryPath,
        IEnumerable<DirectoryRestoreFile> sourceFiles,
        int maxFiles,
        long maxFileBytes,
        long maxTotalBytes,
        CancellationToken cancellationToken)
    {
        if (maxFiles <= 0 || maxFileBytes < 0 || maxTotalBytes < 0 || maxFileBytes > maxTotalBytes)
            throw new ArgumentOutOfRangeException(nameof(maxFiles), "Directory reconstruction limits are invalid.");
        var root = Path.GetFullPath(directoryPath);
        if (Directory.Exists(root) || File.Exists(root))
            throw new IOException("Directory reconstruction target already exists.");
        var parent = Path.GetDirectoryName(root)
            ?? throw new IOException("Directory reconstruction target requires a parent directory.");
        Directory.CreateDirectory(parent);
        for (var current = parent; current is not null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0 || new FileInfo(current).LinkTarget is not null)
                throw new IOException("Directory reconstruction parent contains a symbolic link or reparse point.");

        var files = new List<DirectoryRestoreFile>();
        foreach (var file in sourceFiles)
        {
            if (files.Count == maxFiles) throw new IOException("Directory reconstruction file count limit exceeded.");
            files.Add(file with { RelativePath = ArtifactRelativePath.Validate(file.RelativePath) });
        }
        files.Sort((left, right) => StringComparer.Ordinal.Compare(left.RelativePath, right.RelativePath));
        ValidateNoPathCollisions(files);

        Directory.CreateDirectory(root);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
        long total = 0;
        try
        {
            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (file.PlainLength < 0 || file.PlainLength > maxFileBytes)
                    throw new IOException("Directory artifact file exceeds configured size limit.");
                total = checked(total + file.PlainLength);
                if (total > maxTotalBytes) throw new IOException("Directory artifact exceeds configured total size limit.");
                var target = ArtifactFileSystemSafety.ResolveUnderRoot(root, file.RelativePath, requireExistingFile: false);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                target = ArtifactFileSystemSafety.ResolveUnderRoot(root, file.RelativePath, requireExistingFile: false);
                await using var source = await file.OpenReadAsync(cancellationToken);
                await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                long written = 0;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                while (true)
                {
                    var read = await source.ReadAsync(buffer, cancellationToken);
                    if (read == 0) break;
                    written = checked(written + read);
                    if (written > file.PlainLength || written > maxFileBytes)
                        throw new InvalidDataException("Directory artifact file exceeds declared size.");
                    hash.AppendData(buffer.AsSpan(0, read));
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
                if (written != file.PlainLength)
                    throw new InvalidDataException("Directory artifact file length differs from manifest.");
                var actualSha256 = Convert.ToHexStringLower(hash.GetHashAndReset());
                if (!string.Equals(actualSha256, file.PlainSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Directory artifact file checksum differs from manifest.");
                await output.FlushAsync(cancellationToken);
            }
            return total;
        }
        catch
        {
            try { ArtifactFileSystemSafety.DeleteOwnedRunRoot(parent, root); } catch { }
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static void ValidateNoPathCollisions(IReadOnlyList<DirectoryRestoreFile> files)
    {
        var filePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directoryPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            if (!filePaths.Add(file.RelativePath) || directoryPaths.Contains(file.RelativePath))
                throw new InvalidDataException("Directory artifact contains colliding paths.");
            var segments = file.RelativePath.Split('/');
            for (var index = 1; index < segments.Length; index++)
            {
                var directory = string.Join('/', segments, 0, index);
                if (filePaths.Contains(directory))
                    throw new InvalidDataException("Directory artifact contains a file/directory path collision.");
                directoryPaths.Add(directory);
            }
        }
    }

    internal static PostgresToolException? FindPostgresToolFailure(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
            if (current is PostgresToolException toolFailure)
                return toolFailure;
        return null;
    }

    private async Task MonitorAsync(Guid id, CancellationTokenSource cancellation)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Clamp(_options.PollSeconds, 1, 30)));
        while (await timer.WaitForNextTickAsync(cancellation.Token))
        {
            await using var scope = scopes.CreateAsyncScope();
            var progressDb = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
            var row = await progressDb.RestoreRuns.SingleOrDefaultAsync(x => x.Id == id, cancellation.Token);
            if (row is null || row.Status is RestoreRunStatus.Cancelling or RestoreRunStatus.RecoveryRequired)
            { cancellation.Cancel(); return; }
            row.HeartbeatAt = DateTimeOffset.UtcNow;
            try { await progressDb.SaveChangesAsync(cancellation.Token); } catch (DbUpdateConcurrencyException) { }
        }
    }

    private async Task PhaseAsync(RestoreRun run, string name, int sequence, Func<Task> action, CancellationToken ct)
    {
        run.CurrentPhase = name; run.HeartbeatAt = DateTimeOffset.UtcNow;
        var step = run.Steps.FirstOrDefault(x => x.Sequence == sequence) ?? new RestoreRunStep
            { RestoreRunId = run.Id, Sequence = sequence, Name = name, Status = "Running", StartedAt = DateTimeOffset.UtcNow };
        if (step.Id == 0 && !run.Steps.Contains(step)) { run.Steps.Add(step); db.RestoreRunSteps.Add(step); }
        step.Status = "Running"; step.StartedAt ??= DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        try { await action(); step.Status = "Succeeded"; step.CompletedAt = DateTimeOffset.UtcNow; step.ProcessedBytes = run.ProcessedBytes; }
        catch (Exception exception) { step.Status = "Failed"; step.SafeError = Safe(exception); step.CompletedAt = DateTimeOffset.UtcNow; throw; }
        finally
        {
            try { await db.SaveChangesAsync(CancellationToken.None); }
            catch (DbUpdateConcurrencyException) when (ct.IsCancellationRequested) { }
        }
    }

    private async Task NotifyAsync(RestoreRun run, NotificationEvent eventType, CancellationToken ct)
    {
        var snapshot = JsonSerializer.Deserialize<BackupPolicySnapshot>(run.BackupRun!.PolicySnapshotJson, JsonOptions);
        if (snapshot is null) return;
        foreach (var reference in snapshot.Notifications)
        {
            var profile = await db.NotificationProfileVersions.AsNoTracking().SingleOrDefaultAsync(
                x => x.NotificationProfileId == reference.Id && x.Version == reference.Version, ct);
            if (profile is null) continue;
            var delivery = new NotificationDelivery { BackupRunId = run.BackupRunId, RestoreRunId = run.Id,
                NotificationProfileId = reference.Id, NotificationProfileVersion = reference.Version,
                Event = eventType, Status = DeliveryStatus.Sending, AttemptCount = 1, LastAttemptAt = DateTimeOffset.UtcNow };
            db.NotificationDeliveries.Add(delivery);
            try
            {
                await notifications.SendAsync(profile, new($"Citus restore {run.Status}",
                    $"Restore {run.Id}; backup {run.BackupRunId}; error {run.SafeError ?? "none"}.", eventType), ct);
                delivery.Status = DeliveryStatus.Succeeded; delivery.DeliveredAt = DateTimeOffset.UtcNow;
            }
            catch (Exception exception) { delivery.Status = DeliveryStatus.Failed; delivery.SafeError = Safe(exception); }
        }
        await db.SaveChangesAsync(ct);
    }

    private async Task FinishAsync(RestoreRun run)
    {
        run.CompletedAt = DateTimeOffset.UtcNow; run.CurrentPhase = run.Status.ToString();
        run.ProtectedTargetConnectionJson = null; run.TargetCredentialsExpireAt = null; run.Version++;
        try { await db.SaveChangesAsync(CancellationToken.None); } catch (DbUpdateConcurrencyException) { }
    }
    private async Task ForceTerminalAsync(Guid id, RestoreRunStatus status, string error)
    {
        await using var scope = scopes.CreateAsyncScope();
        var terminalDb = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        await terminalDb.RestoreRuns.Where(x => x.Id == id).ExecuteUpdateAsync(setters => setters
            .SetProperty(x => x.Status, status)
            .SetProperty(x => x.CurrentPhase, status.ToString())
            .SetProperty(x => x.SafeError, error)
            .SetProperty(x => x.CompletedAt, DateTimeOffset.UtcNow)
            .SetProperty(x => x.ProtectedTargetConnectionJson, (string?)null)
            .SetProperty(x => x.TargetCredentialsExpireAt, (DateTimeOffset?)null)
            .SetProperty(x => x.HeartbeatAt, DateTimeOffset.UtcNow));
    }
    private static string Safe(Exception exception) => exception.Message.Length <= 2000 ? exception.Message : exception.Message[..2000];
}

public sealed class RestoreRunWorker(
    IServiceScopeFactory scopes,
    IControlPlaneLeaseProvider leases,
    IApplicationUpdateGate updateGate,
    Microsoft.Extensions.Options.IOptions<BackupExecutionOptions> configured,
    ILogger<RestoreRunWorker> logger) : BackgroundService
{
    private readonly BackupExecutionOptions _options = configured.Value;
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (updateGate.IsClosed)
                {
                    await Task.Delay(TimeSpan.FromSeconds(_options.WorkerIdleSeconds), stoppingToken);
                    continue;
                }
                await using var queryScope = scopes.CreateAsyncScope();
                var db = queryScope.ServiceProvider.GetRequiredService<ControlDbContext>();
                var item = await db.RestoreRuns.AsNoTracking().Where(x => x.Status == RestoreRunStatus.Queued ||
                        x.Engine == BackupEngine.PhysicalPitr && x.Status == RestoreRunStatus.Running)
                    .OrderBy(x => x.CreatedAt).Select(x => new { x.Id, x.SourceClusterId, x.TargetClusterId, x.TargetIdentityHash }).FirstOrDefaultAsync(stoppingToken);
                if (item is null) { await Task.Delay(TimeSpan.FromSeconds(_options.WorkerIdleSeconds), stoppingToken); continue; }
                var targetLeaseId = item.TargetClusterId ?? IdentityLease(item.TargetIdentityHash) ?? item.SourceClusterId;
                var acquired = new List<IAsyncDisposable>();
                try
                {
                    foreach (var leaseId in new[] { item.SourceClusterId, targetLeaseId }.Distinct().Order())
                    {
                        var lease = await leases.TryAcquireClusterAsync(leaseId, stoppingToken);
                        if (lease is null) break;
                        acquired.Add(lease);
                    }
                    if (acquired.Count != new[] { item.SourceClusterId, targetLeaseId }.Distinct().Count())
                    { await Task.Delay(1000, stoppingToken); continue; }
                    await using var executionScope = scopes.CreateAsyncScope();
                    await executionScope.ServiceProvider.GetRequiredService<IRestoreRunExecutor>().ExecuteAsync(item.Id, stoppingToken);
                }
                finally
                {
                    for (var index = acquired.Count - 1; index >= 0; index--) await acquired[index].DisposeAsync();
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception exception) { logger.LogError(exception, "Restore worker iteration failed ({ErrorType}).", exception.GetType().Name); await Task.Delay(2000, stoppingToken); }
        }
    }
    private static Guid? IdentityLease(string? hash)
    {
        if (string.IsNullOrWhiteSpace(hash)) return null;
        var bytes = Convert.FromHexString(hash);
        return new Guid(bytes.AsSpan(0, 16));
    }
}
