using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Kododo.Reiho.AspNetCore.API;
using Xunit;

namespace Kododo.Reiho.AspNetCore.Tests.API;

public sealed class RequestHandlingTests : IAsyncLifetime
{
    private IHost? _host;
    private HttpClient? _client;

    public async ValueTask InitializeAsync()
    {
        _host = await new HostBuilder()
            .ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services =>
                {
                    services.AddRequestHandlers(Assembly.GetExecutingAssembly());
                    services.AddRouting();
                });
                web.Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(endpoints =>
                    {
                        endpoints.MapRequests(Assembly.GetExecutingAssembly());
                    });
                });
            })
            .StartAsync();

        _client = _host.GetTestClient();
        // What a browser client sends, e.g. Way.Shell: an empty request needs it, or a JSON content type.
        _client.DefaultRequestHeaders.Add("X-Requested-With", "XMLHttpRequest");
        PingHandler.CallCount = 0;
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

    // ── IRequest (no result) ──────────────────────────────────────────────────

    [Fact]
    public async Task Void_request_with_no_body_and_parameterless_ctor_returns_204()
    {
        var response = await _client!.PostAsync("/PingRequest", content: null);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task Void_request_with_no_body_invokes_handler()
    {
        await _client!.PostAsync("/PingRequest", content: null);
        Assert.Equal(1, PingHandler.CallCount);
    }

    [Fact]
    public async Task Void_request_with_valid_json_body_returns_204()
    {
        var json = new StringContent("{}", Encoding.UTF8, "application/json");
        var response = await _client!.PostAsync("/PingRequest", json);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task Void_request_with_no_body_and_no_parameterless_ctor_returns_400()
    {
        var response = await _client!.PostAsync("/DeleteItemRequest", content: null);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Void_request_with_valid_body_returns_204()
    {
        // System.Text.Json default options are case-sensitive → PascalCase keys required
        var json = new StringContent("""{"Id":42}""", Encoding.UTF8, "application/json");
        var response = await _client!.PostAsync("/DeleteItemRequest", json);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task Void_request_with_invalid_json_returns_400()
    {
        var badJson = new StringContent("not-json", Encoding.UTF8, "application/json");
        var response = await _client!.PostAsync("/DeleteItemRequest", badJson);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        // A problem details response also without AddProblemDetails().
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(400, problem.RootElement.GetProperty("status").GetInt32());
    }

    [Fact]
    public async Task Void_request_with_chunked_body_returns_204()
    {
        // A non-seekable stream has no known length, so the body is sent without Content-Length.
        var stream = new NonSeekableStream(Encoding.UTF8.GetBytes("""{"Id":42}"""));
        var content = new StreamContent(stream);
        content.Headers.ContentType = new("application/json");

        var response = await _client!.PostAsync("/DeleteItemRequest", content);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    // ── Content type: a body that needs no CORS preflight is turned away ─────

    [Theory]
    [InlineData("/PingRequest", "{}", "text/plain")]
    [InlineData("/DeleteItemRequest", """{"Id":42}""", "text/plain")]
    [InlineData("/DeleteItemRequest", """{"Id":42}""", "application/x-www-form-urlencoded")]
    [InlineData("/GetGreetingRequest", """{"Name":"World"}""", "text/plain")]
    public async Task Body_that_is_not_json_returns_415_and_does_not_run_the_handler(string path, string body, string contentType)
    {
        // Routing turns these away already, as the endpoint accepts application/json; the handler checks too.
        var response = await _client!.PostAsync(path, new StringContent(body, Encoding.UTF8, contentType));

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.Equal(0, PingHandler.CallCount);
    }

    [Fact]
    public async Task Body_without_a_content_type_returns_415()
    {
        // What fetch sends, with no CORS preflight, for a Blob or ArrayBuffer body; routing lets it through.
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes("""{"Id":42}"""));

        var response = await _client!.PostAsync("/DeleteItemRequest", content);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Empty_form_post_returns_415_and_does_not_run_the_handler()
    {
        var response = await _client!.PostAsync("/PingRequest", new FormUrlEncodedContent([]));

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.Equal(0, PingHandler.CallCount);
    }

    [Fact]
    public async Task Json_with_charset_or_a_json_suffix_is_accepted()
    {
        var charset = await _client!.PostAsync("/DeleteItemRequest", new StringContent("""{"Id":42}""", Encoding.UTF8, "application/json"));
        var suffix = await _client!.PostAsync("/DeleteItemRequest", new StringContent("""{"Id":42}""", Encoding.UTF8, "application/vnd.test+json"));

        Assert.Equal(HttpStatusCode.NoContent, charset.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, suffix.StatusCode);
    }

    [Fact]
    public async Task Empty_request_with_a_json_content_type_returns_204()
    {
        using var client = _host!.GetTestClient();
        var content = new ByteArrayContent([]);
        content.Headers.ContentType = new("application/json");

        var response = await client.PostAsync("/PingRequest", content);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task Empty_request_without_a_content_type_or_x_requested_with_returns_415()
    {
        // What fetch in no-cors mode or sendBeacon sends from another site, with no CORS preflight.
        using var client = _host!.GetTestClient();

        var response = await client.PostAsync("/PingRequest", content: null);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(0, PingHandler.CallCount);
    }

    [Fact]
    public async Task Empty_request_with_x_requested_with_returns_204()
    {
        using var client = _host!.GetTestClient();
        var message = new HttpRequestMessage(HttpMethod.Post, "/PingRequest");
        message.Headers.Add("X-Requested-With", "curl");

        var response = await client.SendAsync(message);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(1, PingHandler.CallCount);
    }

    // ── IRequest<TResult> ────────────────────────────────────────────────────

    [Fact]
    public async Task Result_request_with_valid_body_returns_200()
    {
        var json = new StringContent("""{"Name":"World"}""", Encoding.UTF8, "application/json");
        var response = await _client!.PostAsync("/GetGreetingRequest", json);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Result_request_returns_json_content_type()
    {
        var json = new StringContent("""{"Name":"World"}""", Encoding.UTF8, "application/json");
        var response = await _client!.PostAsync("/GetGreetingRequest", json);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Result_request_returns_correct_json_body()
    {
        var json = new StringContent("""{"Name":"World"}""", Encoding.UTF8, "application/json");
        var response = await _client!.PostAsync("/GetGreetingRequest", json);

        var body = await response.Content.ReadAsStringAsync();
        var doc = JsonDocument.Parse(body);
        Assert.Equal("Hello, World!", doc.RootElement.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Result_request_with_no_body_and_no_ctor_returns_400()
    {
        var response = await _client!.PostAsync("/GetGreetingRequest", content: null);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Result_request_with_invalid_json_returns_400()
    {
        var badJson = new StringContent("not-json", Encoding.UTF8, "application/json");
        var response = await _client!.PostAsync("/GetGreetingRequest", badJson);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // ── Null result ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Result_request_handler_returning_null_returns_200()
    {
        var json = new StringContent("{}", Encoding.UTF8, "application/json");
        var response = await _client!.PostAsync("/GetNullRequest", json);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Result_request_handler_returning_null_serializes_json_null()
    {
        var json = new StringContent("{}", Encoding.UTF8, "application/json");
        var response = await _client!.PostAsync("/GetNullRequest", json);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal("null", body);
    }

    [Fact]
    public async Task Result_is_written_without_indentation()
    {
        var json = new StringContent("""{"name":"Ada"}""", Encoding.UTF8, "application/json");
        var response = await _client!.PostAsync("/GetGreetingRequest", json);
        Assert.Equal("""{"message":"Hello, Ada!"}""", await response.Content.ReadAsStringAsync());
    }

    // ── Enum serialization ───────────────────────────────────────────────────

    [Fact]
    public async Task Enum_in_result_is_serialized_as_string()
    {
        var json = new StringContent("""{"Color":"Green"}""", Encoding.UTF8, "application/json");
        var response = await _client!.PostAsync("/GetColorRequest", json);

        var body = await response.Content.ReadAsStringAsync();
        var doc = JsonDocument.Parse(body);
        Assert.Equal("Green", doc.RootElement.GetProperty("color").GetString());
    }

    [Fact]
    public async Task Enum_in_result_is_not_serialized_as_number()
    {
        var json = new StringContent("""{"Color":"Blue"}""", Encoding.UTF8, "application/json");
        var response = await _client!.PostAsync("/GetColorRequest", json);

        var body = await response.Content.ReadAsStringAsync();
        var doc = JsonDocument.Parse(body);
        Assert.NotEqual(JsonValueKind.Number, doc.RootElement.GetProperty("color").ValueKind);
    }

    [Fact]
    public async Task Enum_in_request_can_be_deserialized_from_string()
    {
        var json = new StringContent("""{"Color":"Red"}""", Encoding.UTF8, "application/json");
        var response = await _client!.PostAsync("/GetColorRequest", json);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // ── Endpoint discovery ───────────────────────────────────────────────────

    [Fact]
    public async Task Unknown_endpoint_returns_404()
    {
        var response = await _client!.PostAsync("/NonExistentRequest", content: null);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private sealed class NonSeekableStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }
}

// Routing already answers 415 for a body that does not fit the endpoint's Accepts metadata. Without that metadata the
// handler's own check is the one that turns the body away, so removing it fails these tests.
public sealed class ContentTypeWithoutRoutingTests : IAsyncLifetime
{
    private IHost? _host;

    public async ValueTask InitializeAsync()
    {
        _host = await new HostBuilder()
            .ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services =>
                {
                    services.AddRequestHandlers(Assembly.GetExecutingAssembly());
                    services.AddRouting();
                });
                web.Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(endpoints =>
                    {
                        var group = endpoints.MapGroup("");
                        group.MapRequests(Assembly.GetExecutingAssembly());
                        ((Microsoft.AspNetCore.Builder.IEndpointConventionBuilder)group).Finally(endpoint =>
                        {
                            foreach (var accepts in endpoint.Metadata.OfType<Microsoft.AspNetCore.Http.Metadata.IAcceptsMetadata>().ToList())
                                endpoint.Metadata.Remove(accepts);
                        });
                    });
                });
            })
            .StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }
    }

    private async Task<(int Status, string Body)> Send(string path, string? body, string? contentType, bool xRequestedWith)
    {
        var context = await _host!.GetTestServer().SendAsync(c =>
        {
            c.Request.Method = "POST";
            c.Request.Path = path;
            if (xRequestedWith)
                c.Request.Headers["X-Requested-With"] = "XMLHttpRequest";
            if (body is not null)
            {
                var bytes = Encoding.UTF8.GetBytes(body);
                c.Request.Body = new MemoryStream(bytes);
                c.Request.ContentLength = bytes.Length;
            }
            if (contentType is not null)
                c.Request.ContentType = contentType;
        });
        return (context.Response.StatusCode, await new StreamReader(context.Response.Body).ReadToEndAsync());
    }

    [Theory]
    [InlineData("text/plain")]
    [InlineData("application/x-www-form-urlencoded")]
    public async Task Json_in_a_body_of_another_content_type_returns_415_from_the_handler(string contentType)
    {
        var (status, body) = await Send("/DeleteItemRequest", """{"Id":42}""", contentType, xRequestedWith: true);

        Assert.Equal(415, status);
        Assert.Contains("must be JSON", body);
    }

    [Fact]
    public async Task Empty_request_without_content_type_or_header_returns_415_from_the_handler()
    {
        var (status, body) = await Send("/DeleteItemRequest", null, null, xRequestedWith: false);

        Assert.Equal(415, status);
        Assert.Contains("X-Requested-With", body);
    }

    [Fact]
    public async Task Json_body_still_runs_the_handler()
    {
        var (status, _) = await Send("/DeleteItemRequest", """{"Id":42}""", "application/json", xRequestedWith: false);

        Assert.Equal(204, status);
    }
}
