using TestProject.Configuration;
using TestProject.Infrastructure;
using TestProject.Models;
using TestProject.Services;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace TestProject.Controllers;

/// <summary>
/// The JSON Web API. Deliberately thin: it reads the HTTP request, calls <see cref="FileSystemService"/>
/// and returns the result. Validation and error mapping live elsewhere (service + ApiControllerBase).
///
///   GET  api/browse?path=&amp;sort=&amp;desc=&amp;skip=&amp;take=   one page of a folder
///   GET  api/search?path=&amp;q=&amp;sort=&amp;desc=              recursive name search
///   GET  api/stats?path=                               recursive folder size
///   GET  api/download?path=                            file bytes (supports HTTP Range)
///   POST api/upload?path=&amp;overwrite=                    multipart file upload (streamed)
///   POST api/folder | rename | move | copy | delete    changes, JSON body
/// </summary>
[ApiController]
[Route("api")]
public sealed class FilesController(FileSystemService files, IOptions<FileBrowserOptions> options, ILogger<FilesController> logger)
    : ApiControllerBase(logger) {
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    [HttpGet("browse")]
    public ActionResult<DirectoryListing> Browse(string? path, SortField sort = SortField.Name, bool desc = false, int skip = 0, int take = 200)
        => Run(() => files.Browse(path, sort, desc, skip, take));

    /// <remarks>
    /// The CancellationToken is HttpContext.RequestAborted: when the user types another letter the browser
    /// aborts the old fetch, and the server stops scanning the disk for it.
    /// </remarks>
    [HttpGet("search")]
    [EnableRateLimiting(RateLimitPolicies.DiskScan)]
    public ActionResult<SearchResult> Search(string? path, string q, SortField sort = SortField.Name, bool desc = false, CancellationToken ct = default)
        => Run(() => files.Search(path, q, sort, desc, ct));

    [HttpGet("stats")]
    [EnableRateLimiting(RateLimitPolicies.DiskScan)]
    public ActionResult<FolderStats> Stats(string? path, CancellationToken ct = default)
        => Run(() => files.GetFolderStats(path, ct));

    /// <summary>
    /// Streams the file straight from disk (never loaded into memory). Range support lets browsers resume
    /// downloads and seek in video/audio.
    /// </summary>
    [HttpGet("download")]
    public IActionResult Download(string path) {
        // Opened here rather than with PhysicalFile(), so a locked file is reported like any other error.
        var opened = Run(() => files.OpenFile(path));
        if (opened.Value is not { } file) return opened.Result!; // MVC closes the file after sending it
        if (!ContentTypes.TryGetContentType(file.Name, out var contentType))
            contentType = "application/octet-stream";

        return new FileStreamResult(file, contentType) {
            FileDownloadName = Path.GetFileName(file.Name),
            LastModified = System.IO.File.GetLastWriteTimeUtc(file.Name),
            EnableRangeProcessing = true,
        };
    }

    /// <summary>
    /// Reads the multipart body section by section and pipes each file straight to disk. Unlike binding
    /// IFormFile, nothing is buffered in memory or in a temp copy first, so a 1 GB upload uses ~80 KB of RAM.
    /// </summary>
    [HttpPost("upload")]
    [DisableFormValueModelBinding] // otherwise MVC reads the whole body before we can stream it
    public Task<ActionResult<IReadOnlyList<FileEntry>>> Upload(string? path, bool overwrite = false, CancellationToken ct = default)
        => RunAsync(() => SaveUploadedFiles(path, overwrite, ct));

    private async Task<IReadOnlyList<FileEntry>> SaveUploadedFiles(string? path, bool overwrite, CancellationToken ct) {
        if (!MediaTypeHeaderValue.TryParse(Request.ContentType, out var mediaType)
            || !mediaType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
            throw ApiException.BadRequest("Expected a multipart/form-data request.");

        var boundary = HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value;
        if (string.IsNullOrEmpty(boundary)) throw ApiException.BadRequest("Missing multipart boundary.");

        // Only uploads may be large. Every other request keeps the server's 30 MB default.
        if (HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = options.Value.MaxUploadBytes;

        var reader = new MultipartReader(boundary, Request.Body);
        var saved = new List<FileEntry>();

        for (var section = await reader.ReadNextSectionAsync(ct); section is not null; section = await reader.ReadNextSectionAsync(ct)) {
            if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)
                || !disposition.IsFileDisposition())
                continue; // ignore ordinary form fields

            // filename* (RFC 5987) carries non-ASCII names; fall back to the plain filename.
            var rawName = disposition.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName;
            var fileName = Path.GetFileName(HeaderUtilities.RemoveQuotes(rawName).Value);

            saved.Add(await files.SaveFileAsync(path, fileName, section.Body, overwrite, ct));
        }

        if (saved.Count == 0) throw ApiException.BadRequest("The request did not contain any files.");
        return saved;
    }

    [HttpPost("folder")]
    public ActionResult<FileEntry> CreateFolder(CreateFolderRequest request) => Run(() => files.CreateFolder(request.Path, request.Name));

    [HttpPost("rename")]
    public ActionResult<FileEntry> Rename(RenameRequest request) => Run(() => files.Rename(request.Path, request.NewName));

    [HttpPost("move")]
    public ActionResult<OperationResult> Move(TransferRequest request, CancellationToken ct = default)
        => Run(() => files.Transfer(request.Sources, request.Destination, copy: false, ct));

    [HttpPost("copy")]
    public ActionResult<OperationResult> Copy(TransferRequest request, CancellationToken ct = default)
        => Run(() => files.Transfer(request.Sources, request.Destination, copy: true, ct));

    /// <remarks>POST rather than DELETE because it takes a list in the body (some proxies drop DELETE bodies).</remarks>
    [HttpPost("delete")]
    public ActionResult<OperationResult> Delete(DeleteRequest request, CancellationToken ct = default)
        => Run(() => files.Delete(request.Paths, ct));
}
