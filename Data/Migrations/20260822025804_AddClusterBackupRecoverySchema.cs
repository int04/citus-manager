using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace CitusManager.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddClusterBackupRecoverySchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AllNodesReachedTarget",
                table: "RestoreRuns",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "DestructiveActionAcknowledged",
                table: "RestoreRuns",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "Engine",
                table: "RestoreRuns",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "NetworkIsolationAcknowledged",
                table: "RestoreRuns",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "RecoveryPointId",
                table: "RestoreRuns",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RestorePlanHash",
                table: "RestoreRuns",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RestorePlanJson",
                table: "RestoreRuns",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "TrafficReleased",
                table: "RestoreRuns",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "Engine",
                table: "ClusterBackupPolicies",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "LogicalArtifactMode",
                table: "ClusterBackupPolicies",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "LogicalConsistencyMode",
                table: "ClusterBackupPolicies",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "LogicalDumpJobs",
                table: "ClusterBackupPolicies",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<int>(
                name: "LogicalRestoreJobs",
                table: "ClusterBackupPolicies",
                type: "integer",
                nullable: false,
                defaultValue: 4);

            migrationBuilder.AddColumn<int>(
                name: "MaxConcurrentNodeBackups",
                table: "ClusterBackupPolicies",
                type: "integer",
                nullable: false,
                defaultValue: 2);

            migrationBuilder.AddColumn<int>(
                name: "MaxConcurrentNodeBackupsPerHost",
                table: "ClusterBackupPolicies",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<long>(
                name: "PerNodeBandwidthLimitBytesPerSecond",
                table: "ClusterBackupPolicies",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PerNodeProcessMax",
                table: "ClusterBackupPolicies",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "PhysicalRepositoryProfileId",
                table: "ClusterBackupPolicies",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RecoveryPointIntervalMinutes",
                table: "ClusterBackupPolicies",
                type: "integer",
                nullable: false,
                defaultValue: 60);

            migrationBuilder.AddColumn<int>(
                name: "RestoreDrillMaxAgeDays",
                table: "ClusterBackupPolicies",
                type: "integer",
                nullable: false,
                defaultValue: 30);

            migrationBuilder.AddColumn<int>(
                name: "ScheduledPhysicalBackupType",
                table: "ClusterBackupPolicies",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "ScheduledRestoreDrillEnabled",
                table: "ClusterBackupPolicies",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "SnapshotBlockTimeoutMs",
                table: "ClusterBackupPolicies",
                type: "integer",
                nullable: false,
                defaultValue: 60000);

            migrationBuilder.AddColumn<int>(
                name: "SnapshotCreateSafetyMarginMs",
                table: "ClusterBackupPolicies",
                type: "integer",
                nullable: false,
                defaultValue: 10000);

            migrationBuilder.AddColumn<Guid>(
                name: "SnapshotProviderProfileId",
                table: "ClusterBackupPolicies",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SourcePreference",
                table: "ClusterBackupPolicies",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "WalArchiveWaitSeconds",
                table: "ClusterBackupPolicies",
                type: "integer",
                nullable: false,
                defaultValue: 300);

            migrationBuilder.AddColumn<string>(
                name: "CapabilitySnapshotJson",
                table: "BackupRuns",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CompletedMandatoryNodeGroupCount",
                table: "BackupRuns",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "ConsistencyClass",
                table: "BackupRuns",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "Engine",
                table: "BackupRuns",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "EnginePlanJson",
                table: "BackupRuns",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MandatoryNodeGroupCount",
                table: "BackupRuns",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "OperationKind",
                table: "BackupRuns",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<Guid>(
                name: "RecoveryPointId",
                table: "BackupRuns",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RecoverySetComplete",
                table: "BackupRuns",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "Restorability",
                table: "BackupRuns",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateTable(
                name: "BackupAgentRegistrations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    HostId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    HostIdentityHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    AgentVersion = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    OperatingSystem = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    CapabilitiesJson = table.Column<string>(type: "text", nullable: false),
                    IsRevoked = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    RegisteredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastHeartbeatAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BackupAgentRegistrations", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ClusterRecoveryPoints",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ClusterId = table.Column<Guid>(type: "uuid", nullable: false),
                    BackupRunId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(63)", maxLength: 63, nullable: false),
                    Engine = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    ConsistencyClass = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    Restorability = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    CoordinatorRestorePointLsn = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    TopologyFingerprint = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    MandatoryGroupCount = table.Column<int>(type: "integer", nullable: false),
                    CoveredGroupCount = table.Column<int>(type: "integer", nullable: false),
                    ManifestJson = table.Column<string>(type: "text", nullable: false),
                    ManifestHmac = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ValidatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastRestoreDrillAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClusterRecoveryPoints", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ClusterRecoveryPoints_BackupRuns_BackupRunId",
                        column: x => x.BackupRunId,
                        principalTable: "BackupRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ClusterRecoveryPoints_Clusters_ClusterId",
                        column: x => x.ClusterId,
                        principalTable: "Clusters",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "NodeBackupSets",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ClusterId = table.Column<Guid>(type: "uuid", nullable: false),
                    CitusGroupId = table.Column<int>(type: "integer", nullable: false),
                    Provider = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ProviderRepositoryId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    ProviderStanza = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    ProviderBackupSetId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    Type = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    SystemIdentifier = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    TimelineId = table.Column<int>(type: "integer", nullable: false),
                    PostgresMajor = table.Column<int>(type: "integer", nullable: false),
                    BackupStartLsn = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    BackupStopLsn = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RepositorySizeBytes = table.Column<long>(type: "bigint", nullable: true),
                    ProviderMetadataJson = table.Column<string>(type: "text", nullable: false),
                    IsCurrentlyAvailable = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    LastReconciledAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NodeBackupSets", x => x.Id);
                    table.ForeignKey(
                        name: "FK_NodeBackupSets_Clusters_ClusterId",
                        column: x => x.ClusterId,
                        principalTable: "Clusters",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PhysicalRepositoryProfiles",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    Provider = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    RepositoryId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    StanzaNamingRule = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    ManagementMode = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    MinimumProviderVersion = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    RequiredEncryption = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    IsEnabled = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PhysicalRepositoryProfiles", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SnapshotProviderProfiles",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    Provider = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ConfigurationProfileId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    IsEnabled = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SnapshotProviderProfiles", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "BackupAgentCertificates",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Thumbprint = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    NotBefore = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RevokedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BackupAgentCertificates", x => x.Id);
                    table.ForeignKey(
                        name: "FK_BackupAgentCertificates_BackupAgentRegistrations_AgentId",
                        column: x => x.AgentId,
                        principalTable: "BackupAgentRegistrations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "BackupAgentHeartbeats",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    RecordedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    StatusJson = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BackupAgentHeartbeats", x => x.Id);
                    table.ForeignKey(
                        name: "FK_BackupAgentHeartbeats_BackupAgentRegistrations_AgentId",
                        column: x => x.AgentId,
                        principalTable: "BackupAgentRegistrations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "BackupAgentInstances",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    InstanceId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    Port = table.Column<int>(type: "integer", nullable: false),
                    DataDirectoryHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    SystemIdentifier = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    PostgresMajor = table.Column<int>(type: "integer", nullable: false),
                    TimelineId = table.Column<int>(type: "integer", nullable: false),
                    CapabilitiesJson = table.Column<string>(type: "text", nullable: false),
                    LastDiscoveredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BackupAgentInstances", x => x.Id);
                    table.ForeignKey(
                        name: "FK_BackupAgentInstances_BackupAgentRegistrations_AgentId",
                        column: x => x.AgentId,
                        principalTable: "BackupAgentRegistrations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "BackupRunNodes",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    BackupRunId = table.Column<Guid>(type: "uuid", nullable: false),
                    CitusGroupId = table.Column<int>(type: "integer", nullable: false),
                    CitusNodeId = table.Column<int>(type: "integer", nullable: true),
                    LogicalRole = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    SourceRole = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: true),
                    InstanceId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    HostIdentityHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    SystemIdentifier = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    TimelineId = table.Column<int>(type: "integer", nullable: false),
                    PostgresMajor = table.Column<int>(type: "integer", nullable: false),
                    CitusVersion = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    CurrentPhase = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ProcessedBytes = table.Column<long>(type: "bigint", nullable: false),
                    TotalBytes = table.Column<long>(type: "bigint", nullable: true),
                    ProviderBackupSetId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    ProviderStanza = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    BackupStartLsn = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    BackupStopLsn = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    WalCoverageProbeLsn = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    WalCoverageSegment = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    SafeError = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    DiagnosticJson = table.Column<string>(type: "text", nullable: true),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    HeartbeatAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BackupRunNodes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_BackupRunNodes_BackupAgentRegistrations_AgentId",
                        column: x => x.AgentId,
                        principalTable: "BackupAgentRegistrations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_BackupRunNodes_BackupRuns_BackupRunId",
                        column: x => x.BackupRunId,
                        principalTable: "BackupRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ClusterRecoveryPointNodes",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    RecoveryPointId = table.Column<Guid>(type: "uuid", nullable: false),
                    CitusGroupId = table.Column<int>(type: "integer", nullable: false),
                    NodeBackupSetId = table.Column<Guid>(type: "uuid", nullable: true),
                    SystemIdentifier = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    TimelineId = table.Column<int>(type: "integer", nullable: false),
                    WalCoverageProbeLsn = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    WalCoverageSegment = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ProviderSnapshotId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClusterRecoveryPointNodes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ClusterRecoveryPointNodes_ClusterRecoveryPoints_RecoveryPoi~",
                        column: x => x.RecoveryPointId,
                        principalTable: "ClusterRecoveryPoints",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ClusterRecoveryPointNodes_NodeBackupSets_NodeBackupSetId",
                        column: x => x.NodeBackupSetId,
                        principalTable: "NodeBackupSets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "RestoreRunNodes",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    RestoreRunId = table.Column<Guid>(type: "uuid", nullable: false),
                    CitusGroupId = table.Column<int>(type: "integer", nullable: false),
                    SourceBackupSetId = table.Column<Guid>(type: "uuid", nullable: false),
                    TargetAgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    TargetInstanceId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    ExpectedSystemIdentifier = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ExpectedTimelineId = table.Column<int>(type: "integer", nullable: false),
                    TargetHost = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    TargetPort = table.Column<int>(type: "integer", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    CurrentPhase = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ProcessedBytes = table.Column<long>(type: "bigint", nullable: false),
                    TotalBytes = table.Column<long>(type: "bigint", nullable: true),
                    RecoveryTargetReached = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    Promoted = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    ValidationStatus = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    SafeError = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    Version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RestoreRunNodes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RestoreRunNodes_BackupAgentRegistrations_TargetAgentId",
                        column: x => x.TargetAgentId,
                        principalTable: "BackupAgentRegistrations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RestoreRunNodes_NodeBackupSets_SourceBackupSetId",
                        column: x => x.SourceBackupSetId,
                        principalTable: "NodeBackupSets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RestoreRunNodes_RestoreRuns_RestoreRunId",
                        column: x => x.RestoreRunId,
                        principalTable: "RestoreRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "BackupAgentJobs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentInstanceId = table.Column<long>(type: "bigint", nullable: true),
                    Operation = table.Column<int>(type: "integer", nullable: false),
                    PayloadSchemaVersion = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    PayloadJson = table.Column<string>(type: "text", nullable: false),
                    IdempotencyKey = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    Nonce = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    IssuedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    LeaseOwner = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    LeaseExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ProcessedBytes = table.Column<long>(type: "bigint", nullable: false),
                    TotalBytes = table.Column<long>(type: "bigint", nullable: true),
                    ResultJson = table.Column<string>(type: "text", nullable: true),
                    SafeError = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    EncryptedDiagnosticReference = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    Version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BackupAgentJobs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_BackupAgentJobs_BackupAgentInstances_AgentInstanceId",
                        column: x => x.AgentInstanceId,
                        principalTable: "BackupAgentInstances",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_BackupAgentJobs_BackupAgentRegistrations_AgentId",
                        column: x => x.AgentId,
                        principalTable: "BackupAgentRegistrations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "BackupArtifacts",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    BackupRunId = table.Column<Guid>(type: "uuid", nullable: false),
                    BackupRunNodeId = table.Column<long>(type: "bigint", nullable: true),
                    Kind = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    RelativePath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    PlainLength = table.Column<long>(type: "bigint", nullable: false),
                    StoredLength = table.Column<long>(type: "bigint", nullable: false),
                    Sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ContentType = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    RequiredForRestore = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    EncryptionMetadataJson = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BackupArtifacts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_BackupArtifacts_BackupRunNodes_BackupRunNodeId",
                        column: x => x.BackupRunNodeId,
                        principalTable: "BackupRunNodes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_BackupArtifacts_BackupRuns_BackupRunId",
                        column: x => x.BackupRunId,
                        principalTable: "BackupRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "BackupAgentJobAttempts",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    JobId = table.Column<Guid>(type: "uuid", nullable: false),
                    AttemptNumber = table.Column<int>(type: "integer", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    HeartbeatAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    SafeError = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    ResultJson = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BackupAgentJobAttempts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_BackupAgentJobAttempts_BackupAgentJobs_JobId",
                        column: x => x.JobId,
                        principalTable: "BackupAgentJobs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RestoreRuns_RecoveryPointId",
                table: "RestoreRuns",
                column: "RecoveryPointId");

            migrationBuilder.CreateIndex(
                name: "IX_ClusterBackupPolicies_PhysicalRepositoryProfileId",
                table: "ClusterBackupPolicies",
                column: "PhysicalRepositoryProfileId");

            migrationBuilder.CreateIndex(
                name: "IX_ClusterBackupPolicies_SnapshotProviderProfileId",
                table: "ClusterBackupPolicies",
                column: "SnapshotProviderProfileId");

            migrationBuilder.CreateIndex(
                name: "IX_BackupRuns_RecoveryPointId",
                table: "BackupRuns",
                column: "RecoveryPointId");

            migrationBuilder.CreateIndex(
                name: "IX_BackupAgentCertificates_AgentId_ExpiresAt",
                table: "BackupAgentCertificates",
                columns: new[] { "AgentId", "ExpiresAt" });

            migrationBuilder.CreateIndex(
                name: "IX_BackupAgentCertificates_Thumbprint",
                table: "BackupAgentCertificates",
                column: "Thumbprint",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_BackupAgentHeartbeats_AgentId_RecordedAt",
                table: "BackupAgentHeartbeats",
                columns: new[] { "AgentId", "RecordedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_BackupAgentInstances_AgentId_InstanceId",
                table: "BackupAgentInstances",
                columns: new[] { "AgentId", "InstanceId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_BackupAgentInstances_SystemIdentifier_TimelineId",
                table: "BackupAgentInstances",
                columns: new[] { "SystemIdentifier", "TimelineId" });

            migrationBuilder.CreateIndex(
                name: "IX_BackupAgentJobAttempts_JobId_AttemptNumber",
                table: "BackupAgentJobAttempts",
                columns: new[] { "JobId", "AttemptNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_BackupAgentJobAttempts_Status_HeartbeatAt",
                table: "BackupAgentJobAttempts",
                columns: new[] { "Status", "HeartbeatAt" });

            migrationBuilder.CreateIndex(
                name: "IX_BackupAgentJobs_AgentId_IdempotencyKey",
                table: "BackupAgentJobs",
                columns: new[] { "AgentId", "IdempotencyKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_BackupAgentJobs_AgentId_Status_LeaseExpiresAt",
                table: "BackupAgentJobs",
                columns: new[] { "AgentId", "Status", "LeaseExpiresAt" });

            migrationBuilder.CreateIndex(
                name: "IX_BackupAgentJobs_AgentInstanceId",
                table: "BackupAgentJobs",
                column: "AgentInstanceId");

            migrationBuilder.CreateIndex(
                name: "IX_BackupAgentJobs_Nonce",
                table: "BackupAgentJobs",
                column: "Nonce",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_BackupAgentJobs_Status_LeaseExpiresAt",
                table: "BackupAgentJobs",
                columns: new[] { "Status", "LeaseExpiresAt" });

            migrationBuilder.CreateIndex(
                name: "IX_BackupAgentRegistrations_HostId",
                table: "BackupAgentRegistrations",
                column: "HostId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_BackupAgentRegistrations_HostIdentityHash",
                table: "BackupAgentRegistrations",
                column: "HostIdentityHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_BackupAgentRegistrations_IsRevoked_LastHeartbeatAt",
                table: "BackupAgentRegistrations",
                columns: new[] { "IsRevoked", "LastHeartbeatAt" });

            migrationBuilder.CreateIndex(
                name: "IX_BackupArtifacts_BackupRunId_RelativePath",
                table: "BackupArtifacts",
                columns: new[] { "BackupRunId", "RelativePath" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_BackupArtifacts_BackupRunNodeId_Kind",
                table: "BackupArtifacts",
                columns: new[] { "BackupRunNodeId", "Kind" });

            migrationBuilder.CreateIndex(
                name: "IX_BackupRunNodes_AgentId_Status",
                table: "BackupRunNodes",
                columns: new[] { "AgentId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_BackupRunNodes_BackupRunId_CitusGroupId",
                table: "BackupRunNodes",
                columns: new[] { "BackupRunId", "CitusGroupId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_BackupRunNodes_BackupRunId_Status",
                table: "BackupRunNodes",
                columns: new[] { "BackupRunId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_BackupRunNodes_SystemIdentifier_TimelineId",
                table: "BackupRunNodes",
                columns: new[] { "SystemIdentifier", "TimelineId" });

            migrationBuilder.CreateIndex(
                name: "IX_ClusterRecoveryPointNodes_NodeBackupSetId",
                table: "ClusterRecoveryPointNodes",
                column: "NodeBackupSetId");

            migrationBuilder.CreateIndex(
                name: "IX_ClusterRecoveryPointNodes_RecoveryPointId_CitusGroupId",
                table: "ClusterRecoveryPointNodes",
                columns: new[] { "RecoveryPointId", "CitusGroupId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ClusterRecoveryPoints_BackupRunId",
                table: "ClusterRecoveryPoints",
                column: "BackupRunId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ClusterRecoveryPoints_ClusterId_Name",
                table: "ClusterRecoveryPoints",
                columns: new[] { "ClusterId", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ClusterRecoveryPoints_ClusterId_Restorability_CreatedAt",
                table: "ClusterRecoveryPoints",
                columns: new[] { "ClusterId", "Restorability", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_NodeBackupSets_ClusterId_CitusGroupId_CompletedAt",
                table: "NodeBackupSets",
                columns: new[] { "ClusterId", "CitusGroupId", "CompletedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_NodeBackupSets_IsCurrentlyAvailable_LastReconciledAt",
                table: "NodeBackupSets",
                columns: new[] { "IsCurrentlyAvailable", "LastReconciledAt" });

            migrationBuilder.CreateIndex(
                name: "IX_NodeBackupSets_Provider_ProviderRepositoryId_ProviderStanza~",
                table: "NodeBackupSets",
                columns: new[] { "Provider", "ProviderRepositoryId", "ProviderStanza", "ProviderBackupSetId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PhysicalRepositoryProfiles_Name",
                table: "PhysicalRepositoryProfiles",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PhysicalRepositoryProfiles_Provider_RepositoryId",
                table: "PhysicalRepositoryProfiles",
                columns: new[] { "Provider", "RepositoryId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RestoreRunNodes_RestoreRunId_CitusGroupId",
                table: "RestoreRunNodes",
                columns: new[] { "RestoreRunId", "CitusGroupId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RestoreRunNodes_RestoreRunId_Status",
                table: "RestoreRunNodes",
                columns: new[] { "RestoreRunId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_RestoreRunNodes_SourceBackupSetId",
                table: "RestoreRunNodes",
                column: "SourceBackupSetId");

            migrationBuilder.CreateIndex(
                name: "IX_RestoreRunNodes_TargetAgentId_Status",
                table: "RestoreRunNodes",
                columns: new[] { "TargetAgentId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_SnapshotProviderProfiles_Name",
                table: "SnapshotProviderProfiles",
                column: "Name",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_BackupRuns_ClusterRecoveryPoints_RecoveryPointId",
                table: "BackupRuns",
                column: "RecoveryPointId",
                principalTable: "ClusterRecoveryPoints",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_ClusterBackupPolicies_PhysicalRepositoryProfiles_PhysicalRe~",
                table: "ClusterBackupPolicies",
                column: "PhysicalRepositoryProfileId",
                principalTable: "PhysicalRepositoryProfiles",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_ClusterBackupPolicies_SnapshotProviderProfiles_SnapshotProv~",
                table: "ClusterBackupPolicies",
                column: "SnapshotProviderProfileId",
                principalTable: "SnapshotProviderProfiles",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_RestoreRuns_ClusterRecoveryPoints_RecoveryPointId",
                table: "RestoreRuns",
                column: "RecoveryPointId",
                principalTable: "ClusterRecoveryPoints",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_BackupRuns_ClusterRecoveryPoints_RecoveryPointId",
                table: "BackupRuns");

            migrationBuilder.DropForeignKey(
                name: "FK_ClusterBackupPolicies_PhysicalRepositoryProfiles_PhysicalRe~",
                table: "ClusterBackupPolicies");

            migrationBuilder.DropForeignKey(
                name: "FK_ClusterBackupPolicies_SnapshotProviderProfiles_SnapshotProv~",
                table: "ClusterBackupPolicies");

            migrationBuilder.DropForeignKey(
                name: "FK_RestoreRuns_ClusterRecoveryPoints_RecoveryPointId",
                table: "RestoreRuns");

            migrationBuilder.DropTable(
                name: "BackupAgentCertificates");

            migrationBuilder.DropTable(
                name: "BackupAgentHeartbeats");

            migrationBuilder.DropTable(
                name: "BackupAgentJobAttempts");

            migrationBuilder.DropTable(
                name: "BackupArtifacts");

            migrationBuilder.DropTable(
                name: "ClusterRecoveryPointNodes");

            migrationBuilder.DropTable(
                name: "PhysicalRepositoryProfiles");

            migrationBuilder.DropTable(
                name: "RestoreRunNodes");

            migrationBuilder.DropTable(
                name: "SnapshotProviderProfiles");

            migrationBuilder.DropTable(
                name: "BackupAgentJobs");

            migrationBuilder.DropTable(
                name: "BackupRunNodes");

            migrationBuilder.DropTable(
                name: "ClusterRecoveryPoints");

            migrationBuilder.DropTable(
                name: "NodeBackupSets");

            migrationBuilder.DropTable(
                name: "BackupAgentInstances");

            migrationBuilder.DropTable(
                name: "BackupAgentRegistrations");

            migrationBuilder.DropIndex(
                name: "IX_RestoreRuns_RecoveryPointId",
                table: "RestoreRuns");

            migrationBuilder.DropIndex(
                name: "IX_ClusterBackupPolicies_PhysicalRepositoryProfileId",
                table: "ClusterBackupPolicies");

            migrationBuilder.DropIndex(
                name: "IX_ClusterBackupPolicies_SnapshotProviderProfileId",
                table: "ClusterBackupPolicies");

            migrationBuilder.DropIndex(
                name: "IX_BackupRuns_RecoveryPointId",
                table: "BackupRuns");

            migrationBuilder.DropColumn(
                name: "AllNodesReachedTarget",
                table: "RestoreRuns");

            migrationBuilder.DropColumn(
                name: "DestructiveActionAcknowledged",
                table: "RestoreRuns");

            migrationBuilder.DropColumn(
                name: "Engine",
                table: "RestoreRuns");

            migrationBuilder.DropColumn(
                name: "NetworkIsolationAcknowledged",
                table: "RestoreRuns");

            migrationBuilder.DropColumn(
                name: "RecoveryPointId",
                table: "RestoreRuns");

            migrationBuilder.DropColumn(
                name: "RestorePlanHash",
                table: "RestoreRuns");

            migrationBuilder.DropColumn(
                name: "RestorePlanJson",
                table: "RestoreRuns");

            migrationBuilder.DropColumn(
                name: "TrafficReleased",
                table: "RestoreRuns");

            migrationBuilder.DropColumn(
                name: "Engine",
                table: "ClusterBackupPolicies");

            migrationBuilder.DropColumn(
                name: "LogicalArtifactMode",
                table: "ClusterBackupPolicies");

            migrationBuilder.DropColumn(
                name: "LogicalConsistencyMode",
                table: "ClusterBackupPolicies");

            migrationBuilder.DropColumn(
                name: "LogicalDumpJobs",
                table: "ClusterBackupPolicies");

            migrationBuilder.DropColumn(
                name: "LogicalRestoreJobs",
                table: "ClusterBackupPolicies");

            migrationBuilder.DropColumn(
                name: "MaxConcurrentNodeBackups",
                table: "ClusterBackupPolicies");

            migrationBuilder.DropColumn(
                name: "MaxConcurrentNodeBackupsPerHost",
                table: "ClusterBackupPolicies");

            migrationBuilder.DropColumn(
                name: "PerNodeBandwidthLimitBytesPerSecond",
                table: "ClusterBackupPolicies");

            migrationBuilder.DropColumn(
                name: "PerNodeProcessMax",
                table: "ClusterBackupPolicies");

            migrationBuilder.DropColumn(
                name: "PhysicalRepositoryProfileId",
                table: "ClusterBackupPolicies");

            migrationBuilder.DropColumn(
                name: "RecoveryPointIntervalMinutes",
                table: "ClusterBackupPolicies");

            migrationBuilder.DropColumn(
                name: "RestoreDrillMaxAgeDays",
                table: "ClusterBackupPolicies");

            migrationBuilder.DropColumn(
                name: "ScheduledPhysicalBackupType",
                table: "ClusterBackupPolicies");

            migrationBuilder.DropColumn(
                name: "ScheduledRestoreDrillEnabled",
                table: "ClusterBackupPolicies");

            migrationBuilder.DropColumn(
                name: "SnapshotBlockTimeoutMs",
                table: "ClusterBackupPolicies");

            migrationBuilder.DropColumn(
                name: "SnapshotCreateSafetyMarginMs",
                table: "ClusterBackupPolicies");

            migrationBuilder.DropColumn(
                name: "SnapshotProviderProfileId",
                table: "ClusterBackupPolicies");

            migrationBuilder.DropColumn(
                name: "SourcePreference",
                table: "ClusterBackupPolicies");

            migrationBuilder.DropColumn(
                name: "WalArchiveWaitSeconds",
                table: "ClusterBackupPolicies");

            migrationBuilder.DropColumn(
                name: "CapabilitySnapshotJson",
                table: "BackupRuns");

            migrationBuilder.DropColumn(
                name: "CompletedMandatoryNodeGroupCount",
                table: "BackupRuns");

            migrationBuilder.DropColumn(
                name: "ConsistencyClass",
                table: "BackupRuns");

            migrationBuilder.DropColumn(
                name: "Engine",
                table: "BackupRuns");

            migrationBuilder.DropColumn(
                name: "EnginePlanJson",
                table: "BackupRuns");

            migrationBuilder.DropColumn(
                name: "MandatoryNodeGroupCount",
                table: "BackupRuns");

            migrationBuilder.DropColumn(
                name: "OperationKind",
                table: "BackupRuns");

            migrationBuilder.DropColumn(
                name: "RecoveryPointId",
                table: "BackupRuns");

            migrationBuilder.DropColumn(
                name: "RecoverySetComplete",
                table: "BackupRuns");

            migrationBuilder.DropColumn(
                name: "Restorability",
                table: "BackupRuns");
        }
    }
}
