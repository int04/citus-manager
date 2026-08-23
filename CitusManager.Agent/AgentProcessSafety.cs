using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace CitusManager.Agent;

public enum AgentProcessOperation
{
    PostgreSqlVersion = 0,
    PgBackRestVersion = 1,
    PgBackRestCheck = 2,
    PgBackRestInfo = 3,
    PgBackRestBackupFull = 4,
    PgBackRestBackupDifferential = 5,
    PgBackRestBackupIncremental = 6,
    PgBackRestVerify = 7,
    PgBackRestVersionText = 8,
    PgBackRestArchiveList = 9,
    PhysicalStopInstance = 10,
    PhysicalPgBackRestRestore = 11,
    PhysicalStartIsolated = 12,
    PhysicalObserveRecovery = 13,
    PhysicalPromote = 14,
    PhysicalResume = 15,
    SnapshotValidateAndStartIsolated = 16,
    SnapshotObserveStorage = 17,
    RestoreDrillCleanup = 18,
    PgBackRestExpire = 19
}

public sealed record AgentProcessRequest(
    AgentProcessOperation Operation, string InstanceId, string? RepositoryId = null,
    string? Stanza = null, string? BackupSet = null, string? ArchiveId = null,
    string? WalSegment = null, string? ServiceId = null, string? DataDirectory = null,
    string? RecoveryTargetName = null, IReadOnlyList<string>? TablespaceMappingIds = null);

public sealed record AgentPgBackRestRepository(string RepositoryId, int RepositoryKey, bool EncryptionEnabled);
public sealed record AgentPhysicalRestoreTarget(string InstanceId, string ServiceId, string StorageRoot, string DataDirectory,
    string DataDirectoryHash, string SystemIdentifier, int TimelineId, int PostgresMajor,
    IReadOnlyList<AgentTablespaceMapping> Tablespaces);
public sealed record AgentTablespaceMapping(string MappingId, string SourcePath, string TargetPath);

public sealed class AgentProcessSafetyOptions
{
    public required string PostgreSqlExecutablePath { get; init; }
    public string? PgBackRestExecutablePath { get; init; }
    public bool AllowPgBackRestRead { get; init; }
    public bool AllowPgBackRestBackup { get; init; }
    public bool AllowWalCoverageRead { get; init; }
    public bool AllowWalSwitch { get; init; }
    public bool AllowPhysicalStop { get; init; }
    public bool AllowPhysicalPrepare { get; init; }
    public bool AllowPhysicalRestore { get; init; }
    public bool AllowPhysicalConfigureRecovery { get; init; }
    public bool AllowPhysicalStartIsolated { get; init; }
    public bool AllowPhysicalObserve { get; init; }
    public bool AllowPhysicalPromoteResume { get; init; }
    public bool AllowSnapshotRestore { get; init; }
    public bool AllowRestoreDrillCleanup { get; init; }
    public bool AllowPgBackRestExpire { get; init; }
    public string? PhysicalServiceWrapperPath { get; init; }
    public string? PhysicalRecoveryWrapperPath { get; init; }
    public string? RestoreAuthorizationPublicKeyPem { get; init; }
    public IReadOnlyList<AgentPhysicalRestoreTarget> PhysicalRestoreTargets { get; init; } = [];
    public required IReadOnlyList<string> ExecutableRoots { get; init; }
    public required IReadOnlyList<string> AllowedInstanceIds { get; init; }
    public IReadOnlyList<string> AllowedStanzas { get; init; } = [];
    public IReadOnlyList<AgentPgBackRestRepository> PgBackRestRepositories { get; init; } = [];
    public IReadOnlyList<string> AllowedServices { get; init; } = [];
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(15);
    public int OutputTailBytes { get; init; } = 16 * 1024;
    public long MaximumOutputBytes { get; init; } = 1024 * 1024;
    public IReadOnlyList<string> SensitiveValues { get; init; } = [];
}

public sealed record AgentProcessDiagnostic(
    AgentProcessOperation Operation, int? ExitCode, bool TimedOut, bool Cancelled, bool OutputLimitExceeded,
    long StandardOutputBytes, long StandardErrorBytes, bool OutputTruncated,
    string StandardOutputTail, string StandardErrorTail, long DurationMilliseconds);

public sealed class AgentProcessException(string message) : Exception(message);

public sealed class SafeAgentProcessRunner
{
    private readonly AgentProcessSafetyOptions _options;
    private readonly Func<AgentProcessRequest, ProcessStartInfo>? _testStartInfoFactory;

    public SafeAgentProcessRunner(AgentProcessSafetyOptions options)
    {
        _options = options;
        ValidateConfiguration(options);
    }

    internal SafeAgentProcessRunner(AgentProcessSafetyOptions options,
        Func<AgentProcessRequest, ProcessStartInfo> testStartInfoFactory) : this(options) =>
        _testStartInfoFactory = testStartInfoFactory;

    public async Task<AgentProcessDiagnostic> RunAsync(AgentProcessRequest request, CancellationToken cancellationToken)
        => (await RunCapturedAsync(request, cancellationToken)).Diagnostic;

    internal async Task<AgentProcessExecution> RunCapturedAsync(AgentProcessRequest request, CancellationToken cancellationToken)
    {
        ValidateRequest(request);
        if (!Enum.IsDefined(request.Operation) || !_options.AllowedInstanceIds.Contains(request.InstanceId, StringComparer.Ordinal))
            throw new AgentProcessException("Agent process request is not allowlisted.");
        var start = Stopwatch.GetTimestamp();
        var info = _testStartInfoFactory?.Invoke(request) ?? BuildStartInfo(request);
        using var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        try
        {
            if (!process.Start()) throw new AgentProcessException("Allowlisted process could not be started.");
        }
        catch (AgentProcessException) { throw; }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        { throw new AgentProcessException("Allowlisted process could not be started."); }

        using var outputLimitSignal = new CancellationTokenSource();
        var budget = new SharedOutputBudget(_options.MaximumOutputBytes, outputLimitSignal);
        var stdout = CaptureAsync(process.StandardOutput.BaseStream, budget, CancellationToken.None);
        var stderr = CaptureAsync(process.StandardError.BaseStream, budget, CancellationToken.None);
        var timedOut = false;
        var cancelled = false;
        var outputLimitExceeded = false;
        using var timeout = new CancellationTokenSource(_options.Timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, timeout.Token, outputLimitSignal.Token);
        try { await process.WaitForExitAsync(linked.Token); }
        catch (OperationCanceledException)
        {
            cancelled = cancellationToken.IsCancellationRequested;
            outputLimitExceeded = !cancelled && budget.Exceeded;
            timedOut = !cancelled && !outputLimitExceeded && timeout.IsCancellationRequested;
            await TerminateAsync(process);
        }
        outputLimitExceeded |= budget.Exceeded;
        if (outputLimitExceeded && !process.HasExited)
        {
            await TerminateAsync(process);
        }
        Capture outCapture;
        Capture errCapture;
        try
        {
            var captures = await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(5));
            outCapture = captures[0];
            errCapture = captures[1];
        }
        catch (TimeoutException)
        {
            process.StandardOutput.Close();
            process.StandardError.Close();
            throw new AgentProcessException("Allowlisted process output did not close after termination.");
        }
        var diagnostic = new AgentProcessDiagnostic(request.Operation, process.HasExited ? process.ExitCode : null, timedOut, cancelled, outputLimitExceeded,
            outCapture.TotalBytes, errCapture.TotalBytes,
            outCapture.TotalBytes > _options.OutputTailBytes || errCapture.TotalBytes > _options.OutputTailBytes ||
                outCapture.TotalBytes + errCapture.TotalBytes > _options.MaximumOutputBytes,
            AgentDiagnosticRedactor.Redact(outCapture.Tail, _options.SensitiveValues),
            AgentDiagnosticRedactor.Redact(errCapture.Tail, _options.SensitiveValues),
            (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        return new(diagnostic, outCapture.Bytes);
    }

    private static async Task TerminateAsync(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException) { throw new AgentProcessException("Allowlisted process tree did not terminate within the safety bound."); }
    }

    internal ProcessStartInfo BuildStartInfo(AgentProcessRequest request)
    {
        ValidateRequest(request);
        // This switch is the command surface: caller data can select only an enum. It cannot
        // supply an executable, argv token, shell fragment, working directory or environment.
        var pgBackRest = request.Operation is not AgentProcessOperation.PostgreSqlVersion and
            not AgentProcessOperation.PhysicalStopInstance and not AgentProcessOperation.PhysicalStartIsolated and
            not AgentProcessOperation.PhysicalObserveRecovery and not AgentProcessOperation.PhysicalPromote and
            not AgentProcessOperation.PhysicalResume and not AgentProcessOperation.SnapshotValidateAndStartIsolated and
            not AgentProcessOperation.SnapshotObserveStorage and not AgentProcessOperation.RestoreDrillCleanup;
        var executable = request.Operation switch
        {
            AgentProcessOperation.PhysicalStopInstance or AgentProcessOperation.PhysicalStartIsolated or
                AgentProcessOperation.SnapshotValidateAndStartIsolated or AgentProcessOperation.SnapshotObserveStorage or
                AgentProcessOperation.RestoreDrillCleanup
                => _options.PhysicalServiceWrapperPath!,
            AgentProcessOperation.PhysicalObserveRecovery or AgentProcessOperation.PhysicalPromote or AgentProcessOperation.PhysicalResume => _options.PhysicalRecoveryWrapperPath!,
            _ => pgBackRest ? _options.PgBackRestExecutablePath! : _options.PostgreSqlExecutablePath
        };
        var info = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        switch (request.Operation)
        {
            case AgentProcessOperation.PostgreSqlVersion:
                info.ArgumentList.Add("--version");
                break;
            case AgentProcessOperation.PgBackRestVersion:
                info.ArgumentList.Add("version");
                info.ArgumentList.Add("--output=num");
                break;
            case AgentProcessOperation.PgBackRestVersionText:
                info.ArgumentList.Add("version");
                break;
            case AgentProcessOperation.PgBackRestCheck:
                AddPgBackRestBinding(info, request);
                info.ArgumentList.Add("--log-level-console=error");
                info.ArgumentList.Add("check");
                break;
            case AgentProcessOperation.PgBackRestInfo:
                AddPgBackRestBinding(info, request);
                info.ArgumentList.Add("--output=json");
                info.ArgumentList.Add("--log-level-console=error");
                info.ArgumentList.Add("info");
                break;
            case AgentProcessOperation.PgBackRestBackupFull:
            case AgentProcessOperation.PgBackRestBackupDifferential:
            case AgentProcessOperation.PgBackRestBackupIncremental:
                AddPgBackRestBinding(info, request);
                info.ArgumentList.Add("--type=" + (request.Operation switch
                {
                    AgentProcessOperation.PgBackRestBackupFull => "full",
                    AgentProcessOperation.PgBackRestBackupDifferential => "diff",
                    _ => "incr"
                }));
                info.ArgumentList.Add("--log-level-console=info");
                info.ArgumentList.Add("backup");
                break;
            case AgentProcessOperation.PgBackRestVerify:
                AddPgBackRestBinding(info, request);
                if (request.BackupSet is not null) info.ArgumentList.Add("--set=" + request.BackupSet);
                info.ArgumentList.Add("--output=none");
                info.ArgumentList.Add("--log-level-console=error");
                info.ArgumentList.Add("verify");
                break;
            case AgentProcessOperation.PgBackRestExpire:
                AddPgBackRestBinding(info, request);
                info.ArgumentList.Add("--set=" + request.BackupSet);
                info.ArgumentList.Add("--log-level-console=error");
                info.ArgumentList.Add("expire");
                break;
            case AgentProcessOperation.PgBackRestArchiveList:
                AddPgBackRestBinding(info, request);
                info.ArgumentList.Add("--output=json");
                info.ArgumentList.Add("--log-level-console=error");
                info.ArgumentList.Add("--recurse");
                info.ArgumentList.Add("--filter=^" + request.WalSegment + "-");
                info.ArgumentList.Add("repo-ls");
                info.ArgumentList.Add("archive/" + request.Stanza + "/" + request.ArchiveId + "/" + request.WalSegment![..16]);
                break;
            case AgentProcessOperation.PhysicalStopInstance:
                info.ArgumentList.Add("stop");
                info.ArgumentList.Add(request.ServiceId!);
                break;
            case AgentProcessOperation.PhysicalStartIsolated:
                info.ArgumentList.Add("start-isolated");
                info.ArgumentList.Add(request.ServiceId!);
                info.ArgumentList.Add(request.DataDirectory!);
                break;
            case AgentProcessOperation.SnapshotValidateAndStartIsolated:
            case AgentProcessOperation.SnapshotObserveStorage:
                info.ArgumentList.Add(request.Operation == AgentProcessOperation.SnapshotValidateAndStartIsolated
                    ? "snapshot-validate-start-isolated" : "snapshot-observe-storage");
                info.ArgumentList.Add(request.ServiceId!);
                info.ArgumentList.Add(request.DataDirectory!);
                foreach (var binding in request.TablespaceMappingIds ?? []) info.ArgumentList.Add(binding);
                break;
            case AgentProcessOperation.RestoreDrillCleanup:
                info.ArgumentList.Add("restore-drill-cleanup");
                info.ArgumentList.Add(request.ServiceId!);
                info.ArgumentList.Add(request.DataDirectory!);
                break;
            case AgentProcessOperation.PhysicalObserveRecovery:
                info.ArgumentList.Add("observe-target");
                info.ArgumentList.Add(request.InstanceId);
                info.ArgumentList.Add(request.DataDirectory!);
                info.ArgumentList.Add(request.RecoveryTargetName!);
                break;
            case AgentProcessOperation.PhysicalPromote:
            case AgentProcessOperation.PhysicalResume:
                info.ArgumentList.Add(request.Operation == AgentProcessOperation.PhysicalPromote ? "promote" : "resume");
                info.ArgumentList.Add(request.InstanceId);
                info.ArgumentList.Add(request.DataDirectory!);
                info.ArgumentList.Add(request.RecoveryTargetName!);
                break;
            case AgentProcessOperation.PhysicalPgBackRestRestore:
                AddPgBackRestBinding(info, request);
                info.ArgumentList.Add("--set=" + request.BackupSet);
                info.ArgumentList.Add("--pg1-path=" + request.DataDirectory);
                info.ArgumentList.Add("--type=name");
                info.ArgumentList.Add("--target=" + request.RecoveryTargetName);
                info.ArgumentList.Add("--target-action=pause");
                foreach (var id in request.TablespaceMappingIds ?? [])
                {
                    var mapping = Target(request).Tablespaces.Single(x => x.MappingId == id);
                    info.ArgumentList.Add("--tablespace-map=" + mapping.SourcePath + "=" + mapping.TargetPath);
                }
                info.ArgumentList.Add("--log-level-console=error");
                info.ArgumentList.Add("restore");
                break;
            default: throw new AgentProcessException("Agent process operation has no installed wrapper.");
        }
        info.Environment.Clear();
        return info;
    }

    private async Task<Capture> CaptureAsync(Stream stream, SharedOutputBudget budget, CancellationToken ct)
    {
        var tail = new Queue<byte>(_options.OutputTailBytes);
        using var captured = new MemoryStream(capacity: (int)Math.Min(_options.MaximumOutputBytes, 1_048_576));
        var buffer = new byte[4096];
        long total = 0;
        while (true)
        {
            int read;
            try { read = await stream.ReadAsync(buffer, ct); }
            catch (Exception exception) when (exception is ObjectDisposedException or IOException) { break; }
            if (read == 0) break;
            total += read;
            budget.Observe(read);
            if (captured.Length < _options.MaximumOutputBytes)
            {
                var remaining = (int)Math.Min(read, _options.MaximumOutputBytes - captured.Length);
                captured.Write(buffer, 0, remaining);
            }
            for (var index = 0; index < read; index++)
            {
                if (tail.Count == _options.OutputTailBytes) tail.Dequeue();
                tail.Enqueue(buffer[index]);
            }
        }
        return new(total, Encoding.UTF8.GetString(tail.ToArray()), captured.ToArray());
    }

    private static void ValidateConfiguration(AgentProcessSafetyOptions options)
    {
        if (!Path.IsPathFullyQualified(options.PostgreSqlExecutablePath) || !File.Exists(options.PostgreSqlExecutablePath) ||
            options.Timeout < TimeSpan.FromMilliseconds(100) || options.Timeout > TimeSpan.FromHours(24) ||
            options.OutputTailBytes is < 256 or > 1_048_576 ||
            options.MaximumOutputBytes < options.OutputTailBytes || options.MaximumOutputBytes > 1_073_741_824 ||
            options.ExecutableRoots.Count is 0 or > 32 || options.AllowedInstanceIds.Count is 0 or > 1024)
            throw new AgentProcessException("Agent process allowlist configuration is invalid.");
        var executableInfo = new FileInfo(Path.GetFullPath(options.PostgreSqlExecutablePath));
        var executable = executableInfo.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? executableInfo.FullName;
        if (!options.ExecutableRoots.Any(root => IsContained(executable, root)))
            throw new AgentProcessException("Agent executable is outside the allowlisted roots.");
        if (options.PgBackRestExecutablePath is not null)
        {
            if (!Path.IsPathFullyQualified(options.PgBackRestExecutablePath) || !File.Exists(options.PgBackRestExecutablePath))
                throw new AgentProcessException("Agent pgBackRest executable configuration is invalid.");
            var pgInfo = new FileInfo(Path.GetFullPath(options.PgBackRestExecutablePath));
            var pgExecutable = pgInfo.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? pgInfo.FullName;
            if (!options.ExecutableRoots.Any(root => IsContained(pgExecutable, root)))
                throw new AgentProcessException("Agent pgBackRest executable is outside the allowlisted roots.");
        }
        foreach (var path in new[] { options.PhysicalServiceWrapperPath, options.PhysicalRecoveryWrapperPath }.Where(x => x is not null))
        {
            var file = new FileInfo(Path.GetFullPath(path!));
            if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                !options.ExecutableRoots.Any(root => IsContained(file.FullName, root)))
                throw new AgentProcessException("Agent physical restore wrapper configuration is invalid.");
        }
        if (options.AllowPgBackRestBackup && !options.AllowPgBackRestRead ||
            options.AllowWalCoverageRead && !options.AllowPgBackRestRead ||
            (options.AllowPgBackRestRead || options.AllowPgBackRestBackup) &&
            (options.PgBackRestExecutablePath is null || options.AllowedStanzas.Count == 0 ||
             options.PgBackRestRepositories.Count == 0))
            throw new AgentProcessException("Agent pgBackRest capability configuration is incoherent.");
        AgentAllowlistRules.ValidateNames(options.AllowedInstanceIds, "instance");
        AgentAllowlistRules.ValidateNames(options.AllowedStanzas, "stanza");
        AgentAllowlistRules.ValidateNames(options.PgBackRestRepositories.Select(x => x.RepositoryId).ToArray(), "repository");
        if (options.PgBackRestRepositories.Count > 256 ||
            options.PgBackRestRepositories.Any(x => x.RepositoryKey is < 1 or > 256) ||
            options.PgBackRestRepositories.Select(x => x.RepositoryId).Distinct(StringComparer.Ordinal).Count() != options.PgBackRestRepositories.Count)
            throw new AgentProcessException("Agent pgBackRest repository allowlist configuration is invalid.");
        AgentAllowlistRules.ValidateNames(options.AllowedServices, "service");
        ValidatePhysicalConfiguration(options);
    }

    private static bool IsContained(string path, string root)
    {
        if (!Path.IsPathFullyQualified(root)) return false;
        var normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return path.StartsWith(normalizedRoot, comparison);
    }
    private void ValidateRequest(AgentProcessRequest request)
    {
        if (request.Operation is >= AgentProcessOperation.PhysicalStopInstance and <= AgentProcessOperation.RestoreDrillCleanup)
        {
            ValidatePhysicalRequest(request);
            return;
        }
        if (request.Operation == AgentProcessOperation.PostgreSqlVersion) return;
        if (_options.PgBackRestExecutablePath is null) throw new AgentProcessException("Agent pgBackRest handler is unavailable.");
        if (request.Operation is AgentProcessOperation.PgBackRestBackupFull or
                AgentProcessOperation.PgBackRestBackupDifferential or AgentProcessOperation.PgBackRestBackupIncremental)
        {
            if (!_options.AllowPgBackRestBackup)
                throw new AgentProcessException("Agent pgBackRest backup capability is disabled.");
        }
        else if (request.Operation == AgentProcessOperation.PgBackRestExpire)
        {
            if (!_options.AllowPgBackRestExpire)
                throw new AgentProcessException("Agent pgBackRest expiration capability is disabled.");
        }
        else if (!_options.AllowPgBackRestRead)
            throw new AgentProcessException("Agent pgBackRest read capability is disabled.");
        if (request.Operation is AgentProcessOperation.PgBackRestVersion or AgentProcessOperation.PgBackRestVersionText)
        {
            if (request.RepositoryId is not null || request.Stanza is not null || request.BackupSet is not null ||
                request.ArchiveId is not null || request.WalSegment is not null)
                throw new AgentProcessException("Agent process request is not allowlisted.");
            return;
        }
        if (!_options.AllowedStanzas.Contains(request.Stanza, StringComparer.Ordinal) ||
            !_options.PgBackRestRepositories.Any(x => x.RepositoryId == request.RepositoryId) ||
            request.BackupSet is not null && !PgBackRestBackupLabel.IsMatch(request.BackupSet))
            throw new AgentProcessException("Agent pgBackRest request is not allowlisted.");
        if (request.Operation == AgentProcessOperation.PgBackRestArchiveList &&
            (!_options.AllowWalCoverageRead || request.ArchiveId is null || !PgBackRestArchiveId.IsMatch(request.ArchiveId) ||
             request.WalSegment is null || !PgBackRestWalSegment.IsMatch(request.WalSegment)))
            throw new AgentProcessException("Agent WAL archive request is not allowlisted.");
        if (request.Operation != AgentProcessOperation.PgBackRestArchiveList &&
            (request.ArchiveId is not null || request.WalSegment is not null))
            throw new AgentProcessException("Agent process request is not allowlisted.");
    }

    private void ValidatePhysicalRequest(AgentProcessRequest request)
    {
        var target = Target(request);
        var enabled = request.Operation switch
        {
            AgentProcessOperation.PhysicalStopInstance => _options.AllowPhysicalStop,
            AgentProcessOperation.PhysicalPgBackRestRestore => _options.AllowPhysicalRestore,
            AgentProcessOperation.PhysicalStartIsolated => _options.AllowPhysicalStartIsolated,
            AgentProcessOperation.PhysicalObserveRecovery => _options.AllowPhysicalObserve,
            AgentProcessOperation.PhysicalPromote or AgentProcessOperation.PhysicalResume => _options.AllowPhysicalPromoteResume,
            AgentProcessOperation.SnapshotValidateAndStartIsolated or AgentProcessOperation.SnapshotObserveStorage => _options.AllowSnapshotRestore,
            AgentProcessOperation.RestoreDrillCleanup => _options.AllowRestoreDrillCleanup,
            _ => false
        };
        if (!enabled || request.ServiceId != target.ServiceId ||
            request.DataDirectory is not null && !PathEquals(request.DataDirectory, target.DataDirectory))
            throw new AgentProcessException("Agent physical restore request is not allowlisted.");
        if (request.Operation == AgentProcessOperation.PhysicalPgBackRestRestore)
        {
            if (!_options.AllowPgBackRestRead || _options.PgBackRestExecutablePath is null ||
                !_options.AllowedStanzas.Contains(request.Stanza, StringComparer.Ordinal) ||
                !_options.PgBackRestRepositories.Any(x => x.RepositoryId == request.RepositoryId) ||
                request.BackupSet is null || !PgBackRestBackupLabel.IsMatch(request.BackupSet) ||
                !ValidRecoveryTargetName(request.RecoveryTargetName) || request.TablespaceMappingIds is null ||
                request.TablespaceMappingIds.Distinct(StringComparer.Ordinal).Count() != request.TablespaceMappingIds.Count ||
                request.TablespaceMappingIds.Any(id => target.Tablespaces.All(x => x.MappingId != id)))
                throw new AgentProcessException("Agent physical restore request is not allowlisted.");
        }
        else if (request.Operation is AgentProcessOperation.PhysicalObserveRecovery or AgentProcessOperation.PhysicalPromote or AgentProcessOperation.PhysicalResume)
        {
            if (!ValidRecoveryTargetName(request.RecoveryTargetName)) throw new AgentProcessException("Agent physical restore request is not allowlisted.");
        }
        else if (request.Operation is AgentProcessOperation.SnapshotValidateAndStartIsolated or AgentProcessOperation.SnapshotObserveStorage)
        {
            if (request.TablespaceMappingIds is null || request.TablespaceMappingIds.Count is < 1 or > 64 ||
                request.TablespaceMappingIds.Distinct(StringComparer.Ordinal).Count() != request.TablespaceMappingIds.Count ||
                request.TablespaceMappingIds.Any(x => x.Length is < 1 or > 512 || x.Any(char.IsControl)))
                throw new AgentProcessException("Agent snapshot restore request is not allowlisted.");
        }
    }

    private AgentPhysicalRestoreTarget Target(AgentProcessRequest request) =>
        _options.PhysicalRestoreTargets.SingleOrDefault(x => x.InstanceId == request.InstanceId)
        ?? throw new AgentProcessException("Agent physical restore target is not allowlisted.");

    private static void ValidatePhysicalConfiguration(AgentProcessSafetyOptions options)
    {
        var any = options.AllowPhysicalStop || options.AllowPhysicalPrepare || options.AllowPhysicalRestore ||
            options.AllowPhysicalConfigureRecovery || options.AllowPhysicalStartIsolated || options.AllowPhysicalObserve ||
            options.AllowPhysicalPromoteResume || options.AllowSnapshotRestore || options.AllowRestoreDrillCleanup;
        if (!any) return;
        if (options.PhysicalRestoreTargets.Count is 0 or > 128 || string.IsNullOrWhiteSpace(options.RestoreAuthorizationPublicKeyPem) ||
            options.PhysicalRestoreTargets.Select(x => x.InstanceId).Distinct(StringComparer.Ordinal).Count() != options.PhysicalRestoreTargets.Count ||
            options.PhysicalRestoreTargets.Any(x => !options.AllowedInstanceIds.Contains(x.InstanceId, StringComparer.Ordinal) ||
                !options.AllowedServices.Contains(x.ServiceId, StringComparer.Ordinal) || !Path.IsPathFullyQualified(x.StorageRoot) || !Path.IsPathFullyQualified(x.DataDirectory) ||
                x.DataDirectoryHash.Length != 64 || !x.DataDirectoryHash.All(Uri.IsHexDigit) ||
                !ulong.TryParse(x.SystemIdentifier, out var systemId) || systemId == 0 || x.TimelineId <= 0 || x.PostgresMajor is < 14 or > 18 ||
                x.Tablespaces is null ||
                x.Tablespaces.Select(m => m.MappingId).Distinct(StringComparer.Ordinal).Count() != x.Tablespaces.Count ||
                x.Tablespaces.Any(m => !Path.IsPathFullyQualified(m.SourcePath) || !Path.IsPathFullyQualified(m.TargetPath))))
            throw new AgentProcessException("Agent physical restore allowlist configuration is invalid.");
        try { _ = RestoreAuthorizationKey.ParseSubjectPublicKeyInfo(options.RestoreAuthorizationPublicKeyPem!); }
        catch (AgentJobValidationException) { throw new AgentProcessException("Agent physical restore authorization public key is invalid."); }
        if ((options.AllowPhysicalStop || options.AllowPhysicalStartIsolated || options.AllowSnapshotRestore || options.AllowRestoreDrillCleanup) && options.PhysicalServiceWrapperPath is null ||
            (options.AllowPhysicalObserve || options.AllowPhysicalPromoteResume) && options.PhysicalRecoveryWrapperPath is null ||
            options.AllowPhysicalRestore && options.PgBackRestExecutablePath is null)
            throw new AgentProcessException("Agent physical restore capability configuration is incoherent.");
    }

    private static bool PathEquals(string left, string right) => string.Equals(Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar),
        Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    private static bool ValidLsn(string? value) => value is { Length: > 2 and <= 24 } && Regex.IsMatch(value, "\\A[0-9A-F]+/[0-9A-F]+\\z", RegexOptions.CultureInvariant);
    private static bool ValidRecoveryTargetName(string? value) => value is { Length: > 0 and <= 63 } &&
        Encoding.UTF8.GetByteCount(value) <= 63 && Regex.IsMatch(value, "\\A[a-z0-9_]+\\z", RegexOptions.CultureInvariant);

    private void AddPgBackRestBinding(ProcessStartInfo info, AgentProcessRequest request)
    {
        var repository = _options.PgBackRestRepositories.Single(x => x.RepositoryId == request.RepositoryId);
        info.ArgumentList.Add("--stanza=" + request.Stanza);
        info.ArgumentList.Add("--repo=" + repository.RepositoryKey.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private static readonly Regex PgBackRestBackupLabel = new("\\A[0-9]{8}-[0-9]{6}F(?:_[0-9]{8}-[0-9]{6}[DI])?\\z", RegexOptions.CultureInvariant);
    private static readonly Regex PgBackRestArchiveId = new("\\A[0-9]{2}-[1-9][0-9]*\\z", RegexOptions.CultureInvariant);
    private static readonly Regex PgBackRestWalSegment = new("\\A[0-9A-F]{24}\\z", RegexOptions.CultureInvariant);
    private sealed record Capture(long TotalBytes, string Tail, byte[] Bytes);

    private sealed class SharedOutputBudget(long maximumBytes, CancellationTokenSource signal)
    {
        private long _observed;
        private int _exceeded;
        public bool Exceeded => Volatile.Read(ref _exceeded) != 0;
        public void Observe(int bytes)
        {
            if (Interlocked.Add(ref _observed, bytes) <= maximumBytes ||
                Interlocked.Exchange(ref _exceeded, 1) != 0) return;
            signal.Cancel();
        }
    }
}

internal sealed record AgentProcessExecution(AgentProcessDiagnostic Diagnostic, byte[] StandardOutput);

public static partial class AgentAllowlistRules
{
    private static readonly Regex SafeName = SafeNameRegex();
    public static void ValidateNames(IReadOnlyList<string> names, string kind)
    {
        if (names.Count > 1024 || names.Distinct(StringComparer.Ordinal).Count() != names.Count ||
            names.Any(name => string.IsNullOrWhiteSpace(name) || name.Length > 128 || !SafeName.IsMatch(name)))
            throw new AgentProcessException($"Agent {kind} allowlist configuration is invalid.");
    }
    [GeneratedRegex("\\A[A-Za-z0-9][A-Za-z0-9_.:-]{0,127}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex SafeNameRegex();
}

public static partial class AgentDiagnosticRedactor
{
    public static string Redact(string? value, IReadOnlyList<string>? sensitiveValues = null)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var safe = ConnectionSecretRegex().Replace(value, "$1=<redacted>");
        safe = UriSecretRegex().Replace(safe, "$1<redacted>@");
        safe = RepositorySecretRegex().Replace(safe, "$1=<redacted>");
        safe = WindowsPathRegex().Replace(safe, "<local-path>");
        safe = UnixPathRegex().Replace(safe, "<local-path>");
        foreach (var secret in sensitiveValues ?? [])
            if (!string.IsNullOrEmpty(secret)) safe = safe.Replace(secret, "<redacted>", StringComparison.Ordinal);
        safe = safe.Replace('\r', ' ').Replace('\n', ' ');
        return safe.Length <= 16_384 ? safe : safe[^16_384..];
    }

    [GeneratedRegex("(?i)(password|pwd|passphrase|repo[-_ ]?key|secret|token)\\s*=\\s*([^;\\s]+)", RegexOptions.CultureInvariant)]
    private static partial Regex ConnectionSecretRegex();
    [GeneratedRegex("(?i)(postgres(?:ql)?://[^:/@\\s]+:)[^@\\s]+@", RegexOptions.CultureInvariant)]
    private static partial Regex UriSecretRegex();
    [GeneratedRegex("(?i)(repo[0-9-]*-(?:cipher-pass|s3-key-secret|azure-key|gcs-key))\\s*=\\s*([^\\s]+)", RegexOptions.CultureInvariant)]
    private static partial Regex RepositorySecretRegex();
    [GeneratedRegex("(?<![A-Za-z0-9])[A-Za-z]:\\\\(?:[^\\s\\r\\n;]+\\\\?)+", RegexOptions.CultureInvariant)]
    private static partial Regex WindowsPathRegex();
    [GeneratedRegex("(?<![A-Za-z0-9])/(?:[^\\s\\r\\n;]+/?)+", RegexOptions.CultureInvariant)]
    private static partial Regex UnixPathRegex();
}
