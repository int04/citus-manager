namespace CitusManager.Services.Manifests;

/// <summary>
/// Resolves a versioned manifest HMAC key from configuration. The key value is intended to be
/// supplied by an environment/secret provider, never committed to appsettings or persisted in a manifest.
/// </summary>
public sealed class ConfiguredManifestKeyResolver(IConfiguration configuration) : IManifestKeyResolver
{
    public const string DefaultKeyId = "physical-recovery-manifest";
    public const int DefaultKeyVersion = 1;

    public bool TryResolve(string keyId, int keyVersion, out byte[] key)
    {
        key = [];
        if (keyId != DefaultKeyId || keyVersion != DefaultKeyVersion) return false;
        var encoded = configuration["Backup:Manifest:KeyBase64"];
        if (string.IsNullOrWhiteSpace(encoded)) return false;
        try
        {
            var decoded = Convert.FromBase64String(encoded);
            if (decoded.Length < 32)
            {
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(decoded);
                return false;
            }
            key = decoded;
            return true;
        }
        catch (FormatException) { return false; }
    }
}
