using MapLarge.FileBrowser.Models;

namespace MapLarge.FileBrowser.Services;

/// <summary>
/// Sort order for listings: folders first, then the chosen column, then name (natural order),
/// then full path as a final tie-breaker so the order is always deterministic (important for paging:
/// an unstable order could show the same entry on two pages).
/// </summary>
public sealed class FileEntryComparer(SortField field, bool descending) : IComparer<FileEntry>
{
    public int Compare(FileEntry? a, FileEntry? b)
    {
        if (ReferenceEquals(a, b)) return 0;
        if (a is null) return -1;
        if (b is null) return 1;

        // Folders stay on top regardless of direction.
        if (a.IsDirectory != b.IsDirectory) return a.IsDirectory ? -1 : 1;

        int result = field switch
        {
            SortField.Size => a.Size.CompareTo(b.Size),
            SortField.Modified => a.Modified.CompareTo(b.Modified),
            // Span overloads: compare extensions without allocating substrings.
            SortField.Type => Path.GetExtension(a.Name.AsSpan()).CompareTo(Path.GetExtension(b.Name.AsSpan()), StringComparison.OrdinalIgnoreCase),
            _ => 0,
        };
        if (result == 0) result = NaturalStringComparer.Instance.Compare(a.Name, b.Name);
        if (result == 0) result = string.CompareOrdinal(a.Path, b.Path);

        return descending ? -result : result;
    }
}
