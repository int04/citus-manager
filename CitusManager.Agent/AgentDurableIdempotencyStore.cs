using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CitusManager.Agent;

public sealed class AgentDurableStoreException(string message) : Exception(message);
public sealed class AgentDurableProgressConflictException(string message) : AgentJobValidationException(message);

public sealed class AgentDurableIdempotencyStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _path;
    private readonly string _keyPath;
    private readonly string _markerPath;
    private readonly int _maximumOutcomes;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public AgentDurableIdempotencyStore(string path, int maximumOutcomes = 2048)
    {
        if (string.IsNullOrWhiteSpace(path) || maximumOutcomes is < 16 or > 100_000)
            throw new AgentDurableStoreException("Agent durable store configuration is invalid.");
        _path = Path.GetFullPath(path);
        _keyPath = _path + ".key";
        _markerPath = _path + ".initialized";
        _maximumOutcomes = maximumOutcomes;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (File.Exists(_markerPath))
            {
                _ = await LoadAsync(cancellationToken);
                return;
            }
            if (File.Exists(_path) || File.Exists(_keyPath))
                throw new AgentDurableStoreException("Agent durable store bootstrap state is inconsistent.");
            var key = await LoadOrCreateKeyAsync(cancellationToken);
            await SaveAsync(new State(), cancellationToken);
            var marker = Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes("citus-manager-agent-store-v1")));
            await AtomicWriteAsync(_markerPath, Encoding.ASCII.GetBytes(marker), cancellationToken);
        }
        finally { _gate.Release(); }
    }

    public async Task ValidateAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try { _ = await LoadAsync(cancellationToken); }
        finally { _gate.Release(); }
    }

    public async Task<T> ExecuteAsync<T>(string idempotencyKey, string fingerprint, string nonce,
        Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        if (!SafeToken(idempotencyKey, 255) || !SafeToken(fingerprint, 128) || !SafeToken(nonce, 128))
            throw new AgentJobValidationException("Agent durable receipt binding is invalid.");
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var state = await LoadAsync(cancellationToken);
            if (state.Outcomes.TryGetValue(idempotencyKey, out var previous))
            {
                if (!FixedEquals(previous.Fingerprint, fingerprint))
                    throw new AgentJobValidationException("Idempotency key is already bound to another job.");
                try { return previous.Result.Deserialize<T>(JsonOptions)!; }
                catch (JsonException) { throw new AgentDurableStoreException("Agent durable store is invalid."); }
            }
            var nonceHash = Hash(nonce);
            if (state.NonceHashes.Contains(nonceHash, StringComparer.Ordinal))
                throw new AgentJobValidationException("Job nonce was already used.");

            var result = await action(cancellationToken);
            state.NonceHashes.Add(nonceHash);
            state.Outcomes.Add(idempotencyKey, new(fingerprint, JsonSerializer.SerializeToElement(result, JsonOptions), DateTimeOffset.UtcNow));
            Trim(state);
            // Once the operation succeeds, finish its atomic receipt even during shutdown.
            await SaveAsync(state, CancellationToken.None);
            return result;
        }
        finally { _gate.Release(); }
    }

    public async Task<T> ExecuteWithDurableProgressAsync<T>(string idempotencyKey, string fingerprint, string nonce,
        Func<DurableProgressContext, CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        if (!SafeToken(idempotencyKey, 255) || !SafeToken(fingerprint, 128) || !SafeToken(nonce, 128))
            throw new AgentJobValidationException("Agent durable receipt binding is invalid.");
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var state = await LoadAsync(cancellationToken);
            if (state.Outcomes.TryGetValue(idempotencyKey, out var previous))
            {
                if (!FixedEquals(previous.Fingerprint, fingerprint))
                    throw new AgentJobValidationException("Idempotency key is already bound to another job.");
                try { return previous.Result.Deserialize<T>(JsonOptions)!; }
                catch (JsonException) { throw new AgentDurableStoreException("Agent durable store is invalid."); }
            }
            var nonceHash = Hash(nonce);
            state.Progress.TryGetValue(idempotencyKey, out var priorProgress);
            if (priorProgress is not null &&
                (!FixedEquals(priorProgress.Fingerprint, fingerprint) || !FixedEquals(priorProgress.NonceHash, nonceHash)))
                throw new AgentDurableProgressConflictException("Durable operation progress is bound to another job.");
            if (priorProgress is null && state.NonceHashes.Contains(nonceHash, StringComparer.Ordinal))
                throw new AgentJobValidationException("Job nonce was already used.");

            async Task Persist(string stage, CancellationToken _)
            {
                if (!SafeToken(stage, 128)) throw new AgentJobValidationException("Durable operation stage is invalid.");
                state.Progress[idempotencyKey] = new(fingerprint, nonceHash, stage, DateTimeOffset.UtcNow);
                // Irreversible intent must survive cancellation and process termination before the side effect begins.
                await SaveAsync(state, CancellationToken.None);
            }
            var context = new DurableProgressContext(priorProgress?.Stage, Persist);
            var result = await action(context, cancellationToken);
            state.NonceHashes.Add(nonceHash);
            state.Progress.Remove(idempotencyKey);
            state.Outcomes.Add(idempotencyKey, new(fingerprint,
                JsonSerializer.SerializeToElement(result, JsonOptions), DateTimeOffset.UtcNow));
            Trim(state);
            await SaveAsync(state, CancellationToken.None);
            return result;
        }
        finally { _gate.Release(); }
    }

    private async Task<State> LoadAsync(CancellationToken ct)
    {
        if (!File.Exists(_markerPath) || !File.Exists(_path) || !File.Exists(_keyPath))
            throw new AgentDurableStoreException("Agent durable store is not initialized or is incomplete.");
        try
        {
            var key = await ReadKeyAsync(ct);
            var marker = await File.ReadAllTextAsync(_markerPath, ct);
            var expectedMarker = Convert.ToHexString(HMACSHA256.HashData(key,
                Encoding.UTF8.GetBytes("citus-manager-agent-store-v1")));
            if (!FixedEquals(marker, expectedMarker))
                throw new AgentDurableStoreException("Agent durable store bootstrap authentication failed.");
            var bytes = await File.ReadAllBytesAsync(_path, ct);
            if (bytes.Length is 0 or > 16_777_216) throw new AgentDurableStoreException("Agent durable store is invalid.");
            var envelope = JsonSerializer.Deserialize<Envelope>(bytes, JsonOptions)
                ?? throw new AgentDurableStoreException("Agent durable store is invalid.");
            if (envelope.SchemaVersion != 1 || string.IsNullOrWhiteSpace(envelope.PayloadBase64) ||
                string.IsNullOrWhiteSpace(envelope.Mac))
                throw new AgentDurableStoreException("Agent durable store is invalid.");
            byte[] payload;
            try { payload = Convert.FromBase64String(envelope.PayloadBase64); }
            catch (FormatException) { throw new AgentDurableStoreException("Agent durable store is invalid."); }
            var expected = HMACSHA256.HashData(key, payload);
            byte[] actual;
            try { actual = Convert.FromHexString(envelope.Mac); }
            catch (FormatException) { throw new AgentDurableStoreException("Agent durable store authentication failed."); }
            if (!CryptographicOperations.FixedTimeEquals(expected, actual))
                throw new AgentDurableStoreException("Agent durable store authentication failed.");
            return JsonSerializer.Deserialize<State>(payload, JsonOptions)
                ?? throw new AgentDurableStoreException("Agent durable store is invalid.");
        }
        catch (AgentDurableStoreException) { throw; }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        { throw new AgentDurableStoreException("Agent durable store is unavailable or invalid."); }
    }

    private async Task SaveAsync(State state, CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        RestrictDirectory(directory);
        var key = await LoadOrCreateKeyAsync(ct);
        var payload = JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions);
        var mac = Convert.ToHexString(HMACSHA256.HashData(key, payload));
        var temporary = _path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, new Envelope(1, Convert.ToBase64String(payload), mac), JsonOptions, ct);
                await stream.FlushAsync(ct);
            }
            RestrictFile(temporary);
            File.Move(temporary, _path, true);
            RestrictFile(_path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static async Task AtomicWriteAsync(string path, byte[] bytes, CancellationToken ct)
    {
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(bytes, ct);
                await stream.FlushAsync(ct);
            }
            RestrictFile(temporary);
            File.Move(temporary, path, false);
            RestrictFile(path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private async Task<byte[]> LoadOrCreateKeyAsync(CancellationToken ct)
    {
        if (File.Exists(_keyPath)) return await ReadKeyAsync(ct);
        var key = RandomNumberGenerator.GetBytes(32);
        var temporary = _keyPath + ".tmp-" + Guid.NewGuid().ToString("N");
        await File.WriteAllBytesAsync(temporary, key, ct);
        RestrictFile(temporary);
        try { File.Move(temporary, _keyPath, false); }
        catch (IOException) { File.Delete(temporary); }
        return await ReadKeyAsync(ct);
    }

    private async Task<byte[]> ReadKeyAsync(CancellationToken ct)
    {
        if (!File.Exists(_keyPath)) throw new AgentDurableStoreException("Agent durable store key is unavailable.");
        var key = await File.ReadAllBytesAsync(_keyPath, ct);
        if (key.Length != 32) throw new AgentDurableStoreException("Agent durable store key is invalid.");
        return key;
    }

    private void Trim(State state)
    {
        if (state.Outcomes.Count <= _maximumOutcomes) return;
        foreach (var key in state.Outcomes.OrderBy(x => x.Value.RecordedAt).Take(state.Outcomes.Count - _maximumOutcomes).Select(x => x.Key).ToArray())
            state.Outcomes.Remove(key);
        state.NonceHashes = state.NonceHashes.TakeLast(_maximumOutcomes).ToList();
    }

    private static void RestrictDirectory(string path)
    {
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
    private static void RestrictFile(string path)
    {
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
    private static bool SafeToken(string value, int max) => !string.IsNullOrWhiteSpace(value) && value.Length <= max &&
        value.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or ':');
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static bool FixedEquals(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));

    private sealed record Envelope(int SchemaVersion, string PayloadBase64, string Mac);
    private sealed class State
    {
        public List<string> NonceHashes { get; set; } = [];
        public Dictionary<string, Outcome> Outcomes { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, Progress> Progress { get; set; } = new(StringComparer.Ordinal);
    }
    private sealed record Outcome(string Fingerprint, JsonElement Result, DateTimeOffset RecordedAt);
    private sealed record Progress(string Fingerprint, string NonceHash, string Stage, DateTimeOffset RecordedAt);
}

public sealed class DurableProgressContext(
    string? stage,
    Func<string, CancellationToken, Task> persist)
{
    public string? Stage { get; } = stage;
    public Task PersistAsync(string nextStage, CancellationToken cancellationToken) => persist(nextStage, cancellationToken);
}
