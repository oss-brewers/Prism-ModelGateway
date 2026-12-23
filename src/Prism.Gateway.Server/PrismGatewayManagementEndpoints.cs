using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Prism.Gateway.Management;
using Prism.Gateway.Storage;
using Prism.Gateway.Usage;

namespace Prism.Gateway.Server;

/// <summary>Maps the management routes of design 07, section 7 (GW-SRV-3). Each calls the member of <see cref="IGatewayAdministration"/> or
/// <see cref="IUsageReader"/> it names with the authenticated caller, so each needs its permission and is audited where the member is. They are
/// mapped only when the host asks, and can be mapped on a port of their own with <c>RequireHost</c>.</summary>
public static class PrismGatewayManagementEndpoints
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>Maps the management routes under <c>/manage</c>.</summary>
    /// <param name="endpoints">The application.</param>
    /// <returns>The group, so that the host can require its authorisation policy.</returns>
    public static RouteGroupBuilder MapPrismGatewayManagement(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var group = endpoints.MapGroup("/manage").WithTags("Management");
        // Every route is mapped through a delegate that names its parameters, with a name, a summary and its types, so that the published
        // OpenAPI document describes it (design 07, section 7).
        group.MapGet("/tenants/{tenant}/settings", GetSettingsAsync)
            .WithName("GetTenantSettings").WithSummary("The tenant's settings and their version, which the ETag header also carries. 404 when the tenant has none.")
            .Produces<JsonElement>(StatusCodes.Status200OK, "application/json").Produces(StatusCodes.Status404NotFound);
        group.MapPut("/tenants/{tenant}/settings", PutSettingsAsync)
            .WithName("UpdateTenantSettings").WithSummary("Replaces the tenant's settings. If-Match names the version replaced, \"0\" for a tenant with none; a stale version is 412.")
            .Accepts<JsonElement>("application/json").Produces<JsonElement>(StatusCodes.Status200OK, "application/json")
            .Produces(StatusCodes.Status412PreconditionFailed).Produces(StatusCodes.Status428PreconditionRequired);
        group.MapGet("/tenants/{tenant}/quotas", (HttpContext c, string tenant) =>
                Run(c, async (admin, _) => Results.Json(await admin.GetQuotasAsync(c.User, tenant, c.RequestAborted), Web)))
            .WithName("GetTenantQuotas").WithSummary("The tenant's quotas and what it has used of them.")
            .Produces<QuotaSnapshot>(StatusCodes.Status200OK, "application/json");
        group.MapPut("/tenants/{tenant}/quotas", (HttpContext c, string tenant) => Run(c, async (admin, _) =>
            {
                var quotas = await JsonSerializer.DeserializeAsync<TenantQuotas>(c.Request.Body, Web, c.RequestAborted) ?? TenantQuotas.None;
                await admin.UpdateQuotasAsync(c.User, tenant, quotas, c.RequestAborted);
                return Results.NoContent();
            }))
            .WithName("UpdateTenantQuotas").WithSummary("Replaces the tenant's quotas.")
            .Accepts<TenantQuotas>("application/json").Produces(StatusCodes.Status204NoContent);
        group.MapPost("/tenants/{tenant}/connections/{name}/check", (HttpContext c, string tenant, string name) =>
                Run(c, async (admin, _) => Results.Json(await admin.CheckConnectionAsync(c.User, tenant, name, c.RequestAborted), Web)))
            .WithName("CheckTenantConnection").WithSummary("Checks a connection as the tenant would use it, with the tenant's credential.")
            .Produces<ConnectionCheck>(StatusCodes.Status200OK, "application/json");
        group.MapGet("/tenants/{tenant}/usage", (HttpContext c, string tenant, [AsParameters] UsageQueryString q) =>
                Run(c, async (_, reader) => Results.Json(await reader.QueryAsync(c.User, tenant, Query(q), c.RequestAborted), Web)))
            .WithName("QueryTenantUsage").WithSummary("A page of the tenant's usage records, newest first; the page's cursor asks for the next.")
            .Produces<UsagePage>(StatusCodes.Status200OK, "application/json");
        group.MapGet("/tenants/{tenant}/usage/sums", (HttpContext c, string tenant, [AsParameters] UsageQueryString q) =>
                Run(c, async (_, reader) => Results.Json(await reader.SumAsync(c.User, tenant, Sums(q), c.RequestAborted), Web)))
            .WithName("SumTenantUsage").WithSummary("Sums of the tenant's usage, grouped by the dimensions groupBy names.")
            .Produces<IReadOnlyList<UsageSum>>(StatusCodes.Status200OK, "application/json");
        group.MapGet("/usage/sums", (HttpContext c, [AsParameters] UsageQueryString q) =>
                Run(c, async (_, reader) => Results.Json(await reader.SumAllTenantsAsync(c.User, Sums(q), c.RequestAborted), Web)))
            .WithName("SumUsageOfAllTenants").WithSummary("Sums of the usage of every tenant; a cross-tenant read, audited.")
            .Produces<IReadOnlyList<UsageSum>>(StatusCodes.Status200OK, "application/json");
        group.MapPost("/tenants/{tenant}/export", (HttpContext c, string tenant) => Run(c, async (admin, _) =>
            {
                // The archive is built in memory: ZipArchive writes synchronously, which the server's response stream refuses.
                var archive = new MemoryStream();
                await admin.ExportTenantAsync(c.User, tenant, archive, c.RequestAborted);
                archive.Position = 0;
                return Results.File(archive, "application/zip", $"{tenant}.zip");
            }))
            .WithName("ExportTenant").WithSummary("A ZIP archive of everything the gateway holds for the tenant.")
            .Produces(StatusCodes.Status200OK, contentType: "application/zip");
        group.MapDelete("/tenants/{tenant}", (HttpContext c, string tenant) =>
                Run(c, async (admin, _) => Results.Json(await admin.DeleteTenantAsync(c.User, tenant, c.RequestAborted), Web)))
            .WithName("DeleteTenant").WithSummary("Deletes everything the gateway holds for the tenant, and reports what was deleted.")
            .Produces<TenantDeletion>(StatusCodes.Status200OK, "application/json");
        return group;
    }

    private static Task GetSettingsAsync(HttpContext context, string tenant) => Run(context, async (admin, _) =>
    {
        var version = await admin.GetSettingsAsync(context.User, tenant, context.RequestAborted);
        if (version is null)
        {
            return Results.NotFound();
        }

        context.Response.Headers.ETag = $"\"{version.Version.ToString(CultureInfo.InvariantCulture)}\"";
        return Results.Text(JsonSerializer.Serialize(new
        {
            version = version.Version,
            changed_by = version.ChangedBy,
            changed_at = version.ChangedAt,
            settings = JsonSerializer.SerializeToElement(version.Settings, TenantSettingsJson.Options),
        }, Web), "application/json");
    });

    private static Task PutSettingsAsync(HttpContext context, string tenant) => Run(context, async (admin, _) =>
    {
        var ifMatch = context.Request.Headers.IfMatch.ToString().Trim().Trim('"');
        if (ifMatch.Length == 0)
        {
            return Error(StatusCodes.Status428PreconditionRequired, GatewayErrorCodes.SettingsVersionConflict,
                "An update of settings names the version it replaces in If-Match; use \"0\" for a tenant with no settings.");
        }

        if (!int.TryParse(ifMatch, NumberStyles.Integer, CultureInfo.InvariantCulture, out var expected))
        {
            return Error(StatusCodes.Status400BadRequest, GatewayErrorCodes.BadRequest, "If-Match must hold the version of the settings, such as \"3\".");
        }

        var settings = await JsonSerializer.DeserializeAsync<TenantModelSettings>(context.Request.Body, TenantSettingsJson.Options, context.RequestAborted) ?? TenantModelSettings.Empty;
        var written = await admin.UpdateSettingsAsync(context.User, tenant, settings, expected, context.RequestAborted);
        context.Response.Headers.ETag = $"\"{written.Version.ToString(CultureInfo.InvariantCulture)}\"";
        return Results.Json(new { version = written.Version }, Web);
    });

    private static async Task Run(HttpContext context, Func<IGatewayAdministration, IUsageReader, Task<IResult>> action)
    {
        var services = context.RequestServices;
        IResult result;
        try
        {
            result = await action(services.GetRequiredService<IGatewayAdministration>(), services.GetRequiredService<IUsageReader>());
        }
        catch (ModelException ex)
        {
            result = Error(GatewayHttpErrors.StatusOf(ex.Code), ex.Code, ex.Message, ex.Retryable);
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or FormatException)
        {
            result = Error(StatusCodes.Status400BadRequest, GatewayErrorCodes.BadRequest, ex is JsonException ? "The request body is not valid JSON." : ex.Message);
        }

        await result.ExecuteAsync(context);
    }

    private static IResult Error(int status, string code, string message, bool retryable = false) =>
        Results.Text(GatewayHttpErrors.Body(code, message, retryable).ToJsonString(), "application/json", statusCode: status);

    private static UsageFilter Filter(UsageQueryString q)
    {
        static string? S(string? value) => string.IsNullOrEmpty(value) ? null : value;
        static DateTimeOffset Time(string? value, DateTimeOffset fallback) =>
            S(value) is { } t ? DateTimeOffset.Parse(t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal) : fallback;
        return new UsageFilter
        {
            From = Time(q.From, DateTimeOffset.UnixEpoch),
            To = Time(q.To, new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero)),
            Kind = S(q.Kind) is { } k ? Enum.Parse<ModelKind>(k, ignoreCase: true) : null,
            Connection = S(q.Connection),
            Model = S(q.Model),
            Feature = S(q.Feature),
            Outcome = S(q.Outcome) is { } o ? Enum.Parse<UsageOutcome>(o.Replace("_", string.Empty, StringComparison.Ordinal), ignoreCase: true) : null,
            Tags = new ModelCallTags { RunId = S(q.Run), SessionId = S(q.Session), UserId = S(q.User) },
        };
    }

    private static UsageQuery Query(UsageQueryString q) => new(Filter(q))
    {
        PageSize = int.TryParse(q.PageSize, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 100,
        Cursor = string.IsNullOrEmpty(q.Cursor) ? null : q.Cursor,
    };

    private static UsageSumQuery Sums(UsageQueryString q) => new(Filter(q),
        string.IsNullOrEmpty(q.GroupBy)
            ? []
            : q.GroupBy.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(g => Enum.Parse<UsageDimension>(g, ignoreCase: true)).ToList());

    /// <summary>The query string of the usage routes. Every value is text, parsed by the route, so that a malformed one is a 400 with the
    /// gateway's error body and not the framework's.</summary>
    internal sealed class UsageQueryString
    {
        /// <summary>The first instant, inclusive (ISO 8601, UTC when no offset is given).</summary>
        [FromQuery(Name = "from")] public string? From { get; init; }

        /// <summary>The last instant, exclusive.</summary>
        [FromQuery(Name = "to")] public string? To { get; init; }

        /// <summary>The kind of model: chat, embedding or rerank.</summary>
        [FromQuery(Name = "kind")] public string? Kind { get; init; }

        /// <summary>The connection.</summary>
        [FromQuery(Name = "connection")] public string? Connection { get; init; }

        /// <summary>The model.</summary>
        [FromQuery(Name = "model")] public string? Model { get; init; }

        /// <summary>The feature tag.</summary>
        [FromQuery(Name = "feature")] public string? Feature { get; init; }

        /// <summary>The outcome, such as success or failed.</summary>
        [FromQuery(Name = "outcome")] public string? Outcome { get; init; }

        /// <summary>The run tag.</summary>
        [FromQuery(Name = "run")] public string? Run { get; init; }

        /// <summary>The session tag.</summary>
        [FromQuery(Name = "session")] public string? Session { get; init; }

        /// <summary>The user tag.</summary>
        [FromQuery(Name = "user")] public string? User { get; init; }

        /// <summary>The dimensions to group sums by, separated by commas.</summary>
        [FromQuery(Name = "groupBy")] public string? GroupBy { get; init; }

        /// <summary>The size of a page of records, 100 by default.</summary>
        [FromQuery(Name = "pageSize")] public string? PageSize { get; init; }

        /// <summary>The cursor of the next page.</summary>
        [FromQuery(Name = "cursor")] public string? Cursor { get; init; }
    }
}
