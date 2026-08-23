using System.ComponentModel.DataAnnotations;
using CitusManager.Domain;

namespace CitusManager.Contracts;

/// <summary>Payload used to register a Citus control coordinator.</summary>
public sealed record CreateClusterRequest
{
    [Required, MaxLength(120)] public required string Name { get; init; }
    [Required, MaxLength(255)] public required string Host { get; init; }
    [Range(1, 65535)] public int Port { get; init; } = 5432;
    [Required, MaxLength(63)] public string Database { get; init; } = "postgres";
    [MaxLength(128)] public string? Username { get; init; }
    public string? Password { get; init; }
    [Url, MaxLength(500)] public string? PrometheusBaseUrl { get; init; }
    public string? PrometheusBearerToken { get; init; }
    public ClusterSslMode SslMode { get; init; } = ClusterSslMode.Prefer;
}

/// <summary>Connection fields used by the read-only coordinator preflight.</summary>
public sealed record TestClusterConnectionRequest
{
    [Required, MaxLength(255)] public required string Host { get; init; }
    [Range(1, 65535)] public int Port { get; init; } = 5432;
    [Required, MaxLength(63)] public string Database { get; init; } = "postgres";
    [MaxLength(128)] public string? Username { get; init; }
    public string? Password { get; init; }
    public ClusterSslMode SslMode { get; init; } = ClusterSslMode.Prefer;
}

/// <summary>Sanitized result of a read-only Citus coordinator connection test.</summary>
public sealed record ClusterConnectionTestResponse(
    bool Success,
    string PostgreSqlVersion,
    string CitusVersion,
    string Database,
    string User,
    int NodeCount,
    int DistributedTableCount,
    DateTimeOffset CheckedAt);

/// <summary>Safe cluster profile; credentials are never returned.</summary>
public sealed record ClusterResponse(
    Guid Id,
    string Name,
    string Host,
    int Port,
    string Database,
    string? Username,
    ClusterSslMode SslMode,
    bool HasStoredPassword,
    bool HasPrometheus,
    bool IsEnabled,
    string? PostgreSqlVersion,
    string? CitusVersion,
    DateTimeOffset? LastCheckedAt,
    string? LastError);

/// <summary>Control-database registration that distinguishes an intentional query endpoint from a drained worker.</summary>
public sealed record ClusterQueryEndpointResponse(
    Guid Id,
    string Host,
    int Port,
    bool IsEnabled,
    QueryEndpointHealth Health,
    bool MetadataSynced,
    DateTimeOffset? LastCheckedAt,
    string? LastError);

/// <summary>Installed database capabilities discovered from the coordinator.</summary>
public sealed record CapabilityResponse(
    string PostgreSqlVersion,
    string CitusVersion,
    string Database,
    string User,
    string? ServerAddress,
    int? ServerPort,
    IReadOnlyList<FunctionCapabilityResponse> Functions,
    IReadOnlyList<string> Views,
    DateTimeOffset CheckedAt)
{
    public int PostgreSqlVersionNumber { get; init; }
    public IReadOnlyList<ExactFunctionCapabilityResponse> ExactFunctions { get; init; } = [];
    public bool HasMxMetadataWorkers { get; init; }
    public string ClusterChangeBlockState { get; init; } = "Unknown";
    public IReadOnlyList<NodeReachabilityResponse> NodeReachability { get; init; } = [];
    public IReadOnlyList<string> SafetyBlockers { get; init; } = [];
    public bool SupportsCoordinatedSnapshot { get; init; }
}

/// <summary>One installed PostgreSQL function signature.</summary>
public sealed record FunctionCapabilityResponse(string Name, string Arguments, string ResultType);

/// <summary>Exact, extension-owned function signature used by physical backup capability gates.</summary>
public sealed record ExactFunctionCapabilityResponse(
    string Signature, bool Available, string? Schema, string? Arguments, string? ResultType);

/// <summary>Sanitized result of one direct, read-only endpoint probe.</summary>
public sealed record NodeReachabilityResponse(int NodeId, int GroupId, bool Reachable, string Status);

/// <summary>Topology node projected from version-dependent Citus metadata.</summary>
public sealed record CitusNodeResponse(
    int NodeId,
    int GroupId,
    string Host,
    int Port,
    string Role,
    bool IsActive,
    bool HasMetadata,
    bool MetadataSynced,
    bool ShouldHaveShards,
    long PlacementCount,
    long ShardBytes);

/// <summary>Citus logical table projected from version-dependent metadata.</summary>
public sealed record CitusTableResponse(
    string Name,
    string Type,
    string? DistributionColumn,
    long? ColocationId,
    int? ShardCount,
    string? TableSize,
    string? AccessMethod);

/// <summary>Current cluster inventory.</summary>
public sealed record ClusterInventoryResponse(
    CapabilityResponse Capability,
    IReadOnlyList<CitusNodeResponse> Nodes,
    IReadOnlyList<CitusTableResponse> Tables,
    DateTimeOffset CollectedAt);

/// <summary>Sanitized active PostgreSQL session; SQL text is intentionally excluded.</summary>
public sealed record DatabaseActivityResponse(
    int Pid,
    string User,
    string Application,
    string? ClientAddress,
    string State,
    string? WaitEventType,
    string? WaitEvent,
    DateTimeOffset? TransactionStartedAt,
    DateTimeOffset? QueryStartedAt,
    int BlockingProcessCount);
