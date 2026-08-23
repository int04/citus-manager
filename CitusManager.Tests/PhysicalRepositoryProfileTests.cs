using System.Text.Json;
using System.Text.Json.Serialization;
using CitusManager.Contracts;
using CitusManager.Domain;
using CitusManager.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CitusManager.Tests;

public sealed class PhysicalRepositoryProfileTests
{
    [Theory]
    [InlineData(RepositoryManagementMode.ExternalRetention, true)]
    [InlineData(RepositoryManagementMode.ExternalRetention, false)]
    [InlineData(RepositoryManagementMode.ManagerControlled, true)]
    [InlineData(RepositoryManagementMode.ManagerControlled, false)]
    public void Valid_pgbackrest_profile_accepts_both_management_modes_and_encryption_requirements(
        RepositoryManagementMode mode, bool requiredEncryption)
    {
        var result = PhysicalRepositoryProfileRules.ValidateAndNormalize(ValidRequest() with
        {
            ManagementMode = mode,
            RequiredEncryption = requiredEncryption
        }, isCreate: true);

        Assert.Equal("PgBackRest", result.Provider);
        Assert.Equal("repo-prod", result.RepositoryId);
        Assert.Equal(mode, result.ManagementMode);
        Assert.Equal(requiredEncryption, result.RequiredEncryption);
    }

    [Fact]
    public void Secret_or_raw_configuration_fields_fail_closed_during_json_binding_validation()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        var request = JsonSerializer.Deserialize<SavePhysicalRepositoryProfileRequest>(
            """
            {
              "name":"production",
              "provider":"PgBackRest",
              "repositoryId":"repo-prod",
              "stanzaNamingRule":"citus-{clusterId}-{role}-{groupId}",
              "managementMode":"ExternalRetention",
              "cipherPass":"must-never-enter-control-plane"
            }
            """, options)!;

        Assert.Contains("cipherPass", request.UnsupportedFields!.Keys);
        Assert.Throws<ArgumentException>(() =>
            PhysicalRepositoryProfileRules.ValidateAndNormalize(request, isCreate: true));
    }

    [Fact]
    public void Unknown_provider_and_path_like_identifiers_are_rejected()
    {
        Assert.Throws<ArgumentException>(() => PhysicalRepositoryProfileRules.ValidateAndNormalize(
            ValidRequest() with { Provider = "CustomShell" }, isCreate: true));
        Assert.Throws<ArgumentException>(() => PhysicalRepositoryProfileRules.ValidateAndNormalize(
            ValidRequest() with { RepositoryId = "../../repo" }, isCreate: true));
        Assert.Throws<ArgumentException>(() => PhysicalRepositoryProfileRules.ValidateAndNormalize(
            ValidRequest() with { StanzaNamingRule = "../{clusterId}-{role}-{groupId}" }, isCreate: true));
        Assert.Throws<ArgumentException>(() => PhysicalRepositoryProfileRules.ValidateAndNormalize(
            ValidRequest() with { StanzaNamingRule = "citus-{clusterId}-{role}-{command}" }, isCreate: true));
    }

    [Fact]
    public void Stanza_mapping_is_deterministic_bounded_and_allowlisted()
    {
        var clusterId = Guid.Parse("11111111-2222-3333-4444-555555555555");

        var stanza = PhysicalRepositoryProfileRules.ResolveStanza(
            "citus-{clusterId}-{role}-{groupId}", clusterId, "worker", 42);

        Assert.Equal("citus-11111111222233334444555555555555-worker-42", stanza);
        Assert.DoesNotContain('/', stanza);
        Assert.InRange(stanza.Length, 1, 64);
        Assert.Throws<ArgumentException>(() => PhysicalRepositoryProfileRules.ResolveStanza(
            "citus-{clusterId}-{role}-{groupId}", clusterId, "../../worker", 42));
    }

    [Fact]
    public void Optimistic_concurrency_rejects_stale_version()
    {
        PhysicalRepositoryProfileRules.ValidateExpectedVersion(actual: 7, expected: 7);
        Assert.Throws<DbUpdateConcurrencyException>(() =>
            PhysicalRepositoryProfileRules.ValidateExpectedVersion(actual: 8, expected: 7));
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public void Disable_or_delete_is_blocked_by_policy_or_active_run(
        bool activePolicy, bool activeRun, bool anyPolicy)
    {
        Assert.Throws<InvalidOperationException>(() =>
            PhysicalRepositoryProfileRules.EnsureReferenceMutationAllowed(activePolicy, activeRun, anyPolicy));
    }

    [Fact]
    public void Active_run_snapshot_reference_survives_later_policy_changes()
    {
        var profileId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var snapshot = new BackupPolicySnapshot(
            Domain.BackupScheduleUnit.Day, 1, 3, 30, 3, 30, true, 1024, [], [],
            Engine: Domain.BackupEngine.PhysicalPitr,
            PhysicalRepository: new PhysicalRepositoryProfileSnapshot(
                profileId, 4, "PgBackRest", "repo-prod", "citus-{clusterId}-{role}-{groupId}",
                RepositoryManagementMode.ExternalRetention, "2.50", true));
        var json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.True(PhysicalRepositoryProfileRules.SnapshotReferencesProfile(json, profileId));
        Assert.False(PhysicalRepositoryProfileRules.SnapshotReferencesProfile(json, Guid.NewGuid()));
        Assert.True(PhysicalRepositoryProfileRules.SnapshotReferencesProfile("{broken", Guid.NewGuid()));
    }

    [Fact]
    public void Safe_response_contract_has_no_secret_or_execution_surface()
    {
        var propertyNames = typeof(PhysicalRepositoryProfileResponse).GetProperties()
            .Select(property => property.Name).ToArray();
        var forbidden = new[]
        {
            "Secret", "Password", "Credential", "Cipher", "AccessKey", "Config", "Command",
            "Argv", "Executable", "LocalPath", "ConnectionString"
        };

        Assert.DoesNotContain(propertyNames, name => forbidden.Any(fragment =>
            name.Contains(fragment, StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(12, propertyNames.Length);
    }

    [Fact]
    public void Default_ui_serialization_preserves_management_mode_as_enum_name()
    {
        var response = new PhysicalRepositoryProfileResponse(
            Guid.NewGuid(), "Production", "PgBackRest", "repo-prod",
            "citus-{clusterId}-{role}-{groupId}", RepositoryManagementMode.ExternalRetention,
            "2.50", true, true, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

        var json = JsonSerializer.Serialize(response);

        Assert.Contains("\"ManagementMode\":\"ExternalRetention\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"ManagementMode\":0", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Snapshot_is_immutable_and_resolves_stanza_from_captured_rule()
    {
        var profile = new PhysicalRepositoryProfile
        {
            Id = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"),
            Name = "Production",
            Provider = "PgBackRest",
            RepositoryId = "repo-prod",
            StanzaNamingRule = "citus-{clusterId}-{role}-{groupId}",
            ManagementMode = RepositoryManagementMode.ExternalRetention,
            MinimumProviderVersion = "2.50.1",
            RequiredEncryption = true,
            IsEnabled = true,
            Version = 4
        };

        var snapshot = PhysicalRepositoryProfileRules.CreateSnapshot(profile);
        profile.RepositoryId = "changed";
        profile.StanzaNamingRule = "changed-{clusterId}-{role}-{groupId}";
        profile.Version = 5;

        Assert.Equal("repo-prod", snapshot.RepositoryId);
        Assert.Equal(4, snapshot.ProfileVersion);
        Assert.Equal("citus-11111111222233334444555555555555-coordinator-0",
            snapshot.ResolveStanza(Guid.Parse("11111111-2222-3333-4444-555555555555"), "coordinator", 0));
    }

    private static SavePhysicalRepositoryProfileRequest ValidRequest() => new()
    {
        Name = "Production repository",
        Provider = "PgBackRest",
        RepositoryId = "repo-prod",
        StanzaNamingRule = "citus-{clusterId}-{role}-{groupId}",
        ManagementMode = RepositoryManagementMode.ExternalRetention,
        MinimumProviderVersion = "2.50.1",
        RequiredEncryption = true,
        IsEnabled = true,
        Version = 0
    };
}
