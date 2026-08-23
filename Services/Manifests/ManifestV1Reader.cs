using CitusManager.Services.BackupArtifacts;
using CitusManager.Services.BackupStorage;

namespace CitusManager.Services.Manifests;

/// <summary>Explicit compatibility adapter for authenticated legacy logical manifest.v1.json artifacts.</summary>
public sealed class ManifestV1Reader(IBackupArtifactReader legacyReader)
{
    public async Task<BackupArtifactManifest> ReadAsync(
        string manifestKey,
        IBackupStorageProvider source,
        CancellationToken cancellationToken = default)
    {
        var manifest = await legacyReader.ReadManifestAsync(manifestKey, source, cancellationToken);
        if (manifest.FormatVersion != 1)
            throw new ManifestIntegrityException("Legacy reader only accepts manifest format version 1.");
        return manifest;
    }
}
