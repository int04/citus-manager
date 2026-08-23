using System.Security.Cryptography;
using System.Text.Json;

namespace CitusManager.Services.Manifests;

public sealed class ManifestV2Writer(IManifestKeyResolver keyResolver, ManifestReadLimits? limits = null)
{
    private readonly ManifestReadLimits _limits = limits ?? new();

    public ManifestWriteResult Write(ManifestV2 manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ManifestV2Validator.Validate(manifest, _limits, requireSignature: false);
        if (!keyResolver.TryResolve(manifest.Security.ManifestKeyId, manifest.Security.ManifestKeyVersion, out var resolvedKey) || resolvedKey is null)
            throw new ManifestIntegrityException("Manifest signing key is unavailable.");
        var key = resolvedKey.ToArray();

        try
        {
            if (key.Length < 32) throw new ManifestIntegrityException("Manifest signing key is too short.");
            var unsigned = manifest with { Signature = manifest.Signature with { Value = string.Empty } };
            using var document = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(unsigned, ManifestJson.Options));
            var signingBytes = ManifestCanonicalizer.Canonicalize(document.RootElement, omitSignatureValue: true);
            var value = Convert.ToBase64String(HMACSHA256.HashData(key, signingBytes));
            var signed = manifest with { Signature = manifest.Signature with { Value = value } };
            using var signedDocument = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(signed, ManifestJson.Options));
            var canonical = ManifestCanonicalizer.Canonicalize(signedDocument.RootElement);
            ManifestJson.Scan(canonical, _limits);
            return new(signed, canonical, $"sha256:{Convert.ToHexStringLower(SHA256.HashData(canonical))}");
        }
        catch (JsonException exception)
        {
            throw new ManifestIntegrityException("Manifest cannot be serialized within schema limits.", exception);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }
}

public sealed class ManifestV2Reader(IManifestKeyResolver keyResolver, ManifestReadLimits? limits = null)
{
    private readonly ManifestReadLimits _limits = limits ?? new();

    public ManifestV2 Read(ReadOnlySpan<byte> utf8Json)
    {
        ManifestJson.Scan(utf8Json, _limits);
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(utf8Json.ToArray(), new JsonDocumentOptions { MaxDepth = _limits.MaxDepth });
        }
        catch (JsonException exception)
        {
            throw new ManifestIntegrityException("Manifest JSON is invalid.", exception);
        }

        using (document)
        {
            ManifestV2Validator.ValidateRawSchema(document.RootElement);
            ManifestV2 manifest;
            try
            {
                manifest = document.RootElement.Deserialize<ManifestV2>(ManifestJson.Options)
                    ?? throw new ManifestIntegrityException("Manifest is empty.");
            }
            catch (JsonException exception)
            {
                throw new ManifestIntegrityException("Manifest schema or value type is invalid.", exception);
            }

            ManifestV2Validator.Validate(manifest, _limits, requireSignature: true);
            Verify(manifest, document.RootElement);
            return manifest;
        }
    }

    public async Task<ManifestV2> ReadAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var memory = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0) break;
            if (memory.Length + read > _limits.MaxBytes) throw new ManifestIntegrityException("Manifest exceeds size limit.");
            memory.Write(buffer, 0, read);
        }
        return Read(memory.GetBuffer().AsSpan(0, checked((int)memory.Length)));
    }

    private void Verify(ManifestV2 manifest, JsonElement root)
    {
        if (!keyResolver.TryResolve(manifest.Security.ManifestKeyId, manifest.Security.ManifestKeyVersion, out var resolvedKey) || resolvedKey is null)
            throw new ManifestIntegrityException("Manifest verification key is unavailable.");
        var key = resolvedKey.ToArray();
        try
        {
            if (key.Length < 32) throw new ManifestIntegrityException("Manifest verification key is too short.");
            byte[] expected;
            try { expected = Convert.FromBase64String(manifest.Signature.Value); }
            catch (FormatException exception) { throw new ManifestIntegrityException("Manifest signature encoding is invalid.", exception); }
            var actual = HMACSHA256.HashData(key, ManifestCanonicalizer.Canonicalize(root, omitSignatureValue: true));
            if (expected.Length != 32 || !CryptographicOperations.FixedTimeEquals(expected, actual))
                throw new ManifestIntegrityException("Manifest authentication failed.");
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
}

internal static class ManifestJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Skip,
        MaxDepth = 64
    };

    public static void Scan(ReadOnlySpan<byte> json, ManifestReadLimits limits)
    {
        if (json.Length == 0) throw new ManifestIntegrityException("Manifest is empty.");
        if (json.Length > limits.MaxBytes) throw new ManifestIntegrityException("Manifest exceeds size limit.");
        var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = limits.MaxDepth });
        var objects = new Stack<HashSet<string>>();
        var tokens = 0;
        try
        {
            while (reader.Read())
            {
                if (++tokens > limits.MaxTokens) throw new ManifestIntegrityException("Manifest token limit exceeded.");
                if (reader.TokenType == JsonTokenType.StartObject) objects.Push(new(StringComparer.Ordinal));
                else if (reader.TokenType == JsonTokenType.EndObject) objects.Pop();
                else if (reader.TokenType == JsonTokenType.PropertyName)
                {
                    var name = reader.GetString()!;
                    if (name.Length > limits.MaxPropertyNameLength) throw new ManifestIntegrityException("Manifest property name exceeds limit.");
                    if (!objects.Peek().Add(name)) throw new ManifestIntegrityException($"Duplicate JSON property '{name}' is not allowed.");
                    if (IsSecretName(name)) throw new ManifestIntegrityException($"Plaintext secret field '{name}' is not allowed in a manifest.");
                }
                else if (reader.TokenType == JsonTokenType.String)
                {
                    var byteLength = reader.HasValueSequence ? reader.ValueSequence.Length : reader.ValueSpan.Length;
                    if (byteLength > limits.MaxStringLength)
                        throw new ManifestIntegrityException("Manifest string exceeds limit.");
                }
            }
        }
        catch (JsonException exception) { throw new ManifestIntegrityException("Manifest JSON is invalid.", exception); }
    }

    private static bool IsSecretName(string name)
    {
        if (name.Equals("containsSecrets", StringComparison.OrdinalIgnoreCase)) return false;
        return name.EndsWith("password", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("secret", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("secrets", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("credential", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("credentials", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("connectionString", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("privateKey", StringComparison.OrdinalIgnoreCase)
            || name.Equals("protectedDataKey", StringComparison.OrdinalIgnoreCase);
    }
}
