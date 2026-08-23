using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Npgsql;

namespace CitusManager.Agent;

public sealed record WalCoverageProbeResultV1(
    int SchemaVersion, string InstanceId, string RepositoryId, string Stanza, long BackupRunNodeId,
    string CoordinatorRestorePointLsn, string ProbeLsn, string ProbeSegment,
    int TimelineId, string SystemIdentifier, int PostgresMajor,
    bool SwitchRequested, string? SwitchLsn, string ArchiveMin, string ArchiveMax,
    DateTimeOffset CoveredAt, int Attempts, bool CoverageProven = true,
    string? IntervalStartSegment = null, string? IntervalStopSegment = null, int IntervalSegmentCount = 0,
    string? IntervalEvidenceSha256 = null, string? ArchiveId = null);

public sealed record WalProbeIdentity(
    string SystemIdentifier, int TimelineId, int PostgresMajor, bool IsInRecovery,
    string ProbeLsn, string ProbeSegment, long WalSegmentSizeBytes = 16L * 1024 * 1024);

public interface IWalCoverageDatabaseProbe
{
    Task<WalProbeIdentity> CaptureAsync(AgentPostgresInstance instance, CancellationToken cancellationToken);
    Task<string> SwitchAsync(AgentPostgresInstance instance, CancellationToken cancellationToken);
}

internal sealed class NpgsqlWalCoverageDatabaseProbe : IWalCoverageDatabaseProbe
{
    // PostgreSQL 14-18 expose these exact function names and signatures. The materialized CTE
    // guarantees pg_current_wal_lsn() is sampled once before deriving the segment name.
    internal const string CaptureSql = """
        WITH probe AS MATERIALIZED (SELECT pg_current_wal_lsn() AS lsn)
        SELECT s.system_identifier::text,
               c.timeline_id::int,
               current_setting('server_version_num')::int / 10000,
               pg_is_in_recovery(),
               probe.lsn::text,
               pg_walfile_name(probe.lsn),
               pg_size_bytes(current_setting('wal_segment_size'))::bigint
        FROM pg_control_system() AS s
        CROSS JOIN pg_control_checkpoint() AS c
        CROSS JOIN probe
        """;
    internal const string SwitchSql = "SELECT pg_switch_wal()::text";

    public async Task<WalProbeIdentity> CaptureAsync(AgentPostgresInstance instance, CancellationToken ct)
    {
        await using var connection = await Open(instance, ct);
        await using var command = new NpgsqlCommand(CaptureSql, connection) { CommandTimeout = 15 };
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new AgentJobValidationException("PostgreSQL WAL identity is unavailable.");
        return new(reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetBoolean(3),
            reader.GetString(4).ToUpperInvariant(), reader.GetString(5).ToUpperInvariant(), reader.GetInt64(6));
    }

    public async Task<string> SwitchAsync(AgentPostgresInstance instance, CancellationToken ct)
    {
        await using var connection = await Open(instance, ct);
        await using var command = new NpgsqlCommand(SwitchSql, connection) { CommandTimeout = 15 };
        return (Convert.ToString(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture)
            ?? throw new AgentJobValidationException("PostgreSQL WAL switch evidence is unavailable.")).ToUpperInvariant();
    }

    private static async Task<NpgsqlConnection> Open(AgentPostgresInstance instance, CancellationToken ct)
    {
        var builder = new NpgsqlConnectionStringBuilder(instance.ConnectionString)
        {
            ApplicationName = "citus-manager-agent-wal-coverage", Timeout = 10, CommandTimeout = 15
        };
        NpgsqlPostgresIdentityProbe.EnsureLocalHost(builder.Host ?? string.Empty);
        var connection = new NpgsqlConnection(builder.ConnectionString);
        await connection.OpenAsync(ct);
        return connection;
    }
}

public sealed class WalCoverageProbeJobHandler
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private readonly Guid _agentId;
    private readonly IReadOnlyList<AgentPostgresInstance> _instances;
    private readonly SafeAgentProcessRunner _runner;
    private readonly AgentProcessSafetyOptions _processOptions;
    private readonly AgentDurableIdempotencyStore _store;
    private readonly TimeProvider _time;
    private readonly IWalCoverageDatabaseProbe _database;

    public WalCoverageProbeJobHandler(Guid agentId, IReadOnlyList<AgentPostgresInstance> instances,
        SafeAgentProcessRunner runner, AgentProcessSafetyOptions processOptions,
        AgentDurableIdempotencyStore store, TimeProvider? timeProvider = null,
        IWalCoverageDatabaseProbe? databaseProbe = null)
    {
        _agentId = agentId;
        _instances = instances;
        _runner = runner;
        _processOptions = processOptions;
        _store = store;
        _time = timeProvider ?? TimeProvider.System;
        _database = databaseProbe ?? new NpgsqlWalCoverageDatabaseProbe();
    }

    public async Task<WalCoverageProbeResultV1> HandleAsync(Guid authenticatedAgentId, string acquiredInstanceId,
        AgentJobEnvelopeV1 job, CancellationToken cancellationToken)
    {
        try
        {
            var payload = Validate(authenticatedAgentId, acquiredInstanceId, job);
            var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('|',
                job.SchemaVersion, job.JobId, job.Operation, job.Nonce, job.IssuedAt.ToUniversalTime().ToString("O"),
                job.ExpiresAt.ToUniversalTime().ToString("O"), job.Payload.GetRawText()))));
            return await _store.ExecuteWithDurableProgressAsync(job.IdempotencyKey, fingerprint, job.Nonce,
                (progress, ct) => ExecuteAsync(payload, progress, ct), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (AgentJobValidationException) { throw; }
        catch (Exception) { throw new AgentJobValidationException("Agent WAL coverage probe failed."); }
    }

    private async Task<WalCoverageProbeResultV1> ExecuteAsync(
        Payload payload, DurableProgressContext progress, CancellationToken ct)
    {
        if (progress.Stage is not null)
            throw new AgentJobValidationException(
                "A prior forced WAL switch has an uncertain outcome; the operation will not replay it.");
        var instance = _instances.Single(x => x.InstanceId == payload.InstanceId);
        var identity = await _database.CaptureAsync(instance, ct);
        if (identity.IsInRecovery || identity.SystemIdentifier != payload.ExpectedSystemIdentifier ||
            identity.TimelineId != payload.ExpectedTimelineId || identity.PostgresMajor != payload.ExpectedPostgresMajor ||
            !ValidLsn(identity.ProbeLsn) || !WalSegment.IsMatch(identity.ProbeSegment) ||
            ParseTimeline(identity.ProbeSegment) != identity.TimelineId)
            throw new AgentJobValidationException("PostgreSQL WAL probe identity does not match the active-primary binding.");

        var probeLsn = payload.RequiredProbeLsn ?? identity.ProbeLsn;
        var probeSegment = payload.RequiredArchiveSegment ?? identity.ProbeSegment;

        var deadline = _time.GetUtcNow().AddSeconds(payload.TimeoutSeconds);
        var switched = false;
        string? switchLsn = null;
        var attempts = 0;
        ArchiveInventory? lastInventory = null;
        var delay = TimeSpan.FromMilliseconds(payload.PollIntervalMilliseconds);
        while (_time.GetUtcNow() < deadline)
        {
            ct.ThrowIfCancellationRequested();
            attempts++;
            var inventory = await ReadArchiveAsync(payload, ct);
            lastInventory = inventory;
            if (inventory.SystemIdentifier != identity.SystemIdentifier || inventory.TimelineId != identity.TimelineId ||
                inventory.PostgresMajor != identity.PostgresMajor)
                throw new AgentJobValidationException("pgBackRest archive identity does not match the PostgreSQL instance binding.");
            if (string.CompareOrdinal(probeSegment, inventory.ArchiveMin) >= 0 &&
                string.CompareOrdinal(probeSegment, inventory.ArchiveMax) <= 0 &&
                await ExactSegmentExistsAsync(payload, inventory.ArchiveId, probeSegment, ct))
            {
                var interval = payload.RequiredIntervalStartLsn is null ? [probeSegment] :
                    ExpandInterval(payload.RequiredIntervalStartLsn, probeLsn, identity.TimelineId, identity.WalSegmentSizeBytes);
                foreach (var segment in interval)
                    if (!await ExactSegmentExistsAsync(payload, inventory.ArchiveId, segment, ct))
                        throw new AgentJobValidationException("A required intermediate WAL archive object is unavailable.");
                var finalIdentity = await _database.CaptureAsync(instance, ct);
                if (finalIdentity.IsInRecovery || finalIdentity.SystemIdentifier != identity.SystemIdentifier ||
                    finalIdentity.TimelineId != identity.TimelineId || finalIdentity.PostgresMajor != identity.PostgresMajor)
                    throw new AgentJobValidationException("PostgreSQL WAL probe identity changed before coverage was proven.");
                return new(1, payload.InstanceId, payload.RepositoryId, payload.Stanza, payload.BackupRunNodeId,
                    payload.CoordinatorRestorePointLsn.ToUpperInvariant(), probeLsn, probeSegment,
                    identity.TimelineId, identity.SystemIdentifier,
                    identity.PostgresMajor, switched, switchLsn, inventory.ArchiveMin, inventory.ArchiveMax,
                    _time.GetUtcNow(), attempts, true, interval[0], interval[^1], interval.Length,
                    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('|', inventory.ArchiveId,
                        identity.SystemIdentifier, identity.TimelineId, string.Join(',', interval))))), inventory.ArchiveId);
            }

            if (!switched && payload.AllowForceWalSwitch && payload.RequiredArchiveSegment is null)
            {
                if (!_processOptions.AllowWalSwitch)
                    throw new AgentJobValidationException("Agent WAL switch capability is disabled.");
                await progress.PersistAsync("wal-switch-intent-v1", ct);
                switchLsn = await _database.SwitchAsync(instance, ct);
                if (!ValidLsn(switchLsn)) throw new AgentJobValidationException("PostgreSQL WAL switch evidence is invalid.");
                switched = true;
            }
            var remaining = deadline - _time.GetUtcNow();
            if (remaining <= TimeSpan.Zero) break;
            await Task.Delay(remaining < delay ? remaining : delay, _time, ct);
            delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 1.5, 5000));
        }
        if (payload.RequiredArchiveSegment is not null && lastInventory is not null)
            return new(1, payload.InstanceId, payload.RepositoryId, payload.Stanza, payload.BackupRunNodeId,
                payload.CoordinatorRestorePointLsn.ToUpperInvariant(), probeLsn, probeSegment,
                identity.TimelineId, identity.SystemIdentifier, identity.PostgresMajor, false, null,
                lastInventory.ArchiveMin, lastInventory.ArchiveMax, _time.GetUtcNow(), attempts, false);
        throw new AgentJobValidationException(payload.RequiredArchiveSegment is null
            ? "The selected pgBackRest repository did not cover the exact WAL probe segment before timeout."
            : "The required historical WAL archive segment is unavailable.");
    }

    private async Task<ArchiveInventory> ReadArchiveAsync(Payload payload, CancellationToken ct)
    {
        var execution = await _runner.RunCapturedAsync(new(AgentProcessOperation.PgBackRestInfo,
            payload.InstanceId, payload.RepositoryId, payload.Stanza), ct);
        EnsureSuccess(execution);
        return WalArchiveInfoParser.Parse(execution.StandardOutput, payload.Stanza,
            _processOptions.PgBackRestRepositories.Single(x => x.RepositoryId == payload.RepositoryId).RepositoryKey);
    }

    private async Task<bool> ExactSegmentExistsAsync(Payload payload, string archiveId, string segment, CancellationToken ct)
    {
        var execution = await _runner.RunCapturedAsync(new(AgentProcessOperation.PgBackRestArchiveList,
            payload.InstanceId, payload.RepositoryId, payload.Stanza, ArchiveId: archiveId, WalSegment: segment), ct);
        EnsureSuccess(execution);
        return WalArchiveListParser.Contains(execution.StandardOutput, segment);
    }

    private Payload Validate(Guid authenticatedAgentId, string acquiredInstanceId, AgentJobEnvelopeV1 job)
    {
        var now = _time.GetUtcNow();
        if (authenticatedAgentId != _agentId || job.SchemaVersion != 1 || job.JobId == Guid.Empty ||
            job.Operation != "CaptureWalCoverageProbe" || job.ExpiresAt <= now || job.LeaseExpiresAt <= now ||
            job.IssuedAt > now.AddMinutes(2) || job.ExpiresAt < job.IssuedAt || job.LeaseExpiresAt > job.ExpiresAt)
            throw new AgentJobValidationException("Agent WAL coverage job envelope is invalid or expired.");
        var required = new[] { "instanceId", "repositoryId", "stanza", "expectedSystemIdentifier",
            "expectedTimelineId", "expectedPostgresMajor", "coordinatorRestorePointLsn", "backupRunNodeId",
            "allowForceWalSwitch", "timeoutSeconds", "pollIntervalMilliseconds" };
        var hasHistorical = job.Payload.TryGetProperty("requiredProbeLsn", out _) || job.Payload.TryGetProperty("requiredArchiveSegment", out _);
        var hasInterval = job.Payload.TryGetProperty("requiredIntervalStartLsn", out _);
        RequireExact(job.Payload, hasHistorical ? (hasInterval ? [.. required, "requiredProbeLsn", "requiredArchiveSegment", "requiredIntervalStartLsn"] :
            [.. required, "requiredProbeLsn", "requiredArchiveSegment"]) : required);
        Payload payload;
        try { payload = job.Payload.Deserialize<Payload>(JsonOptions) ?? throw new JsonException(); }
        catch (JsonException) { throw new AgentJobValidationException("Agent WAL coverage payload is invalid."); }
        if (!_processOptions.AllowWalCoverageRead || payload.InstanceId != acquiredInstanceId ||
            _instances.Count(x => x.InstanceId == payload.InstanceId) != 1 ||
            !_processOptions.AllowedStanzas.Contains(payload.Stanza, StringComparer.Ordinal) ||
            !_processOptions.PgBackRestRepositories.Any(x => x.RepositoryId == payload.RepositoryId) ||
            !ulong.TryParse(payload.ExpectedSystemIdentifier, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id == 0 ||
            payload.ExpectedTimelineId <= 0 || payload.ExpectedPostgresMajor is < 14 or > 18 ||
            !ValidLsn(payload.CoordinatorRestorePointLsn) || payload.BackupRunNodeId <= 0 ||
            (payload.RequiredProbeLsn is null) != (payload.RequiredArchiveSegment is null) ||
            payload.RequiredProbeLsn is not null && (!ValidLsn(payload.RequiredProbeLsn) ||
                payload.RequiredArchiveSegment is not { Length: 24 } || !WalSegment.IsMatch(payload.RequiredArchiveSegment) ||
                ParseTimeline(payload.RequiredArchiveSegment) != payload.ExpectedTimelineId || payload.AllowForceWalSwitch) ||
            payload.RequiredIntervalStartLsn is not null && (!hasHistorical || !ValidLsn(payload.RequiredIntervalStartLsn)) ||
            payload.TimeoutSeconds is < 5 or > 3600 || payload.PollIntervalMilliseconds is < 100 or > 30_000 ||
            payload.AllowForceWalSwitch && !_processOptions.AllowWalSwitch)
            throw new AgentJobValidationException("Agent WAL coverage payload binding is invalid.");
        return payload;
    }

    private static void EnsureSuccess(AgentProcessExecution execution)
    {
        var d = execution.Diagnostic;
        if (d.Cancelled) throw new OperationCanceledException();
        if (d.TimedOut || d.OutputLimitExceeded || d.ExitCode != 0)
            throw new AgentJobValidationException("Agent pgBackRest archive inventory failed safely.");
    }

    private static void RequireExact(JsonElement value, params string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new AgentJobValidationException("Agent WAL coverage payload is invalid.");
        var actual = value.EnumerateObject().Select(x => x.Name).ToArray();
        if (actual.Length != names.Length || actual.Distinct(StringComparer.Ordinal).Count() != actual.Length ||
            actual.Except(names, StringComparer.Ordinal).Any())
            throw new AgentJobValidationException("Agent WAL coverage payload contains unknown or duplicate fields.");
    }

    private static bool ValidLsn(string value)
    {
        var canonical = value.ToUpperInvariant();
        return Lsn.IsMatch(canonical) && canonical != "0/0";
    }
    private static int ParseTimeline(string segment) => int.Parse(segment[..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    internal static string[] ExpandInterval(string startLsn, string stopLsn, int timeline, long segmentSize)
    {
        if (segmentSize < 1024 * 1024 || segmentSize > 1024L * 1024 * 1024 || (segmentSize & (segmentSize - 1)) != 0)
            throw new AgentJobValidationException("PostgreSQL WAL segment size is invalid.");
        static ulong LsnValue(string value) { var p = value.Split('/'); return (ulong.Parse(p[0], NumberStyles.HexNumber,
            CultureInfo.InvariantCulture) << 32) | ulong.Parse(p[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture); }
        var first = LsnValue(startLsn) / (ulong)segmentSize; var last = LsnValue(stopLsn) / (ulong)segmentSize;
        if (last < first || last - first + 1 > 100) throw new AgentJobValidationException("Required WAL interval exceeds the exact lookup bound.");
        var perLog = 0x1_0000_0000UL / (ulong)segmentSize; var result = new List<string>((int)(last - first + 1));
        for (var n = first; n <= last; n++) result.Add($"{timeline:X8}{n / perLog:X8}{n % perLog:X8}");
        return result.ToArray();
    }
    private static readonly Regex Lsn = new("\\A[0-9A-F]{1,16}/[0-9A-F]{1,16}\\z", RegexOptions.CultureInvariant);
    private static readonly Regex WalSegment = new("\\A[0-9A-F]{24}\\z", RegexOptions.CultureInvariant);

    private sealed record Payload(
        [property: JsonPropertyName("instanceId")] string InstanceId,
        [property: JsonPropertyName("repositoryId")] string RepositoryId,
        [property: JsonPropertyName("stanza")] string Stanza,
        [property: JsonPropertyName("expectedSystemIdentifier")] string ExpectedSystemIdentifier,
        [property: JsonPropertyName("expectedTimelineId")] int ExpectedTimelineId,
        [property: JsonPropertyName("expectedPostgresMajor")] int ExpectedPostgresMajor,
        [property: JsonPropertyName("coordinatorRestorePointLsn")] string CoordinatorRestorePointLsn,
        [property: JsonPropertyName("backupRunNodeId")] long BackupRunNodeId,
        [property: JsonPropertyName("allowForceWalSwitch")] bool AllowForceWalSwitch,
        [property: JsonPropertyName("timeoutSeconds")] int TimeoutSeconds,
        [property: JsonPropertyName("pollIntervalMilliseconds")] int PollIntervalMilliseconds,
        [property: JsonPropertyName("requiredProbeLsn")] string? RequiredProbeLsn = null,
        [property: JsonPropertyName("requiredArchiveSegment")] string? RequiredArchiveSegment = null,
        [property: JsonPropertyName("requiredIntervalStartLsn")] string? RequiredIntervalStartLsn = null);
}

internal sealed record ArchiveInventory(string ArchiveId, string SystemIdentifier, int TimelineId,
    int PostgresMajor, string ArchiveMin, string ArchiveMax);

internal static class WalArchiveInfoParser
{
    internal static ArchiveInventory Parse(byte[] json, string stanzaName, int repositoryKey)
    {
        try { return ParseCore(json, stanzaName, repositoryKey); }
        catch (AgentJobValidationException) { throw; }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or
            KeyNotFoundException or FormatException or OverflowException or ArgumentOutOfRangeException)
        { throw Invalid(); }
    }

    private static ArchiveInventory ParseCore(byte[] json, string stanzaName, int repositoryKey)
    {
        StrictJson(json, 8_388_608);
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() != 1)
            throw Invalid();
        var stanza = doc.RootElement[0];
        if (stanza.GetProperty("name").GetString() != stanzaName) throw Invalid();
        var repo = stanza.GetProperty("repo").EnumerateArray()
            .Where(x => x.GetProperty("key").GetInt32() == repositoryKey).ToArray();
        if (repo.Length != 1 || repo[0].GetProperty("status").GetProperty("code").GetInt32() != 0) throw Invalid();
        var db = stanza.GetProperty("db").EnumerateArray()
            .Where(x => x.GetProperty("repo-key").GetInt32() == repositoryKey).ToArray();
        if (db.Length != 1) throw Invalid();
        var dbId = db[0].GetProperty("id").GetInt32();
        var archive = stanza.GetProperty("archive").EnumerateArray().Where(x =>
            x.GetProperty("database").GetProperty("repo-key").GetInt32() == repositoryKey &&
            x.GetProperty("database").GetProperty("id").GetInt32() == dbId).ToArray();
        if (archive.Length != 1) throw Invalid();
        var archiveId = archive[0].GetProperty("id").GetString() ?? string.Empty;
        var min = archive[0].GetProperty("min").GetString() ?? string.Empty;
        var max = archive[0].GetProperty("max").GetString() ?? string.Empty;
        var systemId = db[0].GetProperty("system-id").ToString();
        var version = db[0].GetProperty("version").GetString() ?? string.Empty;
        if (!Regex.IsMatch(archiveId, "\\A[0-9]{2}-[1-9][0-9]*\\z", RegexOptions.CultureInvariant) ||
            !Regex.IsMatch(min, "\\A[0-9A-F]{24}\\z", RegexOptions.CultureInvariant) ||
            !Regex.IsMatch(max, "\\A[0-9A-F]{24}\\z", RegexOptions.CultureInvariant) ||
            string.CompareOrdinal(min, max) > 0 || !ulong.TryParse(systemId, out var sid) || sid == 0 ||
            !int.TryParse(version.Split('.')[0], out var major) || major is < 14 or > 18)
            throw Invalid();
        var timeline = int.Parse(min[..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        if (int.Parse(max[..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture) != timeline) throw Invalid();
        return new(archiveId, systemId, timeline, major, min, max);
    }

    internal static void StrictJson(byte[] json, int maxBytes)
    {
        if (json.Length is 0 || json.Length > maxBytes) throw Invalid();
        try
        {
            var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = 32, CommentHandling = JsonCommentHandling.Disallow });
            var stack = new Stack<HashSet<string>>();
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.StartObject) stack.Push(new(StringComparer.Ordinal));
                else if (reader.TokenType == JsonTokenType.EndObject) stack.Pop();
                else if (reader.TokenType == JsonTokenType.PropertyName && !stack.Peek().Add(reader.GetString()!)) throw Invalid();
            }
        }
        catch (JsonException) { throw Invalid(); }
    }
    private static AgentJobValidationException Invalid() => new("Agent pgBackRest archive inventory is invalid.");
}

internal static class WalArchiveListParser
{
    internal static bool Contains(byte[] json, string segment)
    {
        try
        {
            WalArchiveInfoParser.StrictJson(json, 1_048_576);
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() > 1024)
                throw new AgentJobValidationException("Agent pgBackRest archive listing is invalid.");
            var pattern = new Regex("\\A(?:[^/]+/)*" + Regex.Escape(segment) + "-[0-9a-fA-F]{40}(?:\\.(?:gz|bz2|lz4|zst))?\\z",
                RegexOptions.CultureInvariant);
            return doc.RootElement.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.Object &&
                x.TryGetProperty("type", out var type) && type.GetString() == "file" &&
                x.TryGetProperty("name", out var name) && pattern.IsMatch(name.GetString() ?? string.Empty));
        }
        catch (AgentJobValidationException) { throw; }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        { throw new AgentJobValidationException("Agent pgBackRest archive listing is invalid."); }
    }
}
