using System.Diagnostics;
using System.IO.Compression;
using System.Threading.RateLimiting;
using TestProject.Configuration;
using TestProject.Infrastructure;
using TestProject.Services;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.Options;

namespace TestProject {
    public class Program {
        public static void Main(string[] args) {
            var builder = WebApplication.CreateBuilder(args);

            // ---- Configuration -------------------------------------------------------------------------
            // "FileBrowser" section of appsettings.json. Every value can be overridden without code changes:
            //   environment variable:  FileBrowser__HomeDirectory=C:\Shared
            //   command line:          dotnet run -- --FileBrowser:HomeDirectory=C:\Shared
            builder.Services.Configure<FileBrowserOptions>(builder.Configuration.GetSection(FileBrowserOptions.SectionName));

            // ---- Services ------------------------------------------------------------------------------
            // Both services are stateless (apart from a cache), so one shared instance serves every request.
            builder.Services.AddSingleton(sp => {
                var options = sp.GetRequiredService<IOptions<FileBrowserOptions>>().Value;
                var env = sp.GetRequiredService<IHostEnvironment>();
                return new PathResolver(PathResolver.ResolveHomeDirectory(options.HomeDirectory, env.ContentRootPath));
            });
            builder.Services.AddSingleton<FileSystemService>();
            builder.Services.AddMemoryCache();

            builder.Services.AddControllers();

            // JSON listings of big folders compress ~10x; Fastest keeps CPU cost low under load.
            builder.Services.AddResponseCompression(o => {
                o.EnableForHttps = true;
                o.Providers.Add<BrotliCompressionProvider>();
                o.Providers.Add<GzipCompressionProvider>();
            });
            builder.Services.Configure<BrotliCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);
            builder.Services.Configure<GzipCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);

            // Recursive search / folder-size scans are the only expensive calls. A concurrency limiter caps how
            // many run at once (the rest queue, then get 429) so a burst of searches cannot starve the thread pool
            // and slow down cheap requests like browsing and downloads.
            builder.Services.AddRateLimiter(o => {
                o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                o.AddConcurrencyLimiter(RateLimitPolicies.DiskScan, limiter => {
                    limiter.PermitLimit = Math.Max(2, Environment.ProcessorCount / 2); // the other half stays free
                    limiter.QueueLimit = 100;
                    limiter.QueueProcessingOrder = QueueProcessingOrder.OldestFirst;
                });
            });

            // ---- HTTP pipeline -------------------------------------------------------------------------
            var app = builder.Build();

            app.Logger.LogInformation("Serving files from {HomeDirectory}", app.Services.GetRequiredService<PathResolver>().Root);

            app.UseMiddleware<SecurityMiddleware>();
            app.UseHttpsRedirection();

            // Don't compress file downloads: they are often already compressed (zip, jpg, mp4) and compression
            // would also break HTTP range requests (resumable downloads / video seeking).
            app.UseWhen(ctx => !ctx.Request.Path.StartsWithSegments("/api/download"), branch => branch.UseResponseCompression());

            app.UseDefaultFiles();   // "/" -> "/index.html"
            app.UseStaticFiles();    // wwwroot: the single page app (HTML is static; all rendering happens in JS)
            app.UseRouting();
            app.UseRateLimiter();
            app.MapControllers();

            // Set only in launchSettings.json, for development. If Visual Studio opens the browser instead, it also
            // watches it, and stops the app when some browsers (Brave, Vivaldi) close their file picker.
            if (app.Configuration.GetValue<bool>("OpenBrowser")) {
                app.Lifetime.ApplicationStarted.Register(() =>
                    Process.Start(new ProcessStartInfo(app.Urls.First()) { UseShellExecute = true }));
            }

            app.Run();
        }
    }
}
