using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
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
        var group = endpoints.MapGroup("/manage");
        group.MapGet("/tenants/{tenant}/settings", GetSettingsAsync);
        group.MapPut("/tenants/{tenant}/settings", PutSettingsAsync);
        group.MapGet("/tenants/{tenant}/quotas", (HttpContext c, string tenant) =>
            Run(c, async (admin, _) => Results.Json(await admin.GetQuotasAsync(c.User, tenant, c.RequestAborted), Web)));
        group.MapPut("/tenants/{tenant}/quotas", (HttpContext c, string tenant) => Run(c, async (admin, _) =>
        {
            var quotas = await JsonSerializer.DeserializeAsync<TenantQuotas>(c.Request.Body, Web, c.RequestAborted) ?? TenantQuotas.None;
            await admin.UpdateQuotasAsync(c.User, tenant, quotas, c.RequestAborted);
            return Results.NoContent();
        }));
        group.MapPost("/tenants/{tenant}/connections/{name}/check", (HttpContext c, string tenant, string name) =>
            Run(c, async (admin, _) => Results.Json(await admin.CheckConnectionAsync(c.User, tenant, name, c.RequestAborted), Web)));
        group.MapGet("/tenants/{tenant}/usage", (HttpContext c, string tenant) =>
            Run(c, async (_, reader) => Results.Json(await reader.QueryAsync(c.User, tenant, Query(c.Request.Query), c.RequestAborted), Web)));
        group.MapGet("/tenants/{tenant}/usage/sums", (HttpContext c, string tenant) =>
            Run(c, async (_, reader) => Results.Json(await reader.SumAsync(c.User, tenant, Sums(c.Request.Query), c.RequestAborted), Web)));
        group.MapGet("/usage/sums", (HttpContext c) =>
            Run(c, async (_, reader) => Results.Json(await reader.SumAllTenantsAsync(c.User, Sums(c.Request.Query), c.RequestAborted), Web)));
        group.MapPost("/tenants/{tenant}/export", (HttpContext c, string tenant) => Run(c, async (admin, _) =>
        {
            // The archive is built in memory: ZipArchive writes synchronously, which the server's response stream refuses.
            var archive = new MemoryStream();
            await admin.ExportTenantAsync(c.User, tenant, archive, c.RequestAborted);
            archive.Position = 0;
            return Results.File(archive, "application/zip", $"{tenant}.zip");
        }));
        group.MapDelete("/tenants/{tenant}", (HttpContext c, string tenant) =>
            Run(c, async (admin, _) => Results.Json(await admin.DeleteTenantAsync(c.User, tenant, c.RequestAborted), Web)));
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

    private static UsageFilter Filter(IQueryCollection q)
    {
        static string? S(IQueryCollection q, string name) => q.TryGetValue(name, out var v) && !string.IsNullOrEmpty(v) ? v.ToString() : null;
        DateTimeOffset Time(string name, DateTimeOffset fallback) =>
            S(q, name) is { } t ? DateTimeOffset.Parse(t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal) : fallback;
        return new UsageFilter
        {
            From = Time("from", DateTimeOffset.UnixEpoch),
            To = Time("to", new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero)),
            Kind = S(q, "kind") is { } k ? Enum.Parse<ModelKind>(k, ignoreCase: true) : null,
            Connection = S(q, "connection"),
            Model = S(q, "model"),
            Feature = S(q, "feature"),
            Outcome = S(q, "outcome") is { } o ? Enum.Parse<UsageOutcome>(o.Replace("_", string.Empty, StringComparison.Ordinal), ignoreCase: true) : null,
            Tags = new ModelCallTags { RunId = S(q, "run"), SessionId = S(q, "session"), UserId = S(q, "user") },
        };
    }

    private static UsageQuery Query(IQueryCollection q) => new(Filter(q))
    {
        PageSize = q.TryGetValue("pageSize", out var size) && int.TryParse(size, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 100,
        Cursor = q.TryGetValue("cursor", out var cursor) && !string.IsNullOrEmpty(cursor) ? cursor.ToString() : null,
    };

    private static UsageSumQuery Sums(IQueryCollection q) => new(Filter(q),
        q.TryGetValue("groupBy", out var groups) && !string.IsNullOrEmpty(groups)
            ? groups.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(g => Enum.Parse<UsageDimension>(g, ignoreCase: true)).ToList()
            : []);
}
