namespace CitusManager.Domain;

/// <summary>Durable second-stage activation. Deployment configuration remains the upper gate.</summary>
public sealed class RecoveryFeatureActivation
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string Feature { get; set; }
    public required string ScopeKey { get; set; }
    public Guid? ClusterId { get; set; }
    public bool IsActivated { get; set; }
    public required string ProofHash { get; set; }
    public int ProofVersion { get; set; } = 1;
    public required string SubjectFingerprint { get; set; }
    public DateTimeOffset PreflightedAt { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public Guid? ActivatedBy { get; set; }
    public DateTimeOffset? DeactivatedAt { get; set; }
    public Guid? DeactivatedBy { get; set; }
    public int Version { get; set; }
}
