using System.Data.Common;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using CitusManager.Contracts;
using CitusManager.Data;
using CitusManager.Domain;
using CitusManager.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace CitusManager.Tests;

public sealed record AgentProtocolScaleMeasurement(
    int Workers, int Groups, int Queued, int FirstAcquired, int Reacquired,
    int Heartbeats, int Jobs, int Attempts, int Nonces, int PersistedHeartbeats,
    long SelectCommands, long MutationCommands, long SavedRows, int ResponseBytes);

public sealed class RecoveryProtocolScaleTests
{
    [Fact]
    public async Task Real_agent_disconnect_reconnect_storm_query_and_write_slopes_are_linear_for_10_20_50_workers()
    {
        var rows = new List<AgentProtocolScaleMeasurement>();
        foreach (var workers in new[] { 10, 20, 50 })
        {
            await using var fixture = await ProtocolFixture.CreateAsync(workers);
            rows.Add(await fixture.RunAsync());
        }

        Console.WriteLine(JsonSerializer.Serialize(rows));
        Assert.All(rows, row =>
        {
            Assert.Equal(row.Groups, row.Queued);
            Assert.Equal(row.Groups, row.FirstAcquired);
            Assert.Equal(row.Groups, row.Reacquired);
            Assert.Equal(row.Groups, row.Heartbeats);
            Assert.Equal(row.Groups, row.Jobs);
            Assert.Equal(row.Groups * 2, row.Attempts);
            Assert.Equal(row.Groups * 3, row.Nonces);
            Assert.Equal(row.Groups, row.PersistedHeartbeats);
            Assert.InRange(row.ResponseBytes, 1, 1024 * 1024);
        });

        AssertLinear(rows.Select(x => (x.Groups, x.SelectCommands)).ToArray(), "SELECT commands");
        AssertLinear(rows.Select(x => (x.Groups, x.MutationCommands)).ToArray(), "mutation commands");
        AssertLinear(rows.Select(x => (x.Groups, x.SavedRows)).ToArray(), "saved rows");
    }

    private static void AssertLinear(IReadOnlyList<(int Groups, long Value)> rows, string name)
    {
        var perGroup = rows.Select(x => (double)x.Value / x.Groups).ToArray();
        var minimum = perGroup.Min();
        var maximum = perGroup.Max();
        Assert.True(maximum <= minimum * 1.15 + 1,
            $"{name} regressed beyond a linear slope: {string.Join(", ", rows.Select(x => $"{x.Groups}:{x.Value}"))}");
        Assert.True(rows[^1].Value < rows[1].Value * 3,
            $"{name} has an N-squared-like 20-to-50 slope.");
    }

    private sealed class ProtocolFixture : IAsyncDisposable
    {
        private static readonly DateTimeOffset Epoch = DateTimeOffset.Parse("2026-08-23T00:00:00Z");
        private readonly SqliteConnection connection;
        private readonly ServiceProvider provider;
        private readonly EfCommandRecorder recorder;
        private readonly MutableTime clock;
        private readonly (Guid AgentId, long InstanceId, string InstanceName, X509Certificate2 Certificate)[] agents;
        private readonly int workers;

        private ProtocolFixture(SqliteConnection connection, ServiceProvider provider, EfCommandRecorder recorder,
            MutableTime clock,
            (Guid AgentId, long InstanceId, string InstanceName, X509Certificate2 Certificate)[] agents,
            int workers)
        {
            this.connection = connection;
            this.provider = provider;
            this.recorder = recorder;
            this.clock = clock;
            this.agents = agents;
            this.workers = workers;
        }

        internal static async Task<ProtocolFixture> CreateAsync(int workers)
        {
            var groups = workers + 1;
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var recorder = new EfCommandRecorder();
            var clock = new MutableTime(Epoch);
            var services = new ServiceCollection();
            services.AddSingleton<IRecoveryFeatureGate>(new PermissiveRecoveryFeatureGate());
            services.AddDbContext<ControlDbContext>(options => options.UseSqlite(connection)
                .AddInterceptors(recorder.Commands, recorder.Saves));
            var provider = services.BuildServiceProvider();
            await using (var scope = provider.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<ControlDbContext>().Database.EnsureCreatedAsync();

            var seeded = new (Guid AgentId, long InstanceId, string InstanceName, X509Certificate2 Certificate)[groups];
            await using (var scope = provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
                for (var group = 0; group < groups; group++)
                {
                    var agentId = DeterministicGuid(group + 1);
                    var host = $"scale-host-{group:D3}";
                    var certificate = BoundCertificate(agentId, host);
                    var registration = new BackupAgentRegistration
                    {
                        Id = agentId,
                        HostId = host,
                        HostIdentityHash = BackupAgentProtocolService.Hash(host),
                        AgentVersion = "scale-test",
                        OperatingSystem = "test",
                        CapabilitiesJson = JsonSerializer.Serialize(new[] { BackupAgentCapability.PostgreSqlIdentityRead }),
                        RegisteredAt = Epoch,
                        Certificates =
                        [
                            new BackupAgentCertificate
                            {
                                Thumbprint = ConfiguredBackupAgentCertificateIssuer.NormalizeThumbprint(certificate.Thumbprint),
                                NotBefore = Epoch.AddDays(-1),
                                ExpiresAt = Epoch.AddDays(1)
                            }
                        ],
                        Instances =
                        [
                            new BackupAgentInstance
                            {
                                InstanceId = $"pg-{group}", Port = 5432,
                                DataDirectoryHash = new string('A', 64),
                                SystemIdentifier = (7450000000000000000UL + (ulong)group).ToString(),
                                PostgresMajor = 18, TimelineId = 1,
                                CapabilitiesJson = JsonSerializer.Serialize(new[] { BackupAgentCapability.PostgreSqlIdentityRead }),
                                LastDiscoveredAt = Epoch
                            }
                        ]
                    };
                    db.BackupAgentRegistrations.Add(registration);
                    seeded[group] = (agentId, 0, $"pg-{group}", certificate);
                }
                await db.SaveChangesAsync();
                for (var group = 0; group < groups; group++)
                {
                    var instance = await db.BackupAgentInstances.SingleAsync(x => x.AgentId == seeded[group].AgentId);
                    seeded[group].InstanceId = instance.Id;
                }
            }
            recorder.Reset();
            return new(connection, provider, recorder, clock, seeded, workers);
        }

        internal async Task<AgentProtocolScaleMeasurement> RunAsync()
        {
            var protocol = NewProtocol();
            var queued = 0;
            foreach (var item in agents)
            {
                var payload = JsonSerializer.SerializeToElement(new DiscoverPostgresIdentityPayloadV1(
                    item.InstanceName, new string('A', 64)));
                await protocol.QueueAsync(new QueueBackupAgentJobRequest(item.AgentId, item.InstanceId,
                    BackupAgentOperation.DiscoverPostgresIdentity, 1, payload,
                    $"scale:{workers}:{item.AgentId:N}"), default);
                queued++;
            }

            var first = new List<BackupAgentJobEnvelopeV1>(agents.Length);
            foreach (var item in agents)
            {
                var envelope = await protocol.AcquireAsync(item.AgentId, item.Certificate,
                    new AcquireBackupAgentJobRequest(item.InstanceName, Nonce(), clock.GetUtcNow(), 0), default);
                if (envelope is not null) first.Add(envelope);
            }

            clock.Advance(TimeSpan.FromSeconds(46));
            protocol = NewProtocol(); // manager/connection process state is gone; durable DB remains
            var reacquired = new List<BackupAgentJobEnvelopeV1>(agents.Length);
            foreach (var item in agents)
            {
                var envelope = await protocol.AcquireAsync(item.AgentId, item.Certificate,
                    new AcquireBackupAgentJobRequest(item.InstanceName, Nonce(), clock.GetUtcNow(), 0), default);
                if (envelope is not null) reacquired.Add(envelope);
            }

            foreach (var envelope in reacquired)
            {
                var instanceName = envelope.Payload.GetProperty("instanceId").GetString();
                var item = agents.Single(x => x.InstanceName == instanceName);
                await protocol.HeartbeatAsync(item.AgentId, envelope.JobId, item.Certificate,
                    new BackupAgentJobHeartbeatRequest(item.InstanceName, Nonce(), envelope.Nonce,
                        clock.GetUtcNow(), 1024, 4096), default);
            }

            long selectCommands = recorder.SelectCommands;
            long mutationCommands = recorder.MutationCommands;
            long savedRows = recorder.SavedRows;
            int jobs, attempts, nonces, heartbeats;
            await using (var scope = provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
                jobs = await db.BackupAgentJobs.CountAsync();
                attempts = await db.BackupAgentJobAttempts.CountAsync();
                nonces = await db.BackupAgentRequestNonces.CountAsync();
                heartbeats = await db.BackupAgentHeartbeats.CountAsync();
            }
            var responseBytes = JsonSerializer.SerializeToUtf8Bytes(reacquired).Length;
            return new(workers, agents.Length, queued, first.Count, reacquired.Count, reacquired.Count,
                jobs, attempts, nonces, heartbeats, selectCommands, mutationCommands, savedRows, responseBytes);
        }

        private BackupAgentProtocolService NewProtocol() => new(provider.GetRequiredService<IServiceScopeFactory>(),
            new UnusedIssuer(), new BackupAgentJobSignal(), new BackupAgentJobCompletionSignal(), clock,
            Options.Create(new BackupAgentProtocolOptions { LeaseSeconds = 45, MaximumLongPollSeconds = 30 }),
            Options.Create(new PhysicalRestoreOrchestratorOptions()));

        public async ValueTask DisposeAsync()
        {
            foreach (var item in agents) item.Certificate.Dispose();
            await provider.DisposeAsync();
            await connection.DisposeAsync();
        }

        private static Guid DeterministicGuid(int value) => Guid.Parse($"80400000-0000-0000-0000-{value:D12}");
        private static string Nonce() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

        private static X509Certificate2 BoundCertificate(Guid agentId, string host)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest($"CN=backup-agent-{agentId:N}", key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            request.CertificateExtensions.Add(ConfiguredBackupAgentCertificateIssuer.EncodedBinding(
                ConfiguredBackupAgentCertificateIssuer.AgentIdExtensionOid, agentId.ToString("D")));
            request.CertificateExtensions.Add(ConfiguredBackupAgentCertificateIssuer.EncodedBinding(
                ConfiguredBackupAgentCertificateIssuer.HostIdExtensionOid, host));
            return request.CreateSelfSigned(Epoch.AddDays(-1), Epoch.AddDays(1));
        }
    }

    private sealed class MutableTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        internal void Advance(TimeSpan duration) => now = now.Add(duration);
    }

    private sealed class UnusedIssuer : IBackupAgentCertificateIssuer
    {
        public IssuedBackupAgentCertificate Issue(string certificateSigningRequestPem, Guid agentId,
            string hostId, DateTimeOffset now) => throw new NotSupportedException();
    }

    private sealed class EfCommandRecorder
    {
        private long selectCommands;
        private long mutationCommands;
        private long savedRows;
        internal long SelectCommands => Interlocked.Read(ref selectCommands);
        internal long MutationCommands => Interlocked.Read(ref mutationCommands);
        internal long SavedRows => Interlocked.Read(ref savedRows);
        internal DbCommandInterceptor Commands { get; }
        internal SaveChangesInterceptor Saves { get; }

        internal EfCommandRecorder()
        {
            Commands = new CommandCounter(this);
            Saves = new SaveCounter(this);
        }

        internal void Reset()
        {
            Interlocked.Exchange(ref selectCommands, 0);
            Interlocked.Exchange(ref mutationCommands, 0);
            Interlocked.Exchange(ref savedRows, 0);
        }

        private void Record(DbCommand command)
        {
            var text = command.CommandText.TrimStart();
            if (text.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
                Interlocked.Increment(ref selectCommands);
            if (text.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase))
                Interlocked.Increment(ref mutationCommands);
        }

        private sealed class CommandCounter(EfCommandRecorder owner) : DbCommandInterceptor
        {
            public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command,
                CommandEventData eventData, InterceptionResult<DbDataReader> result)
            { owner.Record(command); return result; }

            public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
                CommandEventData eventData, InterceptionResult<DbDataReader> result,
                CancellationToken cancellationToken = default)
            { owner.Record(command); return ValueTask.FromResult(result); }

            public override InterceptionResult<int> NonQueryExecuting(DbCommand command,
                CommandEventData eventData, InterceptionResult<int> result)
            { owner.Record(command); return result; }

            public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
                CommandEventData eventData, InterceptionResult<int> result,
                CancellationToken cancellationToken = default)
            { owner.Record(command); return ValueTask.FromResult(result); }
        }

        private sealed class SaveCounter(EfCommandRecorder owner) : SaveChangesInterceptor
        {
            public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
            { Interlocked.Add(ref owner.savedRows, result); return result; }

            public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
                CancellationToken cancellationToken = default)
            { Interlocked.Add(ref owner.savedRows, result); return ValueTask.FromResult(result); }
        }
    }
}
