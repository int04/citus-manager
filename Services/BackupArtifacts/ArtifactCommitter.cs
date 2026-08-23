using System.Security.Cryptography;
using System.Collections.Concurrent;

namespace CitusManager.Services.BackupArtifacts;

public sealed class ArtifactCommitter : IArtifactCommitter
{
    public async Task<ArtifactCommitResult> CommitAsync(
        ArtifactCommitRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Producer);
        ArgumentNullException.ThrowIfNull(request.Destinations);
        var options = request.Options ?? new ArtifactCommitOptions();
        ValidateOptions(options, request.Destinations);
        try
        {
            var artifacts = await MaterializeAsync(request.Producer, options, cancellationToken);
            using var limiter = new SemaphoreSlim(options.MaxConcurrency, options.MaxConcurrency);
            var tasks = request.Destinations.Select(destination =>
                CommitDestinationAsync(destination, artifacts, options, limiter, request.Progress, cancellationToken));
            var destinations = await Task.WhenAll(tasks);
            var requiredCopies = destinations.Count(x =>
                x.Requirement == ArtifactDestinationRequirement.RequiredCandidate && x.RequiredArtifactsCommitted);
            var requiredSatisfied = requiredCopies >= options.MinimumRequiredDestinationCopies;
            var copyHealth = destinations.All(x => x.RequiredArtifactsCommitted && x.OptionalArtifactsHealthy);
            return new(requiredSatisfied, requiredCopies, copyHealth, destinations);
        }
        finally
        {
            if (request.Producer is IOwnedArtifactProducerCleanup cleanup)
                await cleanup.CleanupAsync();
        }
    }

    private static async Task<IReadOnlyList<ProducedArtifact>> MaterializeAsync(
        IBackupArtifactProducer producer,
        ArtifactCommitOptions options,
        CancellationToken cancellationToken)
    {
        var artifacts = new List<ProducedArtifact>();
        var paths = new HashSet<string>(StringComparer.Ordinal);
        long totalPlain = 0;
        long total = 0;
        await foreach (var artifact in producer.ProduceAsync(cancellationToken).WithCancellation(cancellationToken))
        {
            if (artifact is null) throw new InvalidDataException("Artifact producer returned a null descriptor.");
            var path = ArtifactRelativePath.Validate(artifact.RelativePath);
            if (!string.Equals(path, artifact.RelativePath, StringComparison.Ordinal))
                throw new InvalidDataException("Artifact path must already be normalized.");
            if (!paths.Add(path)) throw new InvalidDataException("Artifact paths must be unique.");
            if (artifact.PlainLength < 0 || artifact.PlainLength > options.MaxArtifactPlainBytes ||
                artifact.StoredLength < 0 ||
                artifact.StoredLength > options.MaxArtifactStoredBytes)
                throw new InvalidDataException("Artifact length is invalid or exceeds configured limit.");
            ValidateSha256(artifact.PlainSha256);
            ValidateSha256(artifact.StoredSha256);
            if (string.IsNullOrWhiteSpace(artifact.ContentType) || artifact.ContentType.Length > 255)
                throw new InvalidDataException("Artifact content type is invalid.");
            if (artifact.Encryption is not null)
            {
                if (string.IsNullOrWhiteSpace(artifact.Encryption.Algorithm) || artifact.Encryption.Algorithm.Length > 128 ||
                    artifact.Encryption.KeyId?.Length > 255 ||
                    artifact.Encryption.MetadataReference?.Length > ArtifactRelativePath.MaxLength ||
                    artifact.Encryption.FrameSizeBytes is < 1)
                    throw new InvalidDataException("Artifact encryption metadata is invalid.");
                if (artifact.Encryption.MetadataReference is not null)
                    ArtifactRelativePath.Validate(artifact.Encryption.MetadataReference);
            }
            totalPlain = checked(totalPlain + artifact.PlainLength);
            if (totalPlain > options.MaxTotalPlainBytes)
                throw new InvalidDataException("Artifact set exceeds configured plaintext size limit.");
            total = checked(total + artifact.StoredLength);
            if (total > options.MaxTotalStoredBytes) throw new InvalidDataException("Artifact set exceeds configured total size limit.");
            artifacts.Add(artifact);
            if (artifacts.Count > options.MaxArtifacts) throw new InvalidDataException("Artifact count limit exceeded.");
        }

        if (artifacts.Count == 0) throw new InvalidDataException("Artifact producer returned an empty set.");
        return artifacts.OrderBy(x => x.CommitLast).ThenBy(x => x.RelativePath, StringComparer.Ordinal).ToArray();
    }

    private static async Task<ArtifactDestinationCommitResult> CommitDestinationAsync(
        ArtifactCommitDestination destination,
        IReadOnlyList<ProducedArtifact> artifacts,
        ArtifactCommitOptions options,
        SemaphoreSlim limiter,
        Func<ArtifactCommitProgress, CancellationToken, ValueTask>? progress,
        CancellationToken cancellationToken)
    {
        var state = ArtifactDestinationResumeState.Parse(
            destination.ResumeStateJson, options.MaxResumeStateBytes, options.MaxArtifacts);
        var currentPaths = artifacts.Select(x => x.RelativePath).ToHashSet(StringComparer.Ordinal);
        foreach (var stalePath in state.Artifacts.Keys.Where(x => !currentPaths.Contains(x)).ToArray())
            state.Artifacts.Remove(stalePath);
        var results = new ConcurrentBag<ArtifactCommitItemResult>();
        using var stateLock = new SemaphoreSlim(1, 1);
        long uploadedBytes = 0;
        var uploadedArtifacts = 0;
        string? destinationError = null;

        async Task ProcessAsync(ProducedArtifact artifact)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var skipped = false;
            try
            {
                ArtifactResumeEntry? resumed;
                await stateLock.WaitAsync(cancellationToken);
                try { state.Artifacts.TryGetValue(artifact.RelativePath, out resumed); }
                finally { stateLock.Release(); }
                await limiter.WaitAsync(cancellationToken);
                try
                {
                    if (resumed is not null && resumed.Verified && resumed.StoredLength == artifact.StoredLength &&
                        string.Equals(resumed.StoredSha256, artifact.StoredSha256, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(resumed.PlainSha256, artifact.PlainSha256, StringComparison.OrdinalIgnoreCase) &&
                        await destination.Storage.ExistsAsync(artifact.RelativePath, cancellationToken) &&
                        await VerifyRemoteAsync(destination.Storage, artifact, cancellationToken))
                    {
                        skipped = true;
                    }
                    else
                    {
                        await using var source = await artifact.OpenStoredReadAsync(cancellationToken);
                        await destination.Storage.WriteAsync(
                            artifact.RelativePath,
                            source,
                            artifact.StoredLength,
                            artifact.ContentType,
                            cancellationToken);
                        if (!await VerifyRemoteAsync(destination.Storage, artifact, cancellationToken))
                            throw new BackupArtifactIntegrityException("Committed artifact metadata verification failed.");
                        Interlocked.Add(ref uploadedBytes, artifact.StoredLength);
                        Interlocked.Increment(ref uploadedArtifacts);
                    }
                }
                finally
                {
                    limiter.Release();
                }

                await stateLock.WaitAsync(cancellationToken);
                try
                {
                    state.Artifacts[artifact.RelativePath] = new(
                        artifact.StoredLength, artifact.StoredSha256, artifact.PlainSha256, Verified: true);
                    var resumeStateJson = state.Serialize(options.MaxResumeStateBytes);
                    if (progress is not null)
                        await progress(new(destination.DestinationId, artifact.RelativePath, Interlocked.Read(ref uploadedBytes),
                            Volatile.Read(ref uploadedArtifacts), resumeStateJson), cancellationToken);
                }
                finally { stateLock.Release(); }
                results.Add(new(artifact.RelativePath, true, skipped, artifact.RequiredForRestore));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                var safeError = Safe(exception);
                await stateLock.WaitAsync(CancellationToken.None);
                try
                {
                    destinationError ??= safeError;
                    state.Artifacts.Remove(artifact.RelativePath);
                }
                finally { stateLock.Release(); }
                results.Add(new(artifact.RelativePath, false, false, artifact.RequiredForRestore, safeError));
            }
        }

        var regular = artifacts.Where(x => !x.CommitLast).ToArray();
        await Task.WhenAll(regular.Select(ProcessAsync));
        var regularRequiredHealthy = regular.Where(x => x.RequiredForRestore)
            .All(artifact => results.Any(result => result.RelativePath == artifact.RelativePath && result.Succeeded));
        foreach (var artifact in artifacts.Where(x => x.CommitLast))
        {
            if (artifact.RequiredForRestore && !regularRequiredHealthy)
            {
                results.Add(new(artifact.RelativePath, false, false, true,
                    "Required artifacts were not committed; manifest was not published."));
                continue;
            }
            await ProcessAsync(artifact);
        }

        var requiredHealthy = artifacts.Where(x => x.RequiredForRestore)
            .All(artifact => results.Any(result => result.RelativePath == artifact.RelativePath && result.Succeeded));
        var optionalHealthy = artifacts.Where(x => !x.RequiredForRestore)
            .All(artifact => results.Any(result => result.RelativePath == artifact.RelativePath && result.Succeeded));
        return new(destination.DestinationId, destination.Requirement, requiredHealthy, optionalHealthy,
            Interlocked.Read(ref uploadedBytes), Volatile.Read(ref uploadedArtifacts), state.Serialize(options.MaxResumeStateBytes),
            results.OrderBy(x => x.RelativePath, StringComparer.Ordinal).ToArray(), destinationError);
    }

    private static async Task<bool> VerifyRemoteAsync(
        CitusManager.Services.BackupStorage.IBackupStorageProvider storage,
        ProducedArtifact artifact,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var remote = await storage.OpenReadAsync(artifact.RelativePath, cancellationToken);
            var metadata = await ArtifactHashing.HashStreamAsync(remote, artifact.StoredLength, cancellationToken);
            return metadata.Length == artifact.StoredLength &&
                   CryptographicOperations.FixedTimeEquals(
                       Convert.FromHexString(metadata.Sha256),
                       Convert.FromHexString(artifact.StoredSha256));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void ValidateOptions(
        ArtifactCommitOptions options,
        IReadOnlyList<ArtifactCommitDestination> destinations)
    {
        if (options.MaxConcurrency <= 0 || options.MaxDestinations <= 0 || options.MaxArtifacts <= 0 ||
            options.MaxResumeStateBytes <= 0 || options.MaxArtifactPlainBytes < 0 ||
            options.MaxArtifactStoredBytes < 0 || options.MaxTotalPlainBytes < options.MaxArtifactPlainBytes ||
            options.MaxTotalStoredBytes < options.MaxArtifactStoredBytes ||
            options.MinimumRequiredDestinationCopies < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Artifact commit limits are invalid.");
        if (destinations.Count == 0 || destinations.Count > options.MaxDestinations)
            throw new ArgumentOutOfRangeException(nameof(destinations), "Artifact destination count is invalid.");
        if (destinations.Select(x => x.DestinationId).Distinct(StringComparer.Ordinal).Count() != destinations.Count ||
            destinations.Any(x => string.IsNullOrWhiteSpace(x.DestinationId)))
            throw new ArgumentException("Artifact destination IDs must be non-empty and unique.", nameof(destinations));
        var requiredCandidates = destinations.Count(x => x.Requirement == ArtifactDestinationRequirement.RequiredCandidate);
        if (options.MinimumRequiredDestinationCopies > requiredCandidates)
            throw new ArgumentOutOfRangeException(nameof(options), "Required destination quorum exceeds candidate count.");
    }

    private static void ValidateSha256(string value)
    {
        if (value.Length != 64) throw new InvalidDataException("Artifact SHA-256 metadata is invalid.");
        try { _ = Convert.FromHexString(value); }
        catch (FormatException exception) { throw new InvalidDataException("Artifact SHA-256 metadata is invalid.", exception); }
    }

    private static string Safe(Exception exception)
    {
        var message = exception.Message;
        return message.Length <= 2_000 ? message : message[..2_000];
    }
}
