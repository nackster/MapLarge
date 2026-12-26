using System.Diagnostics;
using System.IO.Enumeration;
using TestProject.Configuration;
using TestProject.Infrastructure;
using TestProject.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace TestProject.Services;

/// <summary>
/// All file system work: browse, search, folder sizes, upload, create, rename, move, copy, delete.
/// Knows nothing about HTTP; paths in and out are home-relative strings checked by <see cref="PathResolver"/>.
///
/// Performance notes:
///  * Directory reads use <see cref="FileSystemEnumerable{TResult}"/>: the OS returns name, size, dates and
///    attributes in the same call that lists the folder, and we turn each raw entry straight into our DTO.
///    The usual DirectoryInfo.GetFileSystemInfos() allocates a FileInfo object per entry instead.
///  * Search filters on the raw name (a span) BEFORE any string is created, so the millions of
///    non-matching files cost no allocations; it stops early at the result limit or the time limit and
///    stops immediately if the browser cancels the request.
///  * Recursive folder sizes are cached briefly; every change made through this service clears the cache.
/// </summary>
public sealed class FileSystemService {
    private const int CopyBufferSize = 81_920; // below the 85 KB large-object-heap threshold
    private const string UploadSuffix = ".fb-uploading"; // unfinished uploads, never listed

    // Hidden and system items are skipped by default; IsVisible skips links and unfinished uploads.
    // Opening one unreadable folder is an error (403); a whole-tree scan just skips the ones it meets.
    private static readonly EnumerationOptions OneFolder = new() { IgnoreInaccessible = false };
    private static readonly EnumerationOptions WholeTree = new() { RecurseSubdirectories = true };
    private static readonly EnumerationOptions WholeTreeWithHidden = new() { RecurseSubdirectories = true, AttributesToSkip = 0 };

    private readonly PathResolver _paths;
    private readonly FileBrowserOptions _options;
    private readonly IMemoryCache _cache;

    /// <summary>Cancelling this token expires every cached folder size at once (see InvalidateCaches).</summary>
    private CancellationTokenSource _cacheGeneration = new();

    public FileSystemService(PathResolver paths, IOptions<FileBrowserOptions> options, IMemoryCache cache) {
        _paths = paths;
        _options = options.Value;
        _cache = cache;
    }

    // =========================================================================================
    // Reading
    // =========================================================================================

    /// <summary>
    /// Lists one folder, sorted, and returns the requested page. The folder is read from disk once;
    /// counts and total size cover all of it, not just the page.
    /// </summary>
    public DirectoryListing Browse(string? path, SortField sort, bool descending, int skip, int take) {
        var (fullPath, relativePath) = ResolveDirectory(path);
        var prefix = relativePath.Length == 0 ? "" : relativePath + "/";

        var entries = new FileSystemEnumerable<FileEntry>(fullPath, (ref FileSystemEntry e) => {
            var name = e.FileName.ToString();
            return CreateEntry(ref e, name, prefix + name);
        }, OneFolder) {
            ShouldIncludePredicate = (ref FileSystemEntry e) => IsVisible(ref e),
        };

        var all = entries.ToList();
        var (fileCount, folderCount, totalSize) = CountTotals(all);

        // O(n log n). Sorting has to see every entry anyway, because any entry could belong on page 1.
        all.Sort(new FileEntryComparer(sort, descending));

        take = Math.Clamp(take, 1, _options.MaxPageSize);
        skip = Math.Clamp(skip, 0, all.Count);
        var page = all.GetRange(skip, Math.Min(take, all.Count - skip));

        return new DirectoryListing(relativePath, page, all.Count, skip, take, fileCount, folderCount, totalSize);
    }

    /// <summary>
    /// Finds files and folders under <paramref name="path"/> (recursively) whose name contains
    /// <paramref name="query"/> (case-insensitive), or matches it as a wildcard pattern if it has * or ?.
    /// </summary>
    public SearchResult Search(string? path, string? query, SortField sort, bool descending, CancellationToken cancellationToken) {
        var term = query?.Trim() ?? "";
        if (term.Length == 0) throw ApiException.BadRequest("Search text is required.");

        var (fullPath, relativePath) = ResolveDirectory(path);
        var useWildcards = term.AsSpan().IndexOfAny('*', '?') >= 0;
        var limit = Math.Max(1, _options.MaxSearchResults);
        var stopwatch = Stopwatch.StartNew();

        // The token firing is normal, so the scan just stops, without an exception: the predicate lets the next
        // entry through and the loop below ends.
        using var budget = StartScanBudget(cancellationToken);
        var token = budget.Token;

        var matches = new FileSystemEnumerable<FileEntry>(fullPath, (ref FileSystemEntry e) => {
            // Only runs for entries that passed the predicate below, so only matches allocate strings.
            var name = e.FileName.ToString();
            return CreateEntry(ref e, name, _paths.ToRelativePath(e.ToFullPath()));
        }, WholeTree) {
            ShouldRecursePredicate = (ref FileSystemEntry e) => !IsLink(ref e),
            ShouldIncludePredicate = (ref FileSystemEntry e) => {
                if (token.IsCancellationRequested) return true; // checked per entry, so even a huge scan stops promptly
                var isMatch = useWildcards
                    ? FileSystemName.MatchesSimpleExpression(term, e.FileName, ignoreCase: true)
                    : e.FileName.Contains(term.AsSpan(), StringComparison.OrdinalIgnoreCase);
                return isMatch && IsVisible(ref e);
            },
        };

        var results = new List<FileEntry>();
        bool truncated = false, timedOut = false;
        foreach (var entry in matches) {
            if (token.IsCancellationRequested) { truncated = timedOut = true; break; } // return what we found so far
            if (results.Count == limit) { truncated = true; break; } // early exit: stop touching the disk
            results.Add(entry);
        }

        results.Sort(new FileEntryComparer(sort, descending));
        var (fileCount, folderCount, totalSize) = CountTotals(results);
        return new SearchResult(relativePath, term, results, fileCount, folderCount, totalSize, truncated, timedOut, stopwatch.ElapsedMilliseconds);
    }

    /// <summary>
    /// Counts every file and folder below <paramref name="path"/> and adds up the file sizes.
    /// Results are cached for <see cref="FileBrowserOptions.StatsCacheSeconds"/>, so asking again soon after
    /// does not scan the disk again.
    /// </summary>
    public FolderStats GetFolderStats(string? path, CancellationToken cancellationToken) {
        var (fullPath, relativePath) = ResolveDirectory(path);
        var cacheKey = "stats:" + fullPath;
        if (_cache.TryGetValue(cacheKey, out FolderStats? cached) && cached is not null)
            return cached with { Cached = true };

        using var budget = StartScanBudget(cancellationToken);
        var generation = _cacheGeneration.Token; // captured BEFORE scanning: a change during the scan expires this result

        // Each entry is reduced to a single number: -1 for a folder, otherwise the file size.
        var sizes = new FileSystemEnumerable<long>(fullPath,
            (ref FileSystemEntry e) => e.IsDirectory ? -1L : e.Length, WholeTree) {
            ShouldRecursePredicate = (ref FileSystemEntry e) => !IsLink(ref e),
            ShouldIncludePredicate = (ref FileSystemEntry e) => IsVisible(ref e),
        };

        long files = 0, folders = 0, bytes = 0;
        foreach (var size in sizes) {
            if (budget.IsCancellationRequested) break;
            if (size < 0) folders++;
            else { files++; bytes += size; }
        }

        var stats = new FolderStats(relativePath, files, folders, bytes, TimedOut: budget.IsCancellationRequested, Cached: false);
        if (cancellationToken.IsCancellationRequested) return stats; // the client left: nobody reads this, never cache it

        _cache.Set(cacheKey, stats, new MemoryCacheEntryOptions {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(Math.Max(1, _options.StatsCacheSeconds)),
        }.AddExpirationToken(new CancellationChangeToken(generation)));
        return stats;
    }

    /// <summary>Limits one scan of a folder tree: fires if the client disconnects OR the time is up.</summary>
    private CancellationTokenSource StartScanBudget(CancellationToken clientLeft) {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(clientLeft);
        budget.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _options.ScanTimeoutSeconds)));
        return budget;
    }

    /// <summary>Opens an existing file for streaming to the client. The caller closes it.</summary>
    public FileStream OpenFile(string? path) {
        var fullPath = _paths.ToFullPath(path);
        if (!File.Exists(fullPath))
            throw Directory.Exists(fullPath)
                ? ApiException.BadRequest($"'{path}' is a folder; only files can be downloaded.")
                : ApiException.NotFound($"File '{path}' was not found.");

        // Sharing Delete lets others rename or replace the file while a slow download is running.
        return new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    // =========================================================================================
    // Writing
    // =========================================================================================

    /// <summary>
    /// Streams an uploaded file to disk. It is written to a temporary file first and renamed into place
    /// at the end, so a failed or cancelled upload never leaves a half-written file under the real name.
    /// </summary>
    public async Task<FileEntry> SaveFileAsync(string? folder, string? fileName, Stream content, bool overwrite, CancellationToken cancellationToken) {
        var (directory, _) = ResolveDirectory(folder);
        var target = Path.Combine(directory, PathResolver.ValidateName(fileName));

        if (Directory.Exists(target))
            throw ApiException.Conflict($"A folder named '{Path.GetFileName(target)}' already exists.");
        if (!overwrite && File.Exists(target))
            throw ApiException.Conflict($"'{Path.GetFileName(target)}' already exists.");

        var tempFile = Path.Combine(directory, $".{Guid.NewGuid():N}{UploadSuffix}");
        try {
            await using (var output = new FileStream(tempFile, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan)) {
                await content.CopyToAsync(output, CopyBufferSize, cancellationToken);
            }
            File.Move(tempFile, target, overwrite); // atomic rename on the same volume
        } catch {
            TryDelete(() => File.Delete(tempFile));
            throw;
        }

        InvalidateCaches();
        return CreateEntry(new FileInfo(target));
    }

    public FileEntry CreateFolder(string? parent, string? name) {
        var (directory, _) = ResolveDirectory(parent);
        var target = Path.Combine(directory, PathResolver.ValidateName(name));
        if (Path.Exists(target)) throw ApiException.Conflict($"'{Path.GetFileName(target)}' already exists.");

        var created = Directory.CreateDirectory(target);
        InvalidateCaches();
        return CreateEntry(created);
    }

    public FileEntry Rename(string? path, string? newName) {
        var source = ResolveExisting(path, out var isDirectory);
        var target = Path.Combine(Path.GetDirectoryName(source)!, PathResolver.ValidateName(newName));

        // Allow a case-only rename ("a.txt" -> "A.txt") even though Windows reports the target as existing.
        var caseOnlyChange = string.Equals(source, target, StringComparison.OrdinalIgnoreCase);
        if (!caseOnlyChange && Path.Exists(target))
            throw ApiException.Conflict($"'{Path.GetFileName(target)}' already exists.");

        if (isDirectory) Directory.Move(source, target);
        else File.Move(source, target);

        InvalidateCaches();
        return CreateEntry(isDirectory ? new DirectoryInfo(target) : new FileInfo(target));
    }

    /// <summary>
    /// Moves or copies each source into the destination folder. Items succeed or fail independently. Nothing is
    /// overwritten: if the name is taken, a copy gets a new name ("a - Copy.txt") and a move fails.
    /// </summary>
    public OperationResult Transfer(IReadOnlyList<string> sources, string? destination, bool copy, CancellationToken cancellationToken) {
        var (destinationPath, _) = ResolveDirectory(destination);
        return RunBatch(sources, source => TransferOne(source, destinationPath, copy, cancellationToken), cancellationToken);
    }

    /// <summary>Deletes files and folders (folders recursively). Items succeed or fail independently.</summary>
    public OperationResult Delete(IReadOnlyList<string> paths, CancellationToken cancellationToken) {
        return RunBatch(paths, path => {
            var fullPath = ResolveExisting(path, out var isDirectory);
            if (isDirectory) DeleteDirectory(fullPath);
            else File.Delete(fullPath);
            return _paths.ToRelativePath(fullPath);
        }, cancellationToken);
    }

    // =========================================================================================
    // Helpers
    // =========================================================================================

    private string TransferOne(string source, string destinationDirectory, bool copy, CancellationToken cancellationToken) {
        var sourcePath = ResolveExisting(source, out var isDirectory);
        var target = Path.Combine(destinationDirectory, Path.GetFileName(sourcePath));

        // Moving/copying "a" into "a/b" would recurse forever (copy) or orphan the tree (move).
        if (isDirectory && PathResolver.IsSameOrDescendant(destinationDirectory, sourcePath))
            throw ApiException.BadRequest("A folder cannot be moved or copied into itself.");
        if (copy) target = FindFreeName(target, isDirectory);
        else if (Path.Exists(target))
            throw ApiException.Conflict($"'{Path.GetFileName(target)}' already exists in the destination.");

        if (isDirectory) {
            if (!copy) Directory.Move(sourcePath, target);
            else {
                try { CopyDirectory(sourcePath, target, cancellationToken); } catch {
                    TryDelete(() => DeleteDirectory(target)); // no half copies: target did not exist before
                    throw;
                }
            }
        } else {
            if (copy) File.Copy(sourcePath, target);
            else File.Move(sourcePath, target);
        }
        return _paths.ToRelativePath(target);
    }

    /// <summary>The path itself if it is free, else "a - Copy.txt", "a - Copy (2).txt" and so on, like Windows.</summary>
    private static string FindFreeName(string path, bool isDirectory) {
        var extension = isDirectory ? "" : Path.GetExtension(path); // a folder called "v1.2" has no extension
        var withoutExtension = path[..^extension.Length];

        var candidate = path;
        for (var number = 1; Path.Exists(candidate); number++) {
            candidate = $"{withoutExtension} - Copy{(number == 1 ? "" : $" ({number})")}{extension}";
        }
        return candidate;
    }

    /// <summary>
    /// Copies a folder tree, leaving out links. Uses an explicit stack instead of recursion, so a very deep
    /// tree cannot overflow the call stack.
    /// </summary>
    private static void CopyDirectory(string source, string target, CancellationToken cancellationToken) {
        var pending = new Stack<(string From, string To)>();
        pending.Push((source, target));

        while (pending.Count > 0) {
            cancellationToken.ThrowIfCancellationRequested();
            var (from, to) = pending.Pop();
            Directory.CreateDirectory(to);

            foreach (var item in new DirectoryInfo(from).EnumerateFileSystemInfos()) {
                if (item.LinkTarget is not null) continue;

                var itemTarget = Path.Combine(to, item.Name);
                if (item is FileInfo file) file.CopyTo(itemTarget);
                else pending.Push((item.FullName, itemTarget));
            }
        }
    }

    /// <summary>
    /// Deletes a folder and everything in it. Windows refuses to delete a junction as part of a recursive
    /// delete, so those go first. Only the link is removed, never what it points to.
    /// </summary>
    private static void DeleteDirectory(string path) {
        if (OperatingSystem.IsWindows()) {
            var junctions = new FileSystemEnumerable<string>(path, (ref FileSystemEntry e) => e.ToFullPath(), WholeTreeWithHidden) {
                ShouldRecursePredicate = (ref FileSystemEntry e) => !IsLink(ref e),
                ShouldIncludePredicate = (ref FileSystemEntry e) => e.IsDirectory && IsLink(ref e),
            };
            foreach (var junction in junctions.ToList()) Directory.Delete(junction);
        }
        Directory.Delete(path, recursive: true);
    }

    /// <summary>
    /// Runs <paramref name="operation"/> for each path, collecting per-item successes and failures so one
    /// locked file does not abort the rest of a 500-item delete. Items inside a folder that is also in the
    /// list are left out: they go with their folder (easy to select both in search results).
    /// </summary>
    private OperationResult RunBatch(IReadOnlyList<string> paths, Func<string, string> operation, CancellationToken cancellationToken) {
        var succeeded = new List<string>();
        var failed = new List<OperationError>();
        try {
            var selected = paths.OfType<string>().ToHashSet(StringComparer.Ordinal); // also drops duplicates and nulls
            foreach (var path in selected) {
                if (IsInsideAny(path, selected)) continue;
                cancellationToken.ThrowIfCancellationRequested();
                try {
                    succeeded.Add(operation(path));
                } catch (Exception ex) when (ApiException.From(ex) is { } error) {
                    failed.Add(new OperationError(path, error.Message));
                }
            }
        } finally {
            InvalidateCaches(); // even if everything "failed": half of a folder may be gone already
        }
        return new OperationResult(succeeded, failed);
    }

    /// <summary>True if a parent folder of the client path ("a/b/c.txt" has "a/b" and "a") is in the set.</summary>
    private static bool IsInsideAny(string path, HashSet<string> folders) {
        for (var slash = path.LastIndexOf('/'); slash > 0; slash = path.LastIndexOf('/', slash - 1)) {
            if (folders.Contains(path[..slash])) return true;
        }
        return false;
    }

    /// <summary>Resolves a path that must be an existing folder; returns its absolute and relative forms.</summary>
    private (string FullPath, string RelativePath) ResolveDirectory(string? path) {
        var fullPath = _paths.ToFullPath(path);
        if (!Directory.Exists(fullPath))
            throw File.Exists(fullPath)
                ? ApiException.BadRequest($"'{path}' is a file, not a folder.")
                : ApiException.NotFound($"Folder '{path}' was not found.");
        return (fullPath, _paths.ToRelativePath(fullPath));
    }

    /// <summary>Resolves an existing file or folder that may be modified (so never the home directory).</summary>
    private string ResolveExisting(string? path, out bool isDirectory) {
        var fullPath = _paths.ToFullPath(path);
        _paths.EnsureNotRoot(fullPath);
        isDirectory = Directory.Exists(fullPath);
        if (!isDirectory && !File.Exists(fullPath)) throw ApiException.NotFound($"'{path}' was not found.");
        return fullPath;
    }

    /// <summary>
    /// Links are never listed or followed: they could loop forever or lead outside the home directory.
    /// The attribute check is free and rules out nearly everything. The second check is needed because
    /// other files, such as OneDrive placeholders, carry the same attribute.
    /// </summary>
    private static bool IsLink(ref FileSystemEntry entry) =>
        (entry.Attributes & FileAttributes.ReparsePoint) != 0 && PathResolver.IsLink(entry.ToFullPath());

    private static bool IsVisible(ref FileSystemEntry entry) =>
        !IsLink(ref entry) && !entry.FileName.EndsWith(UploadSuffix, StringComparison.Ordinal);

    private static (int Files, int Folders, long Bytes) CountTotals(List<FileEntry> entries) {
        int files = 0, folders = 0;
        long bytes = 0;
        foreach (var entry in entries) {
            if (entry.IsDirectory) folders++;
            else { files++; bytes += entry.Size; }
        }
        return (files, folders, bytes);
    }

    private static FileEntry CreateEntry(ref FileSystemEntry entry, string name, string relativePath) =>
        new(name, relativePath, entry.IsDirectory, entry.IsDirectory ? 0 : entry.Length, entry.LastWriteTimeUtc.UtcDateTime);

    private FileEntry CreateEntry(FileSystemInfo info) =>
        new(info.Name, _paths.ToRelativePath(info.FullName), info is DirectoryInfo, info is FileInfo file ? file.Length : 0, info.LastWriteTimeUtc);

    /// <summary>
    /// Expires all cached folder sizes: every cache entry carries a change token from the current
    /// generation; cancelling it evicts them all in O(1) without having to know their keys.
    /// The old source is deliberately not disposed: a request may still be reading its Token.
    /// </summary>
    private void InvalidateCaches() => Interlocked.Exchange(ref _cacheGeneration, new CancellationTokenSource()).Cancel();

    /// <summary>Best-effort cleanup: the original error matters more than a failed cleanup.</summary>
    private static void TryDelete(Action delete) {
        try { delete(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
