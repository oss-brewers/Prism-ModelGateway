using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Prism.Gateway.Server;

/// <summary>Maps the model routes of Prism Gateway on a host's ASP.NET Core application (GW-SRV-1, design 07, section 7). Each route builds a
/// <see cref="ModelRequest"/> and calls <see cref="IModelGateway"/>: there is no path around the pipeline.</summary>
public static class PrismGatewayEndpoints
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>Maps <c>POST /v1/chat/completions</c>, <c>POST /v1/embeddings</c> and <c>GET /v1/models</c>.</summary>
    /// <param name="endpoints">The application.</param>
    /// <param name="configure">Changes to the options, over <c>Prism:Gateway:Server</c>.</param>
    /// <returns>The group, so that the host can require its authorisation policy.</returns>
    public static RouteGroupBuilder MapPrismGateway(this IEndpointRouteBuilder endpoints, Action<PrismGatewayServerOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var options = new PrismGatewayServerOptions();
        endpoints.ServiceProvider.GetService<IConfiguration>()?.GetSection(PrismGatewayServerOptions.SectionName).Bind(options);
        configure?.Invoke(options);
        var server = new ModelRoutes(options);
        var group = endpoints.MapGroup("/v1").WithTags("Models");
        // Mapped as delegates, not request delegates, so that the endpoints carry the metadata the published OpenAPI document is made from.
        group.MapPost("/chat/completions", (Func<HttpContext, Task>)server.ChatAsync)
            .WithName("CreateChatCompletion").WithSummary("A chat completion, streamed as server-sent events when the request asks for it.")
            .Accepts<JsonElement>("application/json").Produces<JsonElement>(StatusCodes.Status200OK, "application/json", "text/event-stream");
        group.MapPost("/embeddings", (Func<HttpContext, Task>)server.EmbeddingsAsync)
            .WithName("CreateEmbeddings").WithSummary("Embeddings of one input or a list of inputs.")
            .Accepts<JsonElement>("application/json").Produces<JsonElement>(StatusCodes.Status200OK, "application/json");
        group.MapGet("/models", (Func<HttpContext, Task>)server.ModelsAsync)
            .WithName("ListModels").WithSummary("The models the caller's tenant may use.")
            .Produces<JsonElement>(StatusCodes.Status200OK, "application/json");
        return group;
    }

    internal sealed class ModelRoutes(PrismGatewayServerOptions options)
    {
        private readonly ConcurrentDictionary<string, int> _streams = new(StringComparer.Ordinal);

        public async Task ChatAsync(HttpContext context)
        {
            var caller = Caller(context);
            if (caller is null)
            {
                await Unauthorized(context);
                return;
            }

            try
            {
                var body = await ReadBodyAsync(context);
                if (body is null)
                {
                    return;
                }

                var wire = OpenAiWireMapper.ReadChat(body.Value);
                var gateway = context.RequestServices.GetRequiredService<IModelGateway>();
                var chat = await gateway.GetChatClientAsync(Request(context, caller.Value, wire.Model), context.RequestAborted);
                var created = OpenAiWireMapper.UnixSeconds(context.RequestServices.GetService<TimeProvider>()?.GetUtcNow() ?? TimeProvider.System.GetUtcNow());
                if (!wire.Stream)
                {
                    var response = await chat.GetResponseAsync(wire.Messages, wire.Options, context.RequestAborted);
                    if (response.GetGatewayUsage() is { } usage)
                    {
                        context.Response.Headers["X-Prism-Usage"] = JsonSerializer.Serialize(usage, Web);
                    }

                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync(OpenAiWireMapper.WriteChat(response, wire.Model, created).ToJsonString(), context.RequestAborted);
                    return;
                }

                await StreamAsync(context, caller.Value, chat, wire, created);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                // the client went away: the call was cancelled with it
            }
            catch (Exception ex) when (ex is ModelException or WireFormatException or ArgumentException or JsonException or FormatException)
            {
                await GatewayHttpErrors.TryWriteAsync(context, ex);
            }
        }

        public async Task EmbeddingsAsync(HttpContext context)
        {
            var caller = Caller(context);
            if (caller is null)
            {
                await Unauthorized(context);
                return;
            }

            try
            {
                var body = await ReadBodyAsync(context);
                if (body is null)
                {
                    return;
                }

                var wire = OpenAiWireMapper.ReadEmbeddings(body.Value);
                var gateway = context.RequestServices.GetRequiredService<IModelGateway>();
                var generator = await gateway.GetEmbeddingGeneratorAsync(Request(context, caller.Value, wire.Model), context.RequestAborted);
                var result = await generator.GenerateAsync(wire.Inputs, new EmbeddingGenerationOptions { Dimensions = wire.Dimensions }, context.RequestAborted);
                if (result.GetGatewayUsage() is { } usage)
                {
                    context.Response.Headers["X-Prism-Usage"] = JsonSerializer.Serialize(usage, Web);
                }

                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(OpenAiWireMapper.WriteEmbeddings(result, wire.Model, wire.Base64).ToJsonString(), context.RequestAborted);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (ex is ModelException or WireFormatException or ArgumentException or JsonException or FormatException)
            {
                await GatewayHttpErrors.TryWriteAsync(context, ex);
            }
        }

        public async Task ModelsAsync(HttpContext context)
        {
            var caller = Caller(context);
            if (caller is null)
            {
                await Unauthorized(context);
                return;
            }

            var services = context.RequestServices;
            var catalogue = services.GetRequiredService<IModelCatalogue>();
            var connections = services.GetService<IConfiguration>()?.GetSection("Prism:Gateway:Connections").GetChildren().Select(c => c.Key) ?? [];
            connections = connections.Concat(services.GetServices<DefaultConnectionRegistration>().Select(d => d.Name)).Distinct(StringComparer.Ordinal);
            var data = new JsonArray();
            foreach (var connection in connections)
            {
                try
                {
                    foreach (var model in await catalogue.ListModelsAsync(caller.Value.Tenant, connection, context.RequestAborted))
                    {
                        data.Add(new JsonObject { ["id"] = model.Reference.ToString(), ["object"] = "model", ["created"] = 0, ["owned_by"] = connection });
                    }
                }
                catch (ModelException)
                {
                    // a connection the tenant may not use lists nothing, as an unknown one does
                }
            }

            foreach (var alias in options.ModelAliases.Keys)
            {
                data.Add(new JsonObject { ["id"] = alias, ["object"] = "model", ["created"] = 0, ["owned_by"] = "alias" });
            }

            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(new JsonObject { ["object"] = "list", ["data"] = data }.ToJsonString(), context.RequestAborted);
        }

        private async Task StreamAsync(HttpContext context, (string Tenant, string Subject) caller, IChatClient chat, WireChatRequest wire, long created)
        {
            var key = caller.Tenant + "\0" + caller.Subject;
            if (_streams.AddOrUpdate(key, 1, (_, n) => n + 1) > options.MaxConcurrentStreamsPerCaller)
            {
                _streams.AddOrUpdate(key, 0, (_, n) => n - 1);
                await GatewayHttpErrors.WriteAsync(context, StatusCodes.Status429TooManyRequests, GatewayErrorCodes.RateLimited,
                    $"At most {options.MaxConcurrentStreamsPerCaller} streams may be open for one caller.", true, TimeSpan.FromSeconds(1));
                return;
            }

            try
            {
                var id = "chatcmpl-" + Guid.NewGuid().ToString("N");
                UsageDetails? usage = null;
                ModelCallUsage? gatewayUsage = null;
                var toolIndex = 0;
                var enumerator = chat.GetStreamingResponseAsync(wire.Messages, wire.Options, context.RequestAborted).GetAsyncEnumerator(context.RequestAborted);
                try
                {
                    // The first update decides the status: a refusal before it is an ordinary error response.
                    var hasFirst = await enumerator.MoveNextAsync();
                    context.Response.ContentType = "text/event-stream";
                    context.Response.Headers.CacheControl = "no-cache";
                    var more = hasFirst;
                    while (more)
                    {
                        var update = enumerator.Current;
                        foreach (var u in update.Contents.OfType<UsageContent>())
                        {
                            usage ??= new UsageDetails();
                            usage.Add(u.Details);
                        }

                        gatewayUsage ??= update.GetGatewayUsage();
                        var chunk = OpenAiWireMapper.WriteChunk(update, id, wire.Model, created, ref toolIndex);
                        if (chunk is not null)
                        {
                            await WriteEventAsync(context, chunk.ToJsonString());
                        }

                        try
                        {
                            more = await enumerator.MoveNextAsync();
                        }
                        catch (ModelException ex)
                        {
                            // After the first update the status is sent: the error is the stream's last event.
                            await WriteEventAsync(context, GatewayHttpErrors.Body(ex.Code, ex.Message, ex.Retryable).ToJsonString());
                            return;
                        }
                    }
                }
                finally
                {
                    await enumerator.DisposeAsync();
                }

                var final = new JsonObject { ["id"] = id, ["object"] = "chat.completion.chunk", ["created"] = created, ["model"] = wire.Model, ["choices"] = new JsonArray(), ["usage"] = OpenAiWireMapper.Usage(usage ?? new UsageDetails()) };
                if (gatewayUsage is not null)
                {
                    final["prism_usage"] = JsonSerializer.SerializeToNode(gatewayUsage, Web);
                }

                await WriteEventAsync(context, final.ToJsonString());
                await context.Response.WriteAsync("data: [DONE]\n\n", context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
            }
            finally
            {
                _streams.AddOrUpdate(key, 0, (_, n) => n - 1);
            }
        }

        private static async Task WriteEventAsync(HttpContext context, string json)
        {
            await context.Response.WriteAsync("data: " + json + "\n\n", context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
        }

        private ModelRequest Request(HttpContext context, (string Tenant, string Subject) caller, string model)
        {
            var headers = context.Request.Headers;
            var feature = options.AllowFeatureHeader && Header(headers, "X-Prism-Feature") is { } f ? f : options.DefaultFeature;
            var lane = string.Equals(Header(headers, "X-Prism-Lane"), "background", StringComparison.OrdinalIgnoreCase) ? ModelLane.Background : ModelLane.Interactive;
            DateTimeOffset? deadline = null;
            if (Header(headers, "X-Prism-Timeout-Ms") is { } timeout)
            {
                if (!long.TryParse(timeout, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms) || ms <= 0)
                {
                    throw new WireFormatException("The header X-Prism-Timeout-Ms must be a positive number of milliseconds.");
                }

                var now = context.RequestServices.GetService<TimeProvider>()?.GetUtcNow() ?? TimeProvider.System.GetUtcNow();
                deadline = now + TimeSpan.FromMilliseconds(Math.Min(ms, options.MaxTimeout.TotalMilliseconds));
            }

            return new ModelRequest
            {
                Tenant = caller.Tenant,
                Target = Target(model),
                Use = new ModelUse(feature)
                {
                    Lane = lane,
                    Tags = new ModelCallTags { RunId = Header(headers, "X-Prism-Run-Id"), SessionId = Header(headers, "X-Prism-Session-Id"), UserId = caller.Subject },
                },
                Deadline = deadline,
            };
        }

        /// <summary>The model field: a model reference, <c>route:&lt;name&gt;</c>, or an alias.</summary>
        private ModelTarget Target(string model)
        {
            if (options.ModelAliases.TryGetValue(model, out var aliased))
            {
                model = aliased;
            }

            if (model.StartsWith("route:", StringComparison.Ordinal))
            {
                return new ModelTarget.Route(model["route:".Length..]);
            }

            return ModelRef.TryParse(model, out var reference)
                ? reference
                : throw new ModelUnknownException(GatewayErrorCodes.ModelUnknown, $"The model '{model}' is not a model reference, a route or an alias.");
        }

        private async Task<JsonElement?> ReadBodyAsync(HttpContext context)
        {
            if (context.Request.ContentLength > options.MaxRequestBytes)
            {
                await TooLarge(context);
                return null;
            }

            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await context.Request.Body.ReadAsync(chunk, context.RequestAborted)) > 0)
            {
                if (buffer.Length + read > options.MaxRequestBytes)
                {
                    await TooLarge(context);
                    return null;
                }

                buffer.Write(chunk, 0, read);
            }

            using var document = JsonDocument.Parse(buffer.ToArray());
            return document.RootElement.Clone();
        }

        private Task TooLarge(HttpContext context) => GatewayHttpErrors.WriteAsync(context, StatusCodes.Status413PayloadTooLarge, GatewayErrorCodes.BadRequest,
            $"The request body is larger than {options.MaxRequestBytes} bytes.", false);

        private static (string Tenant, string Subject)? Caller(HttpContext context)
        {
            var user = context.User;
            if (user.Identity?.IsAuthenticated != true)
            {
                return null;
            }

            var tenant = context.RequestServices.GetService<ITenantFromPrincipal>()?.GetTenant(user);
            if (string.IsNullOrEmpty(tenant))
            {
                return null;
            }

            var subject = user.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? user.FindFirst("sub")?.Value ?? user.Identity.Name ?? "anonymous";
            return (tenant, subject.Length > ModelCallTags.MaxValueLength ? subject[..ModelCallTags.MaxValueLength] : subject);
        }

        private static Task Unauthorized(HttpContext context) => GatewayHttpErrors.WriteAsync(context, StatusCodes.Status401Unauthorized, "gateway.unauthenticated",
            "The request carries no credential that names a tenant.", false);

        private static string? Header(IHeaderDictionary headers, string name) =>
            headers.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value.ToString()[..Math.Min(value.ToString().Length, ModelCallTags.MaxValueLength)] : null;
    }
}
