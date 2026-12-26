using System.Text;
using TestProject.Configuration;
using TestProject.Infrastructure;
using TestProject.Models;
using TestProject.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace TestProject.Tests;

/// <summary>
/// Runs the service against a real temporary folder:
///   readme.txt (5 bytes)
///   docs/report1.pdf (10)  docs/report2.pdf (2)  docs/report10.pdf (1)
///   docs/nested/deep-report.txt (3)
/// </summary>
public sealed class FileSystemServiceTests : IDisposable {
    private readonly TempDirectory _temp = new();

    public FileSystemServiceTests() {
        _temp.File("readme.txt", "hello");
        _temp.File("docs/report1.pdf", "1234567890");
        _temp.File("docs/report2.pdf", "xy");
        _temp.File("docs/report10.pdf", "x");
        _temp.File("docs/nested/deep-report.txt", "abc");
    }

    public void Dispose() => _temp.Dispose();

    private FileSystemService CreateService(Action<FileBrowserOptions>? configure = null) {
        var options = new FileBrowserOptions();
        configure?.Invoke(options);
        return new FileSystemService(new PathResolver(_temp.Root), Options.Create(options), new MemoryCache(new MemoryCacheOptions()));
    }

    private static string[] Names(IEnumerable<FileEntry> entries) => entries.Select(e => e.Name).ToArray();

    // ---- Browse ---------------------------------------------------------------------------------

    [Fact]
    public void Browse_lists_folders_first_with_counts_and_sizes() {
        var listing = CreateService().Browse(null, SortField.Name, false, 0, 100);

        Assert.Equal(new[] { "docs", "readme.txt" }, Names(listing.Entries));
        Assert.Equal(1, listing.FolderCount);
        Assert.Equal(1, listing.FileCount);
        Assert.Equal(5, listing.TotalSize);
        Assert.Equal("docs", listing.Entries[0].Path);
    }

    [Fact]
    public void Browse_sorts_names_naturally() {
        var listing = CreateService().Browse("docs", SortField.Name, false, 0, 100);

        Assert.Equal(new[] { "nested", "report1.pdf", "report2.pdf", "report10.pdf" }, Names(listing.Entries));
        Assert.Equal("docs/report1.pdf", listing.Entries[1].Path);
    }

    [Fact]
    public void Browse_sorts_by_size_descending_but_keeps_folders_first() {
        var listing = CreateService().Browse("docs", SortField.Size, true, 0, 100);

        Assert.Equal(new[] { "nested", "report1.pdf", "report2.pdf", "report10.pdf" }, Names(listing.Entries));
    }

    [Fact]
    public void Browse_pages_but_totals_cover_the_whole_folder() {
        var listing = CreateService().Browse("docs", SortField.Name, false, skip: 1, take: 2);

        Assert.Equal(new[] { "report1.pdf", "report2.pdf" }, Names(listing.Entries));
        Assert.Equal(4, listing.Total);
        Assert.Equal(3, listing.FileCount);
        Assert.Equal(13, listing.TotalSize);
    }

    [Fact]
    public void Browse_reports_missing_folders_and_files_clearly() {
        var service = CreateService();

        Assert.Equal(404, Assert.Throws<ApiException>(() => service.Browse("nope", SortField.Name, false, 0, 10)).StatusCode);
        Assert.Equal(400, Assert.Throws<ApiException>(() => service.Browse("readme.txt", SortField.Name, false, 0, 10)).StatusCode);
    }

    // ---- Search ---------------------------------------------------------------------------------

    [Fact]
    public void Search_is_recursive_and_case_insensitive() {
        var result = CreateService().Search(null, "REPORT", SortField.Name, false, CancellationToken.None);

        Assert.Equal(4, result.FileCount);
        Assert.Contains(result.Entries, e => e.Path == "docs/nested/deep-report.txt");
        Assert.False(result.Truncated);
    }

    [Fact]
    public void Search_supports_wildcards() {
        var result = CreateService().Search("docs", "*.pdf", SortField.Name, false, CancellationToken.None);

        Assert.Equal(new[] { "report1.pdf", "report2.pdf", "report10.pdf" }, Names(result.Entries));
        Assert.Equal(13, result.TotalSize);
    }

    [Fact]
    public void Search_also_finds_folders() {
        var result = CreateService().Search(null, "nest", SortField.Name, false, CancellationToken.None);

        var match = Assert.Single(result.Entries);
        Assert.True(match.IsDirectory);
        Assert.Equal("docs/nested", match.Path);
    }

    [Fact]
    public void Search_stops_at_the_result_limit() {
        var result = CreateService(o => o.MaxSearchResults = 2).Search(null, "report", SortField.Name, false, CancellationToken.None);

        Assert.Equal(2, result.Entries.Count);
        Assert.True(result.Truncated);
        Assert.False(result.TimedOut);
    }

    [Fact]
    public void Search_with_exactly_the_limit_is_not_truncated() {
        var result = CreateService(o => o.MaxSearchResults = 4).Search(null, "report", SortField.Name, false, CancellationToken.None);

        Assert.Equal(4, result.Entries.Count);
        Assert.False(result.Truncated);
    }

    [Fact]
    public void Search_stops_when_the_client_cancels() {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var result = CreateService().Search(null, "report", SortField.Name, false, cancelled.Token);

        Assert.Empty(result.Entries);
        Assert.True(result.Truncated);
    }

    // ---- Folder stats ---------------------------------------------------------------------------

    [Fact]
    public void Folder_stats_stop_when_the_client_cancels_and_are_not_cached() {
        var service = CreateService();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.Equal(0, service.GetFolderStats(null, cancelled.Token).FileCount);

        var complete = service.GetFolderStats(null, CancellationToken.None);
        Assert.False(complete.Cached);
        Assert.Equal(5, complete.FileCount);
    }

    [Fact]
    public void Folder_stats_count_everything_recursively_and_are_cached_until_a_change() {
        var service = CreateService();

        var first = service.GetFolderStats(null, CancellationToken.None);
        Assert.Equal(5, first.FileCount);
        Assert.Equal(2, first.FolderCount);
        Assert.Equal(21, first.TotalSize);
        Assert.False(first.Cached);

        Assert.True(service.GetFolderStats(null, CancellationToken.None).Cached);

        service.CreateFolder(null, "new-folder"); // any change clears the cache
        var after = service.GetFolderStats(null, CancellationToken.None);
        Assert.False(after.Cached);
        Assert.Equal(3, after.FolderCount);
    }

    // ---- Upload ---------------------------------------------------------------------------------

    [Fact]
    public async Task Upload_writes_the_file_and_refuses_to_overwrite_unless_asked() {
        var service = CreateService();

        var saved = await service.SaveFileAsync("docs", "new.txt", Content("first"), overwrite: false, CancellationToken.None);
        Assert.Equal("docs/new.txt", saved.Path);
        Assert.Equal("first", File.ReadAllText(_temp.PathOf("docs/new.txt")));

        var conflict = await Assert.ThrowsAsync<ApiException>(
            () => service.SaveFileAsync("docs", "new.txt", Content("second"), overwrite: false, CancellationToken.None));
        Assert.Equal(409, conflict.StatusCode);

        await service.SaveFileAsync("docs", "new.txt", Content("second"), overwrite: true, CancellationToken.None);
        Assert.Equal("second", File.ReadAllText(_temp.PathOf("docs/new.txt")));

        // No temporary ".uploading" files are left behind.
        Assert.DoesNotContain(Directory.EnumerateFiles(_temp.PathOf("docs")), f => f.EndsWith("uploading"));
    }

    [Fact]
    public async Task Upload_rejects_names_that_try_to_escape_the_folder() {
        await Assert.ThrowsAsync<ApiException>(
            () => CreateService().SaveFileAsync(null, "..", Content("x"), false, CancellationToken.None));
    }

    // ---- Create / rename / move / copy / delete ---------------------------------------------------

    [Fact]
    public void Create_folder_and_rename() {
        var service = CreateService();

        var folder = service.CreateFolder("docs", "archive");
        Assert.True(folder.IsDirectory);
        Assert.Equal(409, Assert.Throws<ApiException>(() => service.CreateFolder("docs", "archive")).StatusCode);

        var renamed = service.Rename("docs/archive", "old");
        Assert.Equal("docs/old", renamed.Path);
        Assert.True(Directory.Exists(_temp.PathOf("docs/old")));
    }

    [Fact]
    public void Copy_duplicates_a_folder_tree_and_move_relocates_a_file() {
        var service = CreateService();
        _temp.Folder("backup");

        var copy = service.Transfer(new[] { "docs" }, "backup", copy: true, CancellationToken.None);
        Assert.Empty(copy.Failed);
        Assert.True(File.Exists(_temp.PathOf("backup/docs/nested/deep-report.txt")));
        Assert.True(File.Exists(_temp.PathOf("docs/nested/deep-report.txt"))); // original untouched

        var move = service.Transfer(new[] { "readme.txt" }, "backup", copy: false, CancellationToken.None);
        Assert.Equal(new[] { "backup/readme.txt" }, move.Succeeded);
        Assert.False(File.Exists(_temp.PathOf("readme.txt")));
    }

    [Fact]
    public void Transfer_reports_per_item_failures_without_stopping() {
        var service = CreateService();

        var result = service.Transfer(new[] { "docs", "missing.txt", "readme.txt" }, "docs/nested", copy: true, CancellationToken.None);

        Assert.Equal(new[] { "docs/nested/readme.txt" }, result.Succeeded);
        Assert.Equal(2, result.Failed.Count); // "docs" into its own child, and the missing file
        Assert.Contains(result.Failed, f => f.Path == "docs" && f.Error.Contains("into itself"));
    }

    [Fact]
    public void Delete_removes_files_and_folders_but_never_the_home_directory() {
        var service = CreateService();

        var result = service.Delete(new[] { "docs", "readme.txt", "" }, CancellationToken.None);

        Assert.Equal(new[] { "docs", "readme.txt" }, result.Succeeded);
        Assert.Single(result.Failed); // "" = the home directory
        Assert.Empty(Directory.EnumerateFileSystemEntries(_temp.Root));
        Assert.True(Directory.Exists(_temp.Root));
    }

    [Fact]
    public void Delete_that_fails_halfway_still_refreshes_folder_sizes_and_hides_server_paths() {
        if (!OperatingSystem.IsWindows()) return; // Linux allows deleting read-only files

        var service = CreateService();
        service.GetFolderStats(null, CancellationToken.None);
        File.SetAttributes(_temp.PathOf("docs/report2.pdf"), FileAttributes.ReadOnly);

        var failure = Assert.Single(service.Delete(new[] { "docs" }, CancellationToken.None).Failed);

        File.SetAttributes(_temp.PathOf("docs/report2.pdf"), FileAttributes.Normal);
        Assert.DoesNotContain(_temp.Root, failure.Error);
        Assert.False(service.GetFolderStats(null, CancellationToken.None).Cached);
    }

    [Fact]
    public void Selecting_a_folder_and_its_contents_handles_the_folder_once() {
        var service = CreateService();
        _temp.Folder("backup");
        var selection = new[] { "docs", "docs/nested", "docs/nested/deep-report.txt" };

        var copy = service.Transfer(selection, "backup", copy: true, CancellationToken.None);
        Assert.Equal(new[] { "backup/docs" }, copy.Succeeded);
        Assert.Empty(copy.Failed);

        var delete = service.Delete(selection, CancellationToken.None);
        Assert.Equal(new[] { "docs" }, delete.Succeeded);
        Assert.Empty(delete.Failed);
    }

    [Fact]
    public void Copying_onto_a_taken_name_adds_copy_to_the_name() {
        var service = CreateService();
        _temp.File("v1.2/a.txt", "x");
        string CopyHome(string path) =>
            Assert.Single(service.Transfer(new[] { path }, "", copy: true, CancellationToken.None).Succeeded);

        Assert.Equal("readme - Copy.txt", CopyHome("readme.txt"));
        Assert.Equal("readme - Copy (2).txt", CopyHome("readme.txt"));
        Assert.Equal("v1.2 - Copy", CopyHome("v1.2"));
        Assert.Equal("report1.pdf", CopyHome("docs/report1.pdf")); // the name is free here, so it stays the same

        Assert.Equal("hello", File.ReadAllText(_temp.PathOf("readme - Copy (2).txt")));
        Assert.True(File.Exists(_temp.PathOf("v1.2 - Copy/a.txt")));
    }

    [Fact]
    public void Moving_onto_a_taken_name_fails_and_changes_nothing() {
        _temp.File("docs/readme.txt", "other");

        Assert.Single(CreateService().Transfer(new[] { "readme.txt" }, "docs", copy: false, CancellationToken.None).Failed);
        Assert.Equal("hello", File.ReadAllText(_temp.PathOf("readme.txt")));
        Assert.Equal("other", File.ReadAllText(_temp.PathOf("docs/readme.txt")));
    }

    [Fact]
    public void A_copy_that_fails_leaves_nothing_behind() {
        if (!OperatingSystem.IsWindows()) return; // other systems do not lock open files

        _temp.Folder("backup");
        using var locked = new FileStream(_temp.PathOf("docs/report2.pdf"), FileMode.Open, FileAccess.Read, FileShare.None);

        Assert.Single(CreateService().Transfer(new[] { "docs" }, "backup", copy: true, CancellationToken.None).Failed);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_temp.PathOf("backup")));
    }

    // ---- Links ------------------------------------------------------------------------------------

    [Fact]
    public void Links_out_of_the_home_directory_are_not_listed_followed_or_copied() {
        using var outside = new TempDirectory();
        outside.File("secret.txt", "secret");
        _temp.Link("docs/link", outside.Root);
        _temp.Folder("backup");
        Assert.True(File.Exists(_temp.PathOf("docs/link/secret.txt"))); // the link itself works

        var service = CreateService();

        Assert.DoesNotContain("link", Names(service.Browse("docs", SortField.Name, false, 0, 100).Entries));
        Assert.Empty(service.Search(null, "secret", SortField.Name, false, CancellationToken.None).Entries);
        Assert.Equal(21, service.GetFolderStats(null, CancellationToken.None).TotalSize);
        Assert.Throws<ApiException>(() => service.Browse("docs/link", SortField.Name, false, 0, 100));
        Assert.Throws<ApiException>(() => service.OpenFile("docs/link/secret.txt"));

        Assert.Empty(service.Transfer(new[] { "docs" }, "backup", copy: true, CancellationToken.None).Failed);
        Assert.False(Path.Exists(_temp.PathOf("backup/docs/link")));
        Assert.True(File.Exists(_temp.PathOf("backup/docs/nested/deep-report.txt")));

        // Deleting the folder removes the link, never what it points to.
        Assert.Empty(service.Delete(new[] { "docs" }, CancellationToken.None).Failed);
        Assert.False(Path.Exists(_temp.PathOf("docs")));
        Assert.True(File.Exists(outside.PathOf("secret.txt")));
    }

    private static MemoryStream Content(string text) => new(Encoding.UTF8.GetBytes(text));
}
