using System.IO.Pipelines;
using System.Text.Json;
using CitusManager.Data;
using CitusManager.Domain;
using CitusManager.Security;
using CitusManager.Services.BackupArtifacts;
using CitusManager.Services.BackupStorage;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CitusManager.Services;

public sealed class BackupExecutionOptions
{
    public string SpoolPath { get; set; } = Path.Combine(AppContext.BaseDirectory, "backup-spool");
    public int PollSeconds { get; set; } = 5;
    public int WorkerIdleSeconds { get; set; } = 5;
    public int RestoreParallelJobs { get; set; } = 2;
}

public sealed class LogicalBackupOptions
{
    public LogicalArtifactMode DefaultArtifactMode { get; set; } = LogicalArtifactMode.CustomStream;
    public int MaxDumpJobs { get; set; } = 16;
    public int MaxRestoreJobs { get; set; } = 32;
    public double DirectorySpoolSafetyFactor { get; set; } = 1.25;
    public int MaxArtifactsPerRun { get; set; } = 100_000;
    public long MaxArtifactBytes { get; set; } = 1L << 40;
    public int UploadConcurrency { get; set; } = 4;
}

internal readonly record struct LegacyArtifactCopyProgress(long UploadedBytes, int UploadedObjects);

internal static class LegacyArtifactCopyProgressCalculator
{
    public static LegacyArtifactCopyProgress Calculate(
        IReadOnlyList<BackupArtifactObjectManifest> archiveObjects,
        IEnumerable<string> verifiedPaths)
    {
        var verified = verifiedPaths.ToHashSet(StringComparer.Ordinal);
        var objects = archiveObjects.Where(x => verified.Contains(x.Key)).ToArray();
        return new(objects.Sum(x => x.StoredLength), objects.Length);
    }
}

public sealed class LogicalBackupEngine(
    ControlDbContext db,
    IPostgresToolRunner postgres,
    ICitusBackupMetadataCollector metadata,
    IBackupArtifactWriter artifactWriter,
    IBackupArtifactReader artifactReader,
    IArtifactCommitter artifactCommitter,
    IBackupStorageProviderFactory storageFactory,
    IBackupSecretProtector secrets,
    INotificationSender notifications,
    Microsoft.Extensions.Options.IOptions<BackupExecutionOptions> configured,
    Microsoft.Extensions.Options.IOptions<LogicalBackupOptions> logicalConfigured,
    IBackupPhaseRunner phases,
    IBackupCancellationWatcher cancellationWatcher,
    IBackupTerminalStateService terminalStates,
    ICitusConnectionFactory connections,
    IApplicationMaintenanceProvider maintenance,
    ILogger<LogicalBackupEngine> logger) : IBackupEngine
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly BackupExecutionOptions _options = configured.Value;
    private readonly LogicalBackupOptions _logical = logicalConfigured.Value;

    public BackupEngine Kind => BackupEngine.LogicalPortable;

    public async Task ExecuteAsync(BackupExecutionContext context, CancellationToken cancellationToken)
    {
        var runId = context.RunId;
        var run = await db.BackupRuns.Include(x => x.Cluster).Include(x => x.Steps).Include(x => x.DestinationCopies)
            .Include(x => x.Artifacts)
            .SingleAsync(x => x.Id == runId, cancellationToken);
        if (run.Engine != Kind || run.Engine != context.Engine)
            throw new UnsupportedBackupEngineException(run.Engine);
        if (run.Status is not (BackupRunStatus.Queued or BackupRunStatus.RetryScheduled)) return;
        if (run.Status == BackupRunStatus.RetryScheduled)
            foreach (var copy in run.DestinationCopies)
            {
                copy.Status = BackupCopyStatus.Pending; copy.ManifestCommitted = false; copy.UploadedBytes = 0;
                copy.UploadedObjects = 0; copy.SafeError = null; copy.CompletedAt = null;
            }
        run.Status = BackupRunStatus.Running;
        run.StartedAt ??= DateTimeOffset.UtcNow;
        run.RetryAt = null;
        run.SafeError = null;
        run.Version++;
        await db.SaveChangesAsync(cancellationToken);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        long dumpedBytes = run.ProcessedBytes;
        var monitor = cancellationWatcher.WatchAsync(run.Id, () => Interlocked.Read(ref dumpedBytes), linked);
        var spool = new LocalBackupStorageProvider(new(_options.SpoolPath));
        BackupArtifactWriteResult? artifactResult = null;
        BackupArtifactWriteResult? globalsResult = null;
        var spoolPrefix = run.DestinationCopies.First().ObjectPrefix ?? $"clusters/{run.ClusterId:N}/backups/{run.Id:N}";
        var policySnapshot = Snapshot(run);
        var directoryRunRoot = Path.Combine(Path.GetFullPath(_options.SpoolPath), "logical-directory-runs", run.Id.ToString("N"));
        LogicalDirectoryArtifactProducer? directoryProducer = null;
        LogicalDirectoryArtifactManifest? directoryManifest = null;
        ApplicationMaintenanceRunState? maintenanceState = ReadMaintenanceState(run.EnginePlanJson);
        try
        {
            var cluster = run.Cluster ?? throw new InvalidOperationException("Backup cluster is unavailable.");
            CitusBackupTopology before = null!;
            CitusBackupTopology after = null!;
            PostgresToolchainInfo toolchain = null!;
            await phases.RunAsync(run, "OptionalQuiesceWrites", 1, async () =>
            {
                run.ConsistencyClass = BackupConsistencyClass.BestEffortLogical;
                if (policySnapshot.LogicalConsistencyMode != LogicalConsistencyMode.QuiescedWrites) return;
                if (!maintenance.IsConfigured || string.IsNullOrWhiteSpace(policySnapshot.MaintenanceProviderId))
                    throw new InvalidOperationException("Quiesced logical backup requires a configured maintenance provider.");
                var request = new ApplicationMaintenanceRequest(run.Id, run.ClusterId, policySnapshot.MaintenanceProviderId);
                // Persist an enter intent first. If the process dies after the remote side quiesces but before
                // returning evidence, startup can issue an idempotent exit keyed by RunId without a lease.
                maintenanceState = new(policySnapshot.MaintenanceProviderId, string.Empty, string.Empty, DateTimeOffset.UtcNow);
                run.EnginePlanJson = JsonSerializer.Serialize(maintenanceState, JsonOptions);
                await db.SaveChangesAsync(linked.Token);
                var lease = await maintenance.EnterAsync(request, linked.Token);
                maintenanceState = new(lease.ProviderId, lease.LeaseId, lease.EvidenceId, lease.EnteredAt);
                run.EnginePlanJson = JsonSerializer.Serialize(maintenanceState, JsonOptions);
                run.ConsistencyClass = BackupConsistencyClass.QuiescedLogical;
                db.AuditEvents.Add(ClusterService.Audit(run.RequestedBy, "backup.maintenance.enter", "backup-run", run.Id,
                    new { lease.ProviderId, lease.EvidenceId, lease.EnteredAt }));
                await db.SaveChangesAsync(linked.Token);
            }, linked.Token);

            await phases.RunAsync(run, "Preflight", 2, async () =>
            {
                before = await metadata.CollectAsync(cluster, linked.Token);
                toolchain = await postgres.ResolveToolchainAsync(Major(before.PostgreSqlVersion), linked.Token);
                if (policySnapshot.IncludeGlobals)
                    toolchain = await postgres.ResolveGlobalsToolchainAsync(toolchain.Major, linked.Token);
                before = before with
                {
                    PgDumpMajor = toolchain.Major,
                    PgDumpVersion = toolchain.PgDumpVersion,
                    PgRestoreVersion = toolchain.PgRestoreVersion
                };
                Directory.CreateDirectory(_options.SpoolPath);
                var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(_options.SpoolPath))!);
                if (policySnapshot.LogicalArtifactMode == LogicalArtifactMode.ParallelDirectory)
                {
                    ValidateDirectoryPolicy(policySnapshot, _logical);
                    ValidateSpoolCapacity(before.DatabaseSizeBytes, drive.AvailableFreeSpace,
                        _logical.DirectorySpoolSafetyFactor);
                    await ValidateConnectionCapacityAsync(cluster, policySnapshot.LogicalDumpJobs, linked.Token);
                }
                else if (drive.AvailableFreeSpace < 512L * 1024 * 1024)
                    throw new IOException("Backup spool has less than 512 MiB free.");
                var usable = 0;
                foreach (var copy in run.DestinationCopies)
                {
                    try { await CreateProvider(copy).TestConnectionAsync(linked.Token); usable++; }
                    catch (Exception exception) { copy.Status = BackupCopyStatus.Failed; copy.SafeError = Safe(exception); }
                }
                if (usable == 0) throw new InvalidOperationException("No storage destination passed write/read/delete preflight.");
            }, linked.Token);

            await phases.RunAsync(run, "CaptureTopologyBefore", 3, () =>
            {
                run.CitusMetadataJson = JsonSerializer.Serialize(before, JsonOptions);
                run.CapabilitySnapshotJson = JsonSerializer.Serialize(before.CapabilitySnapshot, JsonOptions);
                run.EstimatedSourceBytes = before.DatabaseSizeBytes;
                return Task.CompletedTask;
            }, linked.Token);

            if (policySnapshot.IncludeGlobals)
            await phases.RunAsync(run, "DumpGlobals", 4, async () =>
            {
                var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 8L * 1024 * 1024, resumeWriterThreshold: 4L * 1024 * 1024));
                var globalsPrefix = $"{spoolPrefix}/globals";
                var writerTask = artifactWriter.WriteAsync(pipe.Reader.AsStream(), new BackupArtifactWriteRequest(
                    globalsPrefix, CreateGlobalsArtifactOptions(policySnapshot.ObjectSizeBytes, _options.SpoolPath)),
                    spool, linked.Token);
                try
                {
                    // Never retain/log pg_dumpall diagnostics: they may refer to protected role DDL.
                    await postgres.DumpGlobalsAsync(cluster, toolchain.Major, policySnapshot.IncludeRolePasswords,
                        pipe.Writer.AsStream(), null, linked.Token);
                    await pipe.Writer.CompleteAsync();
                    globalsResult = await writerTask;
                }
                catch (Exception exception)
                {
                    await pipe.Writer.CompleteAsync(exception);
                    try { await writerTask; } catch when (!linked.IsCancellationRequested) { }
                    throw;
                }
                finally { await pipe.Reader.CompleteAsync(); }

                foreach (var old in run.Artifacts.Where(x => x.Kind == BackupArtifactKind.GlobalsSql).ToArray())
                { run.Artifacts.Remove(old); db.BackupArtifacts.Remove(old); }
                run.Artifacts.Add(new BackupArtifact
                {
                    BackupRunId = run.Id,
                    Kind = BackupArtifactKind.GlobalsSql,
                    RelativePath = globalsResult.ManifestKey,
                    PlainLength = globalsResult.Manifest.ArchivePlaintextLength,
                    StoredLength = globalsResult.Manifest.Objects.Sum(x => x.StoredLength),
                    Sha256 = globalsResult.Manifest.ArchiveSha256,
                    ContentType = "application/sql",
                    RequiredForRestore = true,
                    EncryptionMetadataJson = JsonSerializer.Serialize(new
                    {
                        Algorithm = "AES-256-GCM-framed",
                        globalsResult.Manifest.FrameSizeBytes,
                        MetadataReference = globalsResult.ManifestKey,
                        PasswordHashesIncluded = policySnapshot.IncludeRolePasswords
                    }, JsonOptions)
                });
            }, linked.Token);

            await phases.RunAsync(run, "DumpDatabase", 5, async () =>
            {
                if (policySnapshot.LogicalArtifactMode == LogicalArtifactMode.ParallelDirectory)
                {
                    if (Directory.Exists(directoryRunRoot))
                        ArtifactFileSystemSafety.DeleteOwnedRunRoot(_options.SpoolPath, directoryRunRoot);
                    var directoryRunsRoot = Path.GetDirectoryName(directoryRunRoot)!;
                    Directory.CreateDirectory(directoryRunsRoot);
                    if (!OperatingSystem.IsWindows())
                        File.SetUnixFileMode(directoryRunsRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    var result = await postgres.DumpDirectoryAsync(cluster, toolchain.Major, directoryRunRoot,
                        policySnapshot.LogicalDumpJobs, bytes =>
                        {
                            Interlocked.Exchange(ref dumpedBytes, bytes);
                            return ValueTask.CompletedTask;
                        }, linked.Token);
                    if (!OperatingSystem.IsWindows())
                        File.SetUnixFileMode(directoryRunRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    run.DiagnosticTail = result.Diagnostic;
                    directoryProducer = new(directoryRunRoot, spoolPrefix, policySnapshot.LogicalDumpJobs,
                        policySnapshot.LogicalRestoreJobs, new()
                        {
                            MaxFiles = _logical.MaxArtifactsPerRun,
                            MaxFileBytes = _logical.MaxArtifactBytes,
                            MaxTotalBytes = _logical.MaxArtifactBytes
                        });
                    directoryManifest = await ReadDirectoryManifestAsync(directoryProducer, linked.Token);
                    run.ProcessedBytes = directoryManifest.TotalBytes;
                    run.ArchiveBytes = directoryManifest.TotalBytes;
                    run.ArchiveSha256 = DirectoryManifestChecksum(directoryManifest);
                    run.ObjectCount = directoryManifest.Files.Count;
                    run.ManifestJson = JsonSerializer.Serialize(directoryManifest, JsonOptions);
                    run.ManifestHmac = null;
                    return;
                }
                var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 16L * 1024 * 1024, resumeWriterThreshold: 8L * 1024 * 1024));
                var json = JsonSerializer.SerializeToElement(before, JsonOptions);
                var artifactPrefix = run.DestinationCopies.First().ObjectPrefix
                    ?? $"clusters/{run.ClusterId:N}/backups/{run.Id:N}";
                var writerTask = artifactWriter.WriteAsync(pipe.Reader.AsStream(), new BackupArtifactWriteRequest(
                    artifactPrefix, new BackupArtifactWriteOptions
                    {
                        ObjectSizeBytes = policySnapshot.ObjectSizeBytes,
                        Encrypt = policySnapshot.EncryptionEnabled,
                        StagingDirectory = _options.SpoolPath
                    }, json, run.ApplicationConsistent), spool, linked.Token);
                try
                {
                    var result = await postgres.DumpAsync(cluster, toolchain.Major, pipe.Writer.AsStream(), bytes =>
                    {
                        Interlocked.Exchange(ref dumpedBytes, bytes);
                        return ValueTask.CompletedTask;
                    }, linked.Token);
                    run.DiagnosticTail = result.Diagnostic;
                    await pipe.Writer.CompleteAsync();
                    artifactResult = await writerTask;
                }
                catch (Exception exception)
                {
                    await pipe.Writer.CompleteAsync(exception);
                    try { await writerTask; }
                    catch (Exception writerException) when (!ReferenceEquals(writerException, exception))
                    {
                        throw new IOException($"Backup artifact writer failed: {Safe(writerException)}", writerException);
                    }
                    throw;
                }
                finally { await pipe.Reader.CompleteAsync(); }
                run.ProcessedBytes = artifactResult.Manifest.ArchivePlaintextLength;
                run.ArchiveBytes = artifactResult.Manifest.Objects.Sum(x => x.StoredLength);
                run.ArchiveSha256 = artifactResult.Manifest.ArchiveSha256;
                run.ObjectCount = artifactResult.Manifest.Objects.Count;
                run.ManifestJson = JsonSerializer.Serialize(artifactResult.Manifest, JsonOptions);
                run.ManifestHmac = artifactResult.Manifest.HmacSha256;
            }, linked.Token);

            await phases.RunAsync(run, "CaptureTopologyAfter", 6, async () =>
            {
                after = await metadata.CollectAsync(cluster, linked.Token);
                if (!string.Equals(before.Fingerprint, after.Fingerprint, StringComparison.Ordinal))
                    throw new InvalidOperationException("Citus DDL/topology changed while pg_dump was running.");
            }, linked.Token);

            await phases.RunAsync(run, "CommitManifest", 7, async () =>
            {
                var copies = run.DestinationCopies.Where(x => x.Status != BackupCopyStatus.Failed).ToArray();
                ArtifactCommitResult commit;
                if (globalsResult is not null)
                {
                    IBackupArtifactProducer primary = policySnapshot.LogicalArtifactMode == LogicalArtifactMode.ParallelDirectory
                        ? directoryProducer!
                        : new LegacyV1ArtifactSetProducer(artifactResult!, spool);
                    var combined = new CompositeBackupArtifactProducer(primary,
                        new LegacyV1ArtifactSetProducer(globalsResult, spool, BackupArtifactKind.GlobalsSql));
                    commit = await CommitCombinedArtifactsAsync(copies, combined, linked.Token);
                }
                else commit = policySnapshot.LogicalArtifactMode == LogicalArtifactMode.ParallelDirectory
                    ? await CommitDirectoryArtifactsAsync(copies, directoryProducer!, linked.Token)
                    : await CommitArtifactsAsync(copies, artifactResult!, spool, linked.Token);
                if (!commit.RequiredDestinationsSatisfied)
                    throw new IOException("No destination has a complete committed manifest.");
            }, linked.Token);

            await phases.RunAsync(run, "ValidateArchive", 8, async () =>
            {
                var target = run.DestinationCopies.First(x => x.Status == BackupCopyStatus.Succeeded && x.ManifestCommitted);
                var provider = CreateProvider(target);
                if (policySnapshot.LogicalArtifactMode == LogicalArtifactMode.CustomStream)
                {
                    var listed = await ListArtifactAsync(toolchain.Major, artifactResult!.ManifestKey, provider, linked.Token);
                    run.DiagnosticTail = listed.Diagnostic;
                }
                else if (!await provider.ExistsAsync($"{target.ObjectPrefix}/{LogicalDirectoryArtifactProducer.ManifestFileName}", linked.Token))
                    throw new InvalidDataException("Committed directory manifest is unavailable.");
                if (globalsResult is not null)
                {
                    var globals = await artifactReader.ReadManifestAsync($"{target.ObjectPrefix}/globals/manifest.v1.json", provider, linked.Token);
                    if (!globals.Encrypted || !string.Equals(globals.ArchiveSha256, globalsResult.Manifest.ArchiveSha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Committed globals artifact is missing, unencrypted, or differs from run metadata.");
                }
                if (!run.DestinationCopies.Any(x => x.Status == BackupCopyStatus.Succeeded && x.ManifestCommitted))
                    throw new InvalidDataException("No required destination has a committed manifest.");
                run.Restorability = BackupRestorability.ArtifactValidated;
            }, linked.Token);

            if (maintenanceState is { ReleasedAt: null })
                await phases.RunAsync(run, "ReleaseMaintenance", 9, async () =>
                {
                    maintenanceState = await ReleaseMaintenanceAsync(run, maintenanceState, CancellationToken.None);
                }, CancellationToken.None);

            run.Status = run.DestinationCopies.All(x => x.Status == BackupCopyStatus.Succeeded)
                ? BackupRunStatus.Succeeded : BackupRunStatus.PartialSucceeded;
            run.CurrentPhase = "Retention";
            await db.SaveChangesAsync(linked.Token);
            await ApplyRetentionAsync(run, linked.Token);
            run.CurrentPhase = "Notifications";
            await SendNotificationsAsync(run, linked.Token);
            run.CompletedAt = DateTimeOffset.UtcNow;
            run.CurrentPhase = run.Status.ToString();
            run.HeartbeatAt = DateTimeOffset.UtcNow;
            run.Version++;
            await db.SaveChangesAsync(linked.Token);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            if (run.Restorability != BackupRestorability.ArtifactValidated && (artifactResult is not null || directoryManifest is not null))
                run.Restorability = BackupRestorability.Incomplete;
            var transition = BackupExecutionTransitions.ForCancellation(
                cancellationToken.IsCancellationRequested, run.Attempt, Snapshot(run).RetryCount);
            if (transition.Status == BackupRunStatus.RetryScheduled)
            {
                run.Status = transition.Status; run.RetryAt = DateTimeOffset.UtcNow;
                run.CurrentPhase = "RetryScheduled"; run.Attempt++;
                run.SafeError = transition.SafeError;
                await terminalStates.FinishFailedAsync(run, CancellationToken.None);
                return;
            }
            run.Status = transition.Status;
            run.SafeError = transition.SafeError;
            await terminalStates.FinishFailedAsync(run, CancellationToken.None);
            await terminalStates.ForceTerminalAsync(run.Id, run.Status, run.SafeError);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Backup run {RunId} failed ({ErrorType}).", run.Id, exception.GetType().Name);
            run.SafeError = Safe(exception);
            if (run.Restorability != BackupRestorability.ArtifactValidated && (artifactResult is not null || directoryManifest is not null))
                run.Restorability = BackupRestorability.Incomplete;
            if (exception is PostgresToolException toolFailure)
            { run.ProcessExitCode = toolFailure.ExitCode; run.DiagnosticTail = toolFailure.Diagnostic; }
            var snapshot = Snapshot(run);
            if (run.Attempt <= snapshot.RetryCount)
            {
                run.Status = BackupRunStatus.RetryScheduled;
                run.RetryAt = DateTimeOffset.UtcNow.AddMinutes(Math.Min(60, 1 << Math.Min(run.Attempt - 1, 10)));
                run.Attempt++;
                run.CurrentPhase = "RetryScheduled";
            }
            else run.Status = BackupRunStatus.Failed;
            await terminalStates.FinishFailedAsync(run, CancellationToken.None);
            try { await SendNotificationsAsync(run, CancellationToken.None); } catch { }
        }
        finally
        {
            linked.Cancel();
            try { await monitor; } catch (OperationCanceledException) { }
            if (maintenanceState is { ReleasedAt: null })
            {
                try { maintenanceState = await ReleaseMaintenanceAsync(run, maintenanceState, CancellationToken.None); }
                catch (Exception releaseException)
                {
                    logger.LogCritical(releaseException, "Backup run {RunId} may still have application writes quiesced.", run.Id);
                    run.Status = BackupRunStatus.Failed;
                    run.CurrentPhase = "ReleaseMaintenanceFailed";
                    run.SafeError = "Application maintenance release failed; operator action is required.";
                    run.CompletedAt = DateTimeOffset.UtcNow;
                    db.AuditEvents.Add(ClusterService.Audit(run.RequestedBy, "backup.maintenance.release-failed", "backup-run", run.Id,
                        new { Provider = maintenanceState.ProviderId, Evidence = maintenanceState.EvidenceId, Error = Safe(releaseException) }));
                    try { await ApplicationMaintenanceAlerts.SetReleaseFailureAsync(db, run, true, CancellationToken.None); } catch { }
                    try { await db.SaveChangesAsync(CancellationToken.None); } catch { }
                }
            }
            if (artifactResult is not null) await CleanupSpoolAsync(spool, artifactResult);
            if (globalsResult is not null) await CleanupSpoolAsync(spool, globalsResult);
            DeleteSpoolPrefix(_options.SpoolPath, spoolPrefix);
            try { ArtifactFileSystemSafety.DeleteOwnedRunRoot(_options.SpoolPath, directoryRunRoot); } catch { }
        }
    }

    private async Task<ApplicationMaintenanceRunState> ReleaseMaintenanceAsync(
        BackupRun run, ApplicationMaintenanceRunState state, CancellationToken cancellationToken)
    {
        var attempted = state with { ReleaseAttemptCount = state.ReleaseAttemptCount + 1, SafeReleaseError = null };
        run.EnginePlanJson = JsonSerializer.Serialize(attempted, JsonOptions);
        await db.SaveChangesAsync(CancellationToken.None);
        try
        {
            var request = new ApplicationMaintenanceRequest(run.Id, run.ClusterId, state.ProviderId);
            await maintenance.ExitAsync(request,
                new(state.ProviderId, state.LeaseId, state.EvidenceId, state.EnteredAt), cancellationToken);
            var released = attempted with { ReleasedAt = DateTimeOffset.UtcNow };
            run.EnginePlanJson = JsonSerializer.Serialize(released, JsonOptions);
            db.AuditEvents.Add(ClusterService.Audit(run.RequestedBy, "backup.maintenance.exit", "backup-run", run.Id,
                new { released.ProviderId, released.EvidenceId, released.ReleasedAt, released.ReleaseAttemptCount }));
            try { await ApplicationMaintenanceAlerts.SetReleaseFailureAsync(db, run, false, CancellationToken.None); } catch { }
            await db.SaveChangesAsync(CancellationToken.None);
            return released;
        }
        catch (Exception exception)
        {
            var failed = attempted with { SafeReleaseError = Safe(exception) };
            run.EnginePlanJson = JsonSerializer.Serialize(failed, JsonOptions);
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    internal static ApplicationMaintenanceRunState? ReadMaintenanceState(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<ApplicationMaintenanceRunState>(json, JsonOptions); }
        catch (JsonException) { return null; }
    }

    private static void ValidateDirectoryPolicy(BackupPolicySnapshot snapshot, LogicalBackupOptions options)
    {
        if (snapshot.LogicalDumpJobs < 1 || snapshot.LogicalDumpJobs > options.MaxDumpJobs)
            throw new InvalidOperationException($"Directory dump jobs must be between 1 and {options.MaxDumpJobs}.");
        if (snapshot.LogicalRestoreJobs < 1 || snapshot.LogicalRestoreJobs > options.MaxRestoreJobs)
            throw new InvalidOperationException($"Directory restore jobs must be between 1 and {options.MaxRestoreJobs}.");
        if (options.DirectorySpoolSafetyFactor < 1 || !double.IsFinite(options.DirectorySpoolSafetyFactor))
            throw new InvalidOperationException("Directory spool safety factor must be finite and at least 1.");
        if (options.MaxArtifactsPerRun < 1 || options.MaxArtifactBytes < 1 || options.UploadConcurrency < 1)
            throw new InvalidOperationException("Logical directory limits are invalid.");
        if (snapshot.EncryptionEnabled)
            throw new InvalidOperationException("Parallel directory artifacts are not encrypted by this release. Disable policy encryption explicitly or use custom stream mode.");
    }

    internal static BackupArtifactWriteOptions CreateGlobalsArtifactOptions(long policyObjectSizeBytes, string stagingDirectory) =>
        new()
        {
            ObjectSizeBytes = Math.Min(policyObjectSizeBytes, 16L * 1024 * 1024),
            Encrypt = true,
            StagingDirectory = stagingDirectory
        };

    private async Task ValidateConnectionCapacityAsync(ClusterProfile cluster, int jobs, CancellationToken ct)
    {
        await using var connection = connections.Create(cluster);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand("""
            SELECT current_setting('max_connections')::int,
                   current_setting('superuser_reserved_connections')::int,
                   (SELECT count(*)::int FROM pg_stat_activity)
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("PostgreSQL connection capacity evidence is unavailable.");
        ValidateConnectionCapacity(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), jobs);
    }

    internal static void ValidateConnectionCapacity(int maxConnections, int reservedConnections, int usedConnections, int jobs)
    {
        var available = maxConnections - reservedConnections - usedConnections;
        var required = checked(jobs + 1);
        if (available < required)
            throw new InvalidOperationException($"Parallel directory dump needs {required} PostgreSQL connections; only {Math.Max(0, available)} are available.");
    }

    internal static void ValidateSpoolCapacity(long estimatedBytes, long availableBytes, double safetyFactor)
    {
        if (estimatedBytes < 0 || availableBytes < 0 || safetyFactor < 1 || !double.IsFinite(safetyFactor))
            throw new ArgumentOutOfRangeException(nameof(estimatedBytes), "Directory spool capacity evidence is invalid.");
        var required = estimatedBytes == 0 ? 0 : checked((long)Math.Ceiling(estimatedBytes * safetyFactor));
        if (availableBytes < required)
            throw new IOException($"Backup spool requires {required} bytes for directory dump safety margin; {availableBytes} available.");
    }

    private static async Task<LogicalDirectoryArtifactManifest> ReadDirectoryManifestAsync(
        LogicalDirectoryArtifactProducer producer, CancellationToken ct)
    {
        await foreach (var artifact in producer.ProduceAsync(ct).WithCancellation(ct))
        {
            if (!artifact.CommitLast) continue;
            await using var stream = await artifact.OpenStoredReadAsync(ct);
            return await JsonSerializer.DeserializeAsync<LogicalDirectoryArtifactManifest>(stream, JsonOptions, ct)
                   ?? throw new InvalidDataException("Directory artifact manifest is invalid.");
        }
        throw new InvalidDataException("Directory artifact manifest is missing.");
    }

    private static string DirectoryManifestChecksum(LogicalDirectoryArtifactManifest manifest) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions)));

    private async Task<ArtifactCommitResult> CommitDirectoryArtifactsAsync(
        IReadOnlyList<BackupDestinationCopy> copies,
        LogicalDirectoryArtifactProducer producer,
        CancellationToken ct)
    {
        var artifactSizes = new Dictionary<string, long>(StringComparer.Ordinal);
        await foreach (var artifact in producer.ProduceAsync(ct).WithCancellation(ct))
            artifactSizes.Add(artifact.RelativePath, artifact.StoredLength);
        foreach (var copy in copies)
        {
            copy.Status = BackupCopyStatus.Uploading;
            copy.StartedAt ??= DateTimeOffset.UtcNow;
            copy.AttemptCount++;
        }
        await db.SaveChangesAsync(ct);
        using var progressLock = new SemaphoreSlim(1, 1);
        var destinations = copies.Select(copy => new ArtifactCommitDestination(
            copy.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), CreateProvider(copy),
            ArtifactDestinationRequirement.RequiredCandidate, copy.ProviderResumeStateJson)).ToArray();
        var result = await artifactCommitter.CommitAsync(new(producer, destinations, new ArtifactCommitOptions
        {
            MaxConcurrency = _logical.UploadConcurrency,
            MaxArtifacts = checked(_logical.MaxArtifactsPerRun + 1),
            MaxArtifactPlainBytes = _logical.MaxArtifactBytes,
            MaxArtifactStoredBytes = _logical.MaxArtifactBytes,
            MaxTotalPlainBytes = _logical.MaxArtifactBytes,
            MaxTotalStoredBytes = _logical.MaxArtifactBytes,
            MinimumRequiredDestinationCopies = 1
        }, async (progress, token) =>
        {
            await progressLock.WaitAsync(token);
            try
            {
                var copy = copies.Single(x => x.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) == progress.DestinationId);
                copy.UploadedBytes = progress.UploadedBytes;
                copy.UploadedObjects = progress.UploadedArtifacts;
                copy.ProviderResumeStateJson = progress.ResumeStateJson;
                copy.SafeError = null;
                await db.SaveChangesAsync(token);
            }
            finally { progressLock.Release(); }
        }), ct);
        foreach (var destination in result.Destinations)
        {
            var copy = copies.Single(x => x.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) == destination.DestinationId);
            copy.ProviderResumeStateJson = destination.ResumeStateJson;
            copy.UploadedBytes = destination.Artifacts.Where(x => x.Succeeded).Sum(x => artifactSizes[x.RelativePath]);
            copy.UploadedObjects = destination.Artifacts.Count(x => x.Succeeded && !x.RelativePath.EndsWith(LogicalDirectoryArtifactProducer.ManifestFileName, StringComparison.Ordinal));
            copy.ManifestCommitted = destination.RequiredArtifactsCommitted;
            copy.Status = destination.RequiredArtifactsCommitted ? BackupCopyStatus.Succeeded : BackupCopyStatus.Failed;
            copy.SafeError = destination.RequiredArtifactsCommitted ? null : destination.SafeError;
            copy.CompletedAt = DateTimeOffset.UtcNow;
        }
        await db.SaveChangesAsync(ct);
        return result;
    }

    private async Task<ArtifactCommitResult> CommitArtifactsAsync(
        IReadOnlyList<BackupDestinationCopy> copies,
        BackupArtifactWriteResult artifact,
        IBackupStorageProvider spool, CancellationToken ct)
    {
        foreach (var copy in copies)
        {
            copy.Status = BackupCopyStatus.Uploading;
            copy.StartedAt ??= DateTimeOffset.UtcNow;
            copy.AttemptCount++;
        }

        await db.SaveChangesAsync(ct);
        using var progressLock = new SemaphoreSlim(1, 1);
        var legacyObjects = artifact.Manifest.Objects.ToDictionary(x => x.Key, StringComparer.Ordinal);
        var verifiedObjects = copies.ToDictionary(
            x => x.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => new HashSet<string>(StringComparer.Ordinal),
            StringComparer.Ordinal);
        var destinations = copies.Select(copy => new ArtifactCommitDestination(
            copy.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            CreateProvider(copy),
            ArtifactDestinationRequirement.RequiredCandidate,
            copy.ProviderResumeStateJson)).ToArray();
        var result = await artifactCommitter.CommitAsync(new(
            new LegacyV1ArtifactSetProducer(artifact, spool),
            destinations,
            new ArtifactCommitOptions
            {
                MaxConcurrency = Math.Clamp(copies.Count, 1, 4),
                MinimumRequiredDestinationCopies = 1
            },
            async (progress, token) =>
            {
                await progressLock.WaitAsync(token);
                try
                {
                    var copy = copies.Single(x => x.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) == progress.DestinationId);
                    if (legacyObjects.ContainsKey(progress.RelativePath))
                        verifiedObjects[progress.DestinationId].Add(progress.RelativePath);
                    var verified = verifiedObjects[progress.DestinationId];
                    var legacyProgress = LegacyArtifactCopyProgressCalculator.Calculate(artifact.Manifest.Objects, verified);
                    copy.UploadedBytes = legacyProgress.UploadedBytes;
                    copy.UploadedObjects = legacyProgress.UploadedObjects;
                    copy.ProviderResumeStateJson = progress.ResumeStateJson;
                    copy.SafeError = null;
                    await db.SaveChangesAsync(token);
                }
                finally { progressLock.Release(); }
            }), ct);

        foreach (var destination in result.Destinations)
        {
            var copy = copies.Single(x => x.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) == destination.DestinationId);
            copy.ProviderResumeStateJson = destination.ResumeStateJson;
            var committedObjects = destination.Artifacts
                .Where(x => x.Succeeded && legacyObjects.ContainsKey(x.RelativePath))
                .Select(x => x.RelativePath)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var legacyProgress = LegacyArtifactCopyProgressCalculator.Calculate(artifact.Manifest.Objects, committedObjects);
            copy.UploadedBytes = legacyProgress.UploadedBytes;
            copy.UploadedObjects = legacyProgress.UploadedObjects;
            copy.ManifestCommitted = destination.RequiredArtifactsCommitted;
            copy.Status = destination.RequiredArtifactsCommitted ? BackupCopyStatus.Succeeded : BackupCopyStatus.Failed;
            copy.SafeError = destination.RequiredArtifactsCommitted ? null : destination.SafeError;
            copy.CompletedAt = DateTimeOffset.UtcNow;
        }
        await db.SaveChangesAsync(ct);
        return result;
    }

    private async Task<ArtifactCommitResult> CommitCombinedArtifactsAsync(
        IReadOnlyList<BackupDestinationCopy> copies, IBackupArtifactProducer producer, CancellationToken ct)
    {
        var descriptors = new List<ProducedArtifact>();
        await foreach (var artifact in producer.ProduceAsync(ct).WithCancellation(ct)) descriptors.Add(artifact);
        foreach (var copy in copies)
        {
            copy.Status = BackupCopyStatus.Uploading;
            copy.StartedAt ??= DateTimeOffset.UtcNow;
            copy.AttemptCount++;
        }
        await db.SaveChangesAsync(ct);
        var destinations = copies.Select(copy => new ArtifactCommitDestination(
            copy.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), CreateProvider(copy),
            ArtifactDestinationRequirement.RequiredCandidate, copy.ProviderResumeStateJson)).ToArray();
        var progressLock = new SemaphoreSlim(1, 1);
        var result = await artifactCommitter.CommitAsync(new(
            new DescriptorBackupArtifactProducer(descriptors), destinations,
            new ArtifactCommitOptions
            {
                MaxConcurrency = Math.Clamp(_logical.UploadConcurrency, 1, 16),
                MaxArtifacts = _logical.MaxArtifactsPerRun,
                MaxArtifactPlainBytes = _logical.MaxArtifactBytes,
                MaxArtifactStoredBytes = _logical.MaxArtifactBytes,
                MaxTotalPlainBytes = _logical.MaxArtifactBytes,
                MaxTotalStoredBytes = _logical.MaxArtifactBytes,
                MinimumRequiredDestinationCopies = 1
            },
            async (progress, token) =>
            {
                await progressLock.WaitAsync(token);
                try
                {
                    var copy = copies.Single(x => x.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) == progress.DestinationId);
                    copy.ProviderResumeStateJson = progress.ResumeStateJson;
                    copy.UploadedBytes = progress.UploadedBytes;
                    copy.UploadedObjects = progress.UploadedArtifacts;
                    copy.SafeError = null;
                    await db.SaveChangesAsync(token);
                }
                finally { progressLock.Release(); }
            }), ct);
        var sizes = descriptors.ToDictionary(x => x.RelativePath, x => x.StoredLength, StringComparer.Ordinal);
        foreach (var destination in result.Destinations)
        {
            var copy = copies.Single(x => x.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) == destination.DestinationId);
            copy.ProviderResumeStateJson = destination.ResumeStateJson;
            copy.UploadedBytes = destination.Artifacts.Where(x => x.Succeeded).Sum(x => sizes[x.RelativePath]);
            copy.UploadedObjects = destination.Artifacts.Count(x => x.Succeeded && !descriptors.Single(d => d.RelativePath == x.RelativePath).CommitLast);
            copy.ManifestCommitted = destination.RequiredArtifactsCommitted;
            copy.Status = destination.RequiredArtifactsCommitted ? BackupCopyStatus.Succeeded : BackupCopyStatus.Failed;
            copy.SafeError = destination.RequiredArtifactsCommitted ? null : destination.SafeError;
            copy.CompletedAt = DateTimeOffset.UtcNow;
        }
        await db.SaveChangesAsync(ct);
        return result;
    }

    private async Task<PostgresToolResult> ListArtifactAsync(int postgresMajor, string manifestKey, IBackupStorageProvider provider, CancellationToken ct)
    {
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 16L * 1024 * 1024, resumeWriterThreshold: 8L * 1024 * 1024));
        var producer = Task.Run(async () =>
        {
            try
            {
                await artifactReader.ReadToAsync(manifestKey, provider, pipe.Writer.AsStream(), _options.SpoolPath, ct);
                await pipe.Writer.CompleteAsync();
            }
            catch (Exception exception) { await pipe.Writer.CompleteAsync(exception); throw; }
        }, ct);
        try
        {
            var result = await postgres.ListStreamAsync(postgresMajor, pipe.Reader.AsStream(), ct);
            await producer;
            return result;
        }
        finally { await pipe.Reader.CompleteAsync(); }
    }

    private static async Task CleanupSpoolAsync(IBackupStorageProvider spool, BackupArtifactWriteResult artifact)
    {
        try
        {
            await spool.DeleteAsync(artifact.ManifestKey, CancellationToken.None);
            foreach (var item in artifact.Manifest.Objects) await spool.DeleteAsync(item.Key, CancellationToken.None);
        }
        catch { }
    }
    private static void DeleteSpoolPrefix(string root, string prefix)
    {
        try
        {
            var target = Path.Combine(Path.GetFullPath(root),
                ArtifactRelativePath.Validate(prefix).Replace('/', Path.DirectorySeparatorChar));
            ArtifactFileSystemSafety.DeleteOwnedRunRoot(root, target);
        }
        catch { }
    }

    private IBackupStorageProvider CreateProvider(BackupDestinationCopy copy)
    {
        var json = secrets.Unprotect(copy.ProtectedStorageSnapshot);
        var profile = JsonSerializer.Deserialize<StorageProfileVersion>(json, JsonOptions)
            ?? throw new InvalidOperationException("Storage snapshot is invalid.");
        return storageFactory.Create(profile);
    }

    private async Task ApplyRetentionAsync(BackupRun current, CancellationToken ct)
    {
        var snapshot = Snapshot(current);
        var runs = await db.BackupRuns.Include(x => x.RestoreRuns).Where(x => x.ClusterId == current.ClusterId &&
            (x.Status == BackupRunStatus.Succeeded || x.Status == BackupRunStatus.PartialSucceeded)).ToListAsync(ct);
        var ids = BackupRetentionSelector.SelectForDeletion(runs.Select(x => new BackupRetentionCandidate(
            x.Id, x.CreatedAt, x.IsPinned, x.RestoreRuns.Any(r => r.Status is RestoreRunStatus.Queued or RestoreRunStatus.Running))),
            DateTimeOffset.UtcNow, snapshot.RetentionMaxAgeDays, snapshot.RetentionMinBackups, snapshot.RetentionMaxBackups);
        foreach (var old in await db.BackupRuns.Include(x => x.DestinationCopies).Where(x => ids.Contains(x.Id)).ToListAsync(ct))
        {
            if (string.IsNullOrWhiteSpace(old.ManifestJson)) continue;
            var directoryManifest = BackupService.TryParseDirectoryManifest(old.ManifestJson);
            var manifest = directoryManifest is null
                ? JsonSerializer.Deserialize<BackupArtifactManifest>(old.ManifestJson, JsonOptions) : null;
            if (manifest is null && directoryManifest is null) continue;
            foreach (var copy in old.DestinationCopies.Where(x => x.ManifestCommitted))
            {
                try
                {
                    var provider = CreateProvider(copy);
                    await BackupService.DeleteArtifactAsync(provider, manifest, directoryManifest, copy.ObjectPrefix, ct);
                    await BackupService.DeleteGlobalsArtifactIfPresentAsync(provider, copy.ObjectPrefix, ct);
                    copy.Status = BackupCopyStatus.Deleted;
                    copy.ManifestCommitted = false;
                }
                catch (Exception exception) { copy.Status = BackupCopyStatus.DeletePending; copy.SafeError = Safe(exception); }
            }
        }
        await db.SaveChangesAsync(ct);
    }

    private async Task SendNotificationsAsync(BackupRun run, CancellationToken ct)
    {
        var snapshot = Snapshot(run);
        var eventType = run.Status switch
        {
            BackupRunStatus.Succeeded => NotificationEvent.BackupSucceeded,
            BackupRunStatus.PartialSucceeded => NotificationEvent.BackupPartial,
            _ => NotificationEvent.BackupFailed
        };
        foreach (var reference in snapshot.Notifications)
        {
            var profile = await db.NotificationProfileVersions.AsNoTracking().SingleOrDefaultAsync(
                x => x.NotificationProfileId == reference.Id && x.Version == reference.Version, ct);
            if (profile is null) continue;
            var delivery = new NotificationDelivery { BackupRunId = run.Id, NotificationProfileId = reference.Id,
                NotificationProfileVersion = reference.Version, Event = eventType, Status = DeliveryStatus.Sending, AttemptCount = 1, LastAttemptAt = DateTimeOffset.UtcNow };
            db.NotificationDeliveries.Add(delivery);
            try
            {
                await notifications.SendAsync(profile, new($"Citus backup {run.Status}",
                    $"Cluster {run.ClusterId}; backup {run.Id}; bytes {run.ArchiveBytes}; error {run.SafeError ?? "none"}.", eventType), ct);
                delivery.Status = DeliveryStatus.Succeeded; delivery.DeliveredAt = DateTimeOffset.UtcNow;
            }
            catch (Exception exception) { delivery.Status = DeliveryStatus.Failed; delivery.SafeError = Safe(exception); }
        }
        await db.SaveChangesAsync(ct);
    }

    private static BackupPolicySnapshot Snapshot(BackupRun run) =>
        JsonSerializer.Deserialize<BackupPolicySnapshot>(run.PolicySnapshotJson, JsonOptions)
        ?? throw new InvalidOperationException("Backup policy snapshot is invalid.");
    private static string Safe(Exception exception) => exception is OperationCanceledException ? "Cancelled." :
        exception.Message.Length <= 2000 ? exception.Message : exception.Message[..2000];
    private static int Major(string value)
    {
        foreach (var token in value.Split([' ', '.'], StringSplitOptions.RemoveEmptyEntries))
            if (int.TryParse(token.TrimEnd(',', ')'), out var major)) return major;
        return 0;
    }
}

public sealed class BackupRunWorker(
    IServiceScopeFactory scopes,
    IControlPlaneLeaseProvider leases,
    IApplicationUpdateGate updateGate,
    Microsoft.Extensions.Options.IOptions<BackupExecutionOptions> configured,
    ILogger<BackupRunWorker> logger) : BackgroundService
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
                var item = await db.BackupRuns.AsNoTracking().Where(x => x.Status == BackupRunStatus.Queued ||
                    x.Status == BackupRunStatus.RetryScheduled && x.RetryAt <= DateTimeOffset.UtcNow)
                    .OrderBy(x => x.CreatedAt).Select(x => new { x.Id, x.ClusterId }).FirstOrDefaultAsync(stoppingToken);
                if (item is null) { await Task.Delay(TimeSpan.FromSeconds(_options.WorkerIdleSeconds), stoppingToken); continue; }
                await using var lease = await leases.TryAcquireClusterAsync(item.ClusterId, stoppingToken);
                if (lease is null) { await Task.Delay(1000, stoppingToken); continue; }
                await using var executionScope = scopes.CreateAsyncScope();
                await executionScope.ServiceProvider.GetRequiredService<IBackupRunExecutor>().ExecuteAsync(item.Id, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception exception) { logger.LogError(exception, "Backup worker iteration failed ({ErrorType}).", exception.GetType().Name); await Task.Delay(2000, stoppingToken); }
        }
    }
}

public sealed class BackupSchedulerWorker(
    IServiceScopeFactory scopes,
    IControlPlaneLeaseProvider leases,
    IApplicationUpdateGate updateGate,
    ILogger<BackupSchedulerWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        do
        {
            try
            {
                if (updateGate.IsClosed) continue;
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
                var service = (BackupService)scope.ServiceProvider.GetRequiredService<IBackupService>();
                var due = await db.ClusterBackupPolicies.Where(x => x.IsEnabled && x.NextRunAt <= DateTimeOffset.UtcNow)
                    .OrderBy(x => x.NextRunAt).Take(20).ToListAsync(stoppingToken);
                foreach (var policy in due)
                {
                    await using var lease = await leases.TryAcquireClusterAsync(policy.ClusterId, stoppingToken);
                    if (lease is null) continue;
                    var scheduledAt = policy.NextRunAt ?? DateTimeOffset.UtcNow;
                    policy.LastScheduledAt = scheduledAt;
                    policy.NextRunAt = BackupScheduleCalculator.CalculateNext(policy, DateTimeOffset.UtcNow, scheduledAt);
                    await db.SaveChangesAsync(stoppingToken);
                    try { await service.QueueAsync(policy.ClusterId, BackupTrigger.Scheduled, null, stoppingToken); }
                    catch (InvalidOperationException exception) { logger.LogWarning("Scheduled backup skipped for cluster {ClusterId}: {Reason}", policy.ClusterId, exception.Message); }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception exception) { logger.LogError(exception, "Backup scheduler iteration failed ({ErrorType}).", exception.GetType().Name); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
