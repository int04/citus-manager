namespace CitusManager.Domain;

public enum RetentionPlanStatus { Draft, Approved, Executing, Succeeded, Cancelled, RecoveryRequired, Invalidated }
public enum RecoveryPointProtectionKind { Pin, LegalHold }

/// <summary>Append-only policy revision. A new revision is inserted instead of updating this row.</summary>
public sealed class RecoveryRetentionPolicy
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ClusterId { get; set; }
    public Guid RepositoryProfileId { get; set; }
    public string RepositoryId { get; set; } = string.Empty;
    public string Stanza { get; set; } = string.Empty;
    public int Revision { get; set; } = 1;
    public RepositoryManagementMode ManagementMode { get; set; } = RepositoryManagementMode.ExternalRetention;
    public int MinimumPoints { get; set; } = 3;
    public int MaximumAgeDays { get; set; } = 30;
    public bool ManagerExpirationEnabled { get; set; }
    public Guid CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string PolicyHash { get; set; } = string.Empty;
}

public sealed class RecoveryRetentionPlan
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid PolicyId { get; set; }
    public Guid ClusterId { get; set; }
    public Guid RepositoryProfileId { get; set; }
    public string RepositoryId { get; set; } = string.Empty;
    public string Stanza { get; set; } = string.Empty;
    public RetentionPlanStatus Status { get; set; } = RetentionPlanStatus.Draft;
    public string PlanJson { get; set; } = string.Empty;
    public string PlanHash { get; set; } = string.Empty;
    public string InventoryFingerprint { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public Guid RequestedBy { get; set; }
    public Guid? FirstApprovedBy { get; set; }
    public Guid? SecondApprovedBy { get; set; }
    public string? AuthorizationHash { get; set; }
    public DateTimeOffset? MutationFencedAt { get; set; }
    public string? SafeErrorCode { get; set; }
    public int Version { get; set; }
}

public sealed class RecoveryPointProtection
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RecoveryPointId { get; set; }
    public RecoveryPointProtectionKind Kind { get; set; }
    public string Reason { get; set; } = string.Empty;
    public Guid CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public Guid? ReleasedBy { get; set; }
    public DateTimeOffset? ReleasedAt { get; set; }
    public string? ReleaseReason { get; set; }
    public int Version { get; set; }
}
