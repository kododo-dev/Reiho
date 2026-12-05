using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;

namespace Kododo.Reiho.AspNetCore.SPA;

public static class ReihoSpaEndpointRouteBuilderExtensions
{
    private const string IndexFileName = "index.html";
    private const string DefaultBasePathPlaceholder = "__BASE_PATH__";
    private const string DefaultRootPath = "SPA/dist";
    private const string ImmutableCacheControl = "public, max-age=31536000, immutable";
    private const string BasePathConfigKey = "PathBase";
    
    private static readonly ConcurrentDictionary<(Assembly, string), SpaFiles> PathCache = new();

    private static readonly FileExtensionContentTypeProvider ContentTypeProvider = new();

    extension(IEndpointRouteBuilder endpoints)
    {
        public IEndpointRouteBuilder MapEmbeddedSpa(
            Assembly assembly,
            string rootPath = DefaultRootPath,
            string basePathPlaceholder = DefaultBasePathPlaceholder) =>
            endpoints.MapEmbeddedSpa(assembly, o =>
            {
                o.RootPath = rootPath;
                o.BasePathPlaceholder = basePathPlaceholder;
            });

        /// <summary>
        /// Serves the SPA embedded in <paramref name="assembly"/>, with <paramref name="configure"/> setting the root
        /// path, the base path placeholder and further placeholders replaced in <c>index.html</c> per request.
        /// </summary>
        public IEndpointRouteBuilder MapEmbeddedSpa(Assembly assembly, Action<EmbeddedSpaOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(configure);
            var options = new EmbeddedSpaOptions();
            configure(options);
            var rootPath = options.RootPath;
            var basePathPlaceholder = options.BasePathPlaceholder;

            var provider = new ManifestEmbeddedFileProvider(assembly, rootPath);
            var files = PathCache.GetOrAdd((assembly, rootPath), _ => SpaFiles.Index(provider));

            var configuredBasePath = endpoints.ServiceProvider.GetService<IConfiguration>()?[BasePathConfigKey];

            endpoints.MapGet("/{**filePath}", async context =>
            {
                var endpoint = context.GetEndpoint() as RouteEndpoint;
                var fullPath = context.Request.Path.Value ?? "";
                var routePattern = endpoint?.RoutePattern.RawText ?? "";
                var groupPrefix = routePattern.Replace("/{**filePath}", "");
                var filePath = fullPath[groupPrefix.Length..];

                // A folder, the root too, stands for its index.html: /sub/ and /sub serve sub/index.html.
                var requested = filePath.TrimStart('/');
                if (requested.Length == 0 || requested.EndsWith('/')) requested += IndexFileName;

                // Only files present in the embedded manifest are served, under their canonical path, so the cache
                // below holds at most one entry per file whatever casing or spelling the request used.
                if (!files.Paths.TryGetValue(requested, out var canonicalPath)
                    && !files.Paths.TryGetValue(requested + "/" + IndexFileName, out canonicalPath))
                {
                    context.Response.StatusCode = 404;
                    return;
                }

                filePath = canonicalPath;
                // index.html in any folder is a document: never cached, with placeholders replaced and the base path of
                // its own folder (see CalculateBasePath). Other .html files are assets like the rest.
                var isIndex = IsIndex(filePath);
                var fileCache = files.Cache;

                if (fileCache.TryGetValue(filePath, out var cached))
                {
                    if (!isIndex)
                        context.Response.Headers.CacheControl = ImmutableCacheControl;

                    context.Response.ContentType = cached.ContentType;
                    await context.Response.Body.WriteAsync(cached.Data, context.RequestAborted);
                    return;
                }

                var fileInfo = provider.GetFileInfo(filePath);
                if (!fileInfo.Exists)
                {
                    context.Response.StatusCode = 404;
                    return;
                }

                await using var stream = fileInfo.CreateReadStream();
                string contentType;
                byte[] fileBytes;

                if (isIndex)
                {
                    contentType = "text/html";
                    context.Response.Headers.CacheControl = "no-store";

                    using var reader = new StreamReader(stream);
                    var html = await reader.ReadToEndAsync();
                    var contextPath = CalculateBasePath(context);
                    html = html.Replace(basePathPlaceholder, ConfiguredPrefix(configuredBasePath, context) + contextPath);
                    foreach (var (placeholder, value) in options.Placeholders)
                        if (html.Contains(placeholder, StringComparison.Ordinal))
                            html = html.Replace(placeholder, await value(context));
                    fileBytes = System.Text.Encoding.UTF8.GetBytes(html);
                }
                else
                {
                    context.Response.Headers.CacheControl = ImmutableCacheControl;

                    using var ms = new MemoryStream();
                    await stream.CopyToAsync(ms);
                    fileBytes = ms.ToArray();

                    if (!ContentTypeProvider.TryGetContentType(fileInfo.Name, out var detected))
                        detected = "application/octet-stream";
                    contentType = detected;
                }

                // index.html is intentionally not cached: base path is computed
                // per-request and the response carries Cache-Control: no-store.
                if (!isIndex)
                    fileCache[filePath] = new CachedFile(fileBytes, contentType);

                context.Response.ContentType = contentType;
                await context.Response.Body.WriteAsync(fileBytes, context.RequestAborted);
            });

            return endpoints;
        }
    }

    private static bool IsIndex(string path) =>
        path.Equals(IndexFileName, StringComparison.OrdinalIgnoreCase)
        || path.EndsWith("/" + IndexFileName, StringComparison.OrdinalIgnoreCase);

    private sealed class SpaFiles
    {
        public required Dictionary<string, string> Paths { get; init; }
        public ConcurrentDictionary<string, CachedFile> Cache { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Lists every embedded file once, keyed case-insensitively like the manifest provider resolves them, with the
        /// canonical relative path (no leading slash) as the value.
        /// </summary>
        public static SpaFiles Index(IFileProvider provider)
        {
            var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Collect(provider, "", paths);
            return new SpaFiles { Paths = paths };
        }

        private static void Collect(IFileProvider provider, string directory, Dictionary<string, string> paths)
        {
            // The manifest provider resolves the root only as "/", not as an empty path.
            foreach (var entry in provider.GetDirectoryContents(directory.Length == 0 ? "/" : directory))
            {
                var path = directory.Length == 0 ? entry.Name : directory + "/" + entry.Name;
                if (entry.IsDirectory)
                    Collect(provider, path, paths);
                else
                    paths.TryAdd(path, path);
            }
        }
    }

    /// <summary>
    /// The configured base path for the prefix a reverse proxy stripped before the request reached the app. When the
    /// app applied it itself (<c>UsePathBase</c> with the same value), it is already in <c>Request.PathBase</c>, which
    /// the context path includes, so it is not added again.
    /// </summary>
    private static string ConfiguredPrefix(string? configuredBasePath, HttpContext context)
    {
        if (configuredBasePath is null) return "";
        var prefix = NormalizeBasePath(configuredBasePath);
        var requestBase = context.Request.PathBase.Value ?? "";
        var applied = prefix.Length > 0 &&
                      requestBase.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                      (requestBase.Length == prefix.Length || requestBase[prefix.Length] == '/');
        return applied ? "" : prefix;
    }

    private static string NormalizeBasePath(string basePath)
    {
        if (!basePath.StartsWith('/')) basePath = "/" + basePath;
        if (basePath.EndsWith('/'))   basePath = basePath[..^1];
        return basePath;
    }

    private static string CalculateBasePath(HttpContext context)
    {
        var pathBase = context.Request.PathBase.HasValue ? context.Request.PathBase.Value : "";
        var path     = context.Request.Path.HasValue     ? context.Request.Path.Value     : "";

        // Only index.html gets here: requested by name, or as its folder.
        string basePath;
        if (path.EndsWith("/" + IndexFileName, StringComparison.OrdinalIgnoreCase))
            basePath = pathBase + path[..^(IndexFileName.Length + 1)];
        else
        {
            basePath = pathBase + path;
            if (!basePath.EndsWith('/')) basePath += "/";
        }

        if (!basePath.StartsWith('/')) basePath = "/" + basePath;
        if (!basePath.EndsWith('/'))   basePath += "/";
        return basePath;
    }
}