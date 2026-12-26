namespace TestProject.Models;

// Data shapes exchanged with the browser as JSON (property names are camelCased on the wire).
// Records give immutability, value equality and a one-line declaration.

/// <summary>One file or folder. <see cref="Path"/> is relative to the home directory and uses '/'.</summary>
public sealed record FileEntry(string Name, string Path, bool IsDirectory, long Size, DateTime Modified);

/// <summary>Columns the listing can be sorted by. Folders are always listed before files.</summary>
public enum SortField { Name, Type, Size, Modified }

// ---- Responses ----------------------------------------------------------------------------

/// <summary>
/// One page of a folder. The counts and <see cref="TotalSize"/> describe the WHOLE folder, not just this page.
/// </summary>
public sealed record DirectoryListing(
    string Path,
    IReadOnlyList<FileEntry> Entries,
    int Total,
    int Skip,
    int Take,
    int FileCount,
    int FolderCount,
    long TotalSize);

/// <summary>Recursive name search results. Counts and size describe the matches.</summary>
public sealed record SearchResult(
    string Path,
    string Query,
    IReadOnlyList<FileEntry> Entries,
    int FileCount,
    int FolderCount,
    long TotalSize,
    bool Truncated,
    bool TimedOut,
    long ElapsedMs);

/// <summary>Everything below a folder, counted recursively. TimedOut = too big to count in time, so the real totals are higher.</summary>
public sealed record FolderStats(string Path, long FileCount, long FolderCount, long TotalSize, bool TimedOut, bool Cached);

/// <summary>Result of a batch operation: each item succeeds or fails on its own.</summary>
public sealed record OperationResult(IReadOnlyList<string> Succeeded, IReadOnlyList<OperationError> Failed);

public sealed record OperationError(string Path, string Error);

// ---- Requests -----------------------------------------------------------------------------

public sealed record CreateFolderRequest(string? Path, string Name);

public sealed record RenameRequest(string Path, string NewName);

/// <summary>Move or copy <see cref="Sources"/> into the <see cref="Destination"/> folder ("" = home).</summary>
public sealed record TransferRequest(IReadOnlyList<string> Sources, string? Destination);

public sealed record DeleteRequest(IReadOnlyList<string> Paths);
