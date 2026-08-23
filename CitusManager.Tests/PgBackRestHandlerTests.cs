using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CitusManager.Agent;
using CitusManager.Domain;
using CitusManager.Services;
using Xunit;

namespace CitusManager.Tests;

public sealed class PgBackRestHandlerTests
{
    [Theory]
    [InlineData(AgentProcessOperation.PgBackRestCheck, "--stanza=cluster-main|--repo=1|--log-level-console=error|check")]
    [InlineData(AgentProcessOperation.PgBackRestInfo, "--stanza=cluster-main|--repo=1|--output=json|--log-level-console=error|info")]
    [InlineData(AgentProcessOperation.PgBackRestBackupFull, "--stanza=cluster-main|--repo=1|--type=full|--log-level-console=info|backup")]
    [InlineData(AgentProcessOperation.PgBackRestBackupDifferential, "--stanza=cluster-main|--repo=1|--type=diff|--log-level-console=info|backup")]
    [InlineData(AgentProcessOperation.PgBackRestBackupIncremental, "--stanza=cluster-main|--repo=1|--type=incr|--log-level-console=info|backup")]
    [InlineData(AgentProcessOperation.PgBackRestVerify, "--stanza=cluster-main|--repo=1|--output=none|--log-level-console=error|verify")]
    public void Operations_build_exact_fixed_argv(AgentProcessOperation operation, string expected)
    {
        var runner = new SafeAgentProcessRunner(Options());
        var start = runner.BuildStartInfo(new(operation, "postgres-main", "repo-prod", "cluster-main"));
        Assert.False(start.UseShellExecute);
        Assert.Empty(start.Environment);
        Assert.Equal(expected, string.Join('|', start.ArgumentList));
    }

    [Fact]
    public void Version_uses_machine_readable_numeric_output()
    {
        var start = new SafeAgentProcessRunner(Options()).BuildStartInfo(
            new(AgentProcessOperation.PgBackRestVersion, "postgres-main"));
        Assert.Equal("version|--output=num", string.Join('|', start.ArgumentList));
        var fallback = new SafeAgentProcessRunner(Options()).BuildStartInfo(
            new(AgentProcessOperation.PgBackRestVersionText, "postgres-main"));
        Assert.Equal("version", string.Join('|', fallback.ArgumentList));
        Assert.Equal(new Version(2, 40), PgBackRestJobHandler.ParseTextVersion(
            FixtureBytes("pgbackrest-version-2.40.txt")));
        Assert.Throws<AgentJobValidationException>(() => PgBackRestJobHandler.ParseTextVersion(
            Encoding.UTF8.GetBytes("pgBackRest 2.40 extra")));
    }

    [Theory]
    [InlineData("../evil", "cluster-main")]
    [InlineData("repo-prod", "../../evil")]
    [InlineData("repo-prod;--config=/tmp/x", "cluster-main")]
    public void Hostile_or_unregistered_repository_and_stanza_are_rejected(string repository, string stanza)
    {
        var runner = new SafeAgentProcessRunner(Options());
        Assert.Throws<AgentProcessException>(() => runner.BuildStartInfo(
            new(AgentProcessOperation.PgBackRestInfo, "postgres-main", repository, stanza)));
    }

    [Fact]
    public async Task Read_only_agent_cannot_advertise_acquire_or_execute_backup()
    {
        var options = Options(allowBackup: false);
        Assert.Equal(["PostgreSqlIdentityRead", "PgBackRestRead"], BackupAgentClient.Capabilities(options));
        var storedCapabilities = JsonSerializer.Serialize(new[]
        {
            CitusManager.Contracts.BackupAgentCapability.PostgreSqlIdentityRead,
            CitusManager.Contracts.BackupAgentCapability.PgBackRestRead
        });
        Assert.True(BackupAgentProtocolRules.CanExecute(storedCapabilities,
            BackupAgentOperation.PgBackRestInfo));
        Assert.False(BackupAgentProtocolRules.CanExecute(storedCapabilities,
            BackupAgentOperation.PgBackRestBackup));
        Assert.DoesNotContain(BackupAgentOperation.PgBackRestBackup,
            BackupAgentProtocolRules.AllowedOperations(storedCapabilities));
        var starts = 0;
        var runner = new SafeAgentProcessRunner(options, _ => { starts++; return PowerShell("exit 0"); });
        await Assert.ThrowsAsync<AgentProcessException>(() => runner.RunAsync(new(
            AgentProcessOperation.PgBackRestBackupFull, "postgres-main", "repo-prod", "cluster-main"), CancellationToken.None));
        Assert.Equal(0, starts);
        var info = runner.BuildStartInfo(new(AgentProcessOperation.PgBackRestInfo,
            "postgres-main", "repo-prod", "cluster-main"));
        Assert.Contains("info", info.ArgumentList);
    }

    [Fact]
    public void PgBackRest_capability_configuration_must_be_coherent()
    {
        var baseline = Options();
        Assert.Throws<AgentProcessException>(() => new SafeAgentProcessRunner(new()
        {
            PostgreSqlExecutablePath = baseline.PostgreSqlExecutablePath,
            PgBackRestExecutablePath = baseline.PgBackRestExecutablePath,
            ExecutableRoots = baseline.ExecutableRoots, AllowedInstanceIds = baseline.AllowedInstanceIds,
            AllowPgBackRestRead = true
        }));
        Assert.Throws<AgentProcessException>(() => new SafeAgentProcessRunner(new()
        {
            PostgreSqlExecutablePath = baseline.PostgreSqlExecutablePath,
            PgBackRestExecutablePath = baseline.PgBackRestExecutablePath,
            ExecutableRoots = baseline.ExecutableRoots, AllowedInstanceIds = baseline.AllowedInstanceIds,
            AllowedStanzas = baseline.AllowedStanzas, PgBackRestRepositories = baseline.PgBackRestRepositories,
            AllowPgBackRestBackup = true
        }));
    }

    [Theory]
    [InlineData("pgbackrest-info-2.40.json")]
    [InlineData("pgbackrest-info-2.56.json")]
    public void Info_json_fixtures_parse_and_unknown_provider_fields_are_tolerated(string fixture)
    {
        var parsed = PgBackRestInfoParser.Parse(FixtureBytes(fixture), "cluster-main", 1);
        Assert.True(parsed.Healthy);
        Assert.True(parsed.EncryptionEnabled);
        var item = Assert.Single(parsed.Items);
        Assert.Equal("20260822-010203F", item.Label);
        Assert.Equal("full", item.Type);
        if (fixture.Contains("2.56", StringComparison.Ordinal))
        {
            Assert.Equal("0/1000028", item.LsnStart);
            Assert.Equal("0/2000050", item.LsnStop);
        }
    }

    [Theory]
    [InlineData("pgbackrest-info-selected-repo-cipher-missing.json")]
    [InlineData("pgbackrest-info-selected-repo-none.json")]
    [InlineData("pgbackrest-info-selected-repo-unknown-cipher.json")]
    public void Selected_repository_cipher_must_explicitly_prove_encryption(string fixture)
    {
        var parsed = PgBackRestInfoParser.Parse(FixtureBytes(fixture), "cluster-main", 1);
        Assert.False(parsed.EncryptionEnabled);
    }

    [Theory]
    [InlineData("pgbackrest-info-selected-repo-cipher-missing.json")]
    [InlineData("pgbackrest-info-selected-repo-none.json")]
    [InlineData("pgbackrest-info-selected-repo-unknown-cipher.json")]
    public async Task Required_encryption_job_rejects_unproven_selected_repository_cipher(string fixture)
    {
        var root = Path.Combine(Path.GetTempPath(), "pgbackrest-cipher-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new AgentDurableIdempotencyStore(Path.Combine(root, "receipts.json"));
            await store.InitializeAsync(CancellationToken.None);
            var options = Options();
            var runner = new SafeAgentProcessRunner(options, request => request.Operation switch
            {
                AgentProcessOperation.PgBackRestVersion => PowerShell("[Console]::Out.Write('2056000')"),
                AgentProcessOperation.PgBackRestInfo => PowerShell("[Console]::Out.Write('" +
                    Ps(Encoding.UTF8.GetString(FixtureBytes(fixture))) + "')"),
                _ => PowerShell("exit 9")
            });
            var agentId = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            using var document = JsonDocument.Parse("""
                {"instanceId":"postgres-main","repositoryId":"repo-prod","stanza":"cluster-main","minimumProviderVersion":"2.50","requiredEncryption":true}
                """);
            var job = new AgentJobEnvelopeV1(1, Guid.NewGuid(), "PgBackRestInfo", "cipher-job", "cipher-nonce",
                now, now.AddMinutes(10), now.AddMinutes(1), document.RootElement.Clone());
            await Assert.ThrowsAsync<AgentJobValidationException>(() => new PgBackRestJobHandler(
                agentId, runner, options, store).HandleAsync(agentId, "postgres-main", job, CancellationToken.None));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Info_json_rejects_duplicate_fields_depth_trailing_and_wrong_stanza()
    {
        Assert.Throws<AgentJobValidationException>(() => PgBackRestInfoParser.Parse(
            Encoding.UTF8.GetBytes("[{\"name\":\"cluster-main\",\"name\":\"evil\"}]"), "cluster-main", 1));
        Assert.ThrowsAny<Exception>(() => PgBackRestInfoParser.Parse(
            Encoding.UTF8.GetBytes("[{\"name\":\"cluster-main\"}] trailing"), "cluster-main", 1));
        var deep = "[{\"name\":\"cluster-main\",\"x\":" + new string('[', 40) + new string(']', 40) + "}]";
        Assert.ThrowsAny<Exception>(() => PgBackRestInfoParser.Parse(Encoding.UTF8.GetBytes(deep), "cluster-main", 1));
        Assert.Throws<AgentJobValidationException>(() => PgBackRestInfoParser.Parse(
            FixtureBytes("pgbackrest-info-2.40.json"), "other", 1));
    }

    [Theory]
    [InlineData("pgbackrest-progress-2.40.log", 2, 40, 37)]
    [InlineData("pgbackrest-progress-2.56.log", 2, 56, 100)]
    public void Versioned_progress_fixtures_are_bounded(string fixture, int major, int minor, int expected)
    {
        Assert.Equal(expected, PgBackRestProgressParser.Parse(new Version(major, minor),
            Encoding.UTF8.GetString(FixtureBytes(fixture))));
        Assert.Null(PgBackRestProgressParser.Parse(new Version(3, 0), "(100%)"));
        Assert.Null(PgBackRestProgressParser.Parse(new Version(2, 56), new string('x', 20_000)));
    }

    [Fact]
    public async Task Backup_requires_encryption_minimum_version_and_one_new_inventory_set()
    {
        var root = Path.Combine(Path.GetTempPath(), "pgbackrest-handler-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new AgentDurableIdempotencyStore(Path.Combine(root, "receipts.json"));
            await store.InitializeAsync(CancellationToken.None);
            var infoCalls = 0;
            var options = Options();
            var runner = new SafeAgentProcessRunner(options, request => request.Operation switch
            {
                AgentProcessOperation.PgBackRestVersion => PowerShell("[Console]::Out.Write('2056000')"),
                AgentProcessOperation.PgBackRestInfo => PowerShell("[Console]::Out.Write('" + Ps(
                    ++infoCalls == 1 ? EmptyInfo() : Encoding.UTF8.GetString(FixtureBytes("pgbackrest-info-2.56.json"))) + "')"),
                AgentProcessOperation.PgBackRestBackupFull => PowerShell("[Console]::Error.Write('(100%)')"),
                _ => PowerShell("exit 9")
            });
            var agentId = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            using var document = JsonDocument.Parse("""
                {"instanceId":"postgres-main","repositoryId":"repo-prod","stanza":"cluster-main","minimumProviderVersion":"2.50","requiredEncryption":true,"backupType":"full","expectedSystemIdentifier":"7312345678901234567","expectedTimelineId":1,"expectedPostgresMajor":18}
                """);
            var job = new AgentJobEnvelopeV1(1, Guid.NewGuid(), "PgBackRestBackup", "backup-1", "nonce-1",
                now, now.AddMinutes(10), now.AddMinutes(1), document.RootElement.Clone());
            var result = await new PgBackRestJobHandler(agentId, runner, options, store).HandleAsync(
                agentId, "postgres-main", job, CancellationToken.None);
            Assert.Equal("20260822-010203F", result.CreatedBackupLabel);
            Assert.Equal(100, result.ProgressPercent);
            Assert.True(result.EncryptionEnabled);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("2049000", "aes-256-cbc", "2.50", true)]
    [InlineData("2056000", "none", "2.50", true)]
    public async Task Minimum_version_and_encryption_policy_fail_closed(
        string installed, string cipher, string minimum, bool requiredEncryption)
    {
        var root = Path.Combine(Path.GetTempPath(), "pgbackrest-policy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new AgentDurableIdempotencyStore(Path.Combine(root, "receipts.json"));
            await store.InitializeAsync(CancellationToken.None);
            var options = Options();
            var runner = new SafeAgentProcessRunner(options, request => request.Operation switch
            {
                AgentProcessOperation.PgBackRestVersion => PowerShell("[Console]::Out.Write('" + installed + "')"),
                AgentProcessOperation.PgBackRestInfo => PowerShell("[Console]::Out.Write('" + Ps(EmptyInfo(cipher)) + "')"),
                _ => PowerShell("exit 9")
            });
            var agentId = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            using var document = JsonDocument.Parse("""
                {"instanceId":"postgres-main","repositoryId":"repo-prod","stanza":"cluster-main","minimumProviderVersion":"MIN","requiredEncryption":REQ}
                """.Replace("MIN", minimum, StringComparison.Ordinal).Replace("REQ", requiredEncryption ? "true" : "false", StringComparison.Ordinal));
            var job = new AgentJobEnvelopeV1(1, Guid.NewGuid(), "PgBackRestInfo", "info-1", "nonce-1",
                now, now.AddMinutes(10), now.AddMinutes(1), document.RootElement.Clone());
            await Assert.ThrowsAsync<AgentJobValidationException>(() => new PgBackRestJobHandler(
                agentId, runner, options, store).HandleAsync(agentId, "postgres-main", job, CancellationToken.None));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Pre_2_55_version_fallback_is_fixed_bounded_and_fixture_parsed()
    {
        var root = Path.Combine(Path.GetTempPath(), "pgbackrest-version-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new AgentDurableIdempotencyStore(Path.Combine(root, "receipts.json"));
            await store.InitializeAsync(CancellationToken.None);
            var options = Options();
            var runner = new SafeAgentProcessRunner(options, request => request.Operation switch
            {
                AgentProcessOperation.PgBackRestVersion => PowerShell("exit 31"),
                AgentProcessOperation.PgBackRestVersionText => PowerShell("[Console]::Out.Write('pgBackRest 2.40')"),
                AgentProcessOperation.PgBackRestInfo => PowerShell("[Console]::Out.Write('" + Ps(EmptyInfo()) + "')"),
                _ => PowerShell("exit 9")
            });
            var agentId = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            using var document = JsonDocument.Parse("""
                {"instanceId":"postgres-main","repositoryId":"repo-prod","stanza":"cluster-main","minimumProviderVersion":"2.40","requiredEncryption":true}
                """);
            var job = new AgentJobEnvelopeV1(1, Guid.NewGuid(), "PgBackRestInfo", "info-old", "nonce-old",
                now, now.AddMinutes(10), now.AddMinutes(1), document.RootElement.Clone());
            var result = await new PgBackRestJobHandler(agentId, runner, options, store).HandleAsync(
                agentId, "postgres-main", job, CancellationToken.None);
            Assert.Equal("2.40", result.ProviderVersion);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Manager_protocol_rejects_unknown_fields_and_accepts_nullable_profile_minimum()
    {
        using var valid = JsonDocument.Parse("""
            {"instanceId":"postgres-main","repositoryId":"repo-prod","stanza":"cluster-main","minimumProviderVersion":null,"requiredEncryption":true}
            """);
        BackupAgentProtocolService.ValidatePayload(BackupAgentOperation.PgBackRestInfo, 1, valid.RootElement);
        using var hostile = JsonDocument.Parse("""
            {"instanceId":"postgres-main","repositoryId":"repo-prod","stanza":"cluster-main","minimumProviderVersion":null,"requiredEncryption":true,"command":"whoami"}
            """);
        Assert.Throws<BackupAgentProtocolException>(() =>
            BackupAgentProtocolService.ValidatePayload(BackupAgentOperation.PgBackRestInfo, 1, hostile.RootElement));
    }

    [Fact]
    public void Manager_validates_exact_result_schema_binding_and_reconciliation()
    {
        var now = DateTimeOffset.UtcNow;
        const string payload = "{\"instanceId\":\"postgres-main\",\"repositoryId\":\"repo-prod\",\"stanza\":\"cluster-main\",\"minimumProviderVersion\":null,\"requiredEncryption\":true}";
        var job = new BackupAgentJob
        {
            Operation = BackupAgentOperation.PgBackRestInfo, PayloadSchemaVersion = 1,
            PayloadJson = payload, IssuedAt = now.AddMinutes(-1)
        };
        var instance = new BackupAgentInstance { InstanceId = "postgres-main" };
        var resultJson = $$"""
            {"schemaVersion":1,"instanceId":"postgres-main","repositoryId":"repo-prod","stanza":"cluster-main","providerVersion":"2.56.0","encryptionEnabled":true,"operation":"PgBackRestInfo","healthy":true,"verified":false,"createdBackupLabel":null,"createdBackupType":null,"progressPercent":null,"inventory":[{"label":"20260822-010203F","type":"full","startedAtUnixSeconds":1787360523,"stoppedAtUnixSeconds":1787360583,"archiveStart":null,"archiveStop":null,"lsnStart":null,"lsnStop":null,"hasError":false}],"missingExpected":[],"unknownExternal":["20260822-010203F"],"observedAt":"{{now:O}}"}
            """;
        using var valid = JsonDocument.Parse(resultJson);
        BackupAgentProtocolService.ValidateResult(job, instance, NodeOperationStatus.Succeeded,
            valid.RootElement, now.AddSeconds(1));
        using var inconsistent = JsonDocument.Parse(resultJson.Replace(
            "\"unknownExternal\":[\"20260822-010203F\"]", "\"unknownExternal\":[]", StringComparison.Ordinal));
        Assert.Throws<BackupAgentProtocolException>(() => BackupAgentProtocolService.ValidateResult(
            job, instance, NodeOperationStatus.Succeeded, inconsistent.RootElement, now.AddSeconds(1)));
        using var unknown = JsonDocument.Parse(resultJson[..^1] + ",\"rawLog\":\"secret\"}");
        Assert.Throws<BackupAgentProtocolException>(() => BackupAgentProtocolService.ValidateResult(
            job, instance, NodeOperationStatus.Succeeded, unknown.RootElement, now.AddSeconds(1)));
    }

    [Theory]
    [InlineData("exit 7", false, false)]
    [InlineData("Start-Sleep -Seconds 5", true, false)]
    [InlineData("$x='z' * 4096; while ($true) { [Console]::Out.Write($x) }", false, true)]
    public async Task Nonzero_timeout_and_output_limit_never_report_process_success(
        string script, bool timedOut, bool outputLimited)
    {
        var baseline = Options();
        var options = new AgentProcessSafetyOptions
        {
            PostgreSqlExecutablePath = baseline.PostgreSqlExecutablePath,
            PgBackRestExecutablePath = baseline.PgBackRestExecutablePath,
            AllowPgBackRestRead = true,
            AllowPgBackRestBackup = true,
            ExecutableRoots = baseline.ExecutableRoots, AllowedInstanceIds = baseline.AllowedInstanceIds,
            AllowedStanzas = baseline.AllowedStanzas, PgBackRestRepositories = baseline.PgBackRestRepositories,
            // PowerShell cold start can exceed 250ms on a loaded CI host before `exit 7` runs.
            // Keep a bounded timeout while leaving enough startup headroom for the nonzero-exit case.
            Timeout = TimeSpan.FromSeconds(1), OutputTailBytes = 256, MaximumOutputBytes = 1024
        };
        var runner = new SafeAgentProcessRunner(options, _ => PowerShell(script));
        var result = await runner.RunAsync(new(AgentProcessOperation.PgBackRestInfo,
            "postgres-main", "repo-prod", "cluster-main"), CancellationToken.None);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal(timedOut, result.TimedOut);
        Assert.Equal(outputLimited, result.OutputLimitExceeded);
    }

    [Fact]
    public void Inventory_reconciliation_reports_missing_unknown_and_never_infers_success()
    {
        var parsed = PgBackRestInfoParser.Parse(FixtureBytes("pgbackrest-info-2.56.json"), "cluster-main", 1);
        var labels = parsed.Items.Select(x => x.Label).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(["20260822-010203F"], labels.Except(["20250101-010101F"], StringComparer.Ordinal));
        Assert.Equal(["20250101-010101F"], new[] { "20250101-010101F" }.Except(labels, StringComparer.Ordinal));
    }

    [Fact]
    public void Diagnostics_redact_repository_secrets_and_local_paths()
    {
        var value = AgentDiagnosticRedactor.Redact("repo1-cipher-pass=secret /var/lib/pgbackrest C:\\repo\\secret");
        Assert.DoesNotContain("secret", value, StringComparison.Ordinal);
        Assert.DoesNotContain("/var/lib", value, StringComparison.Ordinal);
        Assert.DoesNotContain("C:\\repo", value, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Expire_builds_exact_set_argv_and_is_disabled_by_default()
    {
        var disabled = new SafeAgentProcessRunner(Options());
        Assert.Throws<AgentProcessException>(() => disabled.BuildStartInfo(new(AgentProcessOperation.PgBackRestExpire,
            "postgres-main", "repo-prod", "cluster-main", "20260822-010203F")));
        var enabled = new SafeAgentProcessRunner(Options(allowExpire: true));
        var start = enabled.BuildStartInfo(new(AgentProcessOperation.PgBackRestExpire,
            "postgres-main", "repo-prod", "cluster-main", "20260822-010203F"));
        Assert.Equal("--stanza=cluster-main|--repo=1|--set=20260822-010203F|--log-level-console=error|expire",
            string.Join('|', start.ArgumentList));
    }

    [Fact]
    public async Task Expire_is_exact_readback_verified_and_replay_idempotent()
    {
        var root = Path.Combine(Path.GetTempPath(), "pgbackrest-expire-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var store = new AgentDurableIdempotencyStore(Path.Combine(root, "receipts.json")); await store.InitializeAsync(default);
            using var signing = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var publicBytes = signing.ExportSubjectPublicKeyInfo(); var keyId = Convert.ToHexStringLower(SHA256.HashData(publicBytes));
            var publicPem = PemEncoding.WriteString("PUBLIC KEY", publicBytes);
            var expireCalls = 0; var infoCalls = 0; var options = Options(allowExpire: true, publicKey: publicPem);
            var runner = new SafeAgentProcessRunner(options, request => request.Operation switch
            {
                AgentProcessOperation.PgBackRestVersion => PowerShell("[Console]::Out.Write('2056000')"),
                AgentProcessOperation.PgBackRestInfo => PowerShell("[Console]::Out.Write('" + Ps(++infoCalls == 1
                    ? Encoding.UTF8.GetString(FixtureBytes("pgbackrest-info-2.56.json")) : EmptyInfo()) + "')"),
                AgentProcessOperation.PgBackRestExpire => PowerShell("exit " + (expireCalls++ == 0 ? "0" : "9")),
                _ => PowerShell("exit 9")
            });
            var agent = Guid.NewGuid(); var now = DateTimeOffset.UtcNow; var expires = now.AddMinutes(10);
            const string plan = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
            const string inventory = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";
            const string authorizationHash = "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC";
            var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('|', "postgres-main",
                "repo-prod", "cluster-main", "20260822-010203F", plan, inventory, authorizationHash))));
            var canonical = string.Join('|', keyId, 1, "retention-expiration", digest,
                now.ToUniversalTime().ToString("O"), expires.ToUniversalTime().ToString("O"));
            var auth = new CitusManager.Contracts.RetentionExpirationAuthorizationV1(keyId, 1, "retention-expiration", digest,
                now, expires, Convert.ToBase64String(signing.SignData(Encoding.UTF8.GetBytes(canonical), HashAlgorithmName.SHA256)));
            var payload = JsonSerializer.SerializeToElement(new CitusManager.Contracts.PgBackRestExpirePayloadV1("postgres-main",
                "repo-prod", "cluster-main", "2.50", true, ["20260822-010203F"], plan, inventory, authorizationHash, auth));
            var job = new AgentJobEnvelopeV1(1, Guid.NewGuid(), "PgBackRestExpire", "expire-1", "nonce-expire-1", now,
                expires, now.AddMinutes(1), payload);
            var handler = new PgBackRestJobHandler(agent, runner, options, store);
            Assert.True((await handler.HandleAsync(agent, "postgres-main", job, default)).Verified);
            Assert.True((await handler.HandleAsync(agent, "postgres-main", job, default)).Verified);
            Assert.Equal(1, expireCalls);
        }
        finally { Directory.Delete(root, true); }
    }

    private static AgentProcessSafetyOptions Options(bool allowBackup = true, bool allowExpire = false, string? publicKey = null) => new()
    {
        PostgreSqlExecutablePath = PowerShellPath(), PgBackRestExecutablePath = PowerShellPath(),
        AllowPgBackRestRead = true, AllowPgBackRestBackup = allowBackup, AllowPgBackRestExpire = allowExpire,
        RestoreAuthorizationPublicKeyPem = publicKey,
        ExecutableRoots = [Path.GetDirectoryName(PowerShellPath())!], AllowedInstanceIds = ["postgres-main"],
        AllowedStanzas = ["cluster-main"], PgBackRestRepositories = [new("repo-prod", 1, true)],
        OutputTailBytes = 4096, MaximumOutputBytes = 8_388_608, Timeout = TimeSpan.FromSeconds(10)
    };
    private static string EmptyInfo(string cipher = "aes-256-cbc") => "[{\"name\":\"cluster-main\",\"cipher\":\"" + cipher + "\",\"status\":{\"code\":0},\"repo\":[{\"key\":1,\"cipher\":\"" + cipher + "\",\"status\":{\"code\":0}}],\"backup\":[]}]";
    private static string Ps(string value) => value.Replace("'", "''", StringComparison.Ordinal);
    private static ProcessStartInfo PowerShell(string script) => new()
    {
        FileName = PowerShellPath(), UseShellExecute = false, RedirectStandardOutput = true,
        RedirectStandardError = true, CreateNoWindow = true,
        ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", script }
    };
    private static string PowerShellPath() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
        "WindowsPowerShell", "v1.0", "powershell.exe");
    private static byte[] FixtureBytes(string name)
    {
        var assembly = Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream("CitusManager.Tests.Fixtures." + name)
            ?? throw new InvalidOperationException(name);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }
}
