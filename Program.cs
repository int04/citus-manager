using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using CitusManager;
using CitusManager.Data;
using CitusManager.Domain;
using CitusManager.Endpoints;
using CitusManager.Middleware;
using CitusManager.Localization;
using CitusManager.Security;
using CitusManager.Services;
using CitusManager.Services.BackupArtifacts;
using CitusManager.Services.BackupStorage;
using CitusManager.Services.Snapshots;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using System.Threading.RateLimiting;
using CitusManager.Cli;

if (GraduationCli.IsCommand(args))
{
    return await GraduationCli.RunAsync(args);
}

if (RecoveryCatalogCli.IsCommand(args))
{
    return await RecoveryCatalogCli.RunAsync(args);
}

var builder = WebApplication.CreateBuilder(args);

builder.WebHost.ConfigureKestrel(options => options.ConfigureHttpsDefaults(https =>
{
    // TLS obtains proof-of-possession. Application authorization pins the certificate to the
    // durable agent/certificate records, including expiry and revocation state.
    https.ClientCertificateMode = ClientCertificateMode.AllowCertificate;
    https.ClientCertificateValidation = static (_, _, _) => true;
}));

var controlConnection = builder.Configuration.GetConnectionString("ControlDatabase")
    ?? throw new InvalidOperationException("ConnectionStrings:ControlDatabase is required.");
builder.Services.AddDbContext<ControlDbContext>(options => options.UseNpgsql(controlConnection));

builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(
        builder.Configuration["Security:DataProtectionKeyPath"]
        ?? Path.Combine(builder.Environment.ContentRootPath, ".keys")))
    .SetApplicationName("CitusManager");

builder.Services.AddIdentity<ApplicationUser, IdentityRole<Guid>>(options =>
    {
        options.Password.RequiredLength = 12;
        options.Password.RequireDigit = true;
        options.Password.RequireLowercase = true;
        options.Password.RequireUppercase = true;
        options.Password.RequireNonAlphanumeric = true;
        options.Lockout.MaxFailedAccessAttempts = 5;
        options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
        options.User.RequireUniqueEmail = true;
    })
    .AddEntityFrameworkStores<ControlDbContext>()
    .AddDefaultTokenProviders();
builder.Services.AddScoped<IUserClaimsPrincipalFactory<ApplicationUser>, AppUserClaimsPrincipalFactory>();

builder.Services.ConfigureApplicationCookie(options =>
{
    options.LoginPath = "/Account/Login";
    options.AccessDeniedPath = "/Account/Denied";
    options.Cookie.Name = "CitusManager.Auth";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    options.SlidingExpiration = true;
    options.ExpireTimeSpan = TimeSpan.FromDays(1);
});

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("Operator", policy => policy.RequireRole("Operator", "Admin"));
    options.AddPolicy("Admin", policy => policy.RequireRole("Admin"));
    options.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
});
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("agent-enrollment", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    options.AddPolicy("backup-agent", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.ClientCertificate?.Thumbprint ?? context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 120, Window = TimeSpan.FromMinutes(1), QueueLimit = 2 }));
    options.AddPolicy("agent-administration", context => RateLimitPartition.GetFixedWindowLimiter(
        context.User.Identity?.Name ?? context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    options.AddPolicy("backup-administration", context => RateLimitPartition.GetFixedWindowLimiter(
        context.User.Identity?.Name ?? context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});

builder.Services.AddControllersWithViews()
    .AddViewLocalization(LanguageViewLocationExpanderFormat.Suffix)
    .AddDataAnnotationsLocalization(options =>
        options.DataAnnotationLocalizerProvider = (_, factory) => factory.Create(typeof(ValidationResource)))
    .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddValidation();
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
    options.SerializerOptions.PropertyNameCaseInsensitive = false;
    options.SerializerOptions.AllowDuplicateProperties = false;
    options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

builder.Services.AddLocalization(options => options.ResourcesPath = "Resources");
builder.Services.Configure<AppLocalizationOptions>(builder.Configuration.GetSection(AppLocalizationOptions.SectionName));
builder.Services.AddSingleton<IAppLanguageCatalog, AppLanguageCatalog>();
builder.Services.AddSingleton<ILanguagePreferenceAccessor, LanguagePreferenceAccessor>();
builder.Services.AddOptions<RequestLocalizationOptions>()
    .Configure<IAppLanguageCatalog>((options, languages) =>
    {
        var cultures = languages.SupportedLanguages.Select(x => new CultureInfo(x.Code)).ToArray();
        options.DefaultRequestCulture = new(languages.DefaultCulture);
        options.SupportedCultures = cultures;
        options.SupportedUICultures = cultures;
        options.FallBackToParentCultures = true;
        options.FallBackToParentUICultures = true;
        options.RequestCultureProviders =
        [
            new CustomRequestCultureProvider(context =>
            {
                var culture = languages.Normalize(context.User.FindFirst(LanguagePreferenceAccessor.CultureClaimType)?.Value);
                return Task.FromResult(culture is null ? null : new ProviderCultureResult(culture, culture));
            }),
            new CookieRequestCultureProvider(),
            new SupportedAcceptLanguageProvider(languages)
        ];
    });

builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<ApiExceptionHandler>();
builder.Services.AddSingleton<IApplicationVersionProvider, ApplicationVersionProvider>();
builder.Services.AddSingleton<ApplicationUpdateService>();
builder.Services.AddSingleton<IApplicationUpdateService>(services =>
    services.GetRequiredService<ApplicationUpdateService>());
builder.Services.AddSingleton<IApplicationUpdateGate>(services =>
    services.GetRequiredService<ApplicationUpdateService>());
builder.Services.AddHttpClient("application-updates", client => client.Timeout = TimeSpan.FromSeconds(10));

builder.Services.AddScoped<IClusterSecretProtector, ClusterSecretProtector>();
builder.Services.AddScoped<ICitusConnectionFactory, CitusConnectionFactory>();
builder.Services.AddScoped<ICitusInspector, CitusInspector>();
builder.Services.AddScoped<ICitusMutator, CitusMutator>();
builder.Services.AddScoped<ICoordinatorMigrationService, CoordinatorMigrationService>();
builder.Services.AddScoped<ICoordinatorLogicalMigrationService, CoordinatorLogicalMigrationService>();
builder.Services.AddSingleton<IControlPlaneLeaseProvider, ControlPlaneLeaseProvider>();
builder.Services.AddScoped<IClusterService, ClusterService>();
builder.Services.AddSingleton<IClusterTopologyCache, ClusterTopologyCache>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IQueryEndpointHealthRegistry, QueryEndpointHealthRegistry>();
builder.Services.AddSingleton<IQueryEndpointSelector, RoundRobinQueryEndpointSelector>();
builder.Services.AddScoped<IQueryEndpointRouter, QueryEndpointRouter>();
builder.Services.Configure<DatabaseExplorerOptions>(builder.Configuration.GetSection("DatabaseExplorer"));
builder.Services.AddScoped<IDatabaseExplorerService, DatabaseExplorerService>();
builder.Services.AddSingleton<IQueryConsoleExecutionRegistry, QueryConsoleExecutionRegistry>();
builder.Services.AddScoped<IDatabaseQueryConsoleService, DatabaseQueryConsoleService>();
builder.Services.AddScoped<IDatabaseWorkspaceService, DatabaseWorkspaceService>();
builder.Services.AddScoped<IDatabaseRowInspectionService, DatabaseRowInspectionService>();
builder.Services.AddScoped<IDatabaseObjectService, DatabaseObjectService>();
builder.Services.AddScoped<IDatabaseMaintenanceService, DatabaseMaintenanceService>();
builder.Services.AddScoped<IOperationService, OperationService>();
builder.Services.AddScoped<IOperationExecutor, OperationExecutor>();
builder.Services.AddScoped<IPrometheusCollector, PrometheusCollector>();
builder.Services.AddOptions<RecoveryObservabilityOptions>()
    .Bind(builder.Configuration.GetSection(RecoveryObservabilityOptions.SectionName))
    .Validate(x => x.PollSeconds is >= 15 and <= 3600 && x.RpoMinutes > 0 && x.AgentOfflineMinutes > 0 &&
                   x.SnapshotBlockSeconds > 0 && x.BaseBackupMaxAgeHours > 0 && x.RestoreDrillMaxAgeDays > 0 &&
                   x.FireAfterObservations is >= 1 and <= 100 && x.ResolveAfterObservations is >= 1 and <= 100 &&
                   x.MaximumClustersPerSweep is >= 1 and <= 1000,
        "Monitoring:Recovery contains unsafe thresholds.")
    .ValidateOnStart();
builder.Services.AddScoped<IRecoveryMetricsSnapshotCollector, RecoveryMetricsSnapshotCollector>();
builder.Services.AddScoped<IRecoveryMetricsLedger, RecoveryMetricsLedger>();
builder.Services.AddScoped<IRecoveryAlertEvaluator, RecoveryAlertEvaluator>();
builder.Services.AddHostedService<OperationWorker>();
builder.Services.AddHostedService<MonitoringWorker>();
builder.Services.AddHttpClient("alerts", client => client.Timeout = TimeSpan.FromSeconds(10));
builder.Services.AddHttpClient("prometheus", client => client.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddHostedService<AlertNotificationWorker>();
builder.Services.AddHostedService<RecoveryAlertWorker>();
builder.Services.AddHostedService<RecoveryMetricsLedgerWorker>();
builder.Services.Configure<PostgresToolOptions>(builder.Configuration.GetSection(PostgresToolOptions.SectionName));
builder.Services.AddOptions<BackupEngineFeatureOptions>()
    .Bind(builder.Configuration.GetSection(BackupEngineFeatureOptions.SectionName))
    .Validate(x => x.LogicalPortable || x.PhysicalPitr || x.CoordinatedSnapshot,
        "At least one backup engine deployment gate must be enabled.").ValidateOnStart();
builder.Services.AddOptions<AgentFeatureOptions>()
    .Bind(builder.Configuration.GetSection(AgentFeatureOptions.SectionName))
    .Validate(x => string.IsNullOrWhiteSpace(x.TrustBootstrapFingerprint) ||
                   x.TrustBootstrapFingerprint.Length == 64 && x.TrustBootstrapFingerprint.All(Uri.IsHexDigit),
        "Agents:TrustBootstrapFingerprint must be empty or a SHA-256 hex fingerprint.").ValidateOnStart();
builder.Services.AddScoped<IRecoveryFeatureGate, RecoveryFeatureGate>();
builder.Services.Configure<BackupExecutionOptions>(builder.Configuration.GetSection("Backup:Execution"));
builder.Services.Configure<LogicalBackupOptions>(builder.Configuration.GetSection("Backup:Logical"));
builder.Services.Configure<ApplicationMaintenanceOptions>(builder.Configuration.GetSection(ApplicationMaintenanceOptions.SectionName));
builder.Services.Configure<BackupAgentProtocolOptions>(builder.Configuration.GetSection(BackupAgentProtocolOptions.SectionName));
builder.Services.Configure<PostgresPhysicalIdentityOptions>(builder.Configuration.GetSection(PostgresPhysicalIdentityOptions.SectionName));
builder.Services.Configure<PhysicalBackupSchedulerOptions>(builder.Configuration.GetSection(PhysicalBackupSchedulerOptions.SectionName));
builder.Services.Configure<PhysicalBackupReconciliationOptions>(builder.Configuration.GetSection(PhysicalBackupReconciliationOptions.SectionName));
builder.Services.Configure<CitusRecoveryPointOptions>(builder.Configuration.GetSection(CitusRecoveryPointOptions.SectionName));
builder.Services.Configure<CitusClusterChangesBlockOptions>(builder.Configuration.GetSection(CitusClusterChangesBlockOptions.SectionName));
builder.Services.Configure<CoordinatedSnapshotOptions>(builder.Configuration.GetSection(CoordinatedSnapshotOptions.SectionName));
builder.Services.Configure<PhysicalRecoveryPointReconciliationOptions>(builder.Configuration.GetSection(PhysicalRecoveryPointReconciliationOptions.SectionName));
builder.Services.Configure<PhysicalRestoreAddressReconciliationOptions>(builder.Configuration.GetSection(PhysicalRestoreAddressReconciliationOptions.SectionName));
builder.Services.Configure<PostRestoreValidationOptions>(builder.Configuration.GetSection(PostRestoreValidationOptions.SectionName));
builder.Services.Configure<TrafficReleaseOptions>(builder.Configuration.GetSection(TrafficReleaseOptions.SectionName));
builder.Services.Configure<RestoreDrillOptions>(builder.Configuration.GetSection(RestoreDrillOptions.SectionName));
builder.Services.Configure<RetentionOptions>(builder.Configuration.GetSection(RetentionOptions.SectionName));
builder.Services.AddAwsEbsSnapshotProvider(builder.Configuration);
builder.Services.AddSingleton(builder.Configuration.GetSection("Backup:Storage").Get<BackupStorageOptions>() ?? new());
builder.Services.AddScoped<IBackupSecretProtector, BackupSecretProtector>();
builder.Services.AddScoped<IPostgresToolRunner, PostgresToolRunner>();
builder.Services.AddScoped<ICitusCapabilityService, CitusCapabilityService>();
builder.Services.AddScoped<IHighImpactRestorePointExecutor, HighImpactRestorePointExecutor>();
builder.Services.AddScoped<ICitusRecoveryPointStore, CitusRecoveryPointStore>();
builder.Services.AddScoped<ICitusRecoveryPointService, CitusRecoveryPointService>();
builder.Services.AddScoped<ICitusClusterChangesBlockDatabase, CitusClusterChangesBlockDatabase>();
builder.Services.AddScoped<ICitusClusterChangesBlockService, CitusClusterChangesBlockService>();
builder.Services.AddScoped<IRecoveryCoverageValidationService, RecoveryCoverageValidationService>();
builder.Services.AddSingleton<CitusManager.Services.Manifests.IManifestKeyResolver,
    CitusManager.Services.Manifests.ConfiguredManifestKeyResolver>();
builder.Services.AddScoped<IPhysicalRecoveryPointManifestService, PhysicalRecoveryPointManifestService>();
builder.Services.AddScoped<IPhysicalRecoveryPointReconciliationService, PhysicalRecoveryPointReconciliationService>();
builder.Services.AddScoped<IPhysicalRestorePlanService, PhysicalRestorePlanService>();
builder.Services.AddSnapshotRestore(builder.Configuration);
builder.Services.Configure<PhysicalRestoreOrchestratorOptions>(builder.Configuration.GetSection(PhysicalRestoreOrchestratorOptions.SectionName));
builder.Services.AddScoped<IRestoreAuthorizationKeyProvider, ProtectedRestoreAuthorizationKeyProvider>();
builder.Services.AddScoped<IPhysicalRestoreOrchestrator, PhysicalRestoreOrchestrator>();
builder.Services.AddScoped<ICitusAddressReconciliationDatabase, CitusAddressReconciliationDatabase>();
builder.Services.AddScoped<IPhysicalRestoreAddressReconciliationService, PhysicalRestoreAddressReconciliationService>();
builder.Services.AddScoped<IPostRestoreValidationDatabase, PostRestoreValidationDatabase>();
builder.Services.AddScoped<IPostRestoreSmokeWebhookClient, PostRestoreSmokeWebhookClient>();
builder.Services.AddScoped<IPostRestoreValidationService, PostRestoreValidationService>();
builder.Services.AddScoped<ITrafficReleaseAdapter, DisabledTrafficReleaseAdapter>();
builder.Services.AddScoped<ITrafficReleaseService, TrafficReleaseService>();
builder.Services.AddScoped<IRestoreDrillService, RestoreDrillService>();
builder.Services.AddScoped<RetentionPlanService>();
builder.Services.AddScoped<IRetentionInventoryCollector, AgentRetentionInventoryCollector>();
builder.Services.AddScoped<ExternalRetentionDriftService>();
builder.Services.AddScoped<IRetentionExpirationAdapter, AgentRetentionExpirationAdapter>();
builder.Services.AddScoped<IRestoreDrillCleanup, TypedRestoreDrillCleanup>();
builder.Services.AddSingleton<IRestoreDrillEnvironmentCleanupAdapter, DisabledRestoreDrillEnvironmentCleanupAdapter>();
builder.Services.Configure<AgentProviderV1RestoreDrillCleanupOptions>(builder.Configuration.GetSection(AgentProviderV1RestoreDrillCleanupOptions.SectionName));
builder.Services.AddScoped<IRestoreDrillEnvironmentCleanupAdapter, AgentProviderV1RestoreDrillEnvironmentCleanupAdapter>();
builder.Services.AddScoped<IRestoreDrillEnvironmentCleanupAdapterFactory, RestoreDrillEnvironmentCleanupAdapterFactory>();
builder.Services.AddScoped<IRestoreDrillEngine, PhysicalRestoreDrillEngine>();
builder.Services.AddScoped<IRestoreDrillEngine, SnapshotRestoreDrillEngine>();
builder.Services.AddScoped<DirectSqlPostgresPhysicalIdentitySource>();
builder.Services.AddScoped<AgentPostgresPhysicalIdentitySource>();
builder.Services.AddScoped<IPostgresPhysicalIdentitySource, ConfiguredPostgresPhysicalIdentitySource>();
builder.Services.AddScoped<ICitusPhysicalTopologyCollector, CitusPhysicalTopologyCollector>();
builder.Services.AddScoped<ICitusPhysicalTopologyService, CitusPhysicalTopologyService>();
builder.Services.AddScoped<ICitusBackupMetadataCollector, CitusBackupMetadataCollector>();
builder.Services.AddScoped<IBackupArtifactWriter, BackupArtifactWriter>();
builder.Services.AddScoped<IBackupArtifactReader, BackupArtifactReader>();
builder.Services.AddScoped<IArtifactCommitter, ArtifactCommitter>();
builder.Services.AddScoped<IBackupStorageProviderFactory, BackupStorageProviderFactory>();
builder.Services.AddScoped<INotificationSender, BackupNotificationSender>();
builder.Services.AddScoped<IBackupService, BackupService>();
builder.Services.AddScoped<IApplicationMaintenanceProvider, ConfiguredWebhookMaintenanceProvider>();
builder.Services.AddSingleton<BackupAgentJobSignal>();
builder.Services.AddSingleton<BackupAgentJobCompletionSignal>();
builder.Services.AddSingleton<BackupAgentJobCompletionWaiter>();
builder.Services.AddSingleton<IBackupAgentCertificateIssuer, ConfiguredBackupAgentCertificateIssuer>();
builder.Services.AddSingleton<IBackupAgentProtocolService, BackupAgentProtocolService>();
builder.Services.AddScoped<IRestoreService, RestoreService>();
builder.Services.AddScoped<IBackupProfileService, BackupProfileService>();
builder.Services.AddScoped<IPhysicalRepositoryProfileService, PhysicalRepositoryProfileService>();
builder.Services.AddScoped<IBackupEngine, LogicalBackupEngine>();
builder.Services.AddScoped<IBackupEngine, PhysicalPitrBackupEngine>();
builder.Services.AddScoped<ICoordinatedSnapshotOrchestrator, CoordinatedSnapshotOrchestrator>();
builder.Services.AddScoped<IBackupEngine, CoordinatedSnapshotBackupEngine>();
builder.Services.AddScoped<IPhysicalBackupLeaseService, PhysicalBackupLeaseService>();
builder.Services.AddScoped<IPhysicalBackupReconciliationService, PhysicalBackupReconciliationService>();
builder.Services.AddScoped<BackupEngineDispatcher>();
builder.Services.AddScoped<IBackupPhaseRunner, BackupPhaseRunner>();
builder.Services.AddScoped<IBackupCancellationWatcher, BackupCancellationWatcher>();
builder.Services.AddScoped<IBackupTerminalStateService, BackupTerminalStateService>();
builder.Services.AddScoped<IBackupRunExecutor, BackupRunExecutor>();
builder.Services.AddScoped<IRestoreRunExecutor, RestoreRunExecutor>();
builder.Services.AddHttpClient("backup-google-drive", client => client.Timeout = TimeSpan.FromMinutes(10));
builder.Services.AddHttpClient("backup-notifications", client => client.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddHttpClient("backup-maintenance", client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHostedService<BackupBootstrapService>();
builder.Services.AddHostedService<BackupSchedulerWorker>();
builder.Services.AddHostedService<BackupRunWorker>();
builder.Services.AddHostedService<BackupDestinationRepairWorker>();
builder.Services.AddHostedService<PhysicalBackupReconciliationWorker>();
builder.Services.AddHostedService<PhysicalRecoveryPointReconciliationWorker>();
builder.Services.AddHostedService<RestoreRunWorker>();
builder.Services.AddHostedService<SnapshotBlockStartupWatchdog>();
builder.Services.AddHostedService<RestoreDrillSchedulerWorker>();
builder.Services.AddHostedService<RestoreDrillRunWorker>();
builder.Services.AddHostedService<RetentionReconciliationWorker>();

var app = builder.Build();

if (builder.Configuration.GetValue<bool>("Database:AutoCreateSchema"))
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
    await db.Database.MigrateAsync();
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler();
    app.UseHsts();
}
else
{
    app.UseExceptionHandler();
    app.MapOpenApi().AllowAnonymous();
}

app.UseHttpsRedirection();
app.UseMiddleware<SecurityHeadersMiddleware>(app.Environment.IsDevelopment());
app.UseMiddleware<StaticAssetCacheMiddleware>();
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseRequestLocalization();
app.UseAuthorization();
app.UseMiddleware<ApplicationUpdateGateMiddleware>();

app.MapStaticAssets().AllowAnonymous();
app.MapSystemUpdateEndpoints();
app.MapClusterEndpoints();
app.MapOperationEndpoints();
app.MapAuditEndpoints();
app.MapMonitoringEndpoints();
app.MapBackupEndpoints();
app.MapRestoreDrillEndpoints();
app.MapRetentionEndpoints();
app.MapBackupAgentEndpoints();
app.MapRecoveryFeatureEndpoints();
app.MapControllerRoute(
        name: "default",
        pattern: "{controller=Home}/{action=Index}/{id?}")
    .WithStaticAssets();

app.Run();
return 0;

public partial class Program;
