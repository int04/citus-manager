using System.Data;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CitusManager.Data;
using CitusManager.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlSslMode = Npgsql.SslMode;

namespace CitusManager.Services;

public sealed class PostRestoreValidationOptions
{
    public const string SectionName = "Backup:PostRestoreValidation";
    public bool Enabled { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    public int CommandTimeoutSeconds { get; set; } = 20;
    public int LockTimeoutMilliseconds { get; set; } = 2_000;
    public int IdleTransactionTimeoutMilliseconds { get; set; } = 10_000;
    public int MaxConcurrency { get; set; } = 4;
    public int MaxRows { get; set; } = 100;
    public int MaxColumns { get; set; } = 32;
    public int MaxResultBytes { get; set; } = 64 * 1024;
    public Dictionary<string, string> NamedChecks { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, PostRestoreWebhookDefinition> Webhooks { get; set; } = new(StringComparer.Ordinal);
    public string? SmokeWebhookName { get; set; }
}

public sealed class PostRestoreWebhookDefinition
{
    public string Url { get; set; } = string.Empty;
    public string SigningKey { get; set; } = string.Empty;
    public string[] AllowedHosts { get; set; } = [];
    public string[] AllowedIpAddresses { get; set; } = [];
    public bool AllowPrivateAddresses { get; set; }
    public int TimeoutSeconds { get; set; } = 10;
    public int MaxResponseBytes { get; set; } = 32 * 1024;
    public int MaxAttempts { get; set; } = 1;
}

public sealed record PostRestoreExpectedNodeV1(int GroupId, int NodeId, string Host, int Port,
    string SystemIdentifier, int PostgresMajor, string Role, bool MetadataRequired);
public sealed record PostRestoreExpectedTableV1(string QualifiedName, string Kind, long? RowCount,
    string? SampleSha256, string? SampleOrderColumn, int SampleLimit);
public sealed record PostRestoreValidationPlanV1(int SchemaVersion, Guid RestoreRunId, Guid TargetClusterId,
    string RestorePlanHash, string AddressEvidenceInputHash, string InputHash, int RequiredPostgresMajor,
    string RequiredCitusMajor, IReadOnlyList<PostRestoreExpectedNodeV1> Nodes,
    IReadOnlyList<PostRestoreExpectedTableV1> Tables, IReadOnlyList<string> NamedChecks, string? SmokeWebhookName);
public sealed record PostRestoreNodeMetadataV1(int NodeId, int GroupId, string Host, int Port,
    string Role, string Cluster, bool Active, bool HasMetadata, bool MetadataSynced);
public sealed record PostRestoreTableEvidenceV1(string QualifiedName, string Kind, long? RowCount,
    string? SampleSha256, bool ShardPlacementConsistent);
public sealed record PostRestoreNamedCheckEvidenceV1(string Name, int RowCount, int ColumnCount, string ResultSha256);
public sealed record PostRestoreNodeEvidenceV1(int GroupId, string SystemIdentifier, int PostgresMajor,
    string CitusVersion, string ExtensionVersion, bool InRecovery, bool ReadOnly,
    IReadOnlyList<PostRestoreNodeMetadataV1> Metadata, IReadOnlyList<PostRestoreTableEvidenceV1> Tables,
    IReadOnlyList<PostRestoreNamedCheckEvidenceV1> NamedChecks);
public sealed record PostRestoreWebhookEvidenceV1(string Name, string Status, string ResponseSha256);
public sealed record PostRestoreCheckResultV1(string Check, int? GroupId, string Status, string EvidenceSha256,
    string? SafeError = null);
public sealed record PostRestoreValidationReportV1(int SchemaVersion, Guid RestoreRunId, string Status,
    string InputHash, string RestorePlanHash, string AddressEvidenceInputHash,
    IReadOnlyList<PostRestoreCheckResultV1> Checks, DateTimeOffset CompletedAt);
internal sealed record SafeValidationFailure(string Code,string Message)
{ public string Persisted => $"{Code}: {Message}"; }

public interface IPostRestoreValidationDatabase
{
    bool IsConfiguredFor(ClusterProfile target);
    Task<PostRestoreNodeEvidenceV1> ValidateNodeAsync(ClusterProfile target, PostRestoreValidationPlanV1 plan,
        PostRestoreExpectedNodeV1 node, CancellationToken cancellationToken);
}

/// <summary>Disabled-by-default, least-privilege, read-only validation SQL boundary.</summary>
public sealed class PostRestoreValidationDatabase(IOptions<PostRestoreValidationOptions> configured)
    : IPostRestoreValidationDatabase
{
    private readonly PostRestoreValidationOptions options = configured.Value;
    internal const string IdentitySql = """
        SELECT s.system_identifier::text, current_setting('server_version_num')::int / 10000,
               citus_version()::text, e.extversion::text, pg_is_in_recovery(),
               current_setting('transaction_read_only')::bool,
               r.rolsuper, r.rolbypassrls, r.rolcreaterole, r.rolcreatedb, r.rolreplication,
               NOT EXISTS (SELECT 1 FROM pg_auth_members m WHERE m.member=r.oid)
        FROM pg_control_system() s JOIN pg_extension e ON e.extname='citus'
        JOIN pg_roles r ON r.rolname=current_user
        """;
    internal const string MetadataSql = """
        SELECT nodeid, groupid, nodename, nodeport, noderole::text, nodecluster::text,
               isactive, hasmetadata, metadatasynced FROM pg_dist_node ORDER BY groupid,nodeid
        """;
    internal const string TableSql = """
        SELECT logicalrelid::text,
               CASE WHEN partmethod='n' THEN 'reference' ELSE 'distributed' END,
               NOT EXISTS (
                 SELECT 1 FROM pg_dist_shard s
                 WHERE s.logicalrelid=p.logicalrelid AND NOT EXISTS (
                   SELECT 1 FROM pg_dist_placement q JOIN pg_dist_node n ON n.groupid=q.groupid
                   WHERE q.shardid=s.shardid AND q.shardstate=1 AND n.isactive))
        FROM pg_dist_partition p ORDER BY logicalrelid::text
        """;

    public bool IsConfiguredFor(ClusterProfile target) => options.Enabled &&
        !string.IsNullOrWhiteSpace(options.Username) && !string.IsNullOrWhiteSpace(options.Password) &&
        !string.Equals(options.Username, target.Username, StringComparison.OrdinalIgnoreCase) &&
        options.CommandTimeoutSeconds is >= 1 and <= 120 && options.LockTimeoutMilliseconds is >= 100 and <= 30_000 &&
        options.IdleTransactionTimeoutMilliseconds is >= 1_000 and <= 60_000 && options.MaxRows is >= 1 and <= 1_000 &&
        options.MaxColumns is >= 1 and <= 128 && options.MaxResultBytes is >= 1_024 and <= 1_048_576;

    public async Task<PostRestoreNodeEvidenceV1> ValidateNodeAsync(ClusterProfile target,
        PostRestoreValidationPlanV1 plan, PostRestoreExpectedNodeV1 node, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(Build(target, node));
        await connection.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await SessionAsync(connection, tx, ct);
        var identity = await IdentityAsync(connection, tx, ct);
        var metadata = await MetadataAsync(connection, tx, ct);
        var exposesMetadata = node.GroupId==0 || metadata.Any(x=>x.GroupId==node.GroupId && x.HasMetadata);
        var tables = await TablesAsync(connection, tx, exposesMetadata ? plan.Tables : [], ct);
        var checks = new List<PostRestoreNamedCheckEvidenceV1>();
        foreach (var name in node.GroupId==0 ? plan.NamedChecks : [])
        {
            if (!options.NamedChecks.TryGetValue(name, out var sql))
                throw new InvalidOperationException("Named validation check is not configured.");
            SafeValidationSql.Validate(sql);
            checks.Add(await NamedAsync(connection, tx, name, sql, ct));
        }
        await tx.RollbackAsync(ct);
        return new(node.GroupId, identity.SystemIdentifier, identity.PostgresMajor, identity.CitusVersion,
            identity.ExtensionVersion, identity.InRecovery, identity.ReadOnly, metadata, tables, checks);
    }

    internal string Build(ClusterProfile target, PostRestoreExpectedNodeV1 node)
    {
        var b = new NpgsqlConnectionStringBuilder { Host = node.Host, Port = node.Port, Database = target.Database,
            Username = options.Username, Password = options.Password, Pooling = false,
            Timeout = Math.Min(options.CommandTimeoutSeconds, 30), CommandTimeout = options.CommandTimeoutSeconds,
            ApplicationName = "citus-manager-post-restore-validation",
            SslMode = target.SslMode switch { ClusterSslMode.Disable=>NpgsqlSslMode.Disable,
                ClusterSslMode.Prefer=>NpgsqlSslMode.Prefer, ClusterSslMode.Require=>NpgsqlSslMode.Require,
                ClusterSslMode.VerifyCa=>NpgsqlSslMode.VerifyCA, ClusterSslMode.VerifyFull=>NpgsqlSslMode.VerifyFull,
                _=>throw new InvalidOperationException("Target SSL mode is unsupported.") } };
        return b.ConnectionString;
    }

    private async Task SessionAsync(NpgsqlConnection c, NpgsqlTransaction tx, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand(); cmd.Transaction = tx; cmd.CommandTimeout = options.CommandTimeoutSeconds;
        cmd.CommandText = "SET TRANSACTION READ ONLY; SET LOCAL search_path=pg_catalog; SET LOCAL statement_timeout=$1; SET LOCAL lock_timeout=$2; SET LOCAL idle_in_transaction_session_timeout=$3";
        cmd.Parameters.AddWithValue(options.CommandTimeoutSeconds * 1_000);
        cmd.Parameters.AddWithValue(options.LockTimeoutMilliseconds);
        cmd.Parameters.AddWithValue(options.IdleTransactionTimeoutMilliseconds);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task<(string SystemIdentifier,int PostgresMajor,string CitusVersion,string ExtensionVersion,bool InRecovery,bool ReadOnly)>
        IdentityAsync(NpgsqlConnection c, NpgsqlTransaction tx, CancellationToken ct)
    {
        await using var cmd = Fixed(c, tx, IdentitySql); await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct) || r.FieldCount != 12) throw new InvalidOperationException("PostgreSQL/Citus identity is unavailable.");
        ValidateRole(r.GetBoolean(6),r.GetBoolean(7),r.GetBoolean(8),r.GetBoolean(9),r.GetBoolean(10),r.GetBoolean(11));
        return (r.GetString(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetBoolean(4), r.GetBoolean(5));
    }
    internal static void ValidateRole(bool superuser,bool bypassRls,bool createRole,bool createDb,bool replication,bool membershipFree)
    {
        if(superuser||bypassRls||createRole||createDb||replication||!membershipFree)
            throw new InvalidOperationException("Validation login violates the least-privilege policy.");
    }

    private async Task<IReadOnlyList<PostRestoreNodeMetadataV1>> MetadataAsync(NpgsqlConnection c, NpgsqlTransaction tx, CancellationToken ct)
    {
        var values = new List<PostRestoreNodeMetadataV1>(); await using var cmd = Fixed(c, tx, MetadataSql);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) { if (values.Count == 50) throw new InvalidOperationException("Citus metadata exceeds validation bound.");
            values.Add(new(r.GetInt32(0),r.GetInt32(1),r.GetString(2),r.GetInt32(3),r.GetString(4),r.GetString(5),r.GetBoolean(6),r.GetBoolean(7),r.GetBoolean(8))); }
        return values;
    }

    private async Task<IReadOnlyList<PostRestoreTableEvidenceV1>> TablesAsync(NpgsqlConnection c, NpgsqlTransaction tx,
        IReadOnlyList<PostRestoreExpectedTableV1> expected, CancellationToken ct)
    {
        var values = new List<PostRestoreTableEvidenceV1>(); await using var cmd = Fixed(c, tx, TableSql);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) { if (values.Count == 1_000) throw new InvalidOperationException("Citus table inventory exceeds validation bound.");
            values.Add(new(r.GetString(0),r.GetString(1),null,null,r.GetBoolean(2))); }
        foreach (var sample in expected.Where(x => x.RowCount is not null || x.SampleSha256 is not null))
        {
            var index=values.FindIndex(x=>x.QualifiedName==sample.QualifiedName);
            if(index<0) throw new InvalidOperationException("Manifest sample table is absent.");
            var quoted=QuoteQualified(sample.QualifiedName); long? count=null; string? digest=null;
            if(sample.RowCount is not null){await using var countCommand=Fixed(c,tx,$"SELECT count(*) FROM {quoted}"); count=Convert.ToInt64(await countCommand.ExecuteScalarAsync(ct),CultureInfo.InvariantCulture);}
            if(sample.SampleSha256 is not null)
            {
                if(sample.SampleLimit is <1 or >1_000 || string.IsNullOrWhiteSpace(sample.SampleOrderColumn))throw new InvalidOperationException("Manifest sample specification is unsafe.");
                var order=QuoteIdentifier(sample.SampleOrderColumn); await using var sampleCommand=Fixed(c,tx,$"SELECT * FROM {quoted} ORDER BY {order} LIMIT $1"); sampleCommand.Parameters.AddWithValue(sample.SampleLimit);
                await using var sampleReader=await sampleCommand.ExecuteReaderAsync(CommandBehavior.SequentialAccess,ct);
                if(sampleReader.FieldCount>options.MaxColumns)throw new InvalidOperationException("Manifest sample has too many columns.");
                using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);var rows=0;var bytes=0;
                while(await sampleReader.ReadAsync(ct)){if(++rows>options.MaxRows)throw new InvalidOperationException("Manifest sample has too many rows.");for(var column=0;column<sampleReader.FieldCount;column++){var value=sampleReader.IsDBNull(column)?"<null>":Convert.ToString(sampleReader.GetValue(column),CultureInfo.InvariantCulture)??"";var raw=Encoding.UTF8.GetBytes(value);bytes+=raw.Length;if(bytes>options.MaxResultBytes)throw new InvalidOperationException("Manifest sample is too large.");hash.AppendData(raw);hash.AppendData([0]);}hash.AppendData([10]);}digest=Convert.ToHexStringLower(hash.GetHashAndReset());
            }
            values[index]=values[index] with { RowCount=count, SampleSha256=digest };
        }
        return values;
    }

    private async Task<PostRestoreNamedCheckEvidenceV1> NamedAsync(NpgsqlConnection c, NpgsqlTransaction tx,
        string name, string sql, CancellationToken ct)
    {
        await using var cmd = Fixed(c, tx, sql); await using var r = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
        if (r.FieldCount > options.MaxColumns) throw new InvalidOperationException("Named validation result has too many columns.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); var rows = 0; var bytes = 0;
        while (await r.ReadAsync(ct))
        {
            if (++rows > options.MaxRows) throw new InvalidOperationException("Named validation result has too many rows.");
            for (var i=0;i<r.FieldCount;i++) { var value = r.IsDBNull(i) ? "<null>" : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture) ?? "";
                var raw=Encoding.UTF8.GetBytes(value); bytes += raw.Length; if (bytes > options.MaxResultBytes) throw new InvalidOperationException("Named validation result is too large."); hash.AppendData(raw); hash.AppendData([0]); }
        }
        return new(name, rows, r.FieldCount, Convert.ToHexStringLower(hash.GetHashAndReset()));
    }
    private NpgsqlCommand Fixed(NpgsqlConnection c, NpgsqlTransaction tx, string sql) => new(sql,c,tx) { CommandTimeout=options.CommandTimeoutSeconds };
    internal static string QuoteQualified(string value)
    {
        var pieces=value.Split('.'); if(pieces.Length!=2)throw new InvalidOperationException("Manifest table name must be schema-qualified.");
        return $"{QuoteIdentifier(pieces[0])}.{QuoteIdentifier(pieces[1])}";
    }
    internal static string QuoteIdentifier(string value)
    {
        if(string.IsNullOrWhiteSpace(value)||value.Length>63||value.Any(char.IsControl)||
           !Regex.IsMatch(value,"^[A-Za-z_][A-Za-z0-9_$]*$",RegexOptions.CultureInvariant))throw new InvalidOperationException("Manifest SQL identifier is invalid.");
        return $"\"{value.Replace("\"","\"\"",StringComparison.Ordinal)}\"";
    }
}

public static partial class SafeValidationSql
{
    private static readonly string[] Forbidden = [";", "--", "/*", "\\copy", "pg_sleep", "dblink", "lo_import", "lo_export",
        "set ", "reset ", "call ", "do ", "copy ", "insert ", "update ", "delete ", "merge ", "alter ", "create ",
        "drop ", "truncate ", "grant ", "revoke ", "vacuum ", "analyze ", "refresh ", "notify ", "listen ", "unlisten "];
    public static void Validate(string sql)
    {
        var normalized = Regex.Replace(sql ?? "", "\\s+", " ").Trim();
        if (normalized.Length is < 8 or > 16_384 || !normalized.StartsWith("select ", StringComparison.OrdinalIgnoreCase) ||
            Forbidden.Any(x => normalized.Contains(x, StringComparison.OrdinalIgnoreCase)) ||
            QualifiedFunctionCall().IsMatch(normalized) ||
            FunctionCall().Matches(normalized).Cast<Match>().Any(x => !AllowedFunctions.Contains(x.Groups[1].Value)))
            throw new InvalidOperationException("Named validation SQL is outside the conservative read-only allowlist.");
    }
    private static readonly HashSet<string> AllowedFunctions = new(StringComparer.OrdinalIgnoreCase)
        { "count", "sum", "min", "max", "avg", "coalesce", "nullif", "lower", "upper", "length", "octet_length", "md5" };
    [GeneratedRegex(@"(?<![\w.])([a-z_][a-z0-9_]*)\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FunctionCall();
    [GeneratedRegex(@"\b[a-z_][a-z0-9_]*\s*\.\s*[a-z_][a-z0-9_]*\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QualifiedFunctionCall();
}

public interface IPostRestoreSmokeWebhookClient
{
    Task<PostRestoreWebhookEvidenceV1?> InvokeAsync(PostRestoreValidationPlanV1 plan, CancellationToken cancellationToken);
}

public sealed class PostRestoreSmokeWebhookClient(IOptions<PostRestoreValidationOptions> configured) : IPostRestoreSmokeWebhookClient
{
    private readonly PostRestoreValidationOptions options = configured.Value;
    public async Task<PostRestoreWebhookEvidenceV1?> InvokeAsync(PostRestoreValidationPlanV1 plan, CancellationToken ct)
    {
        if (plan.SmokeWebhookName is null) return null;
        if (!options.Webhooks.TryGetValue(plan.SmokeWebhookName, out var def)) throw new InvalidOperationException("Smoke webhook is not configured.");
        var uri = ValidateUri(def); var addresses = await Dns.GetHostAddressesAsync(uri.DnsSafeHost, ct);
        ValidateAddresses(def, addresses); var nonce=Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var payload=JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion=1, plan.RestoreRunId, plan.InputHash, nonce });
        var signature=Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(def.SigningKey),payload));
        var pinned=addresses.OrderBy(x=>x.AddressFamily==AddressFamily.InterNetwork?0:1).First();
        using var handler=new SocketsHttpHandler { AllowAutoRedirect=false, ConnectCallback=async (context,token)=>
        {
            var socket=new Socket(pinned.AddressFamily,SocketType.Stream,ProtocolType.Tcp);
            try { await socket.ConnectAsync(new IPEndPoint(pinned,context.DnsEndPoint.Port),token); return new NetworkStream(socket,true); }
            catch { socket.Dispose(); throw; }
        }};
        using var client=new HttpClient(handler) { Timeout=TimeSpan.FromSeconds(def.TimeoutSeconds) };
        for(var attempt=1;attempt<=def.MaxAttempts;attempt++)
        {
            using var req=new HttpRequestMessage(HttpMethod.Post,uri) { Content=new ByteArrayContent(payload) };
            req.Content.Headers.ContentType=new MediaTypeHeaderValue("application/json"); req.Headers.Add("X-Citus-Manager-Signature",$"sha256={signature}");
            using var res=await client.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,ct);
            if ((int)res.StatusCode is >=300 and <400) throw new InvalidOperationException("Smoke webhook redirects are forbidden.");
            var resolved=await Dns.GetHostAddressesAsync(uri.DnsSafeHost,ct); ValidateAddresses(def,resolved);
            if (!addresses.OrderBy(x=>x.ToString()).Select(x=>x.ToString()).SequenceEqual(resolved.OrderBy(x=>x.ToString()).Select(x=>x.ToString()))) throw new InvalidOperationException("Smoke webhook DNS changed during request.");
            await using var stream=await res.Content.ReadAsStreamAsync(ct); using var memory=new MemoryStream();
            var buffer=new byte[4096]; int read; while((read=await stream.ReadAsync(buffer,ct))>0) { if(memory.Length+read>def.MaxResponseBytes) throw new InvalidOperationException("Smoke webhook response is too large."); memory.Write(buffer,0,read); }
            if (res.IsSuccessStatusCode) { using var doc=JsonDocument.Parse(memory.ToArray()); var root=doc.RootElement;
                if(root.ValueKind!=JsonValueKind.Object || !root.TryGetProperty("status",out var status) || status.GetString()!="ok" ||
                   !root.TryGetProperty("nonce",out var echoed) || echoed.GetString()!=nonce || root.EnumerateObject().Count()!=2)
                    throw new InvalidOperationException("Smoke webhook response schema is invalid.");
                return new(plan.SmokeWebhookName,"Passed",Convert.ToHexStringLower(SHA256.HashData(memory.ToArray()))); }
            if(attempt==def.MaxAttempts) throw new InvalidOperationException("Smoke webhook failed.");
        }
        throw new InvalidOperationException("Smoke webhook failed.");
    }
    internal static Uri ValidateUri(PostRestoreWebhookDefinition def)
    {
        if(!Uri.TryCreate(def.Url,UriKind.Absolute,out var uri) || uri.Scheme!="https" || !string.IsNullOrEmpty(uri.UserInfo) ||
           !string.IsNullOrEmpty(uri.Fragment) || uri.Port is <1 or >65535 || def.AllowedHosts.Length is <1 or >50 ||
           !def.AllowedHosts.Contains(uri.DnsSafeHost,StringComparer.OrdinalIgnoreCase) || def.SigningKey.Length<32 ||
           def.TimeoutSeconds is <1 or >30 || def.MaxResponseBytes is <128 or >1_048_576 || def.MaxAttempts is <1 or >3)
            throw new InvalidOperationException("Smoke webhook configuration is unsafe.");
        return uri;
    }
    internal static void ValidateAddresses(PostRestoreWebhookDefinition def,IReadOnlyList<IPAddress> addresses)
    {
        if(addresses.Count is <1 or >16) throw new InvalidOperationException("Smoke webhook DNS result is invalid.");
        foreach(var address in addresses) { var exact=def.AllowedIpAddresses.Any(x=>IPAddress.TryParse(x,out var allowed)&&allowed.Equals(address));
            if(IsUnsafe(address) && !(def.AllowPrivateAddresses && exact)) throw new InvalidOperationException("Smoke webhook resolved to a forbidden address."); }
    }
    internal static bool IsUnsafe(IPAddress value)
    {
        if(value.IsIPv4MappedToIPv6)value=value.MapToIPv4();
        if(IPAddress.IsLoopback(value)||value.Equals(IPAddress.Any)||value.Equals(IPAddress.IPv6Any)||value.Equals(IPAddress.IPv6None)||value.IsIPv6LinkLocal||value.IsIPv6SiteLocal)return true;
        var b=value.GetAddressBytes(); if(value.AddressFamily==AddressFamily.InterNetwork)
            return b[0]==10 || b[0]==127 || b[0]==0 || b[0]==169&&b[1]==254 || b[0]==172&&b[1] is >=16 and <=31 || b[0]==192&&b[1]==168 || b[0]>=224;
        return b[0]==0xfc || b[0]==0xfd || b[0]==0xff;
    }
}

public interface IPostRestoreValidationService
{ Task<PostRestoreValidationReportV1> ExecuteAsync(Guid restoreRunId, CancellationToken cancellationToken); }

public sealed class PostRestoreValidationService(ControlDbContext db, IPostRestoreValidationDatabase database,
    IPostRestoreSmokeWebhookClient webhook, IPhysicalBackupLeaseService leases,
    IOptions<PostRestoreValidationOptions> configured, TimeProvider clock) : IPostRestoreValidationService
{
    internal const string StepName="PostRestoreValidation"; private const int Maximum=50;
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    private readonly PostRestoreValidationOptions options=configured.Value;
    public async Task<PostRestoreValidationReportV1> ExecuteAsync(Guid id,CancellationToken ct)
    {
        var seed=await LoadAsync(id,ct); var plan=BuildPlan(seed.Run,seed.Target,seed.Frozen,options,seed.ManifestJson);
        var existing=seed.Run.Steps.SingleOrDefault(x=>x.Name==StepName);
        if(existing is not null && existing.Status is "Succeeded" or "Failed")return Adopt(seed.Run,plan,existing);
        if(existing is not null) ValidateRunning(plan,existing);
        var owner=$"validate-{Guid.NewGuid():N}"; await using var lease=await leases.TryAcquireAsync($"restore-validation:{seed.Target.Id:N}",id,owner,ct)
            ?? throw new InvalidOperationException("Another manager owns post-restore validation.");
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct,lease.LeaseLost);
        if(!database.IsConfiguredFor(seed.Target))throw new InvalidOperationException("Post-restore validation credential is disabled or unconfigured.");
        if(existing is null) await RecordStartAsync(id,plan,linked.Token);
        var checks=new List<PostRestoreCheckResultV1>(); SafeValidationFailure? failure=null;
        try
        {
            using var gate=new SemaphoreSlim(Math.Clamp(options.MaxConcurrency,1,8));
            var tasks=plan.Nodes.Select(async node=>{await gate.WaitAsync(linked.Token);try{return await database.ValidateNodeAsync(seed.Target,plan,node,linked.Token);}finally{gate.Release();}}).ToArray();
            var evidence=await Task.WhenAll(tasks); Validate(plan,evidence,checks);
            if(plan.Tables.Count==0)checks.Add(new("manifest-table-sampling",null,"Unavailable",Hash(Encoding.UTF8.GetBytes("signed-manifest-table-inventory-unavailable"))));
            var smoke=await webhook.InvokeAsync(plan,linked.Token); if(smoke is not null)checks.Add(Pass("application-smoke",null,smoke));
        }
        catch(Exception ex) when(ex is not OutOfMemoryException and not StackOverflowException) { failure=Safe(ex); checks.Add(new("validation",null,"Failed",Hash(Encoding.UTF8.GetBytes(failure.Code)),failure.Persisted)); }
        return await CompleteAsync(id,plan,checks,failure,CancellationToken.None);
    }
    internal static PostRestoreValidationPlanV1 BuildPlan(RestoreRun run,ClusterProfile target,PhysicalRestorePlanV1 frozen,PostRestoreValidationOptions options,string? manifestJson=null)
    {
        if(run.Engine!=BackupEngine.PhysicalPitr || run.Status!=RestoreRunStatus.Succeeded || run.CurrentPhase is not ("AddressesReconciled" or "ValidatingIsolated" or "ValidationPassed" or "ValidationFailed") || !run.NetworkIsolationAcknowledged || run.TrafficReleased || !run.AllNodesReachedTarget ||
           run.RestorePlanHash is null || run.TargetClusterId!=target.Id || run.Nodes.Count is <1 or >Maximum || run.Nodes.Any(x=>!x.Promoted))throw new InvalidOperationException("Restore is not at the isolated address-reconciled validation barrier.");
        if(frozen.SchemaVersion!=1 || frozen.TargetClusterId!=target.Id || !PhysicalRestorePlanService.FixedHexEquals(Hash(PhysicalRestorePlanService.Canonical(frozen)),run.RestorePlanHash))throw new InvalidOperationException("Immutable restore plan binding failed.");
        var address=run.Steps.SingleOrDefault(x=>x.Name==PhysicalRestoreAddressReconciliationService.StepName && x.Status=="Succeeded") ?? throw new InvalidOperationException("Address evidence is absent.");
        CitusAddressReconciliationResultV1 ar; try{ar=JsonSerializer.Deserialize<CitusAddressReconciliationResultV1>(address.DetailJson!,Json)!;}catch{throw new InvalidOperationException("Address evidence is invalid.");}
        if(ar.RestoreRunId!=run.Id || ar.Status!="AddressesReconciled")throw new InvalidOperationException("Address evidence binding failed.");
        var nodes=frozen.Nodes.OrderBy(x=>x.CitusGroupId).Select(x=>new PostRestoreExpectedNodeV1(x.CitusGroupId,x.SourceCitusNodeId??throw new InvalidOperationException("Source node identity absent."),x.TargetEndpointHost??throw new InvalidOperationException("Target endpoint absent."),x.TargetEndpointPort??0,x.SourceSystemIdentifier,x.PostgresMajor,"primary",x.CitusGroupId==0)).ToArray();
        if(nodes.Any(x=>x.Port is <1 or >65535)||nodes.Select(x=>x.GroupId).Distinct().Count()!=nodes.Length)throw new InvalidOperationException("Validation node plan is invalid.");
        var tables=ReadTables(manifestJson,frozen.ManifestSha256);
        if(options.MaxConcurrency is <1 or >8)throw new InvalidOperationException("Validation concurrency is outside the supported bound.");
        var named=options.NamedChecks.Keys.Order(StringComparer.Ordinal).Take(Maximum+1).ToArray(); if(named.Length+(options.SmokeWebhookName is null?0:1)>Maximum)throw new InvalidOperationException("Validation check bound exceeded."); foreach(var n in named)SafeValidationSql.Validate(options.NamedChecks[n]);
        if(tables.Count+named.Length+(options.SmokeWebhookName is null?0:1)>Maximum)throw new InvalidOperationException("Validation check bound exceeded.");
        var pre=JsonSerializer.SerializeToUtf8Bytes(new{restoreRunId=run.Id,targetClusterId=target.Id,run.RestorePlanHash,addressInputHash=ar.InputHash,nodes,tables,named,options.SmokeWebhookName},Json);
        return new(1,run.Id,target.Id,run.RestorePlanHash,ar.InputHash,Hash(pre),frozen.RequiredPostgresMajor,Major(frozen.RequiredCitusVersion),nodes,tables,named,options.SmokeWebhookName);
    }
    internal static void Validate(PostRestoreValidationPlanV1 plan,IReadOnlyList<PostRestoreNodeEvidenceV1> evidence,List<PostRestoreCheckResultV1> checks)
    {
        if(evidence.Count!=plan.Nodes.Count||evidence.Select(x=>x.GroupId).Distinct().Count()!=evidence.Count)throw new InvalidOperationException("Node validation evidence is incomplete.");
        var expectedMetadata=plan.Nodes.Select(x=>new{x.NodeId,x.GroupId,x.Host,x.Port,x.Role}).OrderBy(x=>x.GroupId).ToArray();
        var coordinatorMetadata=evidence.SingleOrDefault(x=>x.GroupId==0)?.Metadata.OrderBy(x=>x.GroupId).ThenBy(x=>x.NodeId).ToArray() ?? throw new InvalidOperationException("Coordinator validation evidence is absent.");
        foreach(var node in plan.Nodes){var found=evidence.SingleOrDefault(x=>x.GroupId==node.GroupId)??throw new InvalidOperationException("Node evidence is absent.");
            if(found.SystemIdentifier!=node.SystemIdentifier||found.PostgresMajor!=plan.RequiredPostgresMajor||Major(found.CitusVersion)!=plan.RequiredCitusMajor||Major(found.ExtensionVersion)!=plan.RequiredCitusMajor||found.InRecovery||found.ReadOnly)throw new InvalidOperationException("PostgreSQL/Citus identity, extension, or primary state failed.");
            if(node.MetadataRequired||node.GroupId==0||found.Metadata.Any(x=>x.HasMetadata)){var ordered=found.Metadata.OrderBy(x=>x.GroupId).ThenBy(x=>x.NodeId).ToArray();var actual=ordered.Select(x=>new{x.NodeId,x.GroupId,x.Host,x.Port,x.Role}).ToArray();
                if(!JsonSerializer.SerializeToUtf8Bytes(expectedMetadata,Json).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(actual,Json))||!JsonSerializer.SerializeToUtf8Bytes(coordinatorMetadata,Json).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(ordered,Json))||found.Metadata.Any(x=>!x.Active||(x.HasMetadata&&!x.MetadataSynced)||x.Cluster!="default"))throw new InvalidOperationException("Citus coordinator/MX metadata differs from the immutable topology.");}
            if(node.MetadataRequired||found.Metadata.Any(x=>x.HasMetadata))
            {
                var expectedInventory=plan.Tables.Select(x=>$"{x.Kind}:{x.QualifiedName}").Order(StringComparer.Ordinal).ToArray();
                var actualInventory=found.Tables.Select(x=>$"{x.Kind}:{x.QualifiedName}").Order(StringComparer.Ordinal).ToArray();
                if(found.Tables.Any(x=>!x.ShardPlacementConsistent)||(plan.Tables.Count>0&&!expectedInventory.SequenceEqual(actualInventory,StringComparer.Ordinal))||plan.Tables.Any(t=>!found.Tables.Any(x=>x.QualifiedName==t.QualifiedName&&x.Kind==t.Kind&&(t.RowCount is null||x.RowCount==t.RowCount)&&(t.SampleSha256 is null||x.SampleSha256==t.SampleSha256))))throw new InvalidOperationException("Distributed/reference table, placement, inventory, or sample evidence failed.");
            }
            var expectedNamed=node.GroupId==0?plan.NamedChecks.Count:0;if(found.NamedChecks.Count!=expectedNamed||found.NamedChecks.Any(x=>!plan.NamedChecks.Contains(x.Name,StringComparer.Ordinal)))throw new InvalidOperationException("Named validation check evidence is incomplete."); checks.Add(Pass("node",node.GroupId,found));}
    }
    private async Task<(RestoreRun Run,ClusterProfile Target,PhysicalRestorePlanV1 Frozen,string? ManifestJson)> LoadAsync(Guid id,CancellationToken ct){var run=await db.RestoreRuns.Include(x=>x.Nodes).Include(x=>x.Steps).SingleOrDefaultAsync(x=>x.Id==id,ct)??throw new KeyNotFoundException("Restore run not found.");var target=run.TargetClusterId is null?null:await db.Clusters.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==run.TargetClusterId,ct);if(target is null||!target.IsEnabled)throw new InvalidOperationException("Target cluster unavailable.");PhysicalRestorePlanV1 frozen;try{frozen=JsonSerializer.Deserialize<PhysicalRestorePlanV1>(run.RestorePlanJson!,Json)!;}catch{throw new InvalidOperationException("Restore plan invalid.");}var manifest=run.RecoveryPointId is null?null:await db.ClusterRecoveryPoints.AsNoTracking().Where(x=>x.Id==run.RecoveryPointId).Select(x=>x.ManifestJson).SingleOrDefaultAsync(ct);return(run,target,frozen,manifest);}
    private async Task RecordStartAsync(Guid id,PostRestoreValidationPlanV1 plan,CancellationToken ct){var run=await db.RestoreRuns.Include(x=>x.Steps).SingleAsync(x=>x.Id==id,ct);if(run.Steps.Any(x=>x.Name==StepName))throw new InvalidOperationException("Validation already claimed.");var now=clock.GetUtcNow();run.Steps.Add(new(){Name=StepName,Sequence=run.Steps.Select(x=>x.Sequence).DefaultIfEmpty().Max()+1,Status="Running",StartedAt=now,HeartbeatAt=now,DetailJson=JsonSerializer.Serialize(plan,Json)});run.CurrentPhase="ValidatingIsolated";run.HeartbeatAt=now;run.Version++;db.AuditEvents.Add(ClusterService.Audit(run.RequestedBy,"physical-restore.validation.started","restore-run",id,new{plan.InputHash,plan.RestorePlanHash,nodeCount=plan.Nodes.Count,checkCount=plan.NamedChecks.Count}));await db.SaveChangesAsync(ct);}
    private async Task<PostRestoreValidationReportV1> CompleteAsync(Guid id,PostRestoreValidationPlanV1 plan,IReadOnlyList<PostRestoreCheckResultV1> checks,SafeValidationFailure? failure,CancellationToken ct){var now=clock.GetUtcNow();var report=new PostRestoreValidationReportV1(1,id,failure is null?"ValidationPassed":"ValidationFailed",plan.InputHash,plan.RestorePlanHash,plan.AddressEvidenceInputHash,checks,now);var run=await db.RestoreRuns.Include(x=>x.Steps).SingleAsync(x=>x.Id==id,ct);var step=run.Steps.Single(x=>x.Name==StepName&&x.Status=="Running");step.Status=failure is null?"Succeeded":"Failed";step.DetailJson=JsonSerializer.Serialize(report,Json);step.SafeError=failure?.Persisted;step.CompletedAt=now;step.HeartbeatAt=now;run.CurrentPhase=report.Status;run.SafeError=failure?.Persisted;run.HeartbeatAt=now;run.TrafficReleased=false;run.Version++;db.AuditEvents.Add(ClusterService.Audit(run.RequestedBy,failure is null?"physical-restore.validation.passed":"physical-restore.validation.failed","restore-run",id,new{plan.InputHash,status=report.Status,safeCode=failure?.Code,safeMessage=failure?.Message}));await db.SaveChangesAsync(ct);return report;}
    private static PostRestoreValidationReportV1 Adopt(RestoreRun run,PostRestoreValidationPlanV1 plan,RestoreRunStep step){PostRestoreValidationReportV1 report;try{report=JsonSerializer.Deserialize<PostRestoreValidationReportV1>(step.DetailJson!,Json)!;}catch{throw new InvalidOperationException("Durable validation evidence is invalid.");}if((step.Status is not ("Succeeded" or "Failed"))||report.RestoreRunId!=run.Id||!PhysicalRestorePlanService.FixedHexEquals(report.InputHash,plan.InputHash)||run.TrafficReleased)throw new InvalidOperationException("Prior validation is incomplete or conflicts with immutable input.");return report;}
    private static void ValidateRunning(PostRestoreValidationPlanV1 plan,RestoreRunStep step){PostRestoreValidationPlanV1 prior;try{prior=JsonSerializer.Deserialize<PostRestoreValidationPlanV1>(step.DetailJson!,Json)!;}catch{throw new InvalidOperationException("Durable running validation plan is invalid.");}if(step.Status!="Running"||!PhysicalRestorePlanService.FixedHexEquals(prior.InputHash,plan.InputHash))throw new InvalidOperationException("Prior validation conflicts with immutable input.");}
    internal static IReadOnlyList<PostRestoreExpectedTableV1> ReadTables(string? manifestJson,string expectedHash)
    {
        if(string.IsNullOrWhiteSpace(manifestJson))return [];
        var raw=Encoding.UTF8.GetBytes(manifestJson);if(!PhysicalRestorePlanService.FixedHexEquals(Hash(raw),expectedHash))throw new InvalidOperationException("Signed manifest input changed after restore planning.");
        try
        {
            using var doc=JsonDocument.Parse(raw,new JsonDocumentOptions{MaxDepth=64});var topology=doc.RootElement.GetProperty("cluster").GetProperty("topologySnapshot");var result=new List<PostRestoreExpectedTableV1>();
            ReadArray(topology,"distributedTables","distributed",result);ReadArray(topology,"referenceTables","reference",result);
            if(result.Count>Maximum||result.Select(x=>x.QualifiedName).Distinct(StringComparer.Ordinal).Count()!=result.Count)throw new InvalidOperationException("Manifest validation table inventory is invalid or too large.");return result.OrderBy(x=>x.QualifiedName,StringComparer.Ordinal).ToArray();
        }
        catch(JsonException ex){throw new InvalidOperationException("Signed manifest table inventory is invalid.",ex);}
    }
    private static void ReadArray(JsonElement topology,string property,string kind,List<PostRestoreExpectedTableV1> result)
    {
        if(!topology.TryGetProperty(property,out var items)||items.ValueKind!=JsonValueKind.Array)return;
        foreach(var item in items.EnumerateArray())
        {
            if(item.ValueKind!=JsonValueKind.Object)throw new InvalidOperationException("Manifest table inventory entry is invalid.");
            var name=item.TryGetProperty("qualifiedName",out var q)?q.GetString():item.TryGetProperty("tableName",out var t)?t.GetString():null;
            _=PostRestoreValidationDatabase.QuoteQualified(name??"");long? rows=null;
            if(item.TryGetProperty("rowCount",out var rc)){if(rc.ValueKind!=JsonValueKind.Number||!rc.TryGetInt64(out var count)||count<0)throw new InvalidOperationException("Manifest row count is invalid.");rows=count;}
            var hasChecksum=item.TryGetProperty("sampleSha256",out var sh);var hasOrder=item.TryGetProperty("sampleOrderColumn",out var so);var hasLimit=item.TryGetProperty("sampleLimit",out var sl);
            if(hasChecksum!=hasOrder||hasChecksum!=hasLimit)throw new InvalidOperationException("Manifest sample checksum, order, and limit must be specified together.");
            string? checksum=null;string? order=null;var limit=0;
            if(hasChecksum)
            {
                checksum=sh.ValueKind==JsonValueKind.String?sh.GetString():null;order=so.ValueKind==JsonValueKind.String?so.GetString():null;
                if(checksum is null||checksum.Length!=64||checksum.Any(x=>!Uri.IsHexDigit(x))||string.IsNullOrWhiteSpace(order)||sl.ValueKind!=JsonValueKind.Number||!sl.TryGetInt32(out limit)||limit is <1 or >1_000)throw new InvalidOperationException("Manifest sample specification is invalid.");
                _=PostRestoreValidationDatabase.QuoteIdentifier(order);
            }
            result.Add(new(name!,kind,rows,checksum,order,limit));
        }
    }
    private static PostRestoreCheckResultV1 Pass(string name,int? group,object evidence){var raw=JsonSerializer.SerializeToUtf8Bytes(evidence,Json);return new(name,group,"Passed",Hash(raw));}
    private static string Hash(byte[] raw)=>Convert.ToHexStringLower(SHA256.HashData(raw)); private static string Major(string value)=>value.Split('.','-','+')[0];
    internal static SafeValidationFailure Safe(Exception ex)=>ex switch
    {
        OperationCanceledException=>new("VALIDATION_CANCELLED","Validation was cancelled or its lease was lost."),
        TimeoutException=>new("VALIDATION_TIMEOUT","A bounded validation operation timed out."),
        NpgsqlException=>new("VALIDATION_DATABASE_ERROR","A PostgreSQL validation operation failed."),
        HttpRequestException=>new("VALIDATION_WEBHOOK_ERROR","The configured application smoke check failed."),
        JsonException=>new("VALIDATION_EVIDENCE_INVALID","Validation evidence was malformed."),
        _=>new("VALIDATION_CHECK_FAILED","A post-restore validation gate failed.")
    };
}
