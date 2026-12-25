namespace MapLarge.FileBrowser.Tests;

/// <summary>A unique, throw-away folder for one test class; deleted on Dispose.</summary>
public sealed class TempDirectory : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "filebrowser-tests-" + Guid.NewGuid().ToString("N"));

    private readonly List<string> _links = [];

    public TempDirectory() => Directory.CreateDirectory(Root);

    /// <summary>Creates a file (and its folders) with the given text. Path uses '/'.</summary>
    public string File(string relativePath, string content = "")
    {
        var full = Path.Combine(Root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        System.IO.File.WriteAllText(full, content);
        return full;
    }

    public string Folder(string relativePath) =>
        Directory.CreateDirectory(Path.Combine(Root, relativePath.Replace('/', Path.DirectorySeparatorChar))).FullName;

    /// <summary>Creates a link to a folder. On Windows a junction, because symlinks need admin rights there.</summary>
    public void Link(string relativePath, string targetFolder)
    {
        _links.Add(PathOf(relativePath));
        if (OperatingSystem.IsWindows())
            System.Diagnostics.Process.Start("cmd", ["/c", "mklink", "/J", PathOf(relativePath), targetFolder]).WaitForExit();
        else
            Directory.CreateSymbolicLink(PathOf(relativePath), targetFolder);
    }

    public string PathOf(string relativePath) => Path.Combine(Root, relativePath.Replace('/', Path.DirectorySeparatorChar));

    public void Dispose()
    {
        foreach (var link in _links) Directory.Delete(link); // removes only the link, not what it points to
        try { Directory.Delete(Root, recursive: true); }
        catch (IOException) { /* a test may still hold a handle; temp folder is cleaned eventually */ }
    }
}
