using System.ComponentModel;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;

namespace Kododo.Reiho.AspNetCore.API;

public static class ReihoApiEndpointRouteBuilderExtensions
{
    extension(IEndpointRouteBuilder endpoints)
    {
        /// <summary>
        /// Maps each request type of <paramref name="assembly"/> to a <c>POST</c> endpoint named after it. The result
        /// configures all of them, or one with <c>For&lt;TRequest&gt;()</c>.
        /// </summary>
        public RequestEndpoints MapRequests(Assembly assembly)
        {
            var map = typeof(ReihoApiEndpointRouteBuilderExtensions).GetMethods()
                .First(m => m is { Name: "Map", IsGenericMethodDefinition: true } && m.GetGenericArguments().Length == 1);
            var mapResult = typeof(ReihoApiEndpointRouteBuilderExtensions).GetMethods()
                .First(m => m is { Name: "Map", IsGenericMethodDefinition: true } && m.GetGenericArguments().Length == 2);

            var mapped = new Dictionary<Type, RouteHandlerBuilder>();
            foreach (var (request, result) in RequestType.Find(assembly))
            {
                var generic = result is null ? map.MakeGenericMethod(request) : mapResult.MakeGenericMethod(request, result);
                mapped[request] = (RouteHandlerBuilder)generic.Invoke(null, [endpoints, null])!;
            }

            return new RequestEndpoints(mapped);
        }

        /// <summary>Maps <typeparamref name="TRequest"/> to a <c>POST</c> endpoint, at <paramref name="path"/> or named after it.</summary>
        public RouteHandlerBuilder Map<TRequest>(string? path = null)
            where  TRequest : IRequest
        {
            return endpoints.MapPost(path ?? typeof(TRequest).Name, (HttpContext ctx, CancellationToken ct) =>
                HandleAsync<TRequest>(ctx, ct, async request =>
                {
                    await RequestPipeline.InvokeAsync(Filtered(request!, ctx, ct), async () =>
                    {
                        await ctx.RequestServices.GetRequiredService<IRequestHandler<TRequest>>().HandleAsync(request, ct);
                        return null;
                    });
                    ctx.Response.StatusCode = StatusCodes.Status204NoContent;
                }))
            .WithFileMetadata<TRequest>()
            .WithRequestAttributes<TRequest>()
            .Describe<TRequest>()
            .Produces(StatusCodes.Status204NoContent);
        }

        /// <summary>Maps <typeparamref name="TRequest"/> to a <c>POST</c> endpoint, at <paramref name="path"/> or named after it.</summary>
        public RouteHandlerBuilder Map<TRequest, TResult>(string? path = null)
            where TRequest : IRequest<TResult>
        {
            return endpoints.MapPost(path ?? typeof(TRequest).Name, (HttpContext ctx, CancellationToken ct) =>
                HandleAsync<TRequest>(ctx, ct, async request =>
                {
                    var result = await RequestPipeline.InvokeAsync(Filtered(request!, ctx, ct), async () =>
                        await ctx.RequestServices.GetRequiredService<IRequestHandler<TRequest, TResult>>().HandleAsync(request, ct));
                    if (result is FileResponse file)
                    {
                        await TypedResults.Stream(file.Content, file.ContentType, file.FileName).ExecuteAsync(ctx);
                        return;
                    }
                    ctx.Response.ContentType = "application/json";
                    await JsonSerializer.SerializeAsync(
                        ctx.Response.Body,
                        result,
                        result?.GetType() ?? typeof(object),
                        options: ReihoJson.Options,
                        cancellationToken: ct
                    );
                }))
            .WithFileMetadata<TRequest>()
            .WithRequestAttributes<TRequest>()
            .Describe<TRequest>()
            .ProducesResult<TResult>();
        }

        // Reads and validates the request, runs the handler, and answers errors the caller can act on with problem
        // details; through IProblemDetailsService when the app has AddProblemDetails().
        private static async Task HandleAsync<TRequest>(HttpContext ctx, CancellationToken ct, Func<TRequest, Task> handle)
        {
            var (request, problem) = await ReadRequestAsync<TRequest>(ctx, ct);
            if (problem is not null)
            {
                ReihoTelemetry.LogRejected(ctx.RequestServices, typeof(TRequest), RequestTransport.Http, problem switch
                {
                    ValidationProblem validation => "not valid: " + string.Join(", ", validation.ProblemDetails.Errors.Keys),
                    ProblemHttpResult other => other.ProblemDetails.Detail ?? "the body is not valid",
                    _ => "the body is not valid",
                });
                await problem.ExecuteAsync(ctx);
                return;
            }

            if (RequestValidator.Validate(request!) is { } errors)
            {
                ReihoTelemetry.LogInvalid(ctx.RequestServices, typeof(TRequest), RequestTransport.Http, errors);
                await TypedResults.ValidationProblem(errors).ExecuteAsync(ctx);
                return;
            }

            try
            {
                await handle(request!);
            }
            catch (RequestException e) when (!ctx.Response.HasStarted)
            {
                IResult result = e.Errors is { } fieldErrors
                    ? TypedResults.ValidationProblem(RequestValidator.ByJsonName(fieldErrors))
                    : TypedResults.Problem(detail: e.Message, statusCode: e.StatusCode);
                await result.ExecuteAsync(ctx);
            }
        }

        private static async Task<(TRequest? Request, IResult? Problem)> ReadRequestAsync<TRequest>(HttpContext ctx, CancellationToken ct)
        {
            // A chunked body has no Content-Length, so ask the server whether there is a body at all.
            var hasBody = ctx.Request.ContentLength is > 0
                          || (ctx.Request.ContentLength is null
                              && ctx.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true);

            // Only a request that receives files takes a form, which the endpoint's antiforgery metadata guards. The
            // antiforgery middleware only records its verdict, and the form refuses to be read after a failed one; as
            // for minimal APIs, the endpoint turns the post away, an empty one too. Checked first: after a failed verdict
            // even HasFormContentType throws.
            if (RequestInfo<TRequest>.ReceivesFiles && ctx.Features.Get<IAntiforgeryValidationFeature>() is { IsValid: false })
                return (default, TypedResults.Problem(detail: "The antiforgery token is missing or not valid.", statusCode: StatusCodes.Status400BadRequest));
            var takesForm = RequestInfo<TRequest>.ReceivesFiles && ctx.Request.HasFormContentType;

            // Any other request is JSON. A form, or text/plain, needs no CORS preflight, so a cross-site page could post
            // one with the user's cookies; a JSON content type cannot be sent without a preflight, so the body must say
            // it is JSON. An empty request without a content type needs no preflight either (fetch in no-cors mode,
            // sendBeacon), so it has to carry the JSON content type or an X-Requested-With header, which a cross-site
            // page cannot add without a preflight; curl -X POST takes -H X-Requested-With:curl.
            if (!takesForm)
            {
                if (hasBody || ctx.Request.ContentType is not null)
                {
                    if (!ctx.Request.HasJsonContentType())
                        return (default, NotJson());
                }
                else if (StringValues.IsNullOrEmpty(ctx.Request.Headers.XRequestedWith))
                    return (default, NoHeader());
            }

            if (!hasBody)
            {
                return RequestInfo<TRequest>.HasParameterlessConstructor
                    ? ((TRequest)Activator.CreateInstance(typeof(TRequest))!, null)
                    : (default, BodyRequired());
            }

            if (takesForm)
                return await ReadFormAsync<TRequest>(ctx, ct);

            try
            {
                var request = await JsonSerializer.DeserializeAsync<TRequest>(ctx.Request.Body, ReihoJson.Options, cancellationToken: ct);
                return request is null ? (default, BodyRequired()) : (request, null);
            }
            catch (Exception e) when (e is JsonException or NotSupportedException)
            {
                return (default, InvalidBody(typeof(TRequest), e));
            }
        }

        private static async Task<(TRequest? Request, IResult? Problem)> ReadFormAsync<TRequest>(HttpContext ctx, CancellationToken ct)
        {
            IFormCollection form;
            try
            {
                form = await ctx.Request.ReadFormAsync(ct);
            }
            catch (InvalidDataException)
            {
                return (default, TypedResults.Problem(detail: "The form is not valid.", statusCode: StatusCodes.Status400BadRequest));
            }

            TRequest? request;
            try
            {
                request = RequestFiles.Fields(typeof(TRequest), form).Deserialize<TRequest>(ReihoJson.Options);
            }
            catch (Exception e) when (e is JsonException or NotSupportedException)
            {
                return (default, InvalidBody(typeof(TRequest), e));
            }
            if (request is null)
                return (default, BodyRequired());

            RequestFiles.SetFiles(request, form.Files);
            return (request, null);
        }

    }

    private static RequestFilterContext Filtered(object request, HttpContext ctx, CancellationToken ct) =>
        new(request, RequestTransport.Http, ctx.RequestServices, ctx, ct);

    // A new result each time: the problem details service adds to the ProblemDetails it writes, e.g. a trace id.
    private static IResult BodyRequired() =>
        TypedResults.Problem(detail: "A JSON body is required for this request.", statusCode: StatusCodes.Status400BadRequest);

    private static IResult NotJson() =>
        TypedResults.Problem(detail: "The request body must be JSON, sent with Content-Type: application/json.",
            statusCode: StatusCodes.Status415UnsupportedMediaType);

    private static IResult NoHeader() =>
        TypedResults.Problem(detail: "An empty request needs Content-Type: application/json or an X-Requested-With header.",
            statusCode: StatusCodes.Status415UnsupportedMediaType);

    // The path names the field when the JSON is well formed but a value does not fit, or the request has no such field;
    // the message is not returned, as it names .NET types.
    private static IResult InvalidBody(Type requestType, Exception e) =>
        e is JsonException { Path: { Length: > 2 } path } && path.StartsWith("$.")
            ? TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                [path[2..]] = [HasField(requestType, path[2..]) ? "The value is not valid." : "The request has no such field."],
            })
            : TypedResults.Problem(detail: "The request body is not valid JSON for this request.", statusCode: StatusCodes.Status400BadRequest);

    // Follows a JSON path such as "lines[1].product" through the request's properties, and collections' items.
    private static bool HasField(Type type, string path)
    {
        foreach (var segment in path.Split('.'))
        {
            var name = segment.Split('[')[0];
            var property = type.GetProperties().FirstOrDefault(p =>
                string.Equals(RequestValidator.JsonName(p), name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            if (property is null)
                return false;
            type = property.PropertyType;
            if (segment.Contains('['))
                type = type.IsArray ? type.GetElementType()! : type.GetGenericArguments().LastOrDefault() ?? typeof(object);
        }
        return true;
    }

    // Minimal APIs require an antiforgery token for form posts; so does a request that receives files, unless it says
    // otherwise with [RequireAntiforgeryToken(false)], which, as a request attribute added later, takes precedence.
    private static RouteHandlerBuilder WithFileMetadata<TRequest>(this RouteHandlerBuilder builder) =>
        // RequestFiles itself rather than RequestInfo: a file property it cannot set fails here, at startup, with its own
        // message instead of a TypeInitializationException.
        RequestFiles.Of(typeof(TRequest)).Length > 0 ? builder.WithMetadata(new RequireAntiforgeryTokenAttribute()) : builder;

    private static RouteHandlerBuilder ProducesResult<TResult>(this RouteHandlerBuilder builder) =>
        typeof(FileResponse).IsAssignableFrom(typeof(TResult))
            ? builder.Produces(StatusCodes.Status200OK, typeof(Stream), "application/octet-stream")
            : builder.Produces<TResult>(StatusCodes.Status200OK, "application/json");

    // The handler reads the body itself, so tell ApiExplorer and OpenAPI what the endpoint takes and returns.
    private static RouteHandlerBuilder Describe<TRequest>(this RouteHandlerBuilder builder)
    {
        var form = RequestInfo<TRequest>.ReceivesFiles;
        builder
            .Accepts(typeof(TRequest), isOptional: RequestInfo<TRequest>.HasParameterlessConstructor,
                form ? "multipart/form-data" : "application/json")
            .ProducesValidationProblem();
        if (typeof(TRequest).GetCustomAttribute<DescriptionAttribute>()?.Description is { } description)
            builder.WithSummary(description);
        // Named after the full route, group prefix included, which is only known when the endpoint is built. The route
        // is unique, so the name is too, even for requests of the same name mapped by several libraries.
        builder.Add(endpoint =>
        {
            if (endpoint is not RouteEndpointBuilder { RoutePattern: var pattern } || endpoint.Metadata.OfType<IEndpointNameMetadata>().Any())
                return;
            // Both, as WithName adds them: ApiExplorer reads the route name, link generation the endpoint name.
            var name = NameOf(pattern);
            endpoint.Metadata.Add(new EndpointNameMetadata(name));
            endpoint.Metadata.Add(new RouteNameMetadata(name));
        });
        return builder;
    }

    /// <summary>The route as an identifier: <c>/api/log-way/GetSources</c> → <c>Api_LogWay_GetSources</c>.</summary>
    internal static string NameOf(RoutePattern pattern)
    {
        var segments = pattern.PathSegments.Select(segment =>
        {
            var name = new StringBuilder();
            foreach (var part in segment.Parts)
            {
                var text = part switch
                {
                    RoutePatternLiteralPart literal => literal.Content,
                    RoutePatternParameterPart parameter => parameter.Name,
                    _ => "",
                };
                var upper = true;
                foreach (var c in text)
                {
                    if (!char.IsLetterOrDigit(c))
                    {
                        upper = true;
                        continue;
                    }
                    name.Append(upper ? char.ToUpperInvariant(c) : c);
                    upper = false;
                }
            }
            return name.ToString();
        });
        return string.Join("_", segments.Where(s => s.Length > 0));
    }

    // The request's attributes, e.g. [Authorize], [AllowAnonymous] or [EnableRateLimiting], apply to its endpoint as
    // they would on a controller action; inherited ones too, so a base request can carry them for all derived requests.
    private static RouteHandlerBuilder WithRequestAttributes<TRequest>(this RouteHandlerBuilder builder) =>
        builder.WithMetadata(typeof(TRequest).GetCustomAttributes(inherit: true));

    // What each request needs to know of its type, looked up once rather than on every call.
    private static class RequestInfo<TRequest>
    {
        public static readonly bool HasParameterlessConstructor = typeof(TRequest).GetConstructor(Type.EmptyTypes) != null;

        public static readonly bool ReceivesFiles = RequestFiles.Of(typeof(TRequest)).Length > 0;
    }
}
