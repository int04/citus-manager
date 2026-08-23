using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CitusManager.Data;
using CitusManager.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CitusManager.Services.Snapshots;

public sealed class SnapshotRestorePostAttachWorkflow(
    IServiceScopeFactory scopes, ICitusAddressReconciliationDatabase addresses,
    IPostRestoreValidationDatabase validation, IPostRestoreSmokeWebhookClient webhook,
    IPhysicalBackupLeaseService leases, IOptions<PostRestoreValidationOptions> configured,
    TimeProvider time) : ISnapshotRestorePostAttachWorkflow
{
    internal const string AddressStep = "SnapshotAddressReconciliationV1";
    internal const string ValidationStep = "SnapshotClusterValidationV1";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly PostRestoreValidationOptions options = configured.Value;

    public async Task ReconcileAddressesAsync(Guid id, CancellationToken ct)
    {
        var seed = await LoadAsync(id, ct);
        var mappings = seed.Plan.Targets.OrderBy(x => x.CitusGroupId).Select(x => new CitusAddressMappingV1(
            x.CitusGroupId, checked((int)x.SourceNodeId), x.SourceHost, x.SourcePort,
            x.TargetEndpointHost, x.TargetEndpointPort, "primary", "default")).ToArray();
        PhysicalRestoreAddressReconciliationService.ValidateMappingShape(mappings);
        var input = Hash(JsonSerializer.SerializeToUtf8Bytes(new { id, seed.Plan.TargetClusterId, seed.PlanHash, mappings }, Json));
        var plan = new CitusAddressReconciliationPlanV1(id, seed.Plan.TargetClusterId, seed.PlanHash, input, mappings);
        if (await AdoptAddressAsync(id, plan, ct)) return;
        await using var lease = await leases.TryAcquireAsync($"snapshot-restore-address:{seed.Plan.TargetClusterId:N}",
            id, $"snapshot-address-{Guid.NewGuid():N}", ct)
            ?? throw new InvalidOperationException("Another manager owns snapshot address reconciliation.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lease.LeaseLost);
        if (!addresses.IsConfiguredFor(seed.Target))
            throw new InvalidOperationException("Snapshot address reconciliation is disabled or unconfigured.");
        var observed = await addresses.InspectCoordinatorAsync(seed.Target, linked.Token);
        try
        {
            PhysicalRestoreAddressReconciliationService.ValidateTopology(plan, observed, true);
        }
        catch (InvalidOperationException)
        {
            PhysicalRestoreAddressReconciliationService.ValidateTopology(plan, observed, false);
            await RecordRunningAsync(id, AddressStep, plan, linked.Token);
            await addresses.ApplyAsync(seed.Target, plan, observed, linked.Token);
            observed = await addresses.InspectCoordinatorAsync(seed.Target, linked.Token);
            PhysicalRestoreAddressReconciliationService.ValidateTopology(plan, observed, true);
        }
        await CompleteAddressAsync(id, plan, linked.Token);
    }

    public async Task ValidateClusterAsync(Guid id, CancellationToken ct)
    {
        var seed = await LoadAsync(id, ct);
        if (await AdoptValidationAsync(id, seed.PlanHash, ct)) return;
        await using var lease = await leases.TryAcquireAsync($"snapshot-restore-validation:{seed.Plan.TargetClusterId:N}",
            id, $"snapshot-validation-{Guid.NewGuid():N}", ct)
            ?? throw new InvalidOperationException("Another manager owns snapshot cluster validation.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lease.LeaseLost);
        if (!validation.IsConfiguredFor(seed.Target))
            throw new InvalidOperationException("Snapshot cluster validation is disabled or unconfigured.");
        var address = await ReadAddressAsync(id, linked.Token);
        var expected = seed.Plan.Targets.OrderBy(x => x.CitusGroupId).Select(x => new PostRestoreExpectedNodeV1(
            x.CitusGroupId, checked((int)x.SourceNodeId), x.TargetEndpointHost, x.TargetEndpointPort,
            x.ExpectedSystemIdentifier, x.ExpectedPostgresMajor, "primary", x.CitusGroupId == 0)).ToArray();
        if (expected.Select(x => x.PostgresMajor).Distinct().Count() != 1 ||
            seed.Plan.Targets.Select(x => Major(x.ExpectedCitusVersion)).Distinct(StringComparer.Ordinal).Count() != 1)
            throw new InvalidOperationException("Snapshot validation version bindings differ across nodes.");
        var backupManifest = await ReadManifestAsync(seed.Plan.BackupRunId, linked.Token);
        var tables = PostRestoreValidationService.ReadTables(backupManifest, seed.Plan.ManifestSha256);
        var named = options.NamedChecks.Keys.Order(StringComparer.Ordinal).ToArray();
        foreach (var name in named) SafeValidationSql.Validate(options.NamedChecks[name]);
        var preimage = JsonSerializer.SerializeToUtf8Bytes(new { id, seed.PlanHash, address.InputHash, expected, tables, named }, Json);
        var plan = new PostRestoreValidationPlanV1(1, id, seed.Plan.TargetClusterId, seed.PlanHash,
            address.InputHash, Hash(preimage), expected[0].PostgresMajor,
            Major(seed.Plan.Targets[0].ExpectedCitusVersion), expected, tables, named, options.SmokeWebhookName);
        await RecordRunningAsync(id, ValidationStep, plan, linked.Token);
        var evidence = await Task.WhenAll(expected.Select(node => validation.ValidateNodeAsync(seed.Target, plan, node, linked.Token)));
        var checks = new List<PostRestoreCheckResultV1>();
        PostRestoreValidationService.Validate(plan, evidence, checks);
        var smoke = await webhook.InvokeAsync(plan, linked.Token);
        if (smoke is not null) checks.Add(new("application-smoke", null, "Passed",
            Hash(JsonSerializer.SerializeToUtf8Bytes(smoke, Json))));
        var report = new PostRestoreValidationReportV1(1, id, "ValidationPassed", plan.InputHash,
            seed.PlanHash, address.InputHash, checks, time.GetUtcNow());
        await CompleteStepAsync(id, ValidationStep, JsonSerializer.Serialize(report, Json), linked.Token);
    }

    private async Task<bool> AdoptAddressAsync(Guid id, CitusAddressReconciliationPlanV1 plan, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var step = await scope.ServiceProvider.GetRequiredService<ControlDbContext>().RestoreRunSteps.AsNoTracking()
            .SingleOrDefaultAsync(x => x.RestoreRunId == id && x.Name == AddressStep, ct);
        if (step is null || step.Status == "Running") return false;
        if (step.Status != "Succeeded") throw new InvalidOperationException("Snapshot address evidence is not successful.");
        var result = JsonSerializer.Deserialize<CitusAddressReconciliationResultV1>(step.DetailJson!, Json)
            ?? throw new InvalidOperationException("Snapshot address evidence is invalid.");
        if (result.RestoreRunId != id || result.InputHash != plan.InputHash)
            throw new InvalidOperationException("Snapshot address evidence binding differs.");
        return true;
    }

    private async Task CompleteAddressAsync(Guid id, CitusAddressReconciliationPlanV1 plan, CancellationToken ct)
    {
        var result = new CitusAddressReconciliationResultV1(id, "AddressesReconciled", plan.InputHash,
            plan.Mappings.Count, plan.Mappings.Count - 1, time.GetUtcNow());
        await CompleteStepAsync(id, AddressStep, JsonSerializer.Serialize(result, Json), ct);
    }

    private async Task RecordRunningAsync(Guid id, string name, object detail, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var run = await db.RestoreRuns.Include(x => x.Steps).SingleAsync(x => x.Id == id, ct);
        var existing = run.Steps.SingleOrDefault(x => x.Name == name);
        if (existing is not null)
        {
            if (existing.Status != "Running") throw new InvalidOperationException("Snapshot post-attach substep already completed.");
            using var prior = JsonDocument.Parse(existing.DetailJson ?? string.Empty);
            using var proposed = JsonDocument.Parse(JsonSerializer.Serialize(detail, Json));
            if (!prior.RootElement.TryGetProperty("inputHash", out var priorHash) ||
                !proposed.RootElement.TryGetProperty("inputHash", out var proposedHash) ||
                priorHash.GetString() != proposedHash.GetString())
                throw new DbUpdateConcurrencyException("Snapshot post-attach substep input changed after durable claim.");
            return;
        }
        var now = time.GetUtcNow(); run.Steps.Add(new RestoreRunStep
        {
            Name = name,
            Sequence = run.Steps.Select(x => x.Sequence).DefaultIfEmpty().Max() + 1,
            Status = "Running",
            DetailJson = JsonSerializer.Serialize(detail, Json),
            StartedAt = now,
            HeartbeatAt = now
        });
        run.Version++; await db.SaveChangesAsync(ct);
    }

    private async Task CompleteStepAsync(Guid id, string name, string detail, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var run = await db.RestoreRuns.Include(x => x.Steps).SingleAsync(x => x.Id == id, ct);
        var step = run.Steps.SingleOrDefault(x => x.Name == name);
        if (step is null)
        {
            var now = time.GetUtcNow(); run.Steps.Add(new RestoreRunStep
            {
                Name = name,
                Sequence = run.Steps.Select(x => x.Sequence).DefaultIfEmpty().Max() + 1,
                Status = "Succeeded",
                DetailJson = detail,
                StartedAt = now,
                HeartbeatAt = now,
                CompletedAt = now
            });
            run.Version++; await db.SaveChangesAsync(ct); return;
        }
        if (step.Status == "Succeeded") return;
        if (step.Status != "Running") throw new InvalidOperationException("Snapshot post-attach substep state is invalid.");
        step.Status = "Succeeded"; step.DetailJson = detail; step.CompletedAt = step.HeartbeatAt = time.GetUtcNow();
        run.Version++; await db.SaveChangesAsync(ct);
    }

    private async Task<bool> AdoptValidationAsync(Guid id, string planHash, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope(); var step = await scope.ServiceProvider.GetRequiredService<ControlDbContext>()
            .RestoreRunSteps.AsNoTracking().SingleOrDefaultAsync(x => x.RestoreRunId == id && x.Name == ValidationStep, ct);
        if (step is null || step.Status == "Running") return false;
        if (step.Status != "Succeeded") throw new InvalidOperationException("Snapshot validation evidence is not successful.");
        var report = JsonSerializer.Deserialize<PostRestoreValidationReportV1>(step.DetailJson!, Json)
            ?? throw new InvalidOperationException("Snapshot validation evidence is invalid.");
        if (report.RestoreRunId != id || report.Status != "ValidationPassed" || report.RestorePlanHash != planHash)
            throw new InvalidOperationException("Snapshot validation evidence binding differs.");
        return true;
    }
    private async Task<CitusAddressReconciliationResultV1> ReadAddressAsync(Guid id, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope(); var step = await scope.ServiceProvider.GetRequiredService<ControlDbContext>()
        .RestoreRunSteps.AsNoTracking().SingleAsync(x => x.RestoreRunId == id && x.Name == AddressStep && x.Status == "Succeeded", ct);
        return JsonSerializer.Deserialize<CitusAddressReconciliationResultV1>(step.DetailJson!, Json)!;
    }
    private async Task<string> ReadManifestAsync(Guid backupId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope(); return await scope.ServiceProvider.GetRequiredService<ControlDbContext>()
        .BackupRuns.Where(x => x.Id == backupId).Select(x => x.ManifestJson!).SingleAsync(ct);
    }
    private async Task<(SnapshotRestorePlan Plan, string PlanHash, ClusterProfile Target)> LoadAsync(Guid id, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var run = await db.RestoreRuns.AsNoTracking().SingleAsync(x => x.Id == id && x.Engine == BackupEngine.CoordinatedSnapshot, ct);
        var target = await db.Clusters.AsNoTracking().SingleAsync(x => x.Id == run.TargetClusterId && x.IsEnabled, ct);
        var plan = JsonSerializer.Deserialize<SnapshotRestorePlan>(run.RestorePlanJson!, Json)!;
        if (run.RestorePlanHash != SnapshotRestoreRules.PlanHash(plan) || run.TrafficReleased || !run.NetworkIsolationAcknowledged)
            throw new InvalidOperationException("Snapshot post-attach immutable binding failed.");
        return (plan, run.RestorePlanHash, target);
    }
    private static string Hash(byte[] value) => Convert.ToHexStringLower(SHA256.HashData(value));
    private static string Major(string value) => value.Split('.', '-', '+')[0];
}
