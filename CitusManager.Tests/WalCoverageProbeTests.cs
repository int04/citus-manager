using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CitusManager.Agent;
using CitusManager.Contracts;
using CitusManager.Domain;
using CitusManager.Services;
using Xunit;

namespace CitusManager.Tests;

public sealed class WalCoverageProbeTests
{
    [Fact]
    public void Wal_interval_expansion_is_contiguous_timeline_bound_and_capped()
    {
        Assert.Equal(["000000010000000000000001", "000000010000000000000002", "000000010000000000000003"],
            WalCoverageProbeJobHandler.ExpandInterval("0/01000000", "0/03000000", 1, 16L * 1024 * 1024));
        Assert.All(WalCoverageProbeJobHandler.ExpandInterval("0/FF000000", "1/01000000", 2, 16L * 1024 * 1024),
            x => Assert.StartsWith("00000002", x));
        Assert.Throws<AgentJobValidationException>(() => WalCoverageProbeJobHandler.ExpandInterval("0/0", "7/00000000", 1, 16L * 1024 * 1024));
    }
    [Theory]
    [InlineData(14)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(18)]
    public void PostgreSql_14_through_18_use_only_stable_exact_WAL_functions(int major)
    {
        Assert.Contains("pg_current_wal_lsn()", NpgsqlWalCoverageDatabaseProbe.CaptureSql, StringComparison.Ordinal);
        Assert.Contains("pg_walfile_name(probe.lsn)", NpgsqlWalCoverageDatabaseProbe.CaptureSql, StringComparison.Ordinal);
        Assert.Contains("pg_is_in_recovery()", NpgsqlWalCoverageDatabaseProbe.CaptureSql, StringComparison.Ordinal);
        Assert.Equal("SELECT pg_switch_wal()::text", NpgsqlWalCoverageDatabaseProbe.SwitchSql);
        Assert.DoesNotContain("pg_current_xlog", NpgsqlWalCoverageDatabaseProbe.CaptureSql, StringComparison.OrdinalIgnoreCase);
        Assert.InRange(major, 14, 18);
    }

    [Fact]
    public void Selected_repository_archive_identity_and_exact_range_are_parsed()
    {
        var result = WalArchiveInfoParser.Parse(Encoding.UTF8.GetBytes(InfoJson()), "main", 2);
        Assert.Equal("14-7", result.ArchiveId);
        Assert.Equal("7777777777777777777", result.SystemIdentifier);
        Assert.Equal(2, result.TimelineId);
        Assert.Equal(14, result.PostgresMajor);
        Assert.Equal("000000020000000000000010", result.ArchiveMin);
        Assert.Equal("000000020000000000000020", result.ArchiveMax);
    }

    [Fact]
    public void Other_repository_cannot_prove_selected_repository_coverage()
    {
        var json = InfoJson().Replace("\"key\":2,\"status\"", "\"key\":3,\"status\"", StringComparison.Ordinal);
        Assert.Throws<AgentJobValidationException>(() =>
            WalArchiveInfoParser.Parse(Encoding.UTF8.GetBytes(json), "main", 2));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[] trailing")]
    [InlineData("[{\"name\":\"main\",\"name\":\"evil\"}]")]
    public void Malformed_unknown_or_duplicate_archive_JSON_fails_closed(string json) =>
        Assert.Throws<AgentJobValidationException>(() =>
            WalArchiveInfoParser.Parse(Encoding.UTF8.GetBytes(json), "main", 2));

    [Fact]
    public void Archive_min_max_never_substitute_for_exact_segment_proof()
    {
        Assert.False(WalArchiveListParser.Contains(Encoding.UTF8.GetBytes("[]"), "000000020000000000000018"));
        Assert.True(WalArchiveListParser.Contains(Encoding.UTF8.GetBytes(
            "[{\"name\":\"000000020000000000000018-0123456789abcdef0123456789abcdef01234567.zst\",\"type\":\"file\",\"size\":123}]"),
            "000000020000000000000018"));
        Assert.False(WalArchiveListParser.Contains(Encoding.UTF8.GetBytes(
            "[{\"name\":\"000000020000000000000019-0123456789abcdef0123456789abcdef01234567.zst\",\"type\":\"file\"}]"),
            "000000020000000000000018"));
    }

    [Fact]
    public async Task Idle_primary_switches_once_then_delayed_exact_archive_succeeds_and_restarts_idempotently()
    {
        var root = Temp();
        try
        {
            var options = Options();
            var listCalls = 0;
            var runner = new SafeAgentProcessRunner(options, request => request.Operation switch
            {
                AgentProcessOperation.PgBackRestInfo => Output(InfoJson()),
                AgentProcessOperation.PgBackRestArchiveList => Output(Interlocked.Increment(ref listCalls) == 1
                    ? "[]" : "[{\"name\":\"000000020000000000000018-0123456789abcdef0123456789abcdef01234567.zst\",\"type\":\"file\"}]"),
                _ => Output("")
            });
            var store = new AgentDurableIdempotencyStore(Path.Combine(root, "receipts"));
            await store.InitializeAsync(CancellationToken.None);
            var database = new FakeDatabase(new("7777777777777777777", 2, 14, false,
                "0/18000000", "000000020000000000000018"));
            var handler = new WalCoverageProbeJobHandler(AgentId, [Instance()], runner, options, store, null, database);
            var job = Job();
            var result = await handler.HandleAsync(AgentId, "pg-main", job, CancellationToken.None);
            var replay = await new WalCoverageProbeJobHandler(AgentId, [Instance()], runner, options,
                new AgentDurableIdempotencyStore(Path.Combine(root, "receipts")), null, database)
                .HandleAsync(AgentId, "pg-main", job, CancellationToken.None);
            Assert.True(result.SwitchRequested);
            Assert.Equal("0/19000000", result.SwitchLsn);
            Assert.Equal(2, result.Attempts);
            Assert.Equal(result, replay);
            Assert.Equal(1, database.SwitchCalls);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Standby_wrong_timeline_or_system_id_is_rejected_before_archive_poll()
    {
        foreach (var observed in new[]
        {
            new WalProbeIdentity("7777777777777777777", 2, 14, true, "0/18000000", "000000020000000000000018"),
            new WalProbeIdentity("8888888888888888888", 2, 14, false, "0/18000000", "000000020000000000000018"),
            new WalProbeIdentity("7777777777777777777", 3, 14, false, "0/18000000", "000000030000000000000018")
        })
        {
            var root = Temp();
            try
            {
                var options = Options();
                var processCalls = 0;
                var runner = new SafeAgentProcessRunner(options, _ => { processCalls++; return Output(InfoJson()); });
                var store = new AgentDurableIdempotencyStore(Path.Combine(root, "receipts"));
                await store.InitializeAsync(CancellationToken.None);
                var handler = new WalCoverageProbeJobHandler(AgentId, [Instance()], runner, options, store, null,
                    new FakeDatabase(observed));
                await Assert.ThrowsAsync<AgentJobValidationException>(() =>
                    handler.HandleAsync(AgentId, "pg-main", Job(Guid.NewGuid()), CancellationToken.None));
                Assert.Equal(0, processCalls);
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        }
    }

    [Fact]
    public async Task Archive_gap_times_out_without_claiming_coverage_or_forcing_switch_when_not_opted_in()
    {
        var root = Temp();
        try
        {
            var options = Options(allowSwitch: false);
            var runner = new SafeAgentProcessRunner(options, request => request.Operation switch
            {
                AgentProcessOperation.PgBackRestInfo => Output(InfoJson()),
                AgentProcessOperation.PgBackRestArchiveList => Output("[]"),
                _ => Output("")
            });
            var store = new AgentDurableIdempotencyStore(Path.Combine(root, "receipts"));
            await store.InitializeAsync(CancellationToken.None);
            var database = new FakeDatabase(new("7777777777777777777", 2, 14, false,
                "0/18000000", "000000020000000000000018"));
            var handler = new WalCoverageProbeJobHandler(AgentId, [Instance()], runner, options, store, null, database);
            var job = Job(payload: Payload(allowSwitch: false, timeoutSeconds: 5));
            var error = await Assert.ThrowsAsync<AgentJobValidationException>(() =>
                handler.HandleAsync(AgentId, "pg-main", job, CancellationToken.None));
            Assert.Contains("exact WAL probe segment", error.Message, StringComparison.Ordinal);
            Assert.Equal(0, database.SwitchCalls);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Historical_reconciliation_rechecks_exact_committed_segment_without_switching_or_substituting_current_probe()
    {
        var root = Temp();
        try
        {
            var options = Options();
            var requested = string.Empty;
            var runner = new SafeAgentProcessRunner(options, request => request.Operation switch
            {
                AgentProcessOperation.PgBackRestInfo => Output(InfoJson()),
                AgentProcessOperation.PgBackRestArchiveList => Output(
                    $"[{{\"name\":\"{requested = request.WalSegment!}-0123456789abcdef0123456789abcdef01234567.zst\",\"type\":\"file\"}}]"),
                _ => Output("")
            });
            var store = new AgentDurableIdempotencyStore(Path.Combine(root, "receipts"));
            await store.InitializeAsync(CancellationToken.None);
            var database = new FakeDatabase(new("7777777777777777777", 2, 14, false,
                "0/18000000", "000000020000000000000018"));
            var historicalSegment = "000000020000000000000015";
            var payload = JsonSerializer.SerializeToElement(new CaptureWalCoverageProbePayloadV1(
                "pg-main", "repo-b", "main", "7777777777777777777", 2, 14, "0/100", 42,
                false, 5, 100, "0/15000000", historicalSegment));
            BackupAgentProtocolService.ValidatePayload(BackupAgentOperation.CaptureWalCoverageProbe, 1, payload);

            var result = await new WalCoverageProbeJobHandler(AgentId, [Instance()], runner, options, store, null, database)
                .HandleAsync(AgentId, "pg-main", Job(Guid.NewGuid(), payload), CancellationToken.None);

            Assert.Equal(historicalSegment, requested);
            Assert.Equal(historicalSegment, result.ProbeSegment);
            Assert.Equal("0/15000000", result.ProbeLsn);
            Assert.False(result.SwitchRequested);
            Assert.Equal(0, database.SwitchCalls);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Historical_missing_exact_object_returns_authenticated_negative_evidence_without_switch()
    {
        var root = Temp();
        try
        {
            var options = Options();
            var runner = new SafeAgentProcessRunner(options, request => request.Operation switch
            {
                AgentProcessOperation.PgBackRestInfo => Output(InfoJson()),
                AgentProcessOperation.PgBackRestArchiveList => Output("[]"),
                _ => Output("")
            });
            var store = new AgentDurableIdempotencyStore(Path.Combine(root, "receipts"));
            await store.InitializeAsync(CancellationToken.None);
            var database = new FakeDatabase(new("7777777777777777777", 2, 14, false,
                "0/18000000", "000000020000000000000018"));
            var payload = JsonSerializer.SerializeToElement(new CaptureWalCoverageProbePayloadV1(
                "pg-main", "repo-b", "main", "7777777777777777777", 2, 14, "0/100", 42,
                false, 5, 100, "0/15000000", "000000020000000000000015"));

            var result = await new WalCoverageProbeJobHandler(AgentId, [Instance()], runner, options, store, null, database)
                .HandleAsync(AgentId, "pg-main", Job(Guid.NewGuid(), payload), CancellationToken.None);

            Assert.False(result.CoverageProven);
            Assert.False(result.SwitchRequested);
            Assert.Equal(0, database.SwitchCalls);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Crash_after_durable_switch_intent_never_replays_forced_switch_after_restart()
    {
        var root = Temp();
        try
        {
            var options = Options();
            var runner = new SafeAgentProcessRunner(options, request => request.Operation switch
            {
                AgentProcessOperation.PgBackRestInfo => Output(InfoJson()),
                AgentProcessOperation.PgBackRestArchiveList => Output("[]"),
                _ => Output("")
            });
            var path = Path.Combine(root, "receipts");
            var firstStore = new AgentDurableIdempotencyStore(path);
            await firstStore.InitializeAsync(CancellationToken.None);
            var database = new FakeDatabase(new("7777777777777777777", 2, 14, false,
                "0/18000000", "000000020000000000000018"), failSwitch: true);
            var jobId = Guid.NewGuid();
            var job = Job(jobId);
            var first = new WalCoverageProbeJobHandler(AgentId, [Instance()], runner, options, firstStore, null, database);
            await Assert.ThrowsAsync<AgentJobValidationException>(() =>
                first.HandleAsync(AgentId, "pg-main", job, CancellationToken.None));
            Assert.Equal(1, database.SwitchCalls);

            var restarted = new WalCoverageProbeJobHandler(AgentId, [Instance()], runner, options,
                new AgentDurableIdempotencyStore(path), null, database);
            var uncertain = await Assert.ThrowsAsync<AgentJobValidationException>(() =>
                restarted.HandleAsync(AgentId, "pg-main", job, CancellationToken.None));
            Assert.Contains("uncertain outcome", uncertain.Message, StringComparison.Ordinal);
            Assert.Equal(1, database.SwitchCalls);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void Manager_schema_rejects_unknown_fields_and_mismatched_evidence()
    {
        var payload = Payload();
        BackupAgentProtocolService.ValidatePayload(BackupAgentOperation.CaptureWalCoverageProbe, 1, payload);
        using var bad = JsonDocument.Parse(payload.GetRawText().TrimEnd('}') + ",\"command\":\"x\"}");
        Assert.Throws<BackupAgentProtocolException>(() =>
            BackupAgentProtocolService.ValidatePayload(BackupAgentOperation.CaptureWalCoverageProbe, 1, bad.RootElement));
        var instance = new BackupAgentInstance { InstanceId = "pg-main", SystemIdentifier = "7777777777777777777", TimelineId = 2, PostgresMajor = 14 };
        var job = new BackupAgentJob { Operation = BackupAgentOperation.CaptureWalCoverageProbe, PayloadJson = payload.GetRawText(), IssuedAt = DateTimeOffset.UtcNow };
        var wrongTimeline = JsonSerializer.SerializeToElement(new CaptureWalCoverageProbeResultV1(1, "pg-main", "repo-b", "main", 42,
            "0/100", "0/18000000", "000000030000000000000018", 3, "7777777777777777777", 14, false, null,
            "000000030000000000000010", "000000030000000000000020", DateTimeOffset.UtcNow, 1));
        Assert.Throws<BackupAgentProtocolException>(() => BackupAgentProtocolService.ValidateResult(
            job, instance, NodeOperationStatus.Succeeded, wrongTimeline, DateTimeOffset.UtcNow));

        var wrongCoordinator = JsonSerializer.SerializeToElement(new CaptureWalCoverageProbeResultV1(1,
            "pg-main", "repo-b", "main", 42, "0/999", "0/18000000", "000000020000000000000018",
            2, "7777777777777777777", 14, false, null, "000000020000000000000010",
            "000000020000000000000020", DateTimeOffset.UtcNow, 1));
        Assert.Throws<BackupAgentProtocolException>(() => BackupAgentProtocolService.ValidateResult(
            job, instance, NodeOperationStatus.Succeeded, wrongCoordinator, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Physical_backup_set_binding_rejects_cross_repository_or_stanza_even_with_same_identity()
    {
        var clusterId = Guid.NewGuid();
        var run = new BackupRun { Id = Guid.NewGuid(), ClusterId = clusterId, PolicySnapshotJson = "{}" };
        var node = new BackupRunNode
        {
            BackupRunId = run.Id, CitusGroupId = 7, ProviderBackupSetId = "20260822-010203F",
            ProviderStanza = "main", SystemIdentifier = "7777777777777777777", TimelineId = 2, PostgresMajor = 14
        };
        var set = new NodeBackupSet
        {
            ClusterId = clusterId, CitusGroupId = 7, Provider = "PgBackRest", ProviderRepositoryId = "repo-b",
            ProviderStanza = "main", ProviderBackupSetId = "20260822-010203F",
            SystemIdentifier = node.SystemIdentifier, TimelineId = 2, PostgresMajor = 14, IsCurrentlyAvailable = true
        };
        Assert.True(BackupAgentProtocolService.WalRepositoryBindingMatches(node, run, set, "repo-b", "main"));
        Assert.False(BackupAgentProtocolService.WalRepositoryBindingMatches(node, run, set, "repo-other", "main"));
        Assert.False(BackupAgentProtocolService.WalRepositoryBindingMatches(node, run, set, "repo-b", "other"));
        set.IsCurrentlyAvailable = false;
        Assert.False(BackupAgentProtocolService.WalRepositoryBindingMatches(node, run, set, "repo-b", "main"));
    }

    [Fact]
    public void Fifty_node_ready_payload_validation_is_linear_and_bounded()
    {
        var watch = Stopwatch.StartNew();
        for (var i = 1; i <= 50; i++)
        {
            var value = JsonSerializer.SerializeToElement(new CaptureWalCoverageProbePayloadV1(
                "pg-" + i, "repo-b", "main", "7777777777777777777", 2, 14, "0/100", i,
                false, 300, 500));
            BackupAgentProtocolService.ValidatePayload(BackupAgentOperation.CaptureWalCoverageProbe, 1, value);
        }
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));
    }

    private static JsonElement Payload(bool allowSwitch = true, int timeoutSeconds = 30) =>
        JsonSerializer.SerializeToElement(new CaptureWalCoverageProbePayloadV1(
            "pg-main", "repo-b", "main", "7777777777777777777", 2, 14, "0/100", 42,
            allowSwitch, timeoutSeconds, 100));

    private static AgentJobEnvelopeV1 Job(Guid? id = null, JsonElement? payload = null) => new(1, id ?? Guid.NewGuid(),
        "CaptureWalCoverageProbe", "wal-probe-" + (id ?? Guid.Empty).ToString("N"), "nonce-" + Guid.NewGuid().ToString("N"),
        DateTimeOffset.UtcNow.AddSeconds(-1), DateTimeOffset.UtcNow.AddMinutes(5), DateTimeOffset.UtcNow.AddMinutes(1), payload ?? Payload());

    private static AgentPostgresInstance Instance() => new("pg-main", 5432, Path.GetTempPath(),
        "Host=localhost;Port=5432;Database=postgres;Username=postgres");

    private static readonly Guid AgentId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static AgentProcessSafetyOptions Options(bool allowSwitch = true)
    {
        var executable = Environment.ProcessPath!;
        return new()
        {
            PostgreSqlExecutablePath = executable, PgBackRestExecutablePath = executable,
            ExecutableRoots = [Path.GetDirectoryName(executable)!], AllowedInstanceIds = ["pg-main"],
            AllowedStanzas = ["main"], PgBackRestRepositories = [new("repo-b", 2, true)],
            AllowPgBackRestRead = true, AllowWalCoverageRead = true, AllowWalSwitch = allowSwitch,
            Timeout = TimeSpan.FromSeconds(5)
        };
    }

    private static ProcessStartInfo Output(string value)
    {
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
        var shell = OperatingSystem.IsWindows() ? "powershell.exe" : "/bin/sh";
        var info = new ProcessStartInfo(shell) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        if (OperatingSystem.IsWindows())
        {
            info.ArgumentList.Add("-NoProfile"); info.ArgumentList.Add("-NonInteractive"); info.ArgumentList.Add("-Command");
            info.ArgumentList.Add("[Console]::Out.Write([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('" + encoded + "')))");
        }
        else { info.ArgumentList.Add("-c"); info.ArgumentList.Add("printf %s '" + value.Replace("'", "'\\''") + "'"); }
        return info;
    }

    private static string InfoJson() => """
        [{"archive":[{"database":{"id":7,"repo-key":2},"id":"14-7","max":"000000020000000000000020","min":"000000020000000000000010"}],
        "backup":[],"cipher":"aes-256-cbc","db":[{"id":7,"repo-key":2,"system-id":7777777777777777777,"version":"14"}],
        "name":"main","repo":[{"cipher":"none","key":1,"status":{"code":0,"message":"ok"}},{"cipher":"aes-256-cbc","key":2,"status":{"code":0,"message":"ok"}}],
        "status":{"code":0,"message":"ok"}}]
        """;

    private static string Temp()
    {
        var path = Path.Combine(Path.GetTempPath(), "cm-wal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path); return path;
    }

    private sealed class FakeDatabase(WalProbeIdentity identity, bool failSwitch = false) : IWalCoverageDatabaseProbe
    {
        public int SwitchCalls { get; private set; }
        public Task<WalProbeIdentity> CaptureAsync(AgentPostgresInstance instance, CancellationToken cancellationToken) => Task.FromResult(identity);
        public Task<string> SwitchAsync(AgentPostgresInstance instance, CancellationToken cancellationToken)
        {
            SwitchCalls++;
            return failSwitch
                ? Task.FromException<string>(new IOException("simulated process death after durable intent"))
                : Task.FromResult("0/19000000");
        }
    }
}
