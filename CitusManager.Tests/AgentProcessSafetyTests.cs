using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using CitusManager.Agent;
using Xunit;

namespace CitusManager.Tests;

public sealed class AgentProcessSafetyTests
{
    [Fact]
    public void Process_request_has_no_arbitrary_command_surface_and_builds_fixed_argv()
    {
        var properties = typeof(AgentProcessRequest).GetProperties().Select(x => x.Name).ToArray();
        Assert.Equal(new[] { "Operation", "InstanceId", "RepositoryId", "Stanza", "BackupSet", "ArchiveId", "WalSegment",
            "ServiceId", "DataDirectory", "RecoveryTargetName", "TablespaceMappingIds" }, properties);
        Assert.DoesNotContain(properties, x => x.Contains("Command", StringComparison.OrdinalIgnoreCase) ||
            x.Contains("Executable", StringComparison.OrdinalIgnoreCase) || x.Contains("Argument", StringComparison.OrdinalIgnoreCase) ||
            x.Contains("WorkingDirectory", StringComparison.OrdinalIgnoreCase));
        var runner = Runner();
        var start = runner.BuildStartInfo(new(AgentProcessOperation.PostgreSqlVersion, "postgres-main"));
        Assert.False(start.UseShellExecute);
        Assert.Empty(start.WorkingDirectory);
        Assert.Equal(new[] { "--version" }, start.ArgumentList);
        Assert.Empty(start.Environment);
    }

    [Theory]
    [InlineData("../postgres")]
    [InlineData("postgres;rm")]
    [InlineData("postgres $(evil)")]
    [InlineData("postgres|evil")]
    public void Instance_stanza_and_service_allowlists_reject_traversal_or_metacharacters(string hostile)
    {
        var options = WithLists(Options(), [hostile], [hostile], [hostile]);
        Assert.Throws<AgentProcessException>(() => new SafeAgentProcessRunner(options));
    }

    [Fact]
    public void Executable_must_be_absolute_existing_and_under_fixed_root()
    {
        var options = Options();
        Assert.Throws<AgentProcessException>(() => new SafeAgentProcessRunner(new()
        {
            PostgreSqlExecutablePath = "postgres", ExecutableRoots = options.ExecutableRoots,
            AllowedInstanceIds = options.AllowedInstanceIds
        }));
        Assert.Throws<AgentProcessException>(() => new SafeAgentProcessRunner(new()
        {
            PostgreSqlExecutablePath = options.PostgreSqlExecutablePath,
            ExecutableRoots = [Path.GetTempPath()], AllowedInstanceIds = options.AllowedInstanceIds
        }));
    }

    [Fact]
    public async Task Timeout_kills_process_and_returns_bounded_diagnostic()
    {
        var options = Options(timeout: TimeSpan.FromMilliseconds(200));
        var runner = new SafeAgentProcessRunner(options, _ => PowerShell("Start-Sleep -Seconds 30"));
        var result = await runner.RunAsync(new(AgentProcessOperation.PostgreSqlVersion, "postgres-main"), CancellationToken.None);
        Assert.True(result.TimedOut);
        Assert.False(result.Cancelled);
        Assert.NotNull(result.ExitCode);
        Assert.True(result.DurationMilliseconds < 10_000);
    }

    [Fact]
    public async Task Cancellation_kills_process_tree()
    {
        var root = Temp();
        var marker = Path.Combine(root, "child-finished");
        try
        {
            var escaped = marker.Replace("'", "''", StringComparison.Ordinal);
            var child = $"Start-Sleep -Seconds 2; Set-Content -LiteralPath '{escaped}' -Value done";
            var script = $"Start-Process -WindowStyle Hidden -FilePath '{PowerShellPath().Replace("'", "''")}' -ArgumentList @('-NoProfile','-NonInteractive','-Command',\"{child}\"); Start-Sleep -Seconds 30";
            var runner = new SafeAgentProcessRunner(Options(timeout: TimeSpan.FromSeconds(10)), _ => PowerShell(script));
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            var result = await runner.RunAsync(new(AgentProcessOperation.PostgreSqlVersion, "postgres-main"), cancel.Token);
            Assert.True(result.Cancelled);
            await Task.Delay(TimeSpan.FromSeconds(3));
            Assert.False(File.Exists(marker));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Output_is_byte_counted_tail_capped_and_redacted()
    {
        var secret = "top-secret-value";
        var script = "$s='Password=bad; repo1-cipher-pass=repo-secret; C:\\\\private\\\\pg; " + secret + "'; 1..400 | % { Write-Output $s }";
        var options = Options(tail: 512, secrets: [secret]);
        var runner = new SafeAgentProcessRunner(options, _ => PowerShell(script));
        var result = await runner.RunAsync(new(AgentProcessOperation.PostgreSqlVersion, "postgres-main"), CancellationToken.None);
        Assert.True(result.OutputTruncated);
        Assert.True(result.OutputLimitExceeded);
        Assert.True(result.StandardOutputBytes > 512);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(result.StandardOutputTail) <= 16_384);
        Assert.DoesNotContain("bad", result.StandardOutputTail, StringComparison.Ordinal);
        Assert.DoesNotContain("repo-secret", result.StandardOutputTail, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, result.StandardOutputTail, StringComparison.Ordinal);
        Assert.DoesNotContain("C:\\private", result.StandardOutputTail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Shared_output_budget_kills_unbounded_process_before_timeout()
    {
        var options = Options(timeout: TimeSpan.FromSeconds(10), tail: 512, maximumOutput: 8192);
        var runner = new SafeAgentProcessRunner(options, _ => PowerShell(
            "$chunk='x' * 4096; while ($true) { [Console]::Out.Write($chunk); [Console]::Error.Write($chunk) }"));
        var result = await runner.RunAsync(new(AgentProcessOperation.PostgreSqlVersion, "postgres-main"), CancellationToken.None);
        Assert.True(result.OutputLimitExceeded);
        Assert.False(result.TimedOut);
        Assert.False(result.Cancelled);
        Assert.True(result.StandardOutputBytes + result.StandardErrorBytes > options.MaximumOutputBytes);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(result.StandardOutputTail) <= options.OutputTailBytes);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(result.StandardErrorTail) <= options.OutputTailBytes);
        Assert.True(result.DurationMilliseconds < 5_000);
    }

    [Fact]
    public async Task Durable_store_replays_result_and_fails_closed_on_corruption_or_wrong_binding()
    {
        var root = Temp();
        var path = Path.Combine(root, "receipts.json");
        try
        {
            var calls = 0;
            var initialized = new AgentDurableIdempotencyStore(path);
            await initialized.InitializeAsync(CancellationToken.None);
            var first = await initialized.ExecuteAsync("key-1", "ABC123", "nonce-1", _ =>
            { calls++; return Task.FromResult(new Receipt("ok")); }, CancellationToken.None);
            var second = await new AgentDurableIdempotencyStore(path).ExecuteAsync("key-1", "ABC123", "nonce-1", _ =>
            { calls++; return Task.FromResult(new Receipt("different")); }, CancellationToken.None);
            Assert.Equal("ok", first.Value);
            Assert.Equal("ok", second.Value);
            Assert.Equal(1, calls);
            await Assert.ThrowsAsync<AgentJobValidationException>(() => new AgentDurableIdempotencyStore(path)
                .ExecuteAsync("key-1", "DEF456", "nonce-2", _ => Task.FromResult(new Receipt("bad")), CancellationToken.None));
            var bytes = await File.ReadAllBytesAsync(path);
            bytes[^2] ^= 1;
            await File.WriteAllBytesAsync(path, bytes);
            await Assert.ThrowsAsync<AgentDurableStoreException>(() => new AgentDurableIdempotencyStore(path)
                .ExecuteAsync("key-2", "ABC123", "nonce-3", _ => Task.FromResult(new Receipt("bad")), CancellationToken.None));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Durable_store_requires_explicit_first_initialization()
    {
        var root = Temp();
        try
        {
            var store = new AgentDurableIdempotencyStore(Path.Combine(root, "receipts.json"));
            var calls = 0;
            await Assert.ThrowsAsync<AgentDurableStoreException>(() => store.ExecuteAsync(
                "key-1", "ABC123", "nonce-1", _ => { calls++; return Task.FromResult(new Receipt("bad")); }, CancellationToken.None));
            Assert.Equal(0, calls);
            await store.InitializeAsync(CancellationToken.None);
            var result = await store.ExecuteAsync("key-1", "ABC123", "nonce-1", _ =>
            { calls++; return Task.FromResult(new Receipt("ok")); }, CancellationToken.None);
            Assert.Equal("ok", result.Value);
            Assert.Equal(1, calls);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Initialized_store_never_recreates_deleted_state_or_key(bool deleteState, bool deleteKey)
    {
        var root = Temp();
        var path = Path.Combine(root, "receipts.json");
        try
        {
            var store = new AgentDurableIdempotencyStore(path);
            await store.InitializeAsync(CancellationToken.None);
            var calls = 0;
            await store.ExecuteAsync("key-1", "ABC123", "nonce-1", _ =>
            { calls++; return Task.FromResult(new Receipt("ok")); }, CancellationToken.None);
            Assert.Equal(1, calls);
            if (deleteState) File.Delete(path);
            if (deleteKey) File.Delete(path + ".key");
            var restarted = new AgentDurableIdempotencyStore(path);
            await Assert.ThrowsAsync<AgentDurableStoreException>(() => restarted.ExecuteAsync(
                "key-1", "ABC123", "nonce-1", _ => { calls++; return Task.FromResult(new Receipt("rerun")); }, CancellationToken.None));
            await Assert.ThrowsAsync<AgentDurableStoreException>(() => restarted.InitializeAsync(CancellationToken.None));
            Assert.Equal(1, calls);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void Agent_wire_envelope_and_client_config_do_not_accept_process_fields()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow };
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<AgentJobEnvelopeV1>(
            """{"schemaVersion":1,"jobId":"00000000-0000-0000-0000-000000000001","operation":"DiscoverPostgresIdentity","idempotencyKey":"k","nonce":"n","issuedAt":"2026-08-22T00:00:00Z","expiresAt":"2026-08-22T01:00:00Z","leaseExpiresAt":"2026-08-22T00:01:00Z","payload":{},"command":"rm"}""", options));
        Assert.DoesNotContain(typeof(BackupAgentClientOptions).GetProperties(), property =>
            property.Name is "Command" or "Executable" or "WorkingDirectory" or "Arguments");
    }

    private static SafeAgentProcessRunner Runner() => new(Options());
    private static AgentProcessSafetyOptions Options(TimeSpan? timeout = null, int tail = 1024,
        IReadOnlyList<string>? secrets = null, long maximumOutput = 2048) => new()
    {
        PostgreSqlExecutablePath = PowerShellPath(),
        ExecutableRoots = [Path.GetDirectoryName(PowerShellPath())!],
        AllowedInstanceIds = ["postgres-main"], AllowedStanzas = ["cluster-main"],
        AllowedServices = ["postgresql-main"], Timeout = timeout ?? TimeSpan.FromSeconds(5),
        OutputTailBytes = tail, MaximumOutputBytes = maximumOutput, SensitiveValues = secrets ?? []
    };
    private static AgentProcessSafetyOptions WithLists(AgentProcessSafetyOptions value,
        IReadOnlyList<string> instances, IReadOnlyList<string> stanzas, IReadOnlyList<string> services) => new()
    {
        PostgreSqlExecutablePath = value.PostgreSqlExecutablePath, ExecutableRoots = value.ExecutableRoots,
        AllowedInstanceIds = instances, AllowedStanzas = stanzas, AllowedServices = services
    };
    private static ProcessStartInfo PowerShell(string script) => new()
    {
        FileName = PowerShellPath(), UseShellExecute = false, RedirectStandardOutput = true,
        RedirectStandardError = true, CreateNoWindow = true,
        ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", script }
    };
    private static string PowerShellPath() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
        "WindowsPowerShell", "v1.0", "powershell.exe");
    private static string Temp() { var path = Path.Combine(Path.GetTempPath(), "agent-safe-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(path); return path; }
    private sealed record Receipt(string Value);
}
