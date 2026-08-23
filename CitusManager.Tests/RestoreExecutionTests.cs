using CitusManager.Services;
using Xunit;

namespace CitusManager.Tests;

public sealed class RestoreExecutionTests
{
    [Fact]
    public async Task Cached_archive_is_closed_before_pg_restore_validation()
    {
        var directory = Path.Combine(Path.GetTempPath(), "citus-manager-tests", Guid.NewGuid().ToString("N"));
        var archive = Path.Combine(directory, "restore.dump");
        Directory.CreateDirectory(directory);
        try
        {
            var bytes = new byte[] { 1, 2, 3, 4 };

            var length = await RestoreRunExecutor.CacheAndValidateArchiveAsync(
                archive,
                output => output.WriteAsync(bytes).AsTask(),
                async path =>
                {
                    await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    var restored = new byte[bytes.Length];
                    await input.ReadExactlyAsync(restored);
                    Assert.Equal(bytes, restored);
                });

            Assert.Equal(bytes.Length, length);
        }
        finally
        {
            if (File.Exists(archive)) File.Delete(archive);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [Fact]
    public void Nested_pg_restore_failure_is_retained_for_diagnostics()
    {
        var toolFailure = new PostgresToolException("pg_restore", 1, "could not open input file");
        var wrapped = new InvalidDataException(
            "Every committed destination failed full archive validation.", toolFailure);

        Assert.Same(toolFailure, RestoreRunExecutor.FindPostgresToolFailure(wrapped));
    }

    [Fact]
    public async Task Directory_reconstruction_is_deterministic_and_preserves_bytes()
    {
        var directory = NewTestDirectory();
        try
        {
            var files = new[]
            {
                ArtifactFile("toc.dat", [1, 2, 3]),
                ArtifactFile("data/2.dat.gz", [6]),
                ArtifactFile("data/1.dat.gz", [4, 5])
            };

            var bytes = await RestoreRunExecutor.ReconstructDirectoryAsync(
                directory, files.Reverse(), 10, 100, 1000, CancellationToken.None);

            Assert.Equal(6, bytes);
            Assert.Equal(new byte[] { 4, 5 }, await System.IO.File.ReadAllBytesAsync(Path.Combine(directory, "data", "1.dat.gz")));
            Assert.Equal(new byte[] { 6 }, await System.IO.File.ReadAllBytesAsync(Path.Combine(directory, "data", "2.dat.gz")));
        }
        finally { DeleteTestDirectory(directory); }
    }

    [Theory]
    [InlineData("../escape.dat")]
    [InlineData("rooted\\escape.dat")]
    [InlineData("C:/escape.dat")]
    public async Task Directory_reconstruction_rejects_nonportable_or_traversal_paths(string path)
    {
        var directory = NewTestDirectory();
        try
        {
            await Assert.ThrowsAnyAsync<ArgumentException>(() => RestoreRunExecutor.ReconstructDirectoryAsync(
                directory, [ArtifactFile(path, [1])], 10, 100, 1000, CancellationToken.None));
            Assert.False(Directory.Exists(directory));
        }
        finally { DeleteTestDirectory(directory); }
    }

    [Fact]
    public async Task Directory_reconstruction_rejects_case_and_file_directory_collisions()
    {
        var caseDirectory = NewTestDirectory();
        var prefixDirectory = NewTestDirectory();
        try
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => RestoreRunExecutor.ReconstructDirectoryAsync(
                caseDirectory, [ArtifactFile("data/1.dat", [1]), ArtifactFile("DATA/1.dat", [2])],
                10, 100, 1000, CancellationToken.None));
            await Assert.ThrowsAsync<InvalidDataException>(() => RestoreRunExecutor.ReconstructDirectoryAsync(
                prefixDirectory, [ArtifactFile("data", [1]), ArtifactFile("data/1.dat", [2])],
                10, 100, 1000, CancellationToken.None));
        }
        finally
        {
            DeleteTestDirectory(caseDirectory);
            DeleteTestDirectory(prefixDirectory);
        }
    }

    [Fact]
    public async Task Directory_reconstruction_enforces_file_count_and_declared_sizes()
    {
        var countDirectory = NewTestDirectory();
        var fileSizeDirectory = NewTestDirectory();
        var totalSizeDirectory = NewTestDirectory();
        try
        {
            await Assert.ThrowsAsync<IOException>(() => RestoreRunExecutor.ReconstructDirectoryAsync(
                countDirectory, [ArtifactFile("1.dat", [1]), ArtifactFile("2.dat", [2])],
                1, 10, 10, CancellationToken.None));
            await Assert.ThrowsAsync<IOException>(() => RestoreRunExecutor.ReconstructDirectoryAsync(
                fileSizeDirectory, [ArtifactFile("1.dat", [1, 2])],
                1, 1, 10, CancellationToken.None));
            await Assert.ThrowsAsync<IOException>(() => RestoreRunExecutor.ReconstructDirectoryAsync(
                totalSizeDirectory, [ArtifactFile("1.dat", [1, 2]), ArtifactFile("2.dat", [3, 4])],
                2, 3, 3, CancellationToken.None));
        }
        finally
        {
            DeleteTestDirectory(countDirectory);
            DeleteTestDirectory(fileSizeDirectory);
            DeleteTestDirectory(totalSizeDirectory);
        }
    }

    [Fact]
    public async Task Directory_reconstruction_rejects_symlink_parent()
    {
        var realParent = NewTestDirectory();
        Directory.CreateDirectory(realParent);
        var linkParent = realParent + "-link";
        try
        {
            try { Directory.CreateSymbolicLink(linkParent, realParent); }
            catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            { return; }

            await Assert.ThrowsAsync<IOException>(() => RestoreRunExecutor.ReconstructDirectoryAsync(
                Path.Combine(linkParent, "restore"), [ArtifactFile("toc.dat", [1])],
                10, 100, 1000, CancellationToken.None));
        }
        finally
        {
            if (Directory.Exists(linkParent)) Directory.Delete(linkParent);
            DeleteTestDirectory(realParent);
        }
    }

    [Fact]
    public async Task Directory_reconstruction_rejects_stream_larger_than_manifest_and_rolls_back()
    {
        var directory = NewTestDirectory();
        try
        {
            var dishonest = new DirectoryRestoreFile("toc.dat", 1, Sha256([1]),
                _ => new ValueTask<Stream>(new MemoryStream([1, 2], writable: false)));

            await Assert.ThrowsAsync<InvalidDataException>(() => RestoreRunExecutor.ReconstructDirectoryAsync(
                directory, [dishonest], 10, 100, 1000, CancellationToken.None));

            Assert.False(Directory.Exists(directory));
        }
        finally { DeleteTestDirectory(directory); }
    }

    [Fact]
    public async Task Directory_reconstruction_rejects_checksum_mismatch_and_rolls_back()
    {
        var directory = NewTestDirectory();
        try
        {
            var dishonest = new DirectoryRestoreFile("toc.dat", 2, Sha256([9, 9]),
                _ => new ValueTask<Stream>(new MemoryStream([1, 2], writable: false)));

            await Assert.ThrowsAsync<InvalidDataException>(() => RestoreRunExecutor.ReconstructDirectoryAsync(
                directory, [dishonest], 10, 100, 1000, CancellationToken.None));

            Assert.False(Directory.Exists(directory));
        }
        finally { DeleteTestDirectory(directory); }
    }

    private static DirectoryRestoreFile ArtifactFile(string path, byte[] bytes) =>
        new(path, bytes.LongLength, Sha256(bytes),
            _ => new ValueTask<Stream>(new MemoryStream(bytes, writable: false)));

    private static string Sha256(byte[] bytes) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));

    private static string NewTestDirectory() =>
        Path.Combine(Path.GetTempPath(), "citus-manager-tests", Guid.NewGuid().ToString("N"));

    private static void DeleteTestDirectory(string directory)
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        var parent = Path.GetDirectoryName(directory);
        if (parent is not null && Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
            Directory.Delete(parent);
    }
}
