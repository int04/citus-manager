using System.Buffers;
using System.Security.Cryptography;

namespace CitusManager.Services.Manifests;

public static class ManifestArtifactVerifier
{
    public static async Task VerifyAsync(ManifestArtifact artifact, Stream content, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        ArgumentNullException.ThrowIfNull(content);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
        long length = 0;
        try
        {
            while (true)
            {
                var read = await content.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
                if (read == 0) break;
                length = checked(length + read);
                if (length > artifact.SizeBytes) throw new ManifestIntegrityException("Artifact exceeds declared size.");
                hash.AppendData(buffer, 0, read);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }

        byte[] expected;
        try { expected = Convert.FromHexString(artifact.Sha256); }
        catch (FormatException exception) { throw new ManifestIntegrityException("Artifact checksum encoding is invalid.", exception); }
        var actual = hash.GetHashAndReset();
        if (length != artifact.SizeBytes || expected.Length != 32 || !CryptographicOperations.FixedTimeEquals(expected, actual))
            throw new ManifestIntegrityException("Artifact size or SHA-256 checksum does not match manifest.");
    }
}
