using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Runtime.InteropServices;
using CitusManager.Agent;
using Xunit;

namespace CitusManager.Tests;

public sealed class PhysicalRestoreAgentHandlerTests
{
    private static readonly Guid AgentId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    [Fact]
    public void Destructive_capabilities_default_false() =>
        Assert.DoesNotContain(BackupAgentClient.Capabilities(BaseOptions(Path.GetTempPath(), PublicPem())), x => x.StartsWith("PhysicalRestore", StringComparison.Ordinal));

    [Fact]
    public void Restore_argv_binds_exact_set_repo_stanza_target_and_never_latest()
    {
        var root = Temp();
        try
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var options = Options(root, key.ExportSubjectPublicKeyInfoPem());
            var runner = new SafeAgentProcessRunner(options);
            var request = new AgentProcessRequest(AgentProcessOperation.PhysicalPgBackRestRestore, "pg-main", "repo-b", "main",
                "20260822-010203F", ServiceId: "postgres-main", DataDirectory: Path.Combine(root, "data"),
                RecoveryTargetName: "cmrp_exact_target", TablespaceMappingIds: ["ts-1"]);
            var info = runner.BuildStartInfo(request);
            var argv = info.ArgumentList.ToArray();
            Assert.Contains("--set=20260822-010203F", argv);
            Assert.Contains("--repo=2", argv);
            Assert.Contains("--stanza=main", argv);
            Assert.Contains("--type=name", argv);
            Assert.Contains("--target=cmrp_exact_target", argv);
            Assert.Contains("--target-action=pause", argv);
            Assert.DoesNotContain(argv, x => x.Contains("latest", StringComparison.OrdinalIgnoreCase));
            Assert.False(info.UseShellExecute);
            Assert.Empty(info.Arguments);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(14)] [InlineData(15)] [InlineData(16)] [InlineData(17)] [InlineData(18)]
    public void PostgreSql_14_to_18_recovery_configuration_is_fixed_and_pauses(int major)
    {
        var root = Temp();
        try
        {
            var data = Path.Combine(root, "data"); Directory.CreateDirectory(data);
            var target = Target(root, major);
            PhysicalRestorePathSafety.WriteRecoveryConfiguration(target, "cmrp_exact_target", major);
            var text = File.ReadAllText(Path.Combine(data, "citus_manager_recovery.conf"));
            Assert.Equal($"recovery_target_name = 'cmrp_exact_target'{Environment.NewLine}recovery_target_action = 'pause'{Environment.NewLine}", text);
            Assert.True(File.Exists(Path.Combine(data, "recovery.signal")));
            Assert.Contains("include_if_exists = 'citus_manager_recovery.conf'", File.ReadAllText(Path.Combine(data, "postgresql.auto.conf")), StringComparison.Ordinal);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("")]
    [InlineData("shared_preload_libraries = 'citus'\n")]
    [InlineData("# operator setting\nmax_connections = 200")]
    public void Existing_safe_auto_configuration_is_preserved_and_fixed_include_is_appended(string original)
    {
        var root = Temp();
        try
        {
            var data = Path.Combine(root, "data"); Directory.CreateDirectory(data);
            var path = Path.Combine(data, "postgresql.auto.conf");
            File.WriteAllText(path, original, new UTF8Encoding(false));
            var originalBytes = File.ReadAllBytes(path);
            PhysicalRestorePathSafety.WriteRecoveryConfiguration(Target(root, 14), "cmrp_exact_target", 14);
            var actual = File.ReadAllBytes(path);
            Assert.True(actual.AsSpan(0, originalBytes.Length).SequenceEqual(originalBytes));
            Assert.Contains("include_if_exists = 'citus_manager_recovery.conf'", Encoding.UTF8.GetString(actual), StringComparison.Ordinal);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("recovery_target_lsn = '0/1'\n")]
    [InlineData("recovery_target_name = 'old_target'\n")]
    [InlineData("recovery_target_action = 'promote'\n")]
    [InlineData("include = 'citus_manager_recovery.conf'\n")]
    public void Conflicting_existing_auto_configuration_is_rejected_before_mutation(string content)
    {
        var root = Temp();
        try
        {
            var data = Path.Combine(root, "data"); Directory.CreateDirectory(data);
            File.WriteAllText(Path.Combine(data, "postgresql.auto.conf"), content);
            Assert.Throws<AgentProcessException>(() => PhysicalRestorePathSafety.WriteRecoveryConfiguration(Target(root, 14), "cmrp_exact_target", 14));
            Assert.False(File.Exists(Path.Combine(data, "recovery.signal")));
            Assert.False(File.Exists(Path.Combine(data, "citus_manager_recovery.conf")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Oversize_or_linked_auto_configuration_is_rejected_before_mutation()
    {
        var root = Temp();
        try
        {
            var data = Path.Combine(root, "data"); Directory.CreateDirectory(data);
            var auto = Path.Combine(data, "postgresql.auto.conf");
            using (var stream = new FileStream(auto, FileMode.CreateNew, FileAccess.Write)) stream.SetLength(1_048_577);
            Assert.Throws<AgentProcessException>(() => PhysicalRestorePathSafety.WriteRecoveryConfiguration(Target(root, 14), "cmrp_exact_target", 14));
            File.Delete(auto);
            var source = Path.Combine(root, "linked-source"); File.WriteAllText(source, "max_connections = 100\n");
            try { File.CreateSymbolicLink(auto, source); }
            catch (Exception) { return; }
            Assert.Throws<AgentProcessException>(() => PhysicalRestorePathSafety.WriteRecoveryConfiguration(Target(root, 14), "cmrp_exact_target", 14));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Existing_auto_configuration_crash_boundaries_preserve_or_atomically_replace_original()
    {
        foreach (var boundary in new[] { "auto-temp-flushed", "before-auto-replace", "auto-replaced" })
        {
            var root = Temp();
            try
            {
                var data = Path.Combine(root, "data"); Directory.CreateDirectory(data);
                var auto = Path.Combine(data, "postgresql.auto.conf");
                const string original = "max_connections = 200\n";
                File.WriteAllText(auto, original, new UTF8Encoding(false));
                Assert.Throws<IOException>(() => PhysicalRestorePathSafety.WriteRecoveryConfiguration(
                    Target(root, 14), "cmrp_exact_target", 14, stage => { if (stage == boundary) throw new IOException("simulated crash boundary"); }));
                var text = File.ReadAllText(auto);
                if (boundary == "auto-replaced") Assert.Contains("citus_manager_recovery.conf", text, StringComparison.Ordinal);
                else Assert.Equal(original, text);
                Assert.Empty(Directory.GetFiles(data, ".citus-manager-auto-*.tmp"));
            }
            finally { Directory.Delete(root, true); }
        }
    }

    [Theory]
    [InlineData("include-created")]
    [InlineData("signal-created")]
    [InlineData("auto-created")]
    public void New_auto_configuration_crash_boundaries_leave_fail_closed_non_replayable_evidence(string boundary)
    {
        var root = Temp();
        try
        {
            var data = Path.Combine(root, "data"); Directory.CreateDirectory(data);
            Assert.Throws<IOException>(() => PhysicalRestorePathSafety.WriteRecoveryConfiguration(
                Target(root, 14), "cmrp_exact_target", 14, stage => { if (stage == boundary) throw new IOException("simulated crash boundary"); }));
            Assert.True(File.Exists(Path.Combine(data, "citus_manager_recovery.conf")));
            Assert.Throws<AgentProcessException>(() =>
                PhysicalRestorePathSafety.WriteRecoveryConfiguration(Target(root, 14), "cmrp_exact_target", 14));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Agent_accepts_only_one_public_ECDSA_SPKI_PEM_and_never_a_signing_private_key()
    {
        var root = Temp();
        try
        {
            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var rsa = RSA.Create(2048);
            var publicPem = ecdsa.ExportSubjectPublicKeyInfoPem();
            _ = HandlerWithKey(root, publicPem);
            foreach (var invalid in new[]
            {
                ecdsa.ExportPkcs8PrivateKeyPem(), ecdsa.ExportECPrivateKeyPem(),
                publicPem + publicPem, publicPem + "not-whitespace", rsa.ExportSubjectPublicKeyInfoPem(),
                publicPem.Replace("PUBLIC KEY", "EC PUBLIC KEY", StringComparison.Ordinal)
            })
            {
                Assert.Throws<AgentJobValidationException>(() => HandlerWithKey(root, invalid));
                Assert.Throws<AgentProcessException>(() => new SafeAgentProcessRunner(Options(root, invalid)));
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Windows_hardlinked_auto_configuration_is_rejected_when_link_identity_is_detectable()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Temp();
        try
        {
            var data = Path.Combine(root, "data"); Directory.CreateDirectory(data);
            var source = Path.Combine(root, "source-auto.conf"); File.WriteAllText(source, "max_connections = 100\n");
            var auto = Path.Combine(data, "postgresql.auto.conf");
            Assert.True(CreateHardLink(auto, source, IntPtr.Zero));
            Assert.Throws<AgentProcessException>(() => PhysicalRestorePathSafety.WriteRecoveryConfiguration(Target(root, 14), "cmrp_exact_target", 14));
            Assert.False(File.Exists(Path.Combine(data, "recovery.signal")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Signed_mutation_records_success_and_exact_replay_does_not_mutate_again()
    {
        var root = Temp();
        try
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var store = await Store(root);
            var executor = new FakeExecutor();
            var options = Options(root, key.ExportSubjectPublicKeyInfoPem());
            var job = Job(key, options, PhysicalRestoreAgentOperation.StopInstance);
            var handler = new PhysicalRestoreJobHandler(AgentId, options, store, executor);
            var first = await handler.HandleAsync(AgentId, "pg-main", job, CancellationToken.None);
            var replay = await handler.HandleAsync(AgentId, "pg-main", job, CancellationToken.None);
            Assert.True(first.MutationCommitted);
            Assert.Equal(first, replay);
            Assert.Equal(1, executor.Mutations);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Cross_cluster_pre_restore_and_restored_source_identities_are_distinct_and_observation_uses_source()
    {
        var root = Temp();
        try
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var options = Options(root, key.ExportSubjectPublicKeyInfoPem());
            var job = Job(key, options, PhysicalRestoreAgentOperation.ObserveRecoveryTarget);
            var result = await new PhysicalRestoreJobHandler(AgentId, options, await Store(root), new FakeExecutor())
                .HandleAsync(AgentId, "pg-main", job, CancellationToken.None);
            Assert.False(result.MutationCommitted);
            Assert.Equal("7777777777777777777", result.PreRestoreSystemIdentifier);
            Assert.Equal("8888888888888888888", result.RestoredSystemIdentifier);
            Assert.Equal("8888888888888888888", result.SystemIdentifier);
            Assert.True(result.TargetReached);
            Assert.True(result.Paused);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Swapped_pre_restore_identity_or_wrong_post_restore_observation_is_rejected()
    {
        var root = Temp();
        try
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var options = Options(root, key.ExportSubjectPublicKeyInfoPem());
            var original = Job(key, options, PhysicalRestoreAgentOperation.ObserveRecoveryTarget);
            var swapped = Resign(key, original, payload => payload with
            {
                PreRestoreSystemIdentifier = payload.RestoredSystemIdentifier,
                RestoredSystemIdentifier = payload.PreRestoreSystemIdentifier
            });
            await Assert.ThrowsAsync<AgentJobValidationException>(() =>
                new PhysicalRestoreJobHandler(AgentId, options, awaitNewStore(root), new FakeExecutor())
                    .HandleAsync(AgentId, "pg-main", swapped, CancellationToken.None));

            var wrongObservation = new PhysicalRestoreObservation(true, true,
                "7777777777777777777", 2, 14);
            await Assert.ThrowsAsync<AgentJobValidationException>(() =>
                new PhysicalRestoreJobHandler(AgentId, options, awaitNewStore(root), new FakeExecutor(observation: wrongObservation))
                    .HandleAsync(AgentId, "pg-main", original, CancellationToken.None));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Crash_after_intent_never_replays_and_signals_recovery_required()
    {
        var root = Temp();
        try
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var path = Path.Combine(root, "receipts");
            var store = new AgentDurableIdempotencyStore(path); await store.InitializeAsync(CancellationToken.None);
            var options = Options(root, key.ExportSubjectPublicKeyInfoPem());
            var job = Job(key, options, PhysicalRestoreAgentOperation.RestoreBackupSet);
            var failing = new FakeExecutor(fail: true);
            await Assert.ThrowsAsync<PhysicalRestoreRecoveryRequiredException>(() =>
                new PhysicalRestoreJobHandler(AgentId, options, store, failing).HandleAsync(AgentId, "pg-main", job, CancellationToken.None));
            Assert.Equal(1, failing.Mutations);
            var restarted = new FakeExecutor();
            await Assert.ThrowsAsync<PhysicalRestoreRecoveryRequiredException>(() =>
                new PhysicalRestoreJobHandler(AgentId, options, new AgentDurableIdempotencyStore(path), restarted)
                    .HandleAsync(AgentId, "pg-main", job, CancellationToken.None));
            Assert.Equal(0, restarted.Mutations);

            var reauthorized = Reauthorize(key, job);
            await Assert.ThrowsAsync<PhysicalRestoreRecoveryRequiredException>(() =>
                new PhysicalRestoreJobHandler(AgentId, options, new AgentDurableIdempotencyStore(path), restarted)
                    .HandleAsync(AgentId, "pg-main", reauthorized, CancellationToken.None));
            Assert.Equal(0, restarted.Mutations);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Cancellation_before_intent_is_retryable_but_after_intent_is_recovery_required()
    {
        var root = Temp();
        try
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var options = Options(root, key.ExportSubjectPublicKeyInfoPem());
            var beforeJob = Job(key, options, PhysicalRestoreAgentOperation.StopInstance);
            using var before = new CancellationTokenSource(); before.Cancel();
            var beforeExecutor = new FakeExecutor();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new PhysicalRestoreJobHandler(AgentId, options,
                awaitNewStore(root), beforeExecutor).HandleAsync(AgentId, "pg-main", beforeJob, before.Token));
            Assert.Equal(0, beforeExecutor.Mutations);

            var afterJob = Job(key, options, PhysicalRestoreAgentOperation.StopInstance);
            var afterExecutor = new FakeExecutor(cancel: true);
            await Assert.ThrowsAsync<PhysicalRestoreRecoveryRequiredException>(() => new PhysicalRestoreJobHandler(AgentId, options,
                awaitNewStore(root), afterExecutor).HandleAsync(AgentId, "pg-main", afterJob, CancellationToken.None));
            Assert.Equal(1, afterExecutor.Mutations);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Promote_rejects_original_confirmation_and_requires_separate_barrier_token()
    {
        var root = Temp();
        try
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var options = Options(root, key.ExportSubjectPublicKeyInfoPem());
            var bad = Job(key, options, PhysicalRestoreAgentOperation.Promote, purpose: "confirmation");
            var store = await Store(root);
            await Assert.ThrowsAsync<AgentJobValidationException>(() =>
                new PhysicalRestoreJobHandler(AgentId, options, store, new FakeExecutor())
                    .HandleAsync(AgentId, "pg-main", bad, CancellationToken.None));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Wrong_plan_service_hash_token_or_operation_fails_before_mutation()
    {
        var root = Temp();
        try
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var options = Options(root, key.ExportSubjectPublicKeyInfoPem());
            var valid = Job(key, options, PhysicalRestoreAgentOperation.StopInstance);
            foreach (var payload in new[]
            {
                valid.Payload.Deserialize<PhysicalRestoreJobPayloadV1>()! with { PlanHash = new string('B', 64) },
                valid.Payload.Deserialize<PhysicalRestoreJobPayloadV1>()! with { ServiceId = "other" },
                valid.Payload.Deserialize<PhysicalRestoreJobPayloadV1>()! with { DataDirectoryHash = new string('A', 64) },
                valid.Payload.Deserialize<PhysicalRestoreJobPayloadV1>()! with { BackupSet = "latest" }
            })
            {
                var executor = new FakeExecutor();
                var changed = valid with { JobId = Guid.NewGuid(), Payload = JsonSerializer.SerializeToElement(payload, WebJson) };
                await Assert.ThrowsAsync<AgentJobValidationException>(() => new PhysicalRestoreJobHandler(AgentId, options,
                    awaitNewStore(root), executor).HandleAsync(AgentId, "pg-main", changed, CancellationToken.None));
                Assert.Equal(0, executor.Mutations);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Empty_root_unc_and_symlink_paths_fail_closed()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Throws<AgentProcessException>(() => PhysicalRestorePathSafety.Validate(new("pg", "svc", Path.GetPathRoot(Path.GetTempPath())!,
            Path.GetPathRoot(Path.GetTempPath())!, PostgresIdentityJobHandler.HashPath(Path.GetPathRoot(Path.GetTempPath())!), "7777777777777777777", 2, 14, [])));
        if (OperatingSystem.IsWindows())
            Assert.ThrowsAny<Exception>(() => PhysicalRestorePathSafety.Validate(new("pg", "svc", "\\\\server\\share", "\\\\server\\share\\data",
                PostgresIdentityJobHandler.HashPath("\\\\server\\share\\data"), "7777777777777777777", 2, 14, [])));
        var root = Temp();
        try
        {
            var actual = Path.Combine(root, "actual"); var link = Path.Combine(root, "link"); Directory.CreateDirectory(actual);
            try { Directory.CreateSymbolicLink(link, actual); }
            catch (Exception) { return; }
            Assert.Throws<AgentProcessException>(() => PhysicalRestorePathSafety.Validate(new("pg", "svc", root, Path.Combine(link, "data"),
                PostgresIdentityJobHandler.HashPath(Path.Combine(link, "data")), "7777777777777777777", 2, 14, [])));
        }
        finally { Directory.Delete(root, true); }
    }

    private static AgentJobEnvelopeV1 Job(ECDsa key, AgentProcessSafetyOptions options,
        PhysicalRestoreAgentOperation operation, string? purpose = null)
    {
        var target = options.PhysicalRestoreTargets.Single();
        var now = DateTimeOffset.UtcNow;
        var placeholder = new PhysicalRestoreAuthorizationV1(1, "auth-" + Guid.NewGuid().ToString("N"),
            purpose ?? (operation is PhysicalRestoreAgentOperation.Promote or PhysicalRestoreAgentOperation.Resume ? "barrier" : "confirmation"),
            operation.ToString(), new string('0', 64), now.AddSeconds(-1), now.AddMinutes(5), "x");
        var payload = new PhysicalRestoreJobPayloadV1(1, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1,
            new string('A', 64), AgentId, target.InstanceId, target.ServiceId, target.DataDirectoryHash,
            "7777777777777777777", 2, target.PostgresMajor,
            "8888888888888888888", 3, target.PostgresMajor, "repo-b", "main", "20260822-010203F",
            "cmrp_exact_target", ["ts-1"], placeholder);
        var digest = PhysicalRestoreJobHandler.BindingDigest(operation, payload);
        var auth = placeholder with { BindingDigest = digest };
        var canonical = string.Join('|', auth.SchemaVersion, auth.TokenId, auth.Purpose, auth.Operation, auth.BindingDigest,
            auth.IssuedAt.ToUniversalTime().ToString("O"), auth.ExpiresAt.ToUniversalTime().ToString("O"));
        auth = auth with { SignatureBase64 = Convert.ToBase64String(key.SignData(Encoding.UTF8.GetBytes(canonical), HashAlgorithmName.SHA256)) };
        var finalPayload = payload with { Authorization = auth };
        return new(1, Guid.NewGuid(), operation.ToString(), PhysicalRestoreJobHandler.ActionKey(operation, finalPayload), "nonce-" + Guid.NewGuid().ToString("N"),
            now.AddSeconds(-1), now.AddMinutes(5), now.AddMinutes(1), JsonSerializer.SerializeToElement(finalPayload, WebJson));
    }

    private static AgentJobEnvelopeV1 Reauthorize(ECDsa key, AgentJobEnvelopeV1 job)
    {
        var payload = job.Payload.Deserialize<PhysicalRestoreJobPayloadV1>(WebJson)!;
        var old = payload.Authorization;
        var auth = old with { TokenId = "auth-" + Guid.NewGuid().ToString("N"), SignatureBase64 = "x" };
        var canonical = string.Join('|', auth.SchemaVersion, auth.TokenId, auth.Purpose, auth.Operation, auth.BindingDigest,
            auth.IssuedAt.ToUniversalTime().ToString("O"), auth.ExpiresAt.ToUniversalTime().ToString("O"));
        auth = auth with { SignatureBase64 = Convert.ToBase64String(key.SignData(Encoding.UTF8.GetBytes(canonical), HashAlgorithmName.SHA256)) };
        return job with { JobId = Guid.NewGuid(), Nonce = "nonce-" + Guid.NewGuid().ToString("N"), Payload = JsonSerializer.SerializeToElement(payload with { Authorization = auth }, WebJson) };
    }

    private static AgentJobEnvelopeV1 Resign(ECDsa key, AgentJobEnvelopeV1 job,
        Func<PhysicalRestoreJobPayloadV1, PhysicalRestoreJobPayloadV1> change)
    {
        var payload = change(job.Payload.Deserialize<PhysicalRestoreJobPayloadV1>(WebJson)!);
        var auth = payload.Authorization with { TokenId = "auth-" + Guid.NewGuid().ToString("N"), SignatureBase64 = "x" };
        payload = payload with { Authorization = auth };
        auth = auth with { BindingDigest = PhysicalRestoreJobHandler.BindingDigest(
            Enum.Parse<PhysicalRestoreAgentOperation>(job.Operation), payload) };
        var canonical = string.Join('|', auth.SchemaVersion, auth.TokenId, auth.Purpose, auth.Operation,
            auth.BindingDigest, auth.IssuedAt.ToUniversalTime().ToString("O"), auth.ExpiresAt.ToUniversalTime().ToString("O"));
        auth = auth with { SignatureBase64 = Convert.ToBase64String(key.SignData(
            Encoding.UTF8.GetBytes(canonical), HashAlgorithmName.SHA256)) };
        return job with { JobId = Guid.NewGuid(), Nonce = "nonce-" + Guid.NewGuid().ToString("N"),
            Payload = JsonSerializer.SerializeToElement(payload with { Authorization = auth }, WebJson) };
    }

    private static AgentProcessSafetyOptions Options(string root, string pem)
    {
        var executable = Environment.ProcessPath!;
        var data = Path.Combine(root, "data");
        var tsSource = Path.Combine(root, "source-ts");
        var tsTarget = Path.Combine(root, "target-ts");
        return new()
        {
            PostgreSqlExecutablePath = executable, PgBackRestExecutablePath = executable,
            PhysicalServiceWrapperPath = executable, PhysicalRecoveryWrapperPath = executable,
            ExecutableRoots = [Path.GetDirectoryName(executable)!], AllowedInstanceIds = ["pg-main"],
            AllowedServices = ["postgres-main"], AllowedStanzas = ["main"],
            PgBackRestRepositories = [new("repo-b", 2, true)], AllowPgBackRestRead = true,
            AllowPhysicalStop = true, AllowPhysicalPrepare = true, AllowPhysicalRestore = true,
            AllowPhysicalConfigureRecovery = true, AllowPhysicalStartIsolated = true,
            AllowPhysicalObserve = true, AllowPhysicalPromoteResume = true,
            RestoreAuthorizationPublicKeyPem = pem,
            PhysicalRestoreTargets = [new("pg-main", "postgres-main", root, data, PostgresIdentityJobHandler.HashPath(data), "7777777777777777777", 2, 14,
                [new("ts-1", tsSource, tsTarget)])]
        };
    }

    private static AgentProcessSafetyOptions BaseOptions(string root, string pem)
    {
        var executable = Environment.ProcessPath!;
        return new() { PostgreSqlExecutablePath = executable, ExecutableRoots = [Path.GetDirectoryName(executable)!], AllowedInstanceIds = ["pg-main"] };
    }
    private static AgentPhysicalRestoreTarget Target(string root, int major)
    {
        var data = Path.Combine(root, "data");
        return new("pg-main", "postgres-main", root, data, PostgresIdentityJobHandler.HashPath(data), "7777777777777777777", 2, major, []);
    }
    private static async Task<AgentDurableIdempotencyStore> Store(string root)
    {
        var store = new AgentDurableIdempotencyStore(Path.Combine(root, "receipts")); await store.InitializeAsync(CancellationToken.None); return store;
    }
    private static AgentDurableIdempotencyStore awaitNewStore(string root)
    {
        var path = Path.Combine(root, "store-" + Guid.NewGuid().ToString("N"));
        var store = new AgentDurableIdempotencyStore(path); store.InitializeAsync(CancellationToken.None).GetAwaiter().GetResult(); return store;
    }
    private static string Temp() { var path = Path.Combine(Path.GetTempPath(), "cm-restore-agent-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(path); return path; }
    private static string PublicPem() { using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256); return key.ExportSubjectPublicKeyInfoPem(); }
    private static PhysicalRestoreJobHandler HandlerWithKey(string root, string pem) => new(AgentId, Options(root, pem),
        new AgentDurableIdempotencyStore(Path.Combine(root, "key-test-" + Guid.NewGuid().ToString("N"))), new FakeExecutor());
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string newFileName, string existingFileName, IntPtr securityAttributes);

    private sealed class FakeExecutor(bool fail = false, bool cancel = false,
        PhysicalRestoreObservation? observation = null) : IPhysicalRestoreMutationExecutor
    {
        public int Mutations { get; private set; }
        public Task ExecuteAsync(PhysicalRestoreAgentOperation operation, AgentPhysicalRestoreTarget target, PhysicalRestoreJobPayloadV1 payload, CancellationToken cancellationToken)
        {
            Mutations++;
            return fail ? Task.FromException(new IOException("simulated crash")) :
                cancel ? Task.FromCanceled(new CancellationToken(true)) : Task.CompletedTask;
        }
        public Task<PhysicalRestoreObservation> ObserveAsync(AgentPhysicalRestoreTarget target, PhysicalRestoreJobPayloadV1 payload, CancellationToken cancellationToken) =>
            Task.FromResult(observation ?? new PhysicalRestoreObservation(true, true,
                payload.RestoredSystemIdentifier, payload.RestoredTimelineId, payload.RestoredPostgresMajor));
    }
}
