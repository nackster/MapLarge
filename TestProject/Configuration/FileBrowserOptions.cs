namespace TestProject.Configuration;

/// <summary>
/// Strongly typed settings bound from the "FileBrowser" configuration section.
/// </summary>
public sealed class FileBrowserOptions {
    public const string SectionName = "FileBrowser";

    /// <summary>
    /// Root folder users can browse. Empty = "./data" next to the app. Relative paths are resolved
    /// against the content root and %ENV_VARS% are expanded.
    /// </summary>
    public string HomeDirectory { get; set; } = "";

    /// <summary>Upper bound on entries returned by one browse page.</summary>
    public int MaxPageSize { get; set; } = 1000;

    /// <summary>A search stops scanning the disk once it has this many matches.</summary>
    public int MaxSearchResults { get; set; } = 1000;

    /// <summary>A search or folder size returns whatever it found so far after this long.</summary>
    public int ScanTimeoutSeconds { get; set; } = 15;

    /// <summary>How long a recursive folder-size result is reused before the disk is scanned again.</summary>
    public int StatsCacheSeconds { get; set; } = 30;

    /// <summary>Largest request body accepted by the upload endpoint (default 1 GB).</summary>
    public long MaxUploadBytes { get; set; } = 1L << 30;
}
