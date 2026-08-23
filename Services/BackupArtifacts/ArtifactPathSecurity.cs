namespace CitusManager.Services.BackupArtifacts;

public static class ArtifactRelativePath
{
    public const int MaxLength = 1_000;

    public static string Validate(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxLength || value.IndexOf('\0') >= 0 ||
            value.Contains('\\') || Path.IsPathRooted(value) || value.Contains(':') ||
            value.Any(char.IsControl))
            throw new ArgumentException("Artifact path must be a portable relative path.", nameof(value));

        if (value[0] == '/' || value[^1] == '/' ||
            value.Split('/').Any(x => x is "" or "." or ".."))
            throw new ArgumentException("Artifact path must be a portable relative path.", nameof(value));
        return value;
    }
}

internal static class ArtifactFileSystemSafety
{
    public static string ResolveUnderRoot(string root, string relativePath, bool requireExistingFile)
    {
        var fullRoot = Path.GetFullPath(root);
        RejectLink(fullRoot);
        var relative = ArtifactRelativePath.Validate(relativePath).Replace('/', Path.DirectorySeparatorChar);
        var target = Path.GetFullPath(Path.Combine(fullRoot, relative));
        var prefix = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        if (!target.StartsWith(prefix, PathComparison))
            throw new IOException("Artifact path escapes run root.");

        var current = fullRoot;
        foreach (var segment in Path.GetRelativePath(fullRoot, target).Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, segment);
            RejectLink(current);
        }

        if (requireExistingFile && !File.Exists(target)) throw new FileNotFoundException("Artifact source file is missing.", target);
        return target;
    }

    public static void DeleteOwnedRunRoot(string configuredRoot, string runRoot)
    {
        var target = ValidateOwnedRunRoot(configuredRoot, runRoot);
        if (!Directory.Exists(target)) return;
        var pending = new Stack<string>();
        pending.Push(target);
        while (pending.Count > 0)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(pending.Pop()))
            {
                RejectLink(entry);
                if (Directory.Exists(entry)) pending.Push(entry);
            }
        }
        Directory.Delete(target, recursive: true);
    }

    public static string ValidateOwnedRunRoot(string configuredRoot, string runRoot)
    {
        var root = Path.GetFullPath(configuredRoot);
        var target = Path.GetFullPath(runRoot);
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        if (!target.StartsWith(prefix, PathComparison) || string.Equals(root, target, PathComparison))
            throw new IOException("Run root is not owned by configured spool root.");
        RejectLink(root);
        RejectLink(target);
        return target;
    }

    private static void RejectLink(string path)
    {
        if ((File.Exists(path) || Directory.Exists(path)) &&
            ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 || new FileInfo(path).LinkTarget is not null))
            throw new IOException("Artifact path contains a symbolic link or reparse point.");
    }

    private static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;
}
