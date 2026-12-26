# Design notes

## How it fits together

```
 Browser                                          Server
 index.html   static shell with a <dialog>        SecurityMiddleware    blocks other websites, adds headers
 js/app.js    the component                       FilesController       HTTP in and out, nothing else
   router.js  URL <-> state          -- fetch -->   FileSystemService   all disk work
   view.js    state + data -> HTML   <-- JSON --      PathResolver      keeps every path inside home
   api.js     calls the server                    ApiControllerBase     exceptions -> HTTP errors
   format.js  bytes, dates, escaping              Dtos.cs               JSON shapes
```

1. **The server only speaks JSON** (and file bytes). All HTML is made in the browser.
2. **The URL is the UI state.** Every action changes the URL and the view is redrawn from it, so refresh, Back,
   bookmarks and shared links work without extra code.
3. **Every client path goes through `PathResolver`** before it touches the disk.

There are no repositories and no single-implementation interfaces: the file system is the only data source, so they
would add code without adding anything else.

## Performance

| Concern | What is done |
|---|---|
| Big folders | Read once with `FileSystemEnumerable`, which turns each OS entry straight into a DTO without a `FileInfo`. Sorted O(n log n), sent one page at a time, compressed. |
| Sorting | Natural order (`file2` before `file10`) compared character by character, with no allocations. |
| Searching big trees | Names are compared before any string is created. Stops at a result limit or a time limit, and as soon as the browser cancels. |
| Many heavy requests | A concurrency limiter covers only the whole-tree scans (search, folder size) and leaves half the processor cores free, so browsing stays fast. |
| Folder sizes | Filled in after the list is shown, one folder at a time, and stopped when the user moves on. Limited to 15 seconds each. Cached for 30 seconds. Any change made through the app expires all of them at once. |
| Uploads and downloads | Streamed. Memory use does not depend on file size. |

## Security

| Risk | Answer |
|---|---|
| Paths that leave home (`../..`, `C:\...`) | `PathResolver` resolves the path, then compares whole folder names, so `data2` is not inside `data`. |
| Links that lead out of home | Never listed, followed, copied or opened. |
| Other websites calling the API | The app has no login, so a page open in the same browser could post files to it. A foreign `Origin` gets 403, a foreign host name 400 (`AllowedHosts`). |
| Script in a file name or link | Everything is escaped in `view.js`; the Content-Security-Policy is a second barrier. |
| Leaking server details | Errors are translated in `ApiException.From`. The original text goes to the log only. |
| Oversized requests | Limits on page size, results, search time and upload size. |

**Not included:** a login. Anyone who can reach the port can change files, so keep it on localhost or put it
behind something that authenticates.

## Details worth knowing

- **Upload** reads the multipart body itself instead of using `IFormFile`, which would store each file twice. MVC would
  otherwise read the body first, hence `[DisableFormValueModelBinding]`. The file is written under a temporary name and
  renamed at the end, so nobody sees half a file.
- **Batch actions** report each item separately: one locked file does not stop the rest.
- **Delete is a POST** because it sends a list, and some proxies drop the body of a DELETE.

## Trade-offs and next steps

| Now | Next step if it had to grow |
|---|---|
| Each request reads and sorts the folder again | Cache sorted listings |
| Search walks the disk | A background index kept current by a `FileSystemWatcher` |
| Large copies run inside the request | A background job with progress |
| `prompt()` and `confirm()` for input | A small form inside the dialog |
| No login | Authentication, per-user home directories, an audit log |
