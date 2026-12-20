using MapLarge.FileBrowser.Infrastructure;
using MapLarge.FileBrowser.Services;

namespace MapLarge.FileBrowser.Tests;

public sealed class PathResolverTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly PathResolver _resolver;

    public PathResolverTests() => _resolver = new PathResolver(_temp.Root);

    public void Dispose() => _temp.Dispose();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("\\")]
    public void Empty_paths_mean_the_home_directory(string? input)
    {
        Assert.Equal(_resolver.Root, _resolver.ToFullPath(input));
    }

    [Theory]
    [InlineData("docs/report.pdf")]
    [InlineData("/docs/report.pdf")]
    [InlineData("docs\\report.pdf")]
    [InlineData("docs/./sub/../report.pdf")]
    public void Relative_paths_resolve_inside_the_home_directory(string input)
    {
        var expected = Path.Combine(_resolver.Root, "docs", "report.pdf");
        Assert.Equal(expected, _resolver.ToFullPath(input));
    }

    [Theory]
    [InlineData("..")]
    [InlineData("../secret.txt")]
    [InlineData("docs/../../secret.txt")]
    [InlineData("..\\..\\Windows")]
    public void Traversal_outside_the_home_directory_is_rejected(string input)
    {
        var ex = Assert.Throws<ApiException>(() => _resolver.ToFullPath(input));
        Assert.Equal(400, ex.StatusCode);
    }

    [Fact]
    public void A_sibling_folder_sharing_the_root_prefix_is_rejected()
    {
        // Root "...\abc" must not accept "...\abc-evil" just because the string starts the same.
        var sibling = "../" + Path.GetFileName(_resolver.Root) + "-evil/x.txt";
        Assert.Throws<ApiException>(() => _resolver.ToFullPath(sibling));
    }

    [Fact]
    public void Absolute_paths_are_rejected()
    {
        var absolute = OperatingSystem.IsWindows() ? "C:/Windows" : "/etc/passwd";
        // On Linux "/etc/passwd" is trimmed to "etc/passwd" (relative to home), which is safe; on Windows
        // a drive path must be refused outright.
        if (OperatingSystem.IsWindows())
            Assert.Throws<ApiException>(() => _resolver.ToFullPath(absolute));
        else
            Assert.StartsWith(_resolver.Root, _resolver.ToFullPath(absolute));
    }

    [Fact]
    public void ToRelativePath_round_trips_with_forward_slashes()
    {
        var full = _resolver.ToFullPath("a/b/c.txt");
        Assert.Equal("a/b/c.txt", _resolver.ToRelativePath(full));
        Assert.Equal("", _resolver.ToRelativePath(_resolver.Root));
    }

    [Fact]
    public void The_home_directory_cannot_be_modified()
    {
        Assert.Throws<ApiException>(() => _resolver.EnsureNotRoot(_resolver.Root));
        _resolver.EnsureNotRoot(_resolver.ToFullPath("child")); // does not throw
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("bad\0name")]
    public void Invalid_names_are_rejected(string name)
    {
        Assert.Throws<ApiException>(() => PathResolver.ValidateName(name));
    }

    [Fact]
    public void Valid_names_are_trimmed()
    {
        Assert.Equal("report 2024.pdf", PathResolver.ValidateName("  report 2024.pdf "));
    }

    [Fact]
    public void Configured_home_directory_resolves_relative_to_content_root()
    {
        var contentRoot = _temp.Root;
        Assert.Equal(Path.Combine(contentRoot, "data"), PathResolver.ResolveHomeDirectory("", contentRoot));
        Assert.Equal(Path.Combine(contentRoot, "files"), PathResolver.ResolveHomeDirectory("files", contentRoot));
    }
}
