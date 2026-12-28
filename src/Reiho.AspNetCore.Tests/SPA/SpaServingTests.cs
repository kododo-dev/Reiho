using System.Net;
using System.Reflection;
using Kododo.Reiho.AspNetCore.SPA;
using Microsoft.AspNetCore.TestHost;
using Xunit;

namespace Kododo.Reiho.AspNetCore.Tests.SPA;

// The SPA is mounted under /ui via MapGroup — this is the only supported pattern.
// Accessing /ui (no trailing slash) → serves index.html.
// Accessing /ui/assets/app.js     → serves the static asset.
// The library uses String.Replace on the raw HTML, so the placeholder must appear
// exactly once in the template (not as part of a JS variable name) to avoid mangling.
// TestSpa/index.html uses <base href="__BASE_PATH__"> for this reason.

public sealed class SpaServingTests : IAsyncLifetime
{
    private IHost? _host;
    private HttpClient? _client;

    private static readonly Assembly ThisAssembly = Assembly.GetExecutingAssembly();
    private const string GroupPrefix = "/ui";

    public async ValueTask InitializeAsync()
    {
        _host = await new HostBuilder()
            .ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services => services.AddRouting());
                web.Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(endpoints =>
                    {
                        // MapGroup provides the mount path — MapEmbeddedSpa has no path param.
                        endpoints.MapGroup("/{tenant}/ui").MapEmbeddedSpa(ThisAssembly, rootPath: "SPA/TestSpa");
                        endpoints.MapGroup(GroupPrefix)
                                 .MapEmbeddedSpa(ThisAssembly, rootPath: "SPA/TestSpa");
                    });
                });
            })
            .StartAsync();

        _client = _host.GetTestClient();
    }

    [Theory]
    [InlineData("a")]
    [InlineData("tenant-with-a-long-name")]
    public async Task ParameterizedMountUsesActualPath(string tenant)
    {
        var prefix = $"/{tenant}/ui/";
        Assert.Contains(prefix, await _client!.GetStringAsync(prefix));
        Assert.Equal(await _client.GetStringAsync("/ui/assets/app.js"), await _client.GetStringAsync(prefix + "assets/app.js"));
    }

    public async ValueTask DisposeAsync()
    {
        _client?.Dispose();
        if (_host is not null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }
    }

    [Fact]
    public async Task Group_root_returns_200()
    {
        var response = await _client!.GetAsync(GroupPrefix);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Group_root_returns_html_content_type()
    {
        var response = await _client!.GetAsync(GroupPrefix);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Index_html_has_no_store_cache_control()
    {
        var response = await _client!.GetAsync(GroupPrefix);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task Index_html_has_base_path_placeholder_replaced()
    {
        var response = await _client!.GetAsync(GroupPrefix);
        var body = await response.Content.ReadAsStringAsync();

        // The raw placeholder must be gone…
        Assert.DoesNotContain("__BASE_PATH__", body);
        // …replaced by the calculated base path for the /ui group.
        Assert.Contains($"{GroupPrefix}/", body);
    }

    [Fact]
    public async Task Static_asset_returns_200()
    {
        var response = await _client!.GetAsync($"{GroupPrefix}/assets/app.js");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Static_asset_has_immutable_cache_control()
    {
        var response = await _client!.GetAsync($"{GroupPrefix}/assets/app.js");
        Assert.Equal("public, max-age=31536000, immutable", response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task Static_asset_returns_correct_content_type()
    {
        var response = await _client!.GetAsync($"{GroupPrefix}/assets/app.js");
        Assert.Equal("text/javascript", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Non_existent_file_returns_404()
    {
        var response = await _client!.GetAsync($"{GroupPrefix}/does-not-exist.png");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task File_with_unknown_extension_returns_200()
    {
        var response = await _client!.GetAsync($"{GroupPrefix}/assets/data.xyz");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task File_with_unknown_extension_returns_octet_stream_content_type()
    {
        var response = await _client!.GetAsync($"{GroupPrefix}/assets/data.xyz");
        Assert.Equal("application/octet-stream", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Second_request_for_asset_is_served_from_cache()
    {
        await _client!.GetAsync($"{GroupPrefix}/assets/app.js");
        var response = await _client!.GetAsync($"{GroupPrefix}/assets/app.js");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Second_request_for_asset_has_immutable_cache_control()
    {
        await _client!.GetAsync($"{GroupPrefix}/assets/app.js");
        var response = await _client!.GetAsync($"{GroupPrefix}/assets/app.js");
        Assert.Equal("public, max-age=31536000, immutable", response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task Asset_requested_with_other_casing_is_served_as_the_same_file()
    {
        var original = await _client!.GetByteArrayAsync($"{GroupPrefix}/assets/app.js");
        var response = await _client!.GetAsync($"{GroupPrefix}/ASSETS/App.JS");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(original, await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Explicit_index_html_is_treated_as_index()
    {
        var response = await _client!.GetAsync($"{GroupPrefix}/index.html");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.DoesNotContain("__BASE_PATH__", body);
    }

    [Fact]
    public async Task Index_html_in_a_folder_is_a_document_with_the_folder_as_base_path()
    {
        var response = await _client!.GetAsync($"{GroupPrefix}/sub/index.html");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Contains($"""<base href="{GroupPrefix}/sub/">""", body);
    }

    [Theory]
    [InlineData("/sub/")]
    [InlineData("/sub")]
    [InlineData("/SUB/")]
    public async Task Folder_with_an_index_html_serves_it(string path)
    {
        var response = await _client!.GetAsync(GroupPrefix + path);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Contains("""<div id="sub">""", body);
        Assert.Contains($"""<base href="{GroupPrefix}{path.TrimEnd('/')}/">""", body);
    }

    [Theory]
    [InlineData("/assets/")]
    [InlineData("/assets")]
    public async Task Folder_without_an_index_html_returns_404(string path)
    {
        var response = await _client!.GetAsync(GroupPrefix + path);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Other_html_file_is_served_as_an_asset()
    {
        var response = await _client!.GetAsync($"{GroupPrefix}/about.html");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("public, max-age=31536000, immutable", response.Headers.CacheControl?.ToString());
        // Served as it is: no placeholder replaced.
        Assert.Contains("__BASE_PATH__", body);
    }

    [Theory]
    [InlineData("/./assets/app.js")]
    [InlineData("/assets/../assets/app.js")]
    [InlineData("/assets//app.js")]
    [InlineData("/assets%2Fapp.js")]
    public async Task Path_spelled_other_than_in_the_manifest_returns_404(string path)
    {
        // Sent as is: HttpClient would remove the dots before the request reaches the server.
        var context = await _host!.GetTestServer().SendAsync(c =>
        {
            c.Request.Method = "GET";
            c.Request.Path = GroupPrefix + path;
        });
        Assert.Equal(404, context.Response.StatusCode);
    }
}

public sealed class SpaServingWithExplicitBasePathTests : IAsyncLifetime
{
    private IHost? _host;
    private HttpClient? _client;

    private static readonly Assembly ThisAssembly = Assembly.GetExecutingAssembly();
    private const string GroupPrefix = "/ui";
    private const string ConfiguredBasePath = "/configway/demo";

    public async ValueTask InitializeAsync()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["PathBase"] = ConfiguredBasePath
            })
            .Build();

        _host = await new HostBuilder()
            .ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddSingleton<IConfiguration>(config);
                });
                web.Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(endpoints =>
                    {
                        endpoints.MapGroup(GroupPrefix)
                                 .MapEmbeddedSpa(ThisAssembly, rootPath: "SPA/TestSpa");
                    });
                });
            })
            .StartAsync();

        _client = _host.GetTestClient();
    }

    public async ValueTask DisposeAsync()
    {
        _client?.Dispose();
        if (_host is not null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }
    }

    [Fact]
    public async Task Index_html_contains_configured_base_path_and_context_path()
    {
        var response = await _client!.GetAsync(GroupPrefix);
        var body = await response.Content.ReadAsStringAsync();

        Assert.DoesNotContain("__BASE_PATH__", body);
        Assert.Contains($"{ConfiguredBasePath}{GroupPrefix}/", body);
    }
}

// The app applies the configured base path itself (app.UsePathBase(app.Configuration["PathBase"])), as when no proxy
// strips the prefix: it is already in Request.PathBase and must not appear twice.
public sealed class SpaServingWithAppliedBasePathTests : IAsyncLifetime
{
    private IHost? _host;
    private HttpClient? _client;

    private static readonly Assembly ThisAssembly = Assembly.GetExecutingAssembly();
    private const string GroupPrefix = "/ui";
    private const string ConfiguredBasePath = "/configway/demo";

    public async ValueTask InitializeAsync()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["PathBase"] = ConfiguredBasePath })
            .Build();

        _host = await new HostBuilder()
            .ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddSingleton<IConfiguration>(config);
                });
                web.Configure(app =>
                {
                    app.UsePathBase(ConfiguredBasePath);
                    app.UseRouting();
                    app.UseEndpoints(endpoints =>
                        endpoints.MapGroup(GroupPrefix).MapEmbeddedSpa(ThisAssembly, rootPath: "SPA/TestSpa"));
                });
            })
            .StartAsync();

        _client = _host.GetTestClient();
    }

    public async ValueTask DisposeAsync()
    {
        _client?.Dispose();
        if (_host is not null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }
    }

    [Fact]
    public async Task Base_path_applied_by_the_app_is_not_doubled()
    {
        var body = await (await _client!.GetAsync($"{ConfiguredBasePath}{GroupPrefix}")).Content.ReadAsStringAsync();

        Assert.Contains($"""<base href="{ConfiguredBasePath}{GroupPrefix}/">""", body);
    }

    [Fact]
    public async Task Base_path_stripped_by_a_proxy_is_still_added()
    {
        // The same app behind a proxy that removed the prefix: UsePathBase does not match, the setting supplies it.
        var body = await (await _client!.GetAsync(GroupPrefix)).Content.ReadAsStringAsync();

        Assert.Contains($"""<base href="{ConfiguredBasePath}{GroupPrefix}/">""", body);
    }
}
