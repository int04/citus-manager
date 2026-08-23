using System.Text.Json;
using CitusManager.Domain;
using CitusManager.Services.BackupStorage;

namespace CitusManager.Services.BackupArtifacts;

public sealed record ArtifactEncryptionMetadata(
    string Algorithm,
    string? KeyId = null,
    int? FrameSizeBytes = null,
    string? MetadataReference = null);

public sealed record ProducedArtifact(
    BackupArtifactKind Kind,
    string RelativePath,
    long PlainLength,
    long StoredLength,
    string PlainSha256,
    string StoredSha256,
    string ContentType,
    bool RequiredForRestore,
    ArtifactEncryptionMetadata? Encryption,
    Func<CancellationToken, ValueTask<Stream>> OpenStoredReadAsync,
    bool CommitLast = false);

public interface IBackupArtifactProducer
{
    IAsyncEnumerable<ProducedArtifact> ProduceAsync(CancellationToken cancellationToken);
}

public interface IOwnedArtifactProducerCleanup
{
    ValueTask CleanupAsync();
}

public enum ArtifactDestinationRequirement
{
    RequiredCandidate,
    Optional
}

public sealed record ArtifactCommitDestination(
    string DestinationId,
    IBackupStorageProvider Storage,
    ArtifactDestinationRequirement Requirement,
    string? ResumeStateJson = null);

public sealed record ArtifactCommitOptions
{
    public int MaxConcurrency { get; init; } = 4;
    public int MaxDestinations { get; init; } = 64;
    public int MaxArtifacts { get; init; } = 100_000;
    public int MaxResumeStateBytes { get; init; } = 16 * 1024 * 1024;
    public long MaxArtifactPlainBytes { get; init; } = 4L << 40;
    public long MaxArtifactStoredBytes { get; init; } = 1L << 40;
    public long MaxTotalPlainBytes { get; init; } = 8L << 40;
    public long MaxTotalStoredBytes { get; init; } = 4L << 40;
    public int MinimumRequiredDestinationCopies { get; init; } = 1;
}

public sealed record ArtifactCommitProgress(
    string DestinationId,
    string RelativePath,
    long UploadedBytes,
    int UploadedArtifacts,
    string ResumeStateJson);

public sealed record ArtifactCommitRequest(
    IBackupArtifactProducer Producer,
    IReadOnlyList<ArtifactCommitDestination> Destinations,
    ArtifactCommitOptions? Options = null,
    Func<ArtifactCommitProgress, CancellationToken, ValueTask>? Progress = null);

public sealed record ArtifactCommitItemResult(
    string RelativePath,
    bool Succeeded,
    bool SkippedAfterVerification,
    bool RequiredForRestore,
    string? SafeError = null);

public sealed record ArtifactDestinationCommitResult(
    string DestinationId,
    ArtifactDestinationRequirement Requirement,
    bool RequiredArtifactsCommitted,
    bool OptionalArtifactsHealthy,
    long UploadedBytes,
    int UploadedArtifacts,
    string ResumeStateJson,
    IReadOnlyList<ArtifactCommitItemResult> Artifacts,
    string? SafeError = null);

public sealed record ArtifactCommitResult(
    bool RequiredDestinationsSatisfied,
    int RequiredCopiesCommitted,
    bool OptionalCopyHealthHealthy,
    IReadOnlyList<ArtifactDestinationCommitResult> Destinations);

public interface IArtifactCommitter
{
    Task<ArtifactCommitResult> CommitAsync(ArtifactCommitRequest request, CancellationToken cancellationToken);
}

internal sealed record ArtifactResumeEntry(
    long StoredLength,
    string StoredSha256,
    string PlainSha256,
    bool Verified);

internal sealed class ArtifactDestinationResumeState
{
    public int SchemaVersion { get; init; } = 1;
    public Dictionary<string, ArtifactResumeEntry> Artifacts { get; init; } = new(StringComparer.Ordinal);

    public static ArtifactDestinationResumeState Parse(string? json, int maxBytes, int maxArtifacts)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        if (System.Text.Encoding.UTF8.GetByteCount(json) > maxBytes)
            throw new InvalidDataException("Artifact destination resume state exceeds configured size limit.");
        try
        {
            var state = JsonSerializer.Deserialize<ArtifactDestinationResumeState>(json);
            if (state is not { SchemaVersion: 1, Artifacts: not null }) return new();
            if (state.Artifacts.Count > maxArtifacts)
                throw new InvalidDataException("Artifact destination resume state count limit exceeded.");
            return state;
        }
        catch (JsonException)
        {
            return new();
        }
    }

    public string Serialize(int maxBytes)
    {
        var json = JsonSerializer.Serialize(this);
        if (System.Text.Encoding.UTF8.GetByteCount(json) > maxBytes)
            throw new InvalidDataException("Artifact destination resume state exceeds configured size limit.");
        return json;
    }
}
