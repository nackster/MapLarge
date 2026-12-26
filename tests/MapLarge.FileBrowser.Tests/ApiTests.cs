using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace MapLarge.FileBrowser.Tests;

/// <summary>
/// End-to-end tests: the real app (routing, controller, filters, JSON) running in memory, pointed at a
/// temporary home directory through the same configuration key a deployment would use.
/// </summary>
public sealed class ApiTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public ApiTests()
    {
        _temp.File("hello.txt", "hello world");
        _temp.File("docs/notes.md", "# notes");

        _factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(host => host.UseSetting("FileBrowser:HomeDirectory", _temp.Root));
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        _temp.Dispose();
    }

    [Fact]
    public async Task Home_page_is_the_static_single_page_app()
    {
        var response = await _client.GetAsync("/");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl?.NoCache); // an update must reach the browser
    }

    [Fact]
    public async Task Browse_returns_camel_case_json_with_counts()
    {
        using var json = await GetJson("api/browse");

        var root = json.RootElement;
        Assert.Equal(1, root.GetProperty("fileCount").GetInt32());
        Assert.Equal(1, root.GetProperty("folderCount").GetInt32());
        Assert.Equal(11, root.GetProperty("totalSize").GetInt64());
        var names = root.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("name").GetString());
        Assert.Equal(new[] { "docs", "hello.txt" }, names);
    }

    [Fact]
    public async Task Sort_parameter_is_case_insensitive()
    {
        var response = await _client.GetAsync("api/browse?sort=SIZE&desc=true");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Path_traversal_returns_problem_details()
    {
        var response = await _client.GetAsync("api/browse?path=../..");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Missing_folder_returns_404()
    {
        var response = await _client.GetAsync("api/browse?path=nope");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Search_finds_nested_files()
    {
        using var json = await GetJson("api/search?q=NOTES");

        var entry = Assert.Single(json.RootElement.GetProperty("entries").EnumerateArray());
        Assert.Equal("docs/notes.md", entry.GetProperty("path").GetString());
    }

    [Fact]
    public async Task Search_without_text_is_a_bad_request()
    {
        var response = await _client.GetAsync("api/search");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Upload_then_download_round_trips_the_bytes()
    {
        var bytes = Enumerable.Range(0, 200_000).Select(i => (byte)(i % 251)).ToArray();
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "files", "data.bin");

        var upload = await _client.PostAsync("api/upload?path=docs", form);
        Assert.True(upload.IsSuccessStatusCode, await upload.Content.ReadAsStringAsync());

        var download = await _client.GetAsync("api/download?path=docs/data.bin");
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal("data.bin", download.Content.Headers.ContentDisposition?.FileNameStar ?? download.Content.Headers.ContentDisposition?.FileName);
        Assert.Equal(bytes, await download.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Download_supports_range_requests()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/download?path=hello.txt");
        request.Headers.Range = new RangeHeaderValue(0, 4);

        var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal("hello", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Downloading_a_locked_file_is_a_clean_error()
    {
        if (!OperatingSystem.IsWindows()) return; // other systems do not lock open files

        using var locked = new FileStream(_temp.PathOf("hello.txt"), FileMode.Open, FileAccess.Read, FileShare.None);
        var response = await _client.GetAsync("api/download?path=hello.txt");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.DoesNotContain(Path.GetFileName(_temp.Root), await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("http://localhost", HttpStatusCode.OK)]
    [InlineData("http://evil.example", HttpStatusCode.Forbidden)]
    [InlineData("http://localhost:9999", HttpStatusCode.Forbidden)]
    [InlineData("null", HttpStatusCode.Forbidden)]
    public async Task Other_websites_cannot_upload(string origin, HttpStatusCode expected)
    {
        using var form = new MultipartFormDataContent { { new StringContent("x"), "files", "new.txt" } };
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/upload") { Content = form };
        request.Headers.Add("Origin", origin);

        var response = await _client.SendAsync(request);

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(expected == HttpStatusCode.OK, File.Exists(_temp.PathOf("new.txt")));
    }

    [Fact]
    public async Task Unknown_host_names_are_refused()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/browse");
        request.Headers.Host = "evil.example";

        Assert.Equal(HttpStatusCode.BadRequest, (await _client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task Create_rename_copy_move_and_delete_through_the_api()
    {
        await Post("api/folder", new { path = "", name = "archive" });
        await Post("api/rename", new { path = "archive", newName = "old" });
        await Post("api/copy", new { sources = new[] { "hello.txt" }, destination = "old" });
        await Post("api/move", new { sources = new[] { "docs/notes.md" }, destination = "old" });

        Assert.True(File.Exists(_temp.PathOf("old/hello.txt")));
        Assert.True(File.Exists(_temp.PathOf("old/notes.md")));
        Assert.True(File.Exists(_temp.PathOf("hello.txt")));

        using var result = await Post("api/delete", new { paths = new[] { "old", "docs" } });
        Assert.Equal(2, result.RootElement.GetProperty("succeeded").GetArrayLength());
        Assert.Equal(new[] { "hello.txt" }, Directory.EnumerateFileSystemEntries(_temp.Root).Select(p => Path.GetFileName(p)));
    }

    private async Task<JsonDocument> GetJson(string url)
    {
        var response = await _client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private async Task<JsonDocument> Post(string url, object body)
    {
        var response = await _client.PostAsJsonAsync(url, body);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }
}
