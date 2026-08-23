using CitusManager.Domain;
using CitusManager.Services;
using Xunit;

namespace CitusManager.Tests;

public sealed class BackupPostgresToolTests
{
    [Fact]
    public void Dump_uses_portable_gzip_compression_by_default()
    {
        var source = new ClusterProfile
        {
            Name = "source",
            Host = "coordinator",
            Port = 5432,
            Database = "app",
            Username = "backup"
        };

        var arguments = PostgresToolRunner.BuildDumpArguments(source, new PostgresToolOptions().Compression);

        Assert.Contains("--compress=gzip:5", arguments);
        Assert.Contains("--exclude-extension=citus", arguments);
        Assert.DoesNotContain(arguments, argument => argument.Contains("zstd", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Empty_compression_setting_falls_back_to_gzip()
    {
        var source = new ClusterProfile { Name = "source", Host = "coordinator" };

        var arguments = PostgresToolRunner.BuildDumpArguments(source, "  ");

        Assert.Contains("--compress=gzip:5", arguments);
    }

    [Fact]
    public void Coordinator_schema_dump_contains_no_table_data()
    {
        var source = new ClusterProfile { Name = "source", Host = "coordinator" };

        var arguments = PostgresToolRunner.BuildSchemaDumpArguments(source, "gzip:5");

        Assert.Contains("--schema-only", arguments);
        Assert.DoesNotContain("--data-only", arguments);
    }

    [Fact]
    public void Coordinator_local_data_dump_excludes_distributed_tables_once()
    {
        var source = new ClusterProfile { Name = "source", Host = "coordinator" };

        var arguments = PostgresToolRunner.BuildDataDumpArguments(
            source, "gzip:5", ["\"app\".\"events\"", "\"app\".\"events\"", "\"app\".\"orders\""]);

        Assert.Contains("--data-only", arguments);
        Assert.Equal(1, arguments.Count(x => x == "--exclude-table-data=\"app\".\"events\""));
        Assert.Equal(1, arguments.Count(x => x == "--exclude-table-data=\"app\".\"orders\""));
    }

    [Fact]
    public void Coordinator_dump_environment_disables_citus_ddl_propagation()
    {
        var original = new Dictionary<string, string> { ["PGPASSFILE"] = "secret-file" };

        var environment = PostgresToolRunner.BuildCoordinatorDumpEnvironment(original);

        Assert.Equal("secret-file", environment["PGPASSFILE"]);
        Assert.Equal("-c citus.enable_ddl_propagation=off", environment["PGOPTIONS"]);
        Assert.DoesNotContain("PGOPTIONS", original);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(8)]
    public void Directory_dump_uses_requested_parallel_jobs(int jobs)
    {
        var source = new ClusterProfile
        {
            Name = "source", Host = "coordinator", Port = 5432, Database = "app", Username = "backup"
        };

        var arguments = PostgresToolRunner.BuildDirectoryDumpArguments(
            source, 18, "gzip:5", Path.Combine(Path.GetTempPath(), "logical-directory"), jobs);

        Assert.Contains("--format=directory", arguments);
        AssertArgumentValue(arguments, "--jobs", jobs.ToString());
        AssertArgumentValue(arguments, "--file", Path.GetFullPath(Path.Combine(Path.GetTempPath(), "logical-directory")));
    }

    [Theory]
    [InlineData(14, "5", false)]
    [InlineData(15, "5", false)]
    [InlineData(16, "gzip:5", false)]
    [InlineData(17, "gzip:5", true)]
    [InlineData(18, "gzip:5", true)]
    public void Directory_dump_arguments_are_version_safe(
        int postgresMajor, string expectedCompression, bool expectsExcludeExtension)
    {
        var source = new ClusterProfile { Name = "source", Host = "coordinator" };

        var arguments = PostgresToolRunner.BuildDirectoryDumpArguments(
            source, postgresMajor, "gzip:5", Path.Combine(Path.GetTempPath(), "logical-directory"), 4);

        Assert.Contains($"--compress={expectedCompression}", arguments);
        Assert.Equal(expectsExcludeExtension, arguments.Contains("--exclude-extension=citus"));
    }

    [Theory]
    [InlineData(14, "5", false)]
    [InlineData(15, "5", false)]
    [InlineData(16, "gzip:5", false)]
    [InlineData(17, "gzip:5", true)]
    [InlineData(18, "gzip:5", true)]
    public void Custom_dump_runtime_arguments_are_also_version_safe(
        int postgresMajor, string expectedCompression, bool expectsExcludeExtension)
    {
        var source = new ClusterProfile { Name = "source", Host = "coordinator" };

        var arguments = PostgresToolRunner.BuildDumpArguments(source, postgresMajor, "gzip:5");

        Assert.Contains("--format=custom", arguments);
        Assert.Contains($"--compress={expectedCompression}", arguments);
        Assert.Equal(expectsExcludeExtension, arguments.Contains("--exclude-extension=citus"));
    }

    [Theory]
    [InlineData(14, "zstd:5")]
    [InlineData(15, "lz4:5")]
    [InlineData(16, "brotli:5")]
    [InlineData(17, "unknown")]
    [InlineData(18, "none:5")]
    public void Directory_dump_rejects_unsupported_compression(int postgresMajor, string compression)
    {
        var source = new ClusterProfile { Name = "source", Host = "coordinator" };

        Assert.ThrowsAny<ArgumentException>(() => PostgresToolRunner.BuildDirectoryDumpArguments(
            source, postgresMajor, compression, Path.Combine(Path.GetTempPath(), "logical-directory"), 4));
    }

    [Fact]
    public void Directory_archive_validation_requires_regular_toc_and_counts_files()
    {
        var directory = Path.Combine(Path.GetTempPath(), "citus-manager-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(directory, "data"));
        try
        {
            File.WriteAllBytes(Path.Combine(directory, "data", "1.dat.gz"), [1, 2]);
            Assert.Throws<InvalidDataException>(() => PostgresToolRunner.ValidateDirectoryArchive(directory));

            File.WriteAllBytes(Path.Combine(directory, "toc.dat"), [3, 4, 5]);
            Assert.Equal(5, PostgresToolRunner.ValidateDirectoryArchive(directory));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(33)]
    public void Parallel_jobs_outside_safe_range_are_rejected(int jobs)
    {
        var target = new ClusterProfile { Name = "target", Host = "coordinator" };

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PostgresToolRunner.BuildDirectoryRestoreArguments(target, "data", false, jobs, null));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(8)]
    public void Directory_restore_uses_requested_parallel_jobs(int jobs)
    {
        var target = new ClusterProfile { Name = "target", Host = "coordinator" };

        var arguments = PostgresToolRunner.BuildDirectoryRestoreArguments(target, "data", false, jobs, null);

        Assert.Contains("--format=directory", arguments);
        AssertArgumentValue(arguments, "--jobs", jobs.ToString());
    }

    [Fact]
    public void Stream_restore_remains_single_job_custom_format()
    {
        var target = new ClusterProfile { Name = "target", Host = "coordinator" };

        var arguments = PostgresToolRunner.BuildRestoreArguments(target, "data", false, 1, null);

        Assert.Contains("--format=custom", arguments);
        AssertArgumentValue(arguments, "--jobs", "1");
    }

    [Fact]
    public void Safe_diagnostic_preserves_error_before_long_query()
    {
        var error = "pg_dump: error: query failed: ERROR: failure on connection marked as essential";
        var diagnostic = error + Environment.NewLine +
                         "pg_dump: detail: Query was: LOCK TABLE " + new string('x', 5000);

        var result = PostgresToolRunner.SafeDiagnostic(diagnostic);

        Assert.StartsWith(error, result, StringComparison.Ordinal);
        Assert.Contains("diagnostic truncated", result, StringComparison.Ordinal);
        Assert.True(result.Length <= 2000);
    }

    [Theory]
    [InlineData("pg_dump (PostgreSQL) 16.9", 16)]
    [InlineData("pg_restore (PostgreSQL) 18.4 (Homebrew)", 18)]
    public void Tool_version_parser_returns_postgresql_major(string version, int expected)
    {
        Assert.Equal(expected, PostgresToolRunner.ParseMajor(version));
    }

    [Fact]
    public async Task List_validation_drains_archive_when_pg_restore_closes_stdin_early()
    {
        var bytes = new byte[3 * 1024 * 1024 + 17];
        await using var source = new MemoryStream(bytes, writable: false);
        await using var destination = new BrokenPipeStream();
        var activityCount = 0;

        await PostgresToolRunner.CopyInputAsync(
            source, destination, () => activityCount++, drainAfterDestinationCloses: true, CancellationToken.None);

        Assert.Equal(source.Length, source.Position);
        Assert.True(activityCount >= 3);
    }

    [Fact]
    public void Same_target_restore_list_excludes_only_citus_extension_entry()
    {
        string[] lines =
        [
            "; Archive created at 2026-08-18",
            "1; 3079 16385 EXTENSION - citus ",
            "4378; 0 0 COMMENT - EXTENSION citus ",
            "9; 2615 17799 SCHEMA - app postgres"
        ];

        var filtered = PostgresToolRunner.FilterRestoreList(lines, preserveCitusExtension: true);

        Assert.Equal(";1; 3079 16385 EXTENSION - citus ", filtered[1]);
        Assert.Equal(lines[2], filtered[2]);
        Assert.Equal(lines[3], filtered[3]);
    }

    [Fact]
    public void Same_target_restore_uses_filtered_toc_for_clean_pre_data()
    {
        var target = new ClusterProfile
        {
            Name = "target", Host = "coordinator", Port = 5432, Database = "app", Username = "restore"
        };

        var arguments = PostgresToolRunner.BuildRestoreArguments(
            target, "pre-data", clean: true, jobs: 2, restoreListPath: "restore.list");

        Assert.Contains("--clean", arguments);
        Assert.Contains("--if-exists", arguments);
        var listIndex = arguments.IndexOf("--use-list");
        Assert.True(listIndex >= 0);
        Assert.Equal("restore.list", arguments[listIndex + 1]);
    }

    private sealed class BrokenPipeStream : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new IOException("Broken pipe"));
    }

    private static void AssertArgumentValue(IReadOnlyList<string> arguments, string option, string expected)
    {
        var index = arguments.ToList().IndexOf(option);
        Assert.True(index >= 0);
        Assert.Equal(expected, arguments[index + 1]);
    }
}
