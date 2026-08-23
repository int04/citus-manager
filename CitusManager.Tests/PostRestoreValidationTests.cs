using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CitusManager.Data;
using CitusManager.Domain;
using CitusManager.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace CitusManager.Tests;

public sealed class PostRestoreValidationTests
{
    [Theory]
    [InlineData("SELECT count(*) FROM app.orders")]
    [InlineData("select max(id), min(id) from app.orders")]
    public void Conservative_named_read_checks_are_accepted(string sql) => SafeValidationSql.Validate(sql);

    [Theory]
    [InlineData("SELECT 1; DROP TABLE app.orders")]
    [InlineData("SELECT pg_sleep(10)")]
    [InlineData("SELECT app.security_definer_probe()")]
    [InlineData("SELECT random()")]
    [InlineData("UPDATE app.orders SET id=1")]
    [InlineData("SELECT 1 /* hide command */")]
    public void Multiple_statements_volatile_or_unapproved_functions_are_rejected(string sql) =>
        Assert.Throws<InvalidOperationException>(() => SafeValidationSql.Validate(sql));

    [Fact]
    public void Manifest_identifiers_are_quoted_not_interpolated()
    {
        Assert.Equal("\"app\".\"Order\"", PostRestoreValidationDatabase.QuoteQualified("app.Order"));
        Assert.Throws<InvalidOperationException>(() => PostRestoreValidationDatabase.QuoteIdentifier("odd\"name"));
        Assert.Throws<InvalidOperationException>(() => PostRestoreValidationDatabase.QuoteQualified("app.orders;drop table x"));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.1.2.3")]
    [InlineData("169.254.1.1")]
    [InlineData("192.168.1.2")]
    [InlineData("::1")]
    [InlineData("fe80::1")]
    [InlineData("fc00::1")]
    public void Webhook_SSRF_ranges_are_forbidden(string address) =>
        Assert.True(PostRestoreSmokeWebhookClient.IsUnsafe(IPAddress.Parse(address)));

    [Fact]
    public void Webhook_requires_https_exact_host_long_key_and_bounded_policy()
    {
        var valid = new PostRestoreWebhookDefinition { Url="https://smoke.example.test/check", SigningKey=new string('k',32), AllowedHosts=["smoke.example.test"] };
        Assert.Equal("smoke.example.test", PostRestoreSmokeWebhookClient.ValidateUri(valid).Host);
        Assert.Throws<InvalidOperationException>(() => PostRestoreSmokeWebhookClient.ValidateUri(valid.withUrl("http://smoke.example.test")));
        Assert.Throws<InvalidOperationException>(() => PostRestoreSmokeWebhookClient.ValidateUri(valid.withUrl("https://evil.example.test")));
    }

    [Theory]
    [InlineData(ClusterSslMode.Disable, SslMode.Disable)]
    [InlineData(ClusterSslMode.Prefer, SslMode.Prefer)]
    [InlineData(ClusterSslMode.Require, SslMode.Require)]
    [InlineData(ClusterSslMode.VerifyCa, SslMode.VerifyCA)]
    [InlineData(ClusterSslMode.VerifyFull, SslMode.VerifyFull)]
    public void Validation_connection_preserves_exact_target_TLS_policy(ClusterSslMode configured,SslMode expected)
    {
        var database=new PostRestoreValidationDatabase(Options.Create(new PostRestoreValidationOptions{Username="validator",Password="secret"}));
        var target=new ClusterProfile{Name="target",Host="db.example.test",Database="app",SslMode=configured};var node=new PostRestoreExpectedNodeV1(0,1,"db.example.test",5432,"sys",16,"primary",true);
        Assert.Equal(expected,new NpgsqlConnectionStringBuilder(database.Build(target,node)).SslMode);
    }

    [Theory]
    [InlineData(true,false,false,false,false,true)]
    [InlineData(false,true,false,false,false,true)]
    [InlineData(false,false,true,false,false,true)]
    [InlineData(false,false,false,true,false,true)]
    [InlineData(false,false,false,false,true,true)]
    [InlineData(false,false,false,false,false,false)]
    public void Elevated_or_member_validation_roles_fail_closed(bool superuser,bool bypass,bool createRole,bool createDb,bool replication,bool membershipFree) =>
        Assert.Throws<InvalidOperationException>(()=>PostRestoreValidationDatabase.ValidateRole(superuser,bypass,createRole,createDb,replication,membershipFree));

    [Fact]
    public void Direct_non_elevated_validation_role_is_accepted() =>
        PostRestoreValidationDatabase.ValidateRole(false,false,false,false,false,true);

    [Theory]
    [InlineData("{\"rowCount\":-1}")]
    [InlineData("{\"rowCount\":\"10\"}")]
    [InlineData("{\"sampleSha256\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"}")]
    [InlineData("{\"sampleOrderColumn\":\"id\"}")]
    [InlineData("{\"sampleLimit\":0}")]
    [InlineData("{\"sampleSha256\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"sampleOrderColumn\":\"id\",\"sampleLimit\":1001}")]
    public void Malformed_signed_sample_metadata_is_rejected(string extension)
    {
        var fields=extension[1..^1];var json=$"{{\"cluster\":{{\"topologySnapshot\":{{\"distributedTables\":[{{\"qualifiedName\":\"app.orders\",{fields}}}],\"referenceTables\":[]}}}}}}";
        Assert.Throws<InvalidOperationException>(()=>PostRestoreValidationService.ReadTables(json,Sha(json)));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(7)]
    [InlineData(50)]
    public void Coordinator_workers_and_MX_metadata_validate_at_bounds(int count)
    {
        var plan=Plan(count); var evidence=Evidence(plan,true); var checks=new List<PostRestoreCheckResultV1>();
        PostRestoreValidationService.Validate(plan,evidence,checks);
        Assert.Equal(count,checks.Count); Assert.All(checks,x=>Assert.Equal("Passed",x.Status));
    }

    [Fact]
    public void Wrong_Postgres_Citus_identity_or_standby_fails_closed()
    {
        var plan=Plan(4); var normal=Evidence(plan,true).ToArray();
        AssertFailure(plan,normal.Select((x,i)=>i==1?x with { PostgresMajor=15 }:x).ToArray());
        AssertFailure(plan,normal.Select((x,i)=>i==1?x with { CitusVersion="13.9" }:x).ToArray());
        AssertFailure(plan,normal.Select((x,i)=>i==1?x with { SystemIdentifier="wrong" }:x).ToArray());
        AssertFailure(plan,normal.Select((x,i)=>i==1?x with { InRecovery=true }:x).ToArray());
        AssertFailure(plan,normal.Select((x,i)=>i==1?x with { ReadOnly=true }:x).ToArray());
    }

    [Fact]
    public void Missing_wrong_or_unsynchronized_Citus_MX_topology_fails_closed()
    {
        var plan=Plan(4); var normal=Evidence(plan,true).ToArray();
        AssertFailure(plan,normal.Select((x,i)=>i==0?x with { Metadata=x.Metadata.Skip(1).ToArray() }:x).ToArray());
        AssertFailure(plan,normal.Select((x,i)=>i==2?x with { Metadata=x.Metadata.Select((m,j)=>j==1?m with { MetadataSynced=false }:m).ToArray() }:x).ToArray());
        AssertFailure(plan,normal.Select((x,i)=>i==2?x with { Metadata=x.Metadata.Select((m,j)=>j==1?m with { Host="wrong" }:m).ToArray() }:x).ToArray());
    }

    [Fact]
    public void Missing_shard_reference_or_sample_mismatch_fails_closed()
    {
        var basePlan=Plan(3); var table=new PostRestoreExpectedTableV1("app.orders","distributed",10,new string('a',64),"id",10);
        var plan=basePlan with { Tables=[table] };
        var ok=Evidence(plan,false).Select(x=>x with { Tables=[new("app.orders","distributed",10,new string('a',64),true)] }).ToArray();
        PostRestoreValidationService.Validate(plan,ok,[]);
        AssertFailure(plan,ok.Select((x,i)=>i==0?x with { Tables=[] }:x).ToArray());
        AssertFailure(plan,ok.Select((x,i)=>i==0?x with { Tables=[..x.Tables,new("app.extra","distributed",null,null,true)] }:x).ToArray());
        AssertFailure(plan,ok.Select((x,i)=>i==0?x with { Tables=[new("app.orders","distributed",10,new string('b',64),true)] }:x).ToArray());
        AssertFailure(plan,ok.Select((x,i)=>i==0?x with { Tables=[new("app.orders","distributed",10,new string('a',64),false)] }:x).ToArray());
    }

    [Fact]
    public void Duplicate_or_more_than_fifty_node_evidence_is_rejected()
    {
        var plan=Plan(50); var evidence=Evidence(plan,false).ToList(); evidence.Add(evidence[0]);
        AssertFailure(plan,evidence);
    }

    [Fact]
    public async Task Passed_report_is_durable_idempotent_and_never_releases_traffic()
    {
        await using var fixture=await Fixture.CreateAsync(4);
        var first=await fixture.Service.ExecuteAsync(fixture.Run.Id,default);var second=await fixture.Service.ExecuteAsync(fixture.Run.Id,default);
        Assert.Equal("ValidationPassed",first.Status);Assert.Equal(first.InputHash,second.InputHash);Assert.Equal(first.CompletedAt,second.CompletedAt);Assert.Equal(4,fixture.Database.Calls);
        Assert.Contains(first.Checks,x=>x.Check=="manifest-table-sampling"&&x.Status=="Unavailable");
        var stored=await fixture.Db.RestoreRuns.Include(x=>x.Steps).SingleAsync(x=>x.Id==fixture.Run.Id);
        Assert.Equal("ValidationPassed",stored.CurrentPhase);Assert.False(stored.TrafficReleased);
        Assert.Equal("Succeeded",stored.Steps.Single(x=>x.Name==PostRestoreValidationService.StepName).Status);
    }

    [Fact]
    public async Task Crash_running_plan_is_adopted_and_read_only_checks_resume()
    {
        await using var fixture=await Fixture.CreateAsync(3);
        var plan=PostRestoreValidationService.BuildPlan(fixture.Run,fixture.Target,fixture.Frozen,fixture.Options);
        fixture.Run.Steps.Add(new(){Name=PostRestoreValidationService.StepName,Sequence=2,Status="Running",DetailJson=JsonSerializer.Serialize(plan,new JsonSerializerOptions(JsonSerializerDefaults.Web))});
        fixture.Run.CurrentPhase="ValidatingIsolated";await fixture.Db.SaveChangesAsync();
        var report=await fixture.Service.ExecuteAsync(fixture.Run.Id,default);
        Assert.Equal("ValidationPassed",report.Status);Assert.Equal(3,fixture.Database.Calls);Assert.False(fixture.Run.TrafficReleased);
    }

    [Fact]
    public async Task Inconclusive_or_failed_check_persists_sanitized_failure_and_stays_isolated()
    {
        await using var fixture=await Fixture.CreateAsync(4);fixture.Database.FailGroup=2;fixture.Database.FailureText="Password=secret Host=/private/path SELECT dangerous_sql";
        var report=await fixture.Service.ExecuteAsync(fixture.Run.Id,default);
        Assert.Equal("ValidationFailed",report.Status);Assert.False(fixture.Run.TrafficReleased);
        var step=await fixture.Db.RestoreRunSteps.SingleAsync(x=>x.RestoreRunId==fixture.Run.Id&&x.Name==PostRestoreValidationService.StepName);
        Assert.Equal("Failed",step.Status);Assert.DoesNotContain("Password",step.DetailJson??"",StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret",fixture.Run.SafeError??"",StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("private/path",step.DetailJson??"",StringComparison.OrdinalIgnoreCase);
        Assert.All(await fixture.Db.AuditEvents.ToListAsync(),x=>Assert.DoesNotContain("dangerous_sql",x.DetailJson,StringComparison.OrdinalIgnoreCase));
    }

    private static void AssertFailure(PostRestoreValidationPlanV1 plan,IReadOnlyList<PostRestoreNodeEvidenceV1> evidence) =>
        Assert.Throws<InvalidOperationException>(()=>PostRestoreValidationService.Validate(plan,evidence,[]));

    private static PostRestoreValidationPlanV1 Plan(int count)
    {
        var nodes=Enumerable.Range(0,count).Select(i=>new PostRestoreExpectedNodeV1(i,100+i,$"restore-{i}.isolated",6432,$"sys-{i}",16,"primary",i==0)).ToArray();
        return new(1,Guid.NewGuid(),Guid.NewGuid(),new string('a',64),new string('b',64),new string('c',64),16,"14",nodes,[],[],null);
    }

    private static IReadOnlyList<PostRestoreNodeEvidenceV1> Evidence(PostRestoreValidationPlanV1 plan,bool mx)
    {
        var metadata=plan.Nodes.Select(x=>new PostRestoreNodeMetadataV1(x.NodeId,x.GroupId,x.Host,x.Port,"primary","default",true,mx&&x.GroupId is 1 or 2,mx||x.GroupId==0)).ToArray();
        return plan.Nodes.Select(x=>new PostRestoreNodeEvidenceV1(x.GroupId,x.SystemIdentifier,16,"14.2","14.2",false,false,
            x.GroupId==0||mx&&x.GroupId is 1 or 2?metadata:[],[],[])).ToArray();
    }
    private static string Sha(string value)=>Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private sealed class Fixture : IAsyncDisposable
    {
        public required ControlDbContext Db { get; init; } public required RestoreRun Run { get; init; }
        public required ClusterProfile Target { get; init; } public required PhysicalRestorePlanV1 Frozen { get; init; }
        public required FakeDatabase Database { get; init; } public required PostRestoreValidationService Service { get; init; }
        public required PostRestoreValidationOptions Options { get; init; }
        public static async Task<Fixture> CreateAsync(int count)
        {
            var db=new ControlDbContext(new DbContextOptionsBuilder<ControlDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).ConfigureWarnings(x=>x.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
            var target=new ClusterProfile{Id=Guid.NewGuid(),Name="isolated",Host="restore-0.isolated",Port=6432,Database="app",IsEnabled=true,PostgreSqlVersion="16",CitusVersion="14.2"};
            var nodes=Enumerable.Range(0,count).Select(i=>new PhysicalRestorePlanNodeV1(i,i==0?"coordinator":"worker",Guid.NewGuid(),"PgBackRest","repo","stanza",$"set-{i}",$"sys-{i}",1,16,Guid.NewGuid(),$"host-{i}",$"instance-{i}",$"service-{i}",new string((char)('a'+i),64),$"blank-{i}",1,[],DateTimeOffset.UtcNow,[],100+i,$"prod-{i}",5432,$"restore-{i}.isolated",6432)).ToArray();
            var frozen=new PhysicalRestorePlanV1(1,Guid.NewGuid(),Guid.NewGuid(),target.Id,"rp","1/1",new string('d',64),"topology",16,"14.2",true,true,DateTimeOffset.UtcNow,new string('e',64),nodes);
            var canonical=PhysicalRestorePlanService.Canonical(frozen);var run=new RestoreRun{Id=Guid.NewGuid(),BackupRunId=Guid.NewGuid(),SourceClusterId=frozen.SourceClusterId,TargetClusterId=target.Id,Engine=BackupEngine.PhysicalPitr,Status=RestoreRunStatus.Succeeded,CurrentPhase="AddressesReconciled",NetworkIsolationAcknowledged=true,AllNodesReachedTarget=true,RestorePlanJson=Encoding.UTF8.GetString(canonical),RestorePlanHash=Convert.ToHexStringLower(SHA256.HashData(canonical)),RequestedBy=Guid.NewGuid(),Nodes=nodes.Select(x=>new RestoreRunNode{CitusGroupId=x.CitusGroupId,SourceBackupSetId=x.SourceBackupSetId,TargetAgentId=x.TargetAgentId,TargetInstanceId=x.TargetInstanceId,TargetHost=x.TargetEndpointHost!,TargetPort=x.TargetEndpointPort!.Value,Promoted=true,RecoveryTargetReached=true,Status=NodeOperationStatus.Succeeded}).ToList()};
            var address=new CitusAddressReconciliationResultV1(run.Id,"AddressesReconciled",new string('b',64),count,0,DateTimeOffset.UtcNow);run.Steps.Add(new(){Name=PhysicalRestoreAddressReconciliationService.StepName,Sequence=1,Status="Succeeded",DetailJson=JsonSerializer.Serialize(address,new JsonSerializerOptions(JsonSerializerDefaults.Web))});
            db.Clusters.Add(target);db.RestoreRuns.Add(run);await db.SaveChangesAsync();var options=new PostRestoreValidationOptions{MaxConcurrency=4};var fake=new FakeDatabase();
            return new(){Db=db,Run=run,Target=target,Frozen=frozen,Options=options,Database=fake,Service=new(db,fake,new FakeWebhook(),new FakeLeases(),Microsoft.Extensions.Options.Options.Create(options),TimeProvider.System)};
        }
        public ValueTask DisposeAsync()=>Db.DisposeAsync();
    }
    private sealed class FakeDatabase : IPostRestoreValidationDatabase
    {
        public int Calls;public int? FailGroup;public string FailureText="validation failed";public bool IsConfiguredFor(ClusterProfile target)=>true;
        public Task<PostRestoreNodeEvidenceV1> ValidateNodeAsync(ClusterProfile target,PostRestoreValidationPlanV1 plan,PostRestoreExpectedNodeV1 node,CancellationToken ct)
        {Interlocked.Increment(ref Calls);if(FailGroup==node.GroupId)throw new InvalidOperationException(FailureText);var metadata=plan.Nodes.Select(x=>new PostRestoreNodeMetadataV1(x.NodeId,x.GroupId,x.Host,x.Port,"primary","default",true,false,true)).ToArray();return Task.FromResult(new PostRestoreNodeEvidenceV1(node.GroupId,node.SystemIdentifier,16,"14.2","14.2",false,false,node.GroupId==0?metadata:[],[],[]));}
    }
    private sealed class FakeWebhook : IPostRestoreSmokeWebhookClient { public Task<PostRestoreWebhookEvidenceV1?> InvokeAsync(PostRestoreValidationPlanV1 plan,CancellationToken ct)=>Task.FromResult<PostRestoreWebhookEvidenceV1?>(null); }
    private sealed class FakeLeases : IPhysicalBackupLeaseService
    { public Task<IPhysicalBackupLeaseHandle?> TryAcquireAsync(string resourceKey,Guid runId,string ownerInstanceId,CancellationToken ct)=>Task.FromResult<IPhysicalBackupLeaseHandle?>(new Handle()); private sealed class Handle:IPhysicalBackupLeaseHandle{public CancellationToken LeaseLost=>CancellationToken.None;public ValueTask DisposeAsync()=>ValueTask.CompletedTask;} }
}

file static class WebhookTestExtensions
{
    public static PostRestoreWebhookDefinition withUrl(this PostRestoreWebhookDefinition source,string url)=>new()
    { Url=url,SigningKey=source.SigningKey,AllowedHosts=source.AllowedHosts,AllowedIpAddresses=source.AllowedIpAddresses,
      AllowPrivateAddresses=source.AllowPrivateAddresses,TimeoutSeconds=source.TimeoutSeconds,MaxResponseBytes=source.MaxResponseBytes,MaxAttempts=source.MaxAttempts };
}
