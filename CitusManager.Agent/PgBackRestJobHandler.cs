using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace CitusManager.Agent;

public sealed record PgBackRestInventoryItemV1(
    string Label, string Type, long StartedAtUnixSeconds, long StoppedAtUnixSeconds,
    string? ArchiveStart, string? ArchiveStop, string? LsnStart, string? LsnStop, bool HasError,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PriorBackupLabel = null);

public sealed record PgBackRestResultV1(
    int SchemaVersion, string InstanceId, string RepositoryId, string Stanza,
    string ProviderVersion, bool EncryptionEnabled, string Operation, bool Healthy,
    bool Verified, string? CreatedBackupLabel, string? CreatedBackupType,
    int? ProgressPercent, IReadOnlyList<PgBackRestInventoryItemV1> Inventory,
    IReadOnlyList<string> MissingExpected, IReadOnlyList<string> UnknownExternal,
    DateTimeOffset ObservedAt);

public sealed class PgBackRestJobHandler
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private readonly Guid _agentId;
    private readonly SafeAgentProcessRunner _runner;
    private readonly AgentProcessSafetyOptions _processOptions;
    private readonly AgentDurableIdempotencyStore _store;
    private readonly TimeProvider _time;

    public PgBackRestJobHandler(Guid agentId, SafeAgentProcessRunner runner,
        AgentProcessSafetyOptions processOptions, AgentDurableIdempotencyStore store,
        TimeProvider? timeProvider = null)
    {
        if (agentId == Guid.Empty) throw new AgentJobValidationException("Agent pgBackRest binding is invalid.");
        _agentId = agentId;
        _runner = runner;
        _processOptions = processOptions;
        _store = store;
        _time = timeProvider ?? TimeProvider.System;
    }

    public async Task<PgBackRestResultV1> HandleAsync(Guid authenticatedAgentId, string acquiredInstanceId,
        AgentJobEnvelopeV1 job, CancellationToken cancellationToken)
    {
        try
        {
            var payload = ValidateJob(authenticatedAgentId, acquiredInstanceId, job);
            var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('|',
                job.SchemaVersion, job.JobId, job.Operation, job.Nonce, job.IssuedAt.ToUniversalTime().ToString("O"),
                job.ExpiresAt.ToUniversalTime().ToString("O"), job.Payload.GetRawText()))));
            return await _store.ExecuteAsync(job.IdempotencyKey, fingerprint, job.Nonce,
                ct => ExecuteCoreAsync(job.Operation, payload, ct), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (AgentJobValidationException) { throw; }
        catch (Exception) { throw new AgentJobValidationException("Agent pgBackRest operation failed."); }
    }

    private async Task<PgBackRestResultV1> ExecuteCoreAsync(string operation, Payload payload, CancellationToken ct)
    {
        var versionExecution = await _runner.RunCapturedAsync(
            new(AgentProcessOperation.PgBackRestVersion, payload.InstanceId), ct);
        Version version;
        if (versionExecution.Diagnostic.ExitCode == 0 && !versionExecution.Diagnostic.TimedOut &&
            !versionExecution.Diagnostic.Cancelled && !versionExecution.Diagnostic.OutputLimitExceeded)
            version = ParseNumericVersion(versionExecution.StandardOutput);
        else
        {
            if (versionExecution.Diagnostic.TimedOut || versionExecution.Diagnostic.Cancelled || versionExecution.Diagnostic.OutputLimitExceeded)
                EnsureSuccess(versionExecution, "version");
            var textVersion = await _runner.RunCapturedAsync(
                new(AgentProcessOperation.PgBackRestVersionText, payload.InstanceId), ct);
            EnsureSuccess(textVersion, "version");
            version = ParseTextVersion(textVersion.StandardOutput);
        }
        EnsureMinimumVersion(version, payload.MinimumProviderVersion);

        PgBackRestInventory before;
        if (operation == "PgBackRestCheck")
        {
            EnsureSuccess(await _runner.RunCapturedAsync(Request(AgentProcessOperation.PgBackRestCheck, payload), ct), "check");
            before = await ReadInventoryAsync(payload, ct);
        }
        else before = await ReadInventoryAsync(payload, ct);
        if (!before.Healthy && operation != "PgBackRestInfo")
            throw new AgentJobValidationException("Agent pgBackRest repository is not healthy.");
        var repository = _processOptions.PgBackRestRepositories.Single(x => x.RepositoryId == payload.RepositoryId);
        var encryption = before.EncryptionEnabled && repository.EncryptionEnabled;
        if (payload.RequiredEncryption && !encryption)
            throw new AgentJobValidationException("Agent pgBackRest repository encryption requirement is not met.");

        var verified = false;
        string? createdLabel = null;
        string? createdType = null;
        int? progress = null;
        PgBackRestInventory inventory = before;
        switch (operation)
        {
            case "PgBackRestCheck":
                break;
            case "PgBackRestInfo":
                break;
            case "PgBackRestBackup":
            {
                var processOperation = payload.BackupType switch
                {
                    "full" => AgentProcessOperation.PgBackRestBackupFull,
                    "diff" => AgentProcessOperation.PgBackRestBackupDifferential,
                    "incr" => AgentProcessOperation.PgBackRestBackupIncremental,
                    _ => throw new AgentJobValidationException("Agent pgBackRest backup type is invalid.")
                };
                var execution = await _runner.RunCapturedAsync(Request(processOperation, payload), ct);
                EnsureSuccess(execution, "backup");
                progress = PgBackRestProgressParser.Parse(version, execution.Diagnostic.StandardErrorTail);
                inventory = await ReadInventoryAsync(payload, ct);
                var prior = before.Items.Select(x => x.Label).ToHashSet(StringComparer.Ordinal);
                var created = inventory.Items.Where(x => !prior.Contains(x.Label)).ToArray();
                if (created.Length != 1 || created[0].Type != payload.BackupType || created[0].HasError)
                    throw new AgentJobValidationException("Agent pgBackRest backup inventory did not prove one completed backup.");
                createdLabel = created[0].Label;
                createdType = created[0].Type;
                progress ??= 100;
                break;
            }
            case "PgBackRestVerify":
                EnsureSuccess(await _runner.RunCapturedAsync(Request(AgentProcessOperation.PgBackRestVerify, payload), ct), "verify");
                inventory = await ReadInventoryAsync(payload, ct);
                verified = true;
                break;
            case "PgBackRestExpire":
                if (!_processOptions.AllowPgBackRestExpire)
                    throw new AgentJobValidationException("Agent pgBackRest expiration is disabled.");
                inventory = before;
                foreach (var set in payload.ExactBackupSetIds)
                {
                    if (inventory.Items.All(x => x.Label != set)) continue; // prior/cascade readback proves idempotent absence
                    EnsureSuccess(await _runner.RunCapturedAsync(new(AgentProcessOperation.PgBackRestExpire,
                        payload.InstanceId, payload.RepositoryId, payload.Stanza, set), ct), "expire");
                    inventory = await ReadInventoryAsync(payload, ct);
                }
                if (payload.ExactBackupSetIds.Any(x => inventory.Items.Any(i => i.Label == x)))
                    throw new AgentJobValidationException("Agent pgBackRest expiration readback is incomplete.");
                verified = true;
                break;
            default: throw new AgentJobValidationException("Agent pgBackRest operation is not installed.");
        }

        var labels = inventory.Items.Select(x => x.Label).ToHashSet(StringComparer.Ordinal);
        var expected = payload.ExpectedBackupLabels.ToHashSet(StringComparer.Ordinal);
        var missing = expected.Except(labels).Order(StringComparer.Ordinal).ToArray();
        var unknown = labels.Except(expected).Order(StringComparer.Ordinal).ToArray();
        if (operation == "PgBackRestVerify" && missing.Length != 0)
            throw new AgentJobValidationException("Agent pgBackRest verification inventory is incomplete.");
        return new(1, payload.InstanceId, payload.RepositoryId, payload.Stanza, version.ToString(), encryption,
            operation, inventory.Healthy, verified, createdLabel, createdType, progress,
            inventory.Items, missing, unknown, _time.GetUtcNow());
    }

    private async Task<PgBackRestInventory> ReadInventoryAsync(Payload payload, CancellationToken ct)
    {
        var execution = await _runner.RunCapturedAsync(Request(AgentProcessOperation.PgBackRestInfo, payload), ct);
        EnsureSuccess(execution, "info");
        return PgBackRestInfoParser.Parse(execution.StandardOutput, payload.Stanza,
            _processOptions.PgBackRestRepositories.Single(x => x.RepositoryId == payload.RepositoryId).RepositoryKey);
    }

    private static AgentProcessRequest Request(AgentProcessOperation operation, Payload payload) =>
        new(operation, payload.InstanceId, payload.RepositoryId, payload.Stanza);

    private static void EnsureSuccess(AgentProcessExecution execution, string operation)
    {
        var d = execution.Diagnostic;
        if (d.Cancelled) throw new OperationCanceledException();
        if (d.TimedOut || d.OutputLimitExceeded || d.ExitCode != 0)
            throw new AgentJobValidationException($"Agent pgBackRest {operation} failed safely.");
    }

    private Payload ValidateJob(Guid authenticatedAgentId, string acquiredInstanceId, AgentJobEnvelopeV1 job)
    {
        var now = _time.GetUtcNow();
        if (authenticatedAgentId != _agentId || job.SchemaVersion != 1 || job.JobId == Guid.Empty ||
            job.Operation is not ("PgBackRestCheck" or "PgBackRestInfo" or "PgBackRestBackup" or "PgBackRestVerify" or "PgBackRestExpire") ||
            string.IsNullOrWhiteSpace(job.IdempotencyKey) || job.IdempotencyKey.Length > 255 ||
            string.IsNullOrWhiteSpace(job.Nonce) || job.Nonce.Length > 128 ||
            job.IssuedAt > now.AddMinutes(2) || job.ExpiresAt <= now || job.LeaseExpiresAt <= now ||
            job.ExpiresAt < job.IssuedAt || job.LeaseExpiresAt > job.ExpiresAt)
            throw new AgentJobValidationException("Agent pgBackRest job envelope is invalid or expired.");
        var required = job.Operation switch
        {
            "PgBackRestBackup" => new[] { "instanceId", "repositoryId", "stanza", "minimumProviderVersion", "requiredEncryption", "backupType", "expectedSystemIdentifier", "expectedTimelineId", "expectedPostgresMajor" },
            "PgBackRestVerify" => new[] { "instanceId", "repositoryId", "stanza", "minimumProviderVersion", "requiredEncryption", "expectedBackupLabels" },
            "PgBackRestExpire" => new[] { "instanceId", "repositoryId", "stanza", "minimumProviderVersion", "requiredEncryption", "exactBackupSetIds", "planHash", "inventoryFingerprint", "authorizationHash", "authorization" },
            _ => new[] { "instanceId", "repositoryId", "stanza", "minimumProviderVersion", "requiredEncryption" }
        };
        RequireExactObject(job.Payload, required);
        var payload = job.Payload.Deserialize<Payload>(JsonOptions)
            ?? throw new AgentJobValidationException("Agent pgBackRest payload is invalid.");
        if (payload.InstanceId != acquiredInstanceId ||
            !_processOptions.AllowedInstanceIds.Contains(payload.InstanceId, StringComparer.Ordinal) ||
            !_processOptions.AllowedStanzas.Contains(payload.Stanza, StringComparer.Ordinal) ||
            !_processOptions.PgBackRestRepositories.Any(x => x.RepositoryId == payload.RepositoryId) ||
            payload.ExpectedBackupLabels.Count > 10_000 ||
            payload.ExpectedBackupLabels.Distinct(StringComparer.Ordinal).Count() != payload.ExpectedBackupLabels.Count ||
            payload.ExpectedBackupLabels.Any(x => !PgBackRestInfoParser.BackupLabel.IsMatch(x)) ||
            payload.ExactBackupSetIds.Count > 100 || job.Operation == "PgBackRestExpire" && payload.ExactBackupSetIds.Count == 0 ||
            payload.ExactBackupSetIds.Distinct(StringComparer.Ordinal).Count() != payload.ExactBackupSetIds.Count ||
            payload.ExactBackupSetIds.Any(x => !PgBackRestInfoParser.BackupLabel.IsMatch(x)) ||
            job.Operation == "PgBackRestExpire" && (!Sha256(payload.PlanHash) || !Sha256(payload.InventoryFingerprint) || !Sha256(payload.AuthorizationHash)) ||
            payload.MinimumProviderVersion is { } minimum && !Version.TryParse(minimum, out _) ||
            job.Operation == "PgBackRestBackup" &&
            (!ulong.TryParse(payload.ExpectedSystemIdentifier, NumberStyles.None, CultureInfo.InvariantCulture, out var systemIdentifier) ||
             systemIdentifier == 0 || payload.ExpectedTimelineId is null or <= 0 || payload.ExpectedPostgresMajor is null or < 10))
            throw new AgentJobValidationException("Agent pgBackRest payload binding is invalid.");
        if (job.Operation == "PgBackRestExpire") ValidateExpireAuthorization(payload, job, now);
        return payload;
    }

    private void ValidateExpireAuthorization(Payload payload, AgentJobEnvelopeV1 job, DateTimeOffset now)
    {
        var auth = payload.Authorization ?? throw new AgentJobValidationException("Retention expiration authorization is missing.");
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('|', payload.InstanceId,
            payload.RepositoryId, payload.Stanza, string.Join(',', payload.ExactBackupSetIds), payload.PlanHash,
            payload.InventoryFingerprint, payload.AuthorizationHash))));
        if (auth.Purpose != "retention-expiration" || !string.Equals(auth.BindingDigest, digest, StringComparison.OrdinalIgnoreCase) ||
            auth.KeyVersion <= 0 || !Sha256(auth.KeyId) || auth.IssuedAt > now.AddMinutes(2) || auth.ExpiresAt <= now ||
            auth.ExpiresAt > job.ExpiresAt || auth.ExpiresAt <= auth.IssuedAt || auth.SignatureBase64.Length is < 1 or > 1024 ||
            string.IsNullOrWhiteSpace(_processOptions.RestoreAuthorizationPublicKeyPem))
            throw new AgentJobValidationException("Retention expiration authorization is invalid.");
        byte[] signature;
        try { signature = Convert.FromBase64String(auth.SignatureBase64); }
        catch (FormatException) { throw new AgentJobValidationException("Retention expiration authorization is invalid."); }
        var publicBytes = RestoreAuthorizationKey.ParseSubjectPublicKeyInfo(_processOptions.RestoreAuthorizationPublicKeyPem!);
        using var key = ECDsa.Create(); key.ImportSubjectPublicKeyInfo(publicBytes, out _);
        var keyId = Convert.ToHexStringLower(SHA256.HashData(publicBytes));
        var canonical = string.Join('|', auth.KeyId, auth.KeyVersion, auth.Purpose, auth.BindingDigest,
            auth.IssuedAt.ToUniversalTime().ToString("O"), auth.ExpiresAt.ToUniversalTime().ToString("O"));
        if (!string.Equals(keyId, auth.KeyId, StringComparison.OrdinalIgnoreCase) ||
            !key.VerifyData(Encoding.UTF8.GetBytes(canonical), signature, HashAlgorithmName.SHA256))
            throw new AgentJobValidationException("Retention expiration authorization is invalid.");
    }

    private static bool Sha256(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static Version ParseNumericVersion(byte[] bytes)
    {
        var text = Encoding.UTF8.GetString(bytes).Trim();
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var numeric) || numeric < 1_000_000)
            throw new AgentJobValidationException("Agent pgBackRest version output is invalid.");
        return new(numeric / 1_000_000, numeric / 1_000 % 1_000, numeric % 1_000);
    }

    internal static Version ParseTextVersion(byte[] bytes)
    {
        var text = Encoding.UTF8.GetString(bytes).Trim();
        var match = TextVersion.Match(text);
        if (!match.Success || !Version.TryParse(match.Groups[1].Value, out var version) || version.Major < 1)
            throw new AgentJobValidationException("Agent pgBackRest version output is invalid.");
        return version;
    }

    private static readonly Regex TextVersion = new(
        "\\ApgBackRest ([0-9]+\\.[0-9]+(?:\\.[0-9]+){0,2})\\z", RegexOptions.CultureInvariant);

    private static void EnsureMinimumVersion(Version installed, string? minimum)
    {
        if (minimum is not null && (!Version.TryParse(minimum, out var required) || installed < required))
            throw new AgentJobValidationException("Installed pgBackRest version does not meet the immutable profile minimum.");
    }

    private static void RequireExactObject(JsonElement value, params string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new AgentJobValidationException("Agent pgBackRest payload is invalid.");
        var actual = value.EnumerateObject().Select(x => x.Name).ToArray();
        if (actual.Length != names.Length || actual.Distinct(StringComparer.Ordinal).Count() != actual.Length ||
            actual.Except(names, StringComparer.Ordinal).Any())
            throw new AgentJobValidationException("Agent pgBackRest payload contains unknown or duplicate fields.");
    }

    private sealed record Payload(
        [property: JsonPropertyName("instanceId")] string InstanceId,
        [property: JsonPropertyName("repositoryId")] string RepositoryId,
        [property: JsonPropertyName("stanza")] string Stanza,
        [property: JsonPropertyName("minimumProviderVersion")] string? MinimumProviderVersion,
        [property: JsonPropertyName("requiredEncryption")] bool RequiredEncryption,
        [property: JsonPropertyName("backupType")] string? BackupType = null,
        [property: JsonPropertyName("expectedBackupLabels")] IReadOnlyList<string>? Expected = null,
        [property: JsonPropertyName("expectedSystemIdentifier")] string? ExpectedSystemIdentifier = null,
        [property: JsonPropertyName("expectedTimelineId")] int? ExpectedTimelineId = null,
        [property: JsonPropertyName("expectedPostgresMajor")] int? ExpectedPostgresMajor = null,
        [property: JsonPropertyName("exactBackupSetIds")] IReadOnlyList<string>? ExactSets = null,
        [property: JsonPropertyName("planHash")] string? PlanHash = null,
        [property: JsonPropertyName("inventoryFingerprint")] string? InventoryFingerprint = null,
        [property: JsonPropertyName("authorizationHash")] string? AuthorizationHash = null,
        [property: JsonPropertyName("authorization")] ExpireAuthorization? Authorization = null)
    {
        [JsonIgnore] public IReadOnlyList<string> ExpectedBackupLabels => Expected ?? [];
        [JsonIgnore] public IReadOnlyList<string> ExactBackupSetIds => ExactSets ?? [];
    }
    private sealed record ExpireAuthorization(
        [property: JsonPropertyName("keyId")] string KeyId,
        [property: JsonPropertyName("keyVersion")] int KeyVersion,
        [property: JsonPropertyName("purpose")] string Purpose,
        [property: JsonPropertyName("bindingDigest")] string BindingDigest,
        [property: JsonPropertyName("issuedAt")] DateTimeOffset IssuedAt,
        [property: JsonPropertyName("expiresAt")] DateTimeOffset ExpiresAt,
        [property: JsonPropertyName("signatureBase64")] string SignatureBase64);
}

internal sealed record PgBackRestInventory(bool Healthy, bool EncryptionEnabled, IReadOnlyList<PgBackRestInventoryItemV1> Items);

internal static class PgBackRestInfoParser
{
    internal static readonly Regex BackupLabel = new("\\A[0-9]{8}-[0-9]{6}F(?:_[0-9]{8}-[0-9]{6}[DI])?\\z", RegexOptions.CultureInvariant);

    internal static PgBackRestInventory Parse(byte[] json, string expectedStanza, int repositoryKey)
    {
        if (json.Length is 0 or > 8_388_608) throw new AgentJobValidationException("Agent pgBackRest info output is invalid.");
        ValidateJson(json);
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
        if (document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.GetArrayLength() != 1)
            throw new AgentJobValidationException("Agent pgBackRest info output is ambiguous.");
        var stanza = document.RootElement[0];
        if (!TryString(stanza, "name", out var name) || name != expectedStanza)
            throw new AgentJobValidationException("Agent pgBackRest info stanza binding is invalid.");
        var healthy = TryObject(stanza, "status", out var status) && TryInt(status, "code", out var statusCode) && statusCode == 0;
        var encryption = false;
        if (!stanza.TryGetProperty("repo", out var repositories) || repositories.ValueKind != JsonValueKind.Array)
            throw new AgentJobValidationException("Agent pgBackRest repository inventory binding is invalid.");
        var matching = repositories.EnumerateArray().Where(x => TryInt(x, "key", out var key) && key == repositoryKey).ToArray();
        if (matching.Length != 1) throw new AgentJobValidationException("Agent pgBackRest repository inventory binding is invalid.");
        if (TryString(matching[0], "cipher", out var cipher))
            encryption = cipher == "aes-256-cbc";
        if (!TryObject(matching[0], "status", out var repoStatus) || !TryInt(repoStatus, "code", out var repoCode))
            throw new AgentJobValidationException("Agent pgBackRest repository status evidence is invalid.");
        healthy &= repoCode == 0;
        var items = new List<PgBackRestInventoryItemV1>();
        if (stanza.TryGetProperty("backup", out var backups))
        {
            if (backups.ValueKind != JsonValueKind.Array || backups.GetArrayLength() > 100_000)
                throw new AgentJobValidationException("Agent pgBackRest backup inventory is invalid.");
            foreach (var item in backups.EnumerateArray())
            {
                if (!TryString(item, "label", out var label) || !BackupLabel.IsMatch(label) ||
                    !TryString(item, "type", out var type) || type is not ("full" or "diff" or "incr") ||
                    !TryObject(item, "timestamp", out var timestamp) || !TryLong(timestamp, "start", out var start) ||
                    !TryLong(timestamp, "stop", out var stop) || start <= 0 || stop < start)
                    throw new AgentJobValidationException("Agent pgBackRest backup inventory item is invalid.");
                var error = item.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.True;
                string? archiveStart = null, archiveStop = null, lsnStart = null, lsnStop = null;
                if (TryObject(item, "archive", out var archive))
                {
                    if (TryString(archive, "start", out var a)) archiveStart = a;
                    if (TryString(archive, "stop", out var b)) archiveStop = b;
                }
                if (TryObject(item, "lsn", out var lsn))
                {
                    if (TryString(lsn, "start", out var a)) lsnStart = a;
                    if (TryString(lsn, "stop", out var b)) lsnStop = b;
                }
                if ((archiveStart is null) != (archiveStop is null) ||
                    (lsnStart is null) != (lsnStop is null) ||
                    archiveStart is not null && (!WalSegment.IsMatch(archiveStart) || !WalSegment.IsMatch(archiveStop!)) ||
                    lsnStart is not null && (!PostgresLsn.IsMatch(lsnStart) || !PostgresLsn.IsMatch(lsnStop!)))
                    throw new AgentJobValidationException("Agent pgBackRest backup range evidence is invalid.");
                string? prior = null;
                if (TryString(item, "prior", out var priorValue)) prior = priorValue;
                if (prior is not null && !BackupLabel.IsMatch(prior))
                    throw new AgentJobValidationException("Agent pgBackRest backup ancestry is invalid.");
                if (type == "full" && prior is not null)
                    throw new AgentJobValidationException("Agent pgBackRest backup ancestry is invalid.");
                items.Add(new(label, type, start, stop, archiveStart, archiveStop, lsnStart, lsnStop, error, prior));
            }
        }
        if (items.Select(x => x.Label).Distinct(StringComparer.Ordinal).Count() != items.Count)
            throw new AgentJobValidationException("Agent pgBackRest backup inventory contains duplicate labels.");
        return new(healthy, encryption, items.OrderBy(x => x.Label, StringComparer.Ordinal).ToArray());
    }

    private static void ValidateJson(byte[] json)
    {
        var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = 32, CommentHandling = JsonCommentHandling.Disallow });
        var objects = new Stack<HashSet<string>>();
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.StartObject) objects.Push(new(StringComparer.Ordinal));
            else if (reader.TokenType == JsonTokenType.EndObject) objects.Pop();
            else if (reader.TokenType == JsonTokenType.PropertyName && !objects.Peek().Add(reader.GetString()!))
                throw new AgentJobValidationException("Agent pgBackRest info JSON contains duplicate fields.");
        }
    }

    private static bool TryObject(JsonElement x, string name, out JsonElement value)
    {
        value = default;
        return x.ValueKind == JsonValueKind.Object && x.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Object;
    }
    private static bool TryString(JsonElement x, string name, out string value)
    {
        value = string.Empty;
        return x.ValueKind == JsonValueKind.Object && x.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String &&
               (value = p.GetString() ?? string.Empty).Length <= 256;
    }
    private static bool TryInt(JsonElement x, string name, out int value)
    {
        value = default;
        return x.TryGetProperty(name, out var p) && p.TryGetInt32(out value);
    }
    private static bool TryLong(JsonElement x, string name, out long value)
    {
        value = default;
        return x.TryGetProperty(name, out var p) && p.TryGetInt64(out value);
    }

    private static readonly Regex WalSegment = new("\\A[0-9A-F]{24}\\z", RegexOptions.CultureInvariant);
    private static readonly Regex PostgresLsn = new("\\A[0-9A-F]+/[0-9A-F]+\\z", RegexOptions.CultureInvariant);
}

internal static partial class PgBackRestProgressParser
{
    internal static int? Parse(Version version, string output)
    {
        if (version.Major != 2 || version.Minor < 40 || version.Minor > 99 || output.Length > 16_384) return null;
        var matches = Percent().Matches(output);
        if (matches.Count == 0) return null;
        return matches.Select(x => int.Parse(x.Groups[1].Value, CultureInfo.InvariantCulture)).Where(x => x is >= 0 and <= 100).DefaultIfEmpty().Max();
    }

    [GeneratedRegex("([0-9]{1,3})%\\)", RegexOptions.CultureInvariant)]
    private static partial Regex Percent();
}
