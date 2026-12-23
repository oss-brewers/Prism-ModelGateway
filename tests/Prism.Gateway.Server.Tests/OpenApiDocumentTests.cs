using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Prism.Gateway.Server.Tests;

/// <summary>WP-6.5: the OpenAPI document of both sets of routes, the model routes and the management routes, is generated from the mapped endpoints
/// and compared with the committed <c>docs/reference/openapi.json</c>. Set <c>PRISM_UPDATE_SNAPSHOTS=1</c> to rewrite it after an intended change.</summary>
[Trait("Category", "Component")]
public sealed class OpenApiDocumentTests
{
    [Fact]
    public async Task The_openapi_document_of_the_model_and_management_routes_matches_the_committed_one()
    {
        await using var server = await ServerFixture.StartAsync(services: s => s.AddOpenApi(o =>
        {
            // ASP.NET Core 11 writes OpenAPI 3.2 by default; the published document stays on 3.1, which the console's type generator and most tools read.
            o.OpenApiVersion = Microsoft.OpenApi.OpenApiSpecVersion.OpenApi3_1;
            o.AddDocumentTransformer((document, _, _) =>
            {
                document.Info.Title = "Prism Gateway";
                document.Info.Version = "1.0";
                document.Info.Description = "The model routes (/v1) and the management routes (/manage) of Prism.Gateway.Server.";
                return Task.CompletedTask;
            });
        }), map: app => app.MapOpenApi());
        var document = JsonNode.Parse(await server.Client.GetStringAsync("/openapi/v1.json"))!.AsObject();
        document.Remove("servers"); // the test server's address
        var actual = document.ToJsonString(new JsonSerializerOptions { WriteIndented = true }).ReplaceLineEndings("\n") + "\n";

        var paths = document["paths"]!.AsObject().Select(p => p.Key).ToList();
        paths.Should().Contain(["/v1/chat/completions", "/v1/embeddings"]).And.Contain(p => p.StartsWith("/manage/", StringComparison.Ordinal));

        var path = Committed();
        if (Environment.GetEnvironmentVariable("PRISM_UPDATE_SNAPSHOTS") == "1")
        {
            await File.WriteAllTextAsync(path, actual);
        }

        File.Exists(path).Should().BeTrue("the document is committed; run once with PRISM_UPDATE_SNAPSHOTS=1 to write it");
        actual.Should().Be((await File.ReadAllTextAsync(path)).ReplaceLineEndings("\n"), "a change to a route changes the published document; review it and update the snapshot");
    }

    private static string Committed([CallerFilePath] string source = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "..", "docs", "reference", "openapi.json"));
}
