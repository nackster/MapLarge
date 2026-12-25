using MapLarge.FileBrowser.Infrastructure;

namespace MapLarge.FileBrowser.Services;

/// <summary>
/// Translates between the paths the browser uses ("docs/report.pdf", relative to the home directory,
/// always '/') and absolute paths on disk.
///
/// This is the security boundary of the app: every path that comes from a client goes through
/// <see cref="ToFullPath"/>, which rejects anything that would land outside the home directory
/// ("../../Windows", "C:\Windows", "docs/../../secret", or a link that points somewhere else).
/// </summary>
public sealed class PathResolver
{
    /// <summary>Windows file names are case-insensitive, Linux ones are not.</summary>
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly char[] InvalidNameChars = Path.GetInvalidFileNameChars();

    /// <summary>Root plus a trailing separator, e.g. "C:\data\". Used to cut the root off full paths.</summary>
    private readonly string _rootWithSeparator;

    public PathResolver(string homeDirectory)
    {
        var full = Path.GetFullPath(homeDirectory);
        Directory.CreateDirectory(full); // no-op if it already exists

        // A drive root ("C:\") keeps its separator; every other folder loses it ("C:\data").
        Root = Path.TrimEndingDirectorySeparator(full);
        _rootWithSeparator = Path.EndsInDirectorySeparator(Root) ? Root : Root + Path.DirectorySeparatorChar;
    }

    /// <summary>Absolute path of the home directory.</summary>
    public string Root { get; }

    /// <summary>
    /// Picks the home directory from configuration: empty means "./data" under the content root;
    /// relative paths are resolved against the content root; %VARIABLES% are expanded.
    /// </summary>
    public static string ResolveHomeDirectory(string? configured, string contentRoot) =>
        string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(contentRoot, "data")
            : Path.GetFullPath(Environment.ExpandEnvironmentVariables(configured), contentRoot);

    /// <summary>
    /// Client path -> absolute path. Null/empty means the home directory itself.
    /// Throws 400 if the result would be outside the home directory.
    /// </summary>
    public string ToFullPath(string? relativePath)
    {
        var normalized = (relativePath ?? "").Replace('\\', '/').Trim('/');
        if (normalized.Length == 0) return Root;

        // "C:/x", "C:x" (drive-relative) and similar must never be combined with the root.
        if (Path.IsPathRooted(normalized))
            throw ApiException.BadRequest("Paths must be relative to the home directory.");

        // GetFullPath collapses "." and ".." segments, so the containment check below sees the real target.
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(Root, normalized)));
        if (!IsSameOrDescendant(full, Root))
            throw ApiException.BadRequest("Path is outside the home directory.");

        // GetFullPath only looks at the text. A link inside the home directory could still lead out of it,
        // so no folder on the way down may be one. (The home directory itself may be a link.)
        for (var current = full; current.Length > Root.Length; current = Path.GetDirectoryName(current)!)
        {
            if (IsLink(current)) throw ApiException.BadRequest("Links cannot be opened.");
        }

        return full;
    }

    /// <summary>True for symbolic links and Windows junctions; false for anything else, or if nothing is there.</summary>
    public static bool IsLink(string path) => new FileInfo(path).LinkTarget is not null;

    /// <summary>Absolute path -> client path ("" for the home directory, '/' separators).</summary>
    public string ToRelativePath(string fullPath)
    {
        var path = Path.TrimEndingDirectorySeparator(fullPath);
        if (path.Equals(Root, PathComparison)) return "";

        var relative = path[_rootWithSeparator.Length..];
        return Path.DirectorySeparatorChar == '/' ? relative : relative.Replace(Path.DirectorySeparatorChar, '/');
    }

    /// <summary>Deleting, renaming or moving the home directory itself is never allowed.</summary>
    public void EnsureNotRoot(string fullPath)
    {
        if (Path.TrimEndingDirectorySeparator(fullPath).Equals(Root, PathComparison))
            throw ApiException.BadRequest("The home directory itself cannot be changed.");
    }

    /// <summary>
    /// True if <paramref name="path"/> is <paramref name="ancestor"/> or somewhere inside it.
    /// Compares whole path segments, so "C:\data2" is NOT inside "C:\data".
    /// </summary>
    public static bool IsSameOrDescendant(string path, string ancestor)
    {
        var p = Path.TrimEndingDirectorySeparator(path);
        var a = Path.TrimEndingDirectorySeparator(ancestor);

        if (p.Equals(a, PathComparison)) return true;
        if (!p.StartsWith(a, PathComparison)) return false;

        // Drive roots ("C:\", "/") already end in a separator; otherwise the next char must be one.
        return Path.EndsInDirectorySeparator(a)
            || p[a.Length] == Path.DirectorySeparatorChar
            || p[a.Length] == Path.AltDirectorySeparatorChar;
    }

    /// <summary>Validates a single file/folder name typed by a user (no separators, no "..").</summary>
    public static string ValidateName(string? name)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed)
            || trimmed is "." or ".."
            || trimmed.IndexOfAny(InvalidNameChars) >= 0
            || trimmed.Contains('/')
            || trimmed.Contains('\\'))
        {
            throw ApiException.BadRequest($"'{name}' is not a valid file or folder name.");
        }
        return trimmed;
    }
}
