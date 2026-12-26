# MapLarge File Browser

A web service API to browse, search, upload and download files under a configurable home directory,
plus a single page app (vanilla JavaScript, no UI framework) to use it.

* **Starting point:** the supplied empty project. `TestProject` keeps its name, solution, `Program` class, ports and
  .NET 8 target; `FilesController` replaces the placeholder `TestController`.
* **Back end:** ASP.NET Core, one controller, two services. No database, no templates.
* **Front end:** static `index.html` + ES modules. All HTML is rendered in the browser.
* **Docs:** [docs/DESIGN.md](docs/DESIGN.md) covers the design, performance, security and trade-offs.

## Run it

Requires the [.NET SDK](https://dotnet.microsoft.com/download), version 8 or newer.

```powershell
dotnet run --project TestProject
```

Open <https://localhost:7146> and click **Open file browser**. If the browser warns about the certificate, run
`dotnet dev-certs https --trust` once. Or open `TestProject/TestProject.sln` in Visual Studio 2022+, Rider or VS Code
and press F5.

Using Brave or another less common Chromium browser? Start with **Ctrl+F5** instead. With F5, Visual Studio can mistake
the closing upload window for the browser closing, and then it stops the app
([known issue](https://github.com/dotnet/aspnetcore/issues/28547)). Edge works normally.

Run the tests:

```powershell
dotnet test TestProject.Tests
```

## Choosing the home directory

By default the app serves `TestProject/data` (created on first run). Point it anywhere with
the `FileBrowser:HomeDirectory` setting:

```powershell
# command line
dotnet run --project TestProject -- --FileBrowser:HomeDirectory="C:\Users\Public"

# environment variable (note the double underscore)
$env:FileBrowser__HomeDirectory = "C:\Users\Public"; dotnet run --project TestProject
```

Other settings (`appsettings.json`, section `FileBrowser`):

| Setting | Default | Meaning |
|---|---|---|
| `HomeDirectory` | `""` → `./data` | Root folder users can see. Nothing outside it is reachable. |
| `MaxPageSize` | 1000 | Most entries one browse call returns. |
| `MaxSearchResults` | 1000 | Search stops scanning after this many matches. |
| `ScanTimeoutSeconds` | 15 | A search or folder size returns partial results after this long. |
| `StatsCacheSeconds` | 30 | How long a computed folder size is reused. |
| `MaxUploadBytes` | 1 GB | Largest upload. |

The app only answers to `localhost`. To use it under another host name, add the name to `AllowedHosts`. There is no
login, so do not expose it to a network you do not trust.

## Features vs. requirements

| Requirement | Where |
|---|---|
| Web API: browse & search, JSON | `GET api/browse`, `GET api/search` in `FilesController` |
| Deep-linkable URLs | `TestProject/wwwroot/js/router.js`, e.g. `/#/docs/2024?q=budget&sort=size&desc=1` |
| SPA in vanilla JS | `TestProject/wwwroot/js/*.js`; the server never renders HTML |
| Upload / download | `POST api/upload` (streamed multipart, drag & drop, progress), `GET api/download` (range requests) |
| File & folder counts and sizes for the view | Summary line above the table; the total size of each folder in its row |
| Configurable home directory | `FileBrowser:HomeDirectory` |
| Bonus: component in a dialog with trigger | `<dialog>` opened by the button; opens automatically from a deep link |
| Bonus: delete, move, copy | `POST api/delete`, `api/move`, `api/copy` (+ rename, new folder) |
| Bonus: performance | See [docs/DESIGN.md](docs/DESIGN.md#performance) |

## API

| Method & path | Parameters | Returns |
|---|---|---|
| `GET api/browse` | `path`, `sort` (name/type/size/modified), `desc`, `skip`, `take` | `DirectoryListing` |
| `GET api/search` | `path`, `q` (substring, or wildcard with `*` `?`), `sort`, `desc` | `SearchResult` |
| `GET api/stats` | `path` | `FolderStats` (recursive count and size) |
| `GET api/download` | `path` | file bytes |
| `POST api/upload` | `path`, `overwrite`; multipart body | `FileEntry[]` |
| `POST api/folder` | `{ path, name }` | `FileEntry` |
| `POST api/rename` | `{ path, newName }` | `FileEntry` |
| `POST api/move`, `api/copy` | `{ sources: [...], destination }` | `OperationResult` |
| `POST api/delete` | `{ paths: [...] }` | `OperationResult` |

All paths are relative to the home directory and use `/`. Errors are RFC 7807 `application/problem+json`
(400, 403, 404, 409, 413). When too many scans are waiting, the server answers with an empty 429.
