using System.Text.Json;
using CitusManager.Services;
using CitusManager.Services.Manifests;
using Xunit;

namespace CitusManager.Tests;

public sealed class CompatibilityMatrixTests
{
    private static readonly string Root = FindRoot();
    private static readonly string JsonPath = Path.Combine(Root, "docs", "backup-restore", "compatibility-matrix.json");
    private static readonly string MarkdownPath = Path.Combine(Root, "docs", "backup-restore", "compatibility-matrix.md");
    private static readonly HashSet<string> Levels =
    [
        "live-end-to-end-tested", "integration-relational-tested",
        "deterministic-simulated-control-plane-tested", "parser-contract-unit-tested",
        "implemented-not-environment-validated", "unsupported-rejected"
    ];

    [Fact]
    public void Matrix_schema_claims_and_provenance_are_exact_and_local()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(JsonPath));
        var root = document.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        var rows = root.GetProperty("rows").EnumerateArray().ToArray();
        Assert.NotEmpty(rows);
        Assert.Equal(rows.Length, rows.Select(RowId).Distinct(StringComparer.Ordinal).Count());

        var forbidden = new[] { "all versions", "any version", "mọi version", "every version", "*.*" };
        var json = File.ReadAllText(JsonPath);
        var markdown = File.ReadAllText(MarkdownPath);
        Assert.All(forbidden, claim =>
        {
            Assert.DoesNotContain(claim, json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(claim, markdown, StringComparison.OrdinalIgnoreCase);
        });

        foreach (var row in rows)
        {
            var id = RowId(row);
            Assert.Matches("^[a-z0-9]+(?:-[a-z0-9]+)*$", id);
            Assert.Contains(row.GetProperty("evidenceLevel").GetString()!, Levels);
            foreach (var required in new[] { "component", "combination", "status", "scope", "limitations" })
                Assert.False(string.IsNullOrWhiteSpace(row.GetProperty(required).GetString()));
            Assert.Contains($"`{id}`", markdown, StringComparison.Ordinal);

            var provenance = row.GetProperty("provenance").EnumerateArray().Select(x => x.GetString()!).ToArray();
            Assert.NotEmpty(provenance);
            foreach (var reference in provenance)
            {
                var parts = reference.Split('#', 2);
                var localPath = Path.GetFullPath(Path.Combine(Root, parts[0].Replace('/', Path.DirectorySeparatorChar)));
                Assert.StartsWith(Root, localPath, StringComparison.OrdinalIgnoreCase);
                Assert.True(File.Exists(localPath), $"Missing matrix provenance file: {parts[0]}");
                if (parts.Length == 2)
                    Assert.Contains(parts[1], File.ReadAllText(localPath), StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void Machine_readable_versions_and_hard_bounds_stay_synchronized_with_source()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(JsonPath));
        var rows = document.RootElement.GetProperty("rows").EnumerateArray()
            .ToDictionary(RowId, x => x.GetProperty("combination").GetString()!, StringComparer.Ordinal);

        Assert.Contains("net10.0", rows["runtime-manager-net10"], StringComparison.Ordinal);
        Assert.Contains("PostgreSQL 18.4", rows["control-db-pg18-4"], StringComparison.Ordinal);
        Assert.Contains("AWSSDK.EC2 4.0.90", rows["aws-ebs-sdk-contract"], StringComparison.Ordinal);
        Assert.Contains("Protocol schema 1", rows["agent-protocol-v1"], StringComparison.Ordinal);
        Assert.Contains(RecoveryScaleGuards.MaximumMandatoryGroups.ToString(), rows["hard-bounds"], StringComparison.Ordinal);

        var manifest = new ManifestReadLimits();
        Assert.Contains((manifest.MaxBytes / 1024 / 1024).ToString() + " MiB", rows["manifest-v2"], StringComparison.Ordinal);
        Assert.Contains(manifest.MaxNodes.ToString(), rows["manifest-v2"], StringComparison.Ordinal);
        Assert.Contains(manifest.MaxArtifacts.ToString(), rows["manifest-v2"], StringComparison.Ordinal);
    }

    private static string RowId(JsonElement row) => row.GetProperty("id").GetString()!;

    private static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "CitusManager.sln"))) return directory.FullName;
            directory = directory.Parent;
        }
        throw new DirectoryNotFoundException("Repository root was not found.");
    }
}
