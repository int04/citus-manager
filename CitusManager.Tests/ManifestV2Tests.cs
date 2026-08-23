using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CitusManager.Security;
using CitusManager.Services.BackupArtifacts;
using CitusManager.Services.BackupStorage;
using CitusManager.Services.Manifests;
using Xunit;

namespace CitusManager.Tests;

public sealed class ManifestV2Tests : IDisposable
{
    private const string V1Fixture = "CitusManager.Tests.Fixtures.manifest.v1.json";
    private readonly byte[] _key = Enumerable.Range(1, 32).Select(x => (byte)x).ToArray();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "citus-manifest-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void Fifty_node_round_trip_is_canonical_and_hash_deterministic()
    {
        var codec = CreateCodec();
        var manifest = CreateManifest(50);
        var first = codec.Writer.Write(manifest);
        var second = codec.Writer.Write(manifest);
        var parsed = codec.Reader.Read(first.CanonicalBytes);
        var rewritten = codec.Writer.Write(parsed);

        Assert.Equal(first.CanonicalBytes, second.CanonicalBytes);
        Assert.Equal(first.CanonicalBytes, rewritten.CanonicalBytes);
        Assert.Equal(first.Sha256, rewritten.Sha256);
        Assert.Equal(50, parsed.RecoverySet.Nodes.Count);
        Assert.StartsWith("{\"artifacts\":", Encoding.UTF8.GetString(first.CanonicalBytes));
    }

    [Fact]
    public void Tampered_field_and_invalid_checksum_are_rejected()
    {
        var codec = CreateCodec();
        var bytes = codec.Writer.Write(CreateManifest(1)).CanonicalBytes;
        var tampered = Encoding.UTF8.GetString(bytes).Replace("production", "production-x", StringComparison.Ordinal);
        Assert.Throws<ManifestIntegrityException>(() => codec.Reader.Read(Encoding.UTF8.GetBytes(tampered)));

        var invalid = CreateManifest(1) with
        {
            Artifacts = [CreateManifest(1).Artifacts[0] with { Sha256 = "abc" }]
        };
        Assert.Throws<ManifestIntegrityException>(() => codec.Writer.Write(invalid));
    }

    [Fact]
    public async Task Tampered_artifact_content_is_rejected_by_per_artifact_checksum()
    {
        var content = Encoding.UTF8.GetBytes("artifact-content");
        var manifest = CreateManifest(1);
        var artifact = manifest.Artifacts[0] with
        {
            SizeBytes = content.Length,
            Sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content))
        };
        await ManifestArtifactVerifier.VerifyAsync(artifact, new MemoryStream(content));
        content[0] ^= 0xff;
        await Assert.ThrowsAsync<ManifestIntegrityException>(() => ManifestArtifactVerifier.VerifyAsync(artifact, new MemoryStream(content)));
    }

    [Fact]
    public void Wrong_hmac_is_rejected()
    {
        var codec = CreateCodec();
        var bytes = codec.Writer.Write(CreateManifest(1)).CanonicalBytes;
        var text = Encoding.UTF8.GetString(bytes);
        var marker = "\"value\":\"";
        var index = text.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        var replacement = text[index] == 'A' ? 'B' : 'A';
        var tampered = text[..index] + replacement + text[(index + 1)..];
        Assert.Throws<ManifestIntegrityException>(() => codec.Reader.Read(Encoding.UTF8.GetBytes(tampered)));
    }

    [Fact]
    public void Duplicate_properties_at_any_depth_are_rejected()
    {
        var codec = CreateCodec();
        var json = Encoding.UTF8.GetString(codec.Writer.Write(CreateManifest(1)).CanonicalBytes);
        json = json.Replace("\"name\":\"production\"", "\"name\":\"production\",\"name\":\"evil\"", StringComparison.Ordinal);
        Assert.Throws<ManifestIntegrityException>(() => codec.Reader.Read(Encoding.UTF8.GetBytes(json)));
    }

    [Fact]
    public void Missing_required_field_wrong_type_unknown_enum_and_plaintext_secret_are_rejected()
    {
        var codec = CreateCodec();
        var json = Encoding.UTF8.GetString(codec.Writer.Write(CreateManifest(1)).CanonicalBytes);
        var missing = json.Replace("\"format\":\"citus-manager-backup\",", string.Empty, StringComparison.Ordinal);
        Assert.Throws<ManifestIntegrityException>(() => codec.Reader.Read(Encoding.UTF8.GetBytes(missing)));
        var wrongType = json.Replace("\"formatVersion\":2", "\"formatVersion\":\"2\"", StringComparison.Ordinal);
        Assert.Throws<ManifestIntegrityException>(() => codec.Reader.Read(Encoding.UTF8.GetBytes(wrongType)));
        var unknownEnum = json.Replace("\"engine\":\"PhysicalPitr\"", "\"engine\":\"FutureEngine\"", StringComparison.Ordinal);
        Assert.Throws<ManifestIntegrityException>(() => codec.Reader.Read(Encoding.UTF8.GetBytes(unknownEnum)));
        var secret = json.Replace("\"formatVersion\":2", "\"dbPassword\":\"leak\",\"formatVersion\":2", StringComparison.Ordinal);
        Assert.Throws<ManifestIntegrityException>(() => codec.Reader.Read(Encoding.UTF8.GetBytes(secret)));

        var secretExtension = JsonDocument.Parse("{\"apiSecret\":\"leak\"}").RootElement.Clone();
        var unsafeManifest = CreateManifest(1) with { OptionalExtensions = new Dictionary<string, JsonElement> { ["x-provider"] = secretExtension } };
        Assert.Throws<ManifestIntegrityException>(() => codec.Writer.Write(unsafeManifest));
    }

    [Theory]
    [InlineData("topologySnapshot", "null")]
    [InlineData("recoverySet", "[]")]
    [InlineData("validation", "\"invalid\"")]
    [InlineData("compatibility", "null")]
    [InlineData("security", "[]")]
    [InlineData("signature", "\"invalid\"")]
    [InlineData("recoveryPoint", "[]")]
    public void Wrong_nested_container_kinds_return_stable_integrity_error(string target, string replacementJson)
    {
        var codec = CreateCodec();
        var root = JsonNode.Parse(codec.Writer.Write(CreateManifest(1)).CanonicalBytes)!.AsObject();
        var replacement = JsonNode.Parse(replacementJson);
        if (target == "topologySnapshot") root["cluster"]!["topologySnapshot"] = replacement;
        else root[target] = replacement;

        var exception = Assert.Throws<ManifestIntegrityException>(() => codec.Reader.Read(JsonSerializer.SerializeToUtf8Bytes(root)));
        Assert.DoesNotContain("authentication failed", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Writer_null_required_graph_edges_fail_with_integrity_error()
    {
        var codec = CreateCodec();
        Assert.Throws<ManifestIntegrityException>(() => codec.Writer.Write(CreateManifest(1) with { Cluster = null! }));
        Assert.Throws<ManifestIntegrityException>(() => codec.Writer.Write(CreateManifest(1) with { Artifacts = null! }));
        var noNodes = CreateManifest(1);
        noNodes = noNodes with { RecoverySet = noNodes.RecoverySet with { Nodes = null! } };
        Assert.Throws<ManifestIntegrityException>(() => codec.Writer.Write(noNodes));
        var noTopologyNodes = CreateManifest(1);
        noTopologyNodes = noTopologyNodes with { Cluster = noTopologyNodes.Cluster with { TopologySnapshot = noTopologyNodes.Cluster.TopologySnapshot with { Nodes = null! } } };
        Assert.Throws<ManifestIntegrityException>(() => codec.Writer.Write(noTopologyNodes));
    }

    [Fact]
    public void Physical_pitr_same_major_invariant_is_enforced_for_models_and_hostile_json()
    {
        var codec = CreateCodec();
        var manifest = CreateManifest(1);
        Assert.Throws<ManifestIntegrityException>(() => codec.Writer.Write(manifest with
        {
            Compatibility = manifest.Compatibility with { PhysicalRestoreRequiresSamePostgresMajor = false }
        }));
        Assert.Throws<ManifestIntegrityException>(() => codec.Writer.Write(manifest with
        {
            Compatibility = manifest.Compatibility with { RequiredPostgresMajor = 17 }
        }));
        Assert.Throws<ManifestIntegrityException>(() => codec.Writer.Write(manifest with
        {
            RecoverySet = manifest.RecoverySet with { Nodes = [manifest.RecoverySet.Nodes[0] with { PostgresMajor = 17 }] }
        }));

        var root = JsonNode.Parse(codec.Writer.Write(manifest).CanonicalBytes)!.AsObject();
        root["compatibility"]!["physicalRestoreRequiresSamePostgresMajor"] = false;
        var exception = Assert.Throws<ManifestIntegrityException>(() => codec.Reader.Read(JsonSerializer.SerializeToUtf8Bytes(root)));
        Assert.Contains("same-PostgreSQL-major", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Codec_does_not_mutate_resolver_owned_key_buffer()
    {
        var owned = _key.ToArray();
        var resolver = new SharedKeyResolver(owned);
        var writer = new ManifestV2Writer(resolver);
        var reader = new ManifestV2Reader(resolver);
        var bytes = writer.Write(CreateManifest(1)).CanonicalBytes;
        reader.Read(bytes);
        Assert.Equal(_key, owned);
    }

    [Theory]
    [InlineData("../secret")]
    [InlineData("a/../secret")]
    [InlineData("/root/file")]
    [InlineData("C:/windows/file")]
    [InlineData("//server/share")]
    [InlineData("a\\b")]
    [InlineData("a//b")]
    [InlineData("a/./b")]
    [InlineData("")]
    public void Malicious_artifact_paths_are_rejected(string path)
    {
        var manifest = CreateManifest(1);
        manifest = manifest with { Artifacts = [manifest.Artifacts[0] with { Path = path }] };
        Assert.Throws<ManifestIntegrityException>(() => CreateCodec().Writer.Write(manifest));
    }

    [Fact]
    public void Control_character_and_over_limit_paths_are_rejected()
    {
        foreach (var path in new[] { "a/evil\0file", "a/evil\nfile", "a/evil\u0001file", "a/file?.json", new string('a', 1_025) })
        {
            var manifest = CreateManifest(1);
            manifest = manifest with { Artifacts = [manifest.Artifacts[0] with { Path = path }] };
            Assert.Throws<ManifestIntegrityException>(() => CreateCodec().Writer.Write(manifest));
        }
    }

    [Fact]
    public void Unknown_optional_fields_are_preserved_but_unknown_semantics_are_rejected()
    {
        var codec = CreateCodec();
        var extension = JsonDocument.Parse("{\"enabled\":true}").RootElement.Clone();
        var manifest = CreateManifest(1) with { OptionalExtensions = new Dictionary<string, JsonElement> { ["x-vendor"] = extension } };
        var parsed = codec.Reader.Read(codec.Writer.Write(manifest).CanonicalBytes);
        Assert.True(parsed.OptionalExtensions!["x-vendor"].GetProperty("enabled").GetBoolean());

        var text = Encoding.UTF8.GetString(codec.Writer.Write(CreateManifest(1)).CanonicalBytes);
        text = text.Replace("\"formatVersion\":2", "\"futureRequiredBehavior\":true,\"formatVersion\":2", StringComparison.Ordinal);
        Assert.Throws<ManifestIntegrityException>(() => codec.Reader.Read(Encoding.UTF8.GetBytes(text)));
    }

    [Fact]
    public void Size_node_and_string_limits_fail_closed()
    {
        var lowNodeCodec = CreateCodec(new ManifestReadLimits { MaxNodes = 1 });
        Assert.Throws<ManifestIntegrityException>(() => lowNodeCodec.Writer.Write(CreateManifest(2)));

        var normal = CreateCodec().Writer.Write(CreateManifest(1)).CanonicalBytes;
        var lowSizeCodec = CreateCodec(new ManifestReadLimits { MaxBytes = normal.Length - 1 });
        Assert.Throws<ManifestIntegrityException>(() => lowSizeCodec.Reader.Read(normal));

        var longString = Encoding.UTF8.GetString(normal).Replace("production", new string('x', 100), StringComparison.Ordinal);
        var lowStringCodec = CreateCodec(new ManifestReadLimits { MaxStringLength = 10 });
        Assert.Throws<ManifestIntegrityException>(() => lowStringCodec.Reader.Read(Encoding.UTF8.GetBytes(longString)));

        var noArtifactCodec = CreateCodec(new ManifestReadLimits { MaxArtifacts = 0 });
        Assert.Throws<ManifestIntegrityException>(() => noArtifactCodec.Writer.Write(CreateManifest(1)));

        var lowTokenCodec = CreateCodec(new ManifestReadLimits { MaxTokens = 10 });
        Assert.Throws<ManifestIntegrityException>(() => lowTokenCodec.Reader.Read(normal));
    }

    [Fact]
    public void Excessive_json_depth_is_rejected_before_deserialization()
    {
        var json = Encoding.UTF8.GetString(CreateCodec().Writer.Write(CreateManifest(1)).CanonicalBytes);
        var deep = string.Concat(Enumerable.Repeat("{\"x-next\":", 70)) + "true" + new string('}', 70);
        json = json.Replace("\"formatVersion\":2", $"\"x-deep\":{deep},\"formatVersion\":2", StringComparison.Ordinal);
        Assert.Throws<ManifestIntegrityException>(() => CreateCodec().Reader.Read(Encoding.UTF8.GetBytes(json)));
    }

    [Fact]
    public async Task Explicit_v1_adapter_reads_existing_fixture_without_rewrite()
    {
        Directory.CreateDirectory(_root);
        var storage = new LocalBackupStorageProvider(new LocalBackupStorageOptions(_root));
        await using var fixture = typeof(ManifestV2Tests).Assembly.GetManifestResourceStream(V1Fixture)!;
        await storage.WriteAsync("legacy/manifest.v1.json", fixture, fixture.Length, "application/json", CancellationToken.None);
        var reader = new ManifestV1Reader(new BackupArtifactReader(new FixtureSecretProtector()));
        var manifest = await reader.ReadAsync("legacy/manifest.v1.json", storage);
        Assert.Equal(1, manifest.FormatVersion);
        Assert.Equal("legacy-fixture", manifest.CitusMetadata?.GetProperty("cluster").GetString());
    }

    private (ManifestV2Writer Writer, ManifestV2Reader Reader) CreateCodec(ManifestReadLimits? limits = null)
    {
        var resolver = new TestKeyResolver(_key);
        return (new(resolver, limits), new(resolver, limits));
    }

    private static ManifestV2 CreateManifest(int nodeCount)
    {
        var emptyObject = JsonDocument.Parse("{}").RootElement.Clone();
        var nodes = Enumerable.Range(0, nodeCount).Select(index => new ManifestNodeBackup
        {
            CitusGroupId = index, LogicalRole = index == 0 ? "coordinator" : "worker", SourceRole = "standby", SourceNodeId = index + 1,
            SystemIdentifier = (7440000000000000000UL + (ulong)index).ToString(), TimelineId = 1, PostgresMajor = 18,
            Provider = "pgBackRest", RepositoryId = "repo-prod", Stanza = $"node-{index}", BackupSetId = $"set-{index}", BackupType = "Differential",
            BackupStartLsn = "0/1000000", BackupStopLsn = "0/1800000", WalCoverageProbeLsn = "0/1F00000",
            WalCoverageSegment = "000000010000000000000001", Tablespaces = [], ProviderMetadataSha256 = new string('a', 64)
        }).ToArray();
        return new ManifestV2
        {
            Format = "citus-manager-backup", FormatVersion = 2, BackupId = Guid.Parse("11111111-1111-1111-1111-111111111111"),
            OperationKind = "ClusterRecoveryPoint", Engine = "PhysicalPitr", ConsistencyClass = "ClusterRestorePoint", CreatedAt = DateTimeOffset.Parse("2026-08-22T01:00:00Z"),
            Cluster = new() { ClusterId = Guid.Parse("22222222-2222-2222-2222-222222222222"), Name = "production", PostgresMajor = 18, CitusVersion = "14.2.0", DatabaseName = "appdb", TopologyFingerprint = "sha256:" + new string('b', 64), TopologySnapshot = new() { Coordinator = emptyObject, Nodes = [], DistributedTables = [], ReferenceTables = [], ColocationGroups = [] } },
            RecoveryPoint = new() { Name = "cm_point", CoordinatorLsn = "0/1EA2808", CreatedAt = DateTimeOffset.Parse("2026-08-22T01:00:00Z") },
            RecoverySet = new() { MandatoryGroupCount = nodeCount, CoveredGroupCount = nodeCount, Complete = true, Nodes = nodes },
            Artifacts = [new() { Kind = "ProviderInfo", Path = "provider/info.json.enc", SizeBytes = 42, Sha256 = new string('c', 64), RequiredForRestore = false }],
            Validation = new() { PreflightPassed = true, WalCoveragePassed = true, ArtifactValidationPassed = true },
            Compatibility = new() { PhysicalRestoreRequiresSamePostgresMajor = true, RequiredPostgresMajor = 18, RequiredCitusVersion = "14.2.0", RequiredAgentMinimumVersion = "1.0.0" },
            Security = new() { ManifestKeyId = "manifest-key", ManifestKeyVersion = 3, ArtifactEncryptionKeyId = "artifact-key", ContainsSecrets = false },
            Signature = new() { Algorithm = "HMAC-SHA256", Value = string.Empty }
        };
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    private sealed class TestKeyResolver(byte[] key) : IManifestKeyResolver
    {
        public bool TryResolve(string keyId, int keyVersion, out byte[] resolved) { resolved = key.ToArray(); return keyId == "manifest-key" && keyVersion == 3; }
    }
    private sealed class SharedKeyResolver(byte[] key) : IManifestKeyResolver
    {
        public bool TryResolve(string keyId, int keyVersion, out byte[] resolved) { resolved = key; return keyId == "manifest-key" && keyVersion == 3; }
    }
    private sealed class FixtureSecretProtector : IBackupSecretProtector
    {
        public string Protect(string value) => throw new NotSupportedException(); public string Unprotect(string protectedValue) => throw new NotSupportedException();
        public string ProtectBytes(ReadOnlySpan<byte> value) => throw new NotSupportedException();
        public byte[] UnprotectBytes(string protectedValue) => protectedValue == "fixture-v1-data-key" ? Enumerable.Range(0, 32).Select(x => (byte)x).ToArray() : throw new InvalidOperationException();
    }
}
