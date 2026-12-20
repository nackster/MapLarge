namespace MapLarge.FileBrowser.Infrastructure;

/// <summary>Names of the rate-limiter policies registered in Program.cs.</summary>
public static class RateLimitPolicies
{
    /// <summary>Concurrency limit for endpoints that walk a whole folder tree (search, folder size).</summary>
    public const string DiskScan = "disk-scan";
}
