using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using OpenAI;
using OpenAI.Chat;
using Prism.Gateway.Management;
using Prism.Gateway.Testing;

namespace Prism.Gateway.Server.Tests;

internal static class Wire
{
    public static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    public static object Chat(string model = "scripted/chat-1", bool stream = false, object? extra = null) =>
        new { model, stream, messages = new object[] { new { role = "user", content = "hi" } } };

    public static async Task<JsonNode> BodyAsync(HttpResponseMessage response) => JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
}

[Trait("Category", "Component")]
public sealed class ServerChatRouteTests
{
    [Fact]
    public async Task A_whole_response_in_the_wire_form_with_the_usage_in_the_body_and_the_gateways_usage_in_the_header()
    {
        await using var server = await ServerFixture.StartAsync(p => p.AddChatModel("chat-1").Enqueue(ScriptedResponse.WithText("hello", 7, 3)));
        var response = await server.ClientFor("tenant-a").PostAsync("/v1/chat/completions", Wire.Json(Wire.Chat()));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await Wire.BodyAsync(response);
        body["object"]!.GetValue<string>().Should().Be("chat.completion");
        body["choices"]![0]!["message"]!["content"]!.GetValue<string>().Should().Be("hello");
        body["usage"]!["prompt_tokens"]!.GetValue<long>().Should().Be(7);
        JsonNode.Parse(response.Headers.GetValues("X-Prism-Usage").Single())!["attempts"]!.GetValue<int>().Should().Be(1);
    }

    [Fact]
    public async Task A_stream_in_the_wire_form_ends_with_the_usage_and_done()
    {
        await using var server = await ServerFixture.StartAsync(p => p.AddChatModel("chat-1").Enqueue(ScriptedResponse.WithText("hello world", 4, 2)));
        var response = await server.ClientFor("tenant-a").PostAsync("/v1/chat/completions", Wire.Json(Wire.Chat(stream: true)));
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/event-stream");
        var events = (await response.Content.ReadAsStringAsync()).Split("\n\n", StringSplitOptions.RemoveEmptyEntries).Select(e => e["data: ".Length..]).ToList();
        events[^1].Should().Be("[DONE]");
        var usage = JsonNode.Parse(events[^2])!;
        usage["usage"]!["completion_tokens"]!.GetValue<long>().Should().Be(2);
        usage["prism_usage"].Should().NotBeNull();
        string.Concat(events.Take(events.Count - 2).Select(e => JsonNode.Parse(e)!["choices"]![0]!["delta"]!["content"]?.GetValue<string>())).Should().Be("hello world");
    }

    [Fact]
    public async Task Tools_a_tool_choice_and_json_schema_round_trip()
    {
        await using var server = await ServerFixture.StartAsync(p => p.AddChatModel("chat-1").Enqueue(ScriptedResponse.WithToolCall("lookup", new Dictionary<string, object?> { ["q"] = "x" }, "call_7")));
        var request = new
        {
            model = "scripted/chat-1",
            messages = new object[] { new { role = "user", content = new object[] { new { type = "text", text = "find" }, new { type = "image_url", image_url = new { url = "data:image/png;base64,AAAA" } } } } },
            tools = new object[] { new { type = "function", function = new { name = "lookup", description = "Looks up", parameters = new { type = "object", properties = new { q = new { type = "string" } } } } } },
            tool_choice = "required",
            response_format = new { type = "json_schema", json_schema = new { name = "s", schema = new { type = "object" } } },
            temperature = 0.2,
            max_tokens = 50,
        };
        var body = await Wire.BodyAsync(await server.ClientFor("tenant-a").PostAsync("/v1/chat/completions", Wire.Json(request)));
        body["choices"]![0]!["finish_reason"]!.GetValue<string>().Should().Be("tool_calls");
        var call = body["choices"]![0]!["message"]!["tool_calls"]![0]!;
        (call["id"]!.GetValue<string>(), call["function"]!["name"]!.GetValue<string>()).Should().Be(("call_7", "lookup"));
        var sent = server.Provider.ChatClient("chat-1").Requests.Single();
        sent.Options!.Tools!.Single().Name.Should().Be("lookup");
        sent.Options.ToolMode.Should().Be(ChatToolMode.RequireAny);
        sent.Options.ResponseFormat.Should().BeOfType<ChatResponseFormatJson>();
        (sent.Options.Temperature, sent.Options.MaxOutputTokens).Should().Be((0.2f, 50));
        sent.Messages.Single().Contents.OfType<DataContent>().Should().ContainSingle();
    }

    [Theory]
    [InlineData("scripted/missing", 404, "model.unknown")]
    [InlineData("nonsense", 404, "model.unknown")]
    public async Task Each_error_code_with_its_status(string model, int status, string code)
    {
        await using var server = await ServerFixture.StartAsync(p => p.AddChatModel("chat-1"));
        var response = await server.ClientFor("tenant-a").PostAsync("/v1/chat/completions", Wire.Json(Wire.Chat(model)));
        ((int)response.StatusCode).Should().Be(status);
        var error = (await Wire.BodyAsync(response))["error"]!;
        error["code"]!.GetValue<string>().Should().Be(code);
        error["retryable"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public async Task A_refusal_for_load_is_429_with_retry_after_and_a_request_above_the_size_limit_is_refused()
    {
        await using var server = await ServerFixture.StartAsync(p => p.AddChatModel("chat-1"), o => o.MaxRequestBytes = 2000);
        await server.App.Services.GetRequiredService<Prism.Gateway.Storage.IQuotaStore>().SetLimitsAsync("tenant-q", new TenantQuotas { TokensPerDay = 0 }, "op", default);
        var refused = await server.ClientFor("tenant-q").PostAsync("/v1/chat/completions", Wire.Json(Wire.Chat()));
        refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        refused.Headers.RetryAfter!.Delta.Should().BeGreaterThan(TimeSpan.Zero);
        var error = (await Wire.BodyAsync(refused))["error"]!;
        (error["code"]!.GetValue<string>(), error["retryable"]!.GetValue<bool>()).Should().Be(("quota.exceeded", true));
        var big = new { model = "scripted/chat-1", messages = new object[] { new { role = "user", content = new string('x', 5000) } } };
        (await server.ClientFor("tenant-a").PostAsync("/v1/chat/completions", Wire.Json(big))).StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
    }

    [Fact]
    public async Task A_client_that_disconnects_cancels_the_provider_call()
    {
        await using var server = await ServerFixture.StartAsync(p => p.AddChatModel("chat-1").Enqueue(new ScriptedResponse { Text = "late", Delay = TimeSpan.FromSeconds(30) }));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var act = () => server.ClientFor("tenant-a").PostAsync("/v1/chat/completions", Wire.Json(Wire.Chat()), cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}

[Trait("Category", "Component")]
public sealed class ServerEmbeddingRouteTests
{
    [Fact]
    public async Task One_and_many_inputs_in_both_encodings_with_the_dimensions_option()
    {
        await using var server = await ServerFixture.StartAsync(p => p.AddEmbeddingModel("embed-1", 8));
        var single = await Wire.BodyAsync(await server.ClientFor("tenant-a").PostAsync("/v1/embeddings", Wire.Json(new { model = "scripted/embed-1", input = "one" })));
        single["data"]!.AsArray().Should().ContainSingle();
        single["data"]![0]!["embedding"]!.AsArray().Count.Should().Be(8);
        var many = await Wire.BodyAsync(await server.ClientFor("tenant-a").PostAsync("/v1/embeddings",
            Wire.Json(new { model = "scripted/embed-1", input = new[] { "a", "b", "c" }, encoding_format = "base64", dimensions = 8 })));
        many["data"]!.AsArray().Count.Should().Be(3);
        Convert.FromBase64String(many["data"]![2]!["embedding"]!.GetValue<string>()).Length.Should().Be(8 * 4);
    }

    [Fact]
    public async Task Errors_are_in_the_wire_form()
    {
        await using var server = await ServerFixture.StartAsync(p => p.AddEmbeddingModel("embed-1", 8));
        var response = await server.ClientFor("tenant-a").PostAsync("/v1/embeddings", Wire.Json(new { model = "scripted/embed-1", input = "x", dimensions = 3 }));
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Wire.BodyAsync(response))["error"]!["code"]!.GetValue<string>().Should().Be("model.capability_missing");
        (await server.ClientFor("tenant-a").PostAsync("/v1/embeddings", Wire.Json(new { model = "scripted/embed-1" }))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}

[Trait("Category", "Component")]
public sealed class OpenAiClientCompatibilityTests
{
    private static OpenAIClient Client(ServerFixture server, string tenant)
    {
        var http = server.ClientFor(tenant);
        return new OpenAIClient(new ApiKeyCredential("unused-by-the-test-scheme"), new OpenAIClientOptions
        {
            Endpoint = new Uri(server.Client.BaseAddress!, "/v1"),
            Transport = new HttpClientPipelineTransport(http),
            RetryPolicy = new ClientRetryPolicy(0),
        });
    }

    [Fact]
    public async Task The_vendors_client_completes_a_chat_call_and_an_embedding_call()
    {
        await using var server = await ServerFixture.StartAsync(p => { p.AddChatModel("chat-1").Enqueue(ScriptedResponse.WithText("Hello from the gateway", 5, 4)); p.AddEmbeddingModel("embed-1", 8); });
        var client = Client(server, "tenant-a");
        ChatCompletion completion = await client.GetChatClient("scripted/chat-1").CompleteChatAsync([new UserChatMessage("hi")]);
        completion.Content[0].Text.Should().Be("Hello from the gateway");
        completion.Usage.OutputTokenCount.Should().Be(4);
        var embedding = await client.GetEmbeddingClient("scripted/embed-1").GenerateEmbeddingAsync("text");
        embedding.Value.ToFloats().Length.Should().Be(8);
    }

    [Fact]
    public async Task The_vendors_client_completes_a_streamed_chat_call_with_a_tool_call()
    {
        await using var server = await ServerFixture.StartAsync(p => p.AddChatModel("chat-1").Enqueue(ScriptedResponse.WithToolCall("lookup", new Dictionary<string, object?> { ["q"] = "weather" }, "call_1")));
        var chat = Client(server, "tenant-a").GetChatClient("scripted/chat-1").AsIChatClient();
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in chat.GetStreamingResponseAsync("weather?", new ChatOptions { Tools = [AIFunctionFactory.Create((string q) => q, "lookup")] }))
        {
            updates.Add(update);
        }

        var call = updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>().Should().ContainSingle().Which;
        (call.Name, call.CallId).Should().Be(("lookup", "call_1"));
        updates.SelectMany(u => u.Contents).OfType<UsageContent>().Should().NotBeEmpty();
    }

    [Fact]
    public async Task Quotas_apply_as_for_a_library_call()
    {
        await using var server = await ServerFixture.StartAsync(p => p.AddChatModel("chat-1").Enqueue(new ScriptedResponse { Text = "ok", Repeat = true }));
        await server.App.Services.GetRequiredService<Prism.Gateway.Storage.IQuotaStore>().SetLimitsAsync("tenant-q", new TenantQuotas { TokensPerDay = 0 }, "op", default);
        var thrown = await Record.ExceptionAsync(() => Client(server, "tenant-q").GetChatClient("scripted/chat-1").CompleteChatAsync([new UserChatMessage("hi")]));
        thrown.Should().BeOfType<ClientResultException>().Which.Status.Should().Be(429);
    }
}

[Trait("Category", "Component")]
public sealed class ServerTenantResolutionTests
{
    [Fact]
    public async Task The_tenant_comes_from_the_credential_and_a_tenant_named_in_a_header_or_the_body_is_ignored()
    {
        await using var server = await ServerFixture.StartAsync(p => p.AddChatModel("chat-1").Enqueue(ScriptedResponse.WithText("ok")));
        var client = server.ClientFor("tenant-a");
        client.DefaultRequestHeaders.Add("X-Prism-Tenant", "tenant-evil");
        var request = new { model = "scripted/chat-1", tenant = "tenant-evil", messages = new object[] { new { role = "user", content = "hi" } } };
        (await client.PostAsync("/v1/chat/completions", Wire.Json(request))).StatusCode.Should().Be(HttpStatusCode.OK);
        await server.App.Services.GetRequiredService<Prism.Gateway.Usage.IUsageRecorder>().FlushAsync(default);
        var ledger = server.App.Services.GetRequiredService<Prism.Gateway.Storage.IUsageLedger>();
        var all = new Prism.Gateway.Usage.UsageQuery(new Prism.Gateway.Usage.UsageFilter { From = DateTimeOffset.MinValue, To = DateTimeOffset.MaxValue });
        (await ledger.QueryAsync("tenant-a", all, default)).Records.Should().ContainSingle().Which.Tags.UserId.Should().Be("user-1");
        (await ledger.QueryAsync("tenant-evil", all, default)).Records.Should().BeEmpty();
    }

    [Fact]
    public async Task An_unauthenticated_request_is_401()
    {
        await using var server = await ServerFixture.StartAsync(p => p.AddChatModel("chat-1"));
        (await server.Client.PostAsync("/v1/chat/completions", Wire.Json(Wire.Chat()))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await server.Client.GetAsync("/v1/models")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_caller_of_one_tenant_cannot_list_or_use_another_tenants_models()
    {
        await using var server = await ServerFixture.StartAsync(p => { p.AddChatModel("chat-1"); p.AddChatModel("chat-2"); });
        await server.App.Services.GetRequiredService<Prism.Gateway.Storage.ITenantSettingsStore>()
            .UpdateAsync("tenant-a", new TenantModelSettings { PermittedModels = ["scripted/chat-1"] }, 0, "op", default);
        var models = await Wire.BodyAsync(await server.ClientFor("tenant-a").GetAsync("/v1/models"));
        models["data"]!.AsArray().Select(m => m!["id"]!.GetValue<string>()).Should().Equal("scripted/chat-1");
        var refused = await server.ClientFor("tenant-a").PostAsync("/v1/chat/completions", Wire.Json(Wire.Chat("scripted/chat-2")));
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}

[Trait("Category", "Component")]
public sealed class ServerManagementRouteTests
{
    [Fact]
    public async Task Settings_are_read_and_updated_with_If_Match_and_a_stale_If_Match_is_412()
    {
        await using var server = await ServerFixture.StartAsync(grants: [.. GatewayPermissions.All]);
        var client = server.ClientFor("operator-tenant", "operator");
        var put = new HttpRequestMessage(HttpMethod.Put, "/manage/tenants/tenant-a/settings") { Content = new StringContent("""{"capture_content":true}""", Encoding.UTF8, "application/json") };
        put.Headers.IfMatch.Add(new System.Net.Http.Headers.EntityTagHeaderValue("\"0\""));
        (await client.SendAsync(put)).StatusCode.Should().Be(HttpStatusCode.OK);
        var get = await client.GetAsync("/manage/tenants/tenant-a/settings");
        get.Headers.ETag!.Tag.Should().Be("\"1\"");
        (await Wire.BodyAsync(get))["settings"]!["capture_content"]!.GetValue<bool>().Should().BeTrue();
        var stale = new HttpRequestMessage(HttpMethod.Put, "/manage/tenants/tenant-a/settings") { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        stale.Headers.IfMatch.Add(new System.Net.Http.Headers.EntityTagHeaderValue("\"0\""));
        (await client.SendAsync(stale)).StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);
    }

    [Fact]
    public async Task Each_route_is_refused_with_403_without_its_permission()
    {
        await using var server = await ServerFixture.StartAsync();
        var client = server.ClientFor("t", "operator");
        foreach (var (method, path) in new[]
                 {
                     (HttpMethod.Get, "/manage/tenants/tenant-a/settings"), (HttpMethod.Get, "/manage/tenants/tenant-a/quotas"),
                     (HttpMethod.Post, "/manage/tenants/tenant-a/connections/scripted/check"), (HttpMethod.Get, "/manage/tenants/tenant-a/usage"),
                     (HttpMethod.Get, "/manage/tenants/tenant-a/usage/sums"), (HttpMethod.Get, "/manage/usage/sums"),
                     (HttpMethod.Post, "/manage/tenants/tenant-a/export"), (HttpMethod.Delete, "/manage/tenants/tenant-a"),
                 })
        {
            var response = await client.SendAsync(new HttpRequestMessage(method, path));
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden, path);
            (await Wire.BodyAsync(response))["error"]!["code"]!.GetValue<string>().Should().Be("gateway.forbidden");
        }
    }

    [Fact]
    public async Task Each_route_calls_its_member()
    {
        await using var server = await ServerFixture.StartAsync(p => p.AddChatModel("chat-1").Enqueue(ScriptedResponse.WithText("ok")), grants: [.. GatewayPermissions.All]);
        await server.ClientFor("tenant-a").PostAsync("/v1/chat/completions", Wire.Json(Wire.Chat()));
        var client = server.ClientFor("t", "operator");
        (await client.PutAsync("/manage/tenants/tenant-a/quotas", Wire.Json(new { tokensPerDay = 1000 }))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Wire.BodyAsync(await client.GetAsync("/manage/tenants/tenant-a/quotas")))["limits"]!["tokensPerDay"]!.GetValue<long>().Should().Be(1000);
        (await Wire.BodyAsync(await client.PostAsync("/manage/tenants/tenant-a/connections/scripted/check", null)))["authenticated"]!.GetValue<bool>().Should().BeTrue();
        await server.App.Services.GetRequiredService<Prism.Gateway.Usage.IUsageRecorder>().FlushAsync(default);
        (await Wire.BodyAsync(await client.GetAsync("/manage/tenants/tenant-a/usage")))["records"]!.AsArray().Should().ContainSingle();
        (await Wire.BodyAsync(await client.GetAsync("/manage/tenants/tenant-a/usage/sums?groupBy=model"))).AsArray().Should().ContainSingle();
        (await Wire.BodyAsync(await client.GetAsync("/manage/usage/sums?groupBy=tenant"))).AsArray().Should().ContainSingle();
        var export = await client.PostAsync("/manage/tenants/tenant-a/export", null);
        export.Content.Headers.ContentType!.MediaType.Should().Be("application/zip");
        (await Wire.BodyAsync(await client.DeleteAsync("/manage/tenants/tenant-a")))["usage"]!["records"]!.GetValue<long>().Should().Be(1);
    }

    [Fact]
    public async Task Management_routes_are_absent_unless_mapped()
    {
        await using var server = await ServerFixture.StartAsync(mapManagement: false, grants: [.. GatewayPermissions.All]);
        (await server.ClientFor("t", "operator").GetAsync("/manage/tenants/tenant-a/settings")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
