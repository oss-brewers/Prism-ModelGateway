using System.IO.Compression;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Prism.Gateway.Audit;
using Prism.Gateway.Configuration;
using Prism.Gateway.Connections;
using Prism.Gateway.Hosting;
using Prism.Gateway.Pipeline;
using Prism.Gateway.Quotas;
using Prism.Gateway.Resolution;
using Prism.Gateway.Storage;
using Prism.Gateway.Tenancy;
using Prism.Gateway.Usage;

namespace Prism.Gateway.Management;

/// <summary>The one place that calls the authoriser. A refusal throws <see cref="GatewayForbiddenException"/>, is audited, and says nothing
/// about whether the tenant or the resource exists (design 06, section 5).</summary>
internal sealed class AuthorizationGate(IGatewayAuthorizer authorizer, GatewayAuditWriter audit)
{
    public async ValueTask RequireAsync(ClaimsPrincipal caller, string? tenant, string permission, GatewayResource? resource, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        bool granted;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Diagnostics.TimeoutInventory.Check);
        try
        {
            granted = await authorizer.IsGrantedAsync(caller, tenant, permission, resource, timeout.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            granted = false; // an authoriser that throws or does not answer refuses (GW-SEC-9)
        }

        if (!granted)
        {
            await audit.WriteBestEffortAsync(audit.Build(caller, tenant ?? GatewayTenants.System, GatewayAuditActions.AuthorizationRefused,
                resource?.Kind ?? "operation", resource?.Id ?? permission, "denied", new Dictionary<string, string> { ["permission"] = permission }), ct);
            throw new GatewayForbiddenException(permission);
        }
    }

    /// <summary>The only way to a <see cref="GatewayManagementScope"/>: after the permission check and the audit record (GW-TEN-8).</summary>
    public async ValueTask<GatewayManagementScope> OpenManagementScopeAsync(ClaimsPrincipal caller, UsageSumQuery query, CancellationToken ct)
    {
        await RequireAsync(caller, null, GatewayPermissions.UsageReadAllTenants, new GatewayResource("usage", "all"), ct);
        await audit.WriteRequiredAsync(caller, GatewayTenants.System, GatewayAuditActions.UsageReadAllTenants, "query", "usage", "success",
            new Dictionary<string, string>
            {
                ["from"] = query.Filter.From.ToString("O"),
                ["to"] = query.Filter.To.ToString("O"),
                ["group_by"] = string.Join(",", query.GroupBy),
            }, ct);
        return new GatewayManagementScope(GatewayAuditWriter.Actor(caller).Id);
    }
}

/// <summary>Reads usage after the permission check (design 04, section 7).</summary>
internal sealed class UsageReader(AuthorizationGate gate, PrismGatewayBuilder builder, IUsageLedger? ledger = null, IGatewayManagementReader? management = null) : IUsageReader
{
    public async ValueTask<UsagePage> QueryAsync(ClaimsPrincipal caller, string tenant, UsageQuery query, CancellationToken ct)
    {
        GatewayTenants.Validate(tenant);
        UsageAggregation.Validate(query);
        await gate.RequireAsync(caller, tenant, GatewayPermissions.UsageRead, new GatewayResource("usage", tenant), ct);
        return await Ledger().QueryAsync(tenant, query, ct);
    }

    public async ValueTask<IReadOnlyList<UsageSum>> SumAsync(ClaimsPrincipal caller, string tenant, UsageSumQuery query, CancellationToken ct)
    {
        GatewayTenants.Validate(tenant);
        UsageAggregation.Validate(query, acrossTenants: false);
        await gate.RequireAsync(caller, tenant, GatewayPermissions.UsageRead, new GatewayResource("usage", tenant), ct);
        return await Ledger().SumAsync(tenant, query, ct);
    }

    public async ValueTask<IReadOnlyList<UsageSum>> SumAllTenantsAsync(ClaimsPrincipal caller, UsageSumQuery query, CancellationToken ct)
    {
        UsageAggregation.Validate(query, acrossTenants: true);
        var reader = management ?? throw NoStore();
        var scope = await gate.OpenManagementScopeAsync(caller, query, ct);
        return await reader.SumAsync(scope, query, ct);
    }

    private IUsageLedger Ledger() => ledger is not null && builder.StoreMode != GatewayStoreMode.None ? ledger : throw NoStore();

    internal static GatewayConfigurationException NoStore() => new(
        "Usage cannot be read because the gateway runs with no store (WithoutStores()). Register a store, such as AddPostgreSqlStores(), or read usage through a usage sink.");
}

/// <summary>Validates a tenant's settings when they are written (design 06, section 2).</summary>
internal sealed class TenantSettingsValidator(DeploymentConnections deployment, ConnectionContextFactory contexts, IOptionsMonitor<PrismGatewayOptions> options, PriceTable prices)
{
    public async ValueTask ValidateAsync(string tenant, TenantModelSettings settings, TenantQuotas quotasInForce, CancellationToken ct)
    {
        var current = options.CurrentValue;
        var widened = SettingsNarrowing.FindWidening(settings, DeploymentLimits.From(current), quotasInForce);
        if (widened.Count > 0)
        {
            throw new GatewayConfigurationException(
                $"The settings would widen what the deployment allows, in: {string.Join(", ", widened)}. A tenant's settings can only narrow.", GatewayErrorCodes.SettingsExceedDeployment);
        }

        var errors = new List<string>();
        foreach (var (name, connection) in settings.Connections)
        {
            var key = $"Connections:{name}";
            if (connection.Provider is null)
            {
                if (deployment.Find(name) is null)
                {
                    errors.Add($"`{key}` gives a credential to the connection '{name}', which the deployment does not have.");
                }

                continue;
            }

            if (!GatewayOptionsValidator.IsConnectionName(name))
            {
                errors.Add($"`{key}` has an invalid name. Use lower-case letters, digits and hyphens.");
            }

            var provider = deployment.FindProvider(connection.Provider);
            errors.AddRange(ConnectionValidator.Validate(key, connection.Provider, connection.Endpoint, connection.Settings, connection.Credential,
                connection.AllowInsecureTransport, provider));
            if (provider is not null && connection.Endpoint is not null)
            {
                var resolved = new ResolvedConnection
                {
                    Definition = new ConnectionDefinition { Name = name, Provider = provider.Id, Endpoint = connection.Endpoint, Version = "validation", EndpointFromTenant = true, Origin = ConnectionOrigin.Tenant },
                    Provider = provider,
                    Endpoint = connection.Endpoint,
                    Settings = connection.Settings,
                    Retry = ModelRetryPolicy.Default,
                    EmbeddingBatch = new EmbeddingBatchOptions(),
                };
                await contexts.CheckEndpointAsync(tenant, resolved, ct);
            }
        }

        var available = new HashSet<string>(deployment.Names.Concat(settings.Connections.Keys), StringComparer.Ordinal);
        foreach (var name in settings.PermittedConnections ?? [])
        {
            if (!available.Contains(name))
            {
                errors.Add($"`PermittedConnections` names '{name}', which is neither a deployment connection nor one of the tenant's own.");
            }
        }

        var probe = new EffectiveTenantSettings(tenant, 0, settings, []);
        foreach (var entry in settings.PermittedModels ?? [])
        {
            var connection = entry.Split('/', 2)[0];
            if (!probe.IsConnectionPermitted(connection) || !available.Contains(connection))
            {
                errors.Add($"`PermittedModels` has '{entry}', whose connection is not permitted.");
            }
        }

        foreach (var (route, members) in settings.Routes)
        {
            if (members.Count is 0 or > RouteRules.MaxModels)
            {
                errors.Add($"`Routes:{route}` has {members.Count} models. A route has one to {RouteRules.MaxModels}.");
            }

            foreach (var member in members.Where(m => !probe.IsModelPermitted(m)))
            {
                errors.Add($"`Routes:{route}` names '{member}', which the tenant is not permitted.");
            }
        }

        foreach (var (kind, model) in settings.Defaults.Where(d => !probe.IsModelPermitted(d.Value)))
        {
            errors.Add($"`Defaults:{kind}` names '{model}', which the tenant is not permitted.");
        }

        if (settings.Quotas is { } cap && (cap.CostPerDay is not null || cap.CostPerMonth is not null))
        {
            errors.AddRange(UnpricedModels(settings, current, prices.Current).Select(m =>
                $"`Quotas` sets a cost quota, but the model '{m}' has no price. Add `Prism:Gateway:Prices:{m}`, or leave it out of the permitted models."));
        }

        if (errors.Count > 0)
        {
            throw new GatewayConfigurationException(errors);
        }
    }

    internal static IEnumerable<string> UnpricedModels(TenantModelSettings settings, PrismGatewayOptions options, PriceTableSnapshot table)
    {
        var probe = new EffectiveTenantSettings(string.Empty, 0, settings, []);
        return options.Catalogue.Keys.Concat(options.Routes.Values.SelectMany(r => r))
            .Where(k => ModelRef.TryParse(k, out var r) && probe.IsModelPermitted(r) && table.Find(r) is null)
            .Distinct(StringComparer.Ordinal);
    }
}

/// <summary>Runs a connection check as the tenant: its connection, credential, transport and guard. Ten seconds, no retry (GW-PRV-8).</summary>
internal sealed class ConnectionChecker(TenantSettingsProvider settings, ConnectionResolver connections, ConnectionContextFactory contexts, TimeProvider time)
{
    public static readonly TimeSpan Timeout = Diagnostics.TimeoutInventory.ConnectionCheck;

    public async ValueTask<ConnectionCheck> CheckAsync(string tenant, string connection, CancellationToken ct)
    {
        GatewayTenants.Validate(tenant);
        var effective = await settings.GetAsync(tenant, ct);
        if (!effective.IsConnectionPermitted(connection))
        {
            throw new ModelUnknownException(GatewayErrorCodes.ConnectionUnknown, $"The connection '{connection}' is unknown.");
        }

        var resolved = await connections.ResolveAsync(effective, connection, ct);
        var start = time.GetTimestamp();
        try
        {
            using var timeout = new CancellationTokenSource(Timeout, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            var context = await contexts.CreateAsync(tenant, resolved, linked.Token);
            var result = await resolved.Provider.CheckAsync(context, linked.Token).AsTask().WaitAsync(Timeout, time, ct);
            return result with { Detail = SecretMasker.Mask(result.Detail), Duration = time.GetElapsedTime(start) };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            return new ConnectionCheck
            {
                Connection = connection, Reachable = false, Authenticated = false, ErrorCode = GatewayErrorCodes.Timeout,
                Detail = "The endpoint did not answer within 10 seconds.", Duration = time.GetElapsedTime(start),
            };
        }
        catch (ModelException ex)
        {
            return new ConnectionCheck
            {
                Connection = connection,
                Reachable = ex is not (ModelUnavailableException or ModelTimeoutException or EndpointBlockedException or GatewayUnavailableException),
                Authenticated = false,
                ErrorCode = ex.Code,
                Detail = SecretMasker.Mask(ex.Message),
                Duration = time.GetElapsedTime(start),
            };
        }
    }
}

/// <summary>A ZIP archive written as a stream, one entry at a time, with the manifest last (design 05, section 8).</summary>
internal sealed class ZipTenantExportWriter(ZipArchive archive) : TenantExportWriter
{
    public List<(string Name, long Rows, string Sha256)> Files { get; } = [];

    public override ValueTask<Stream> OpenFileAsync(string name, CancellationToken ct)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        return ValueTask.FromResult<Stream>(new CountingStream(entry.Open(), this, name));
    }

    private sealed class CountingStream(Stream inner, ZipTenantExportWriter owner, string name) : Stream
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private long _rows;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _hash.AppendData(buffer);
            foreach (var b in buffer)
            {
                if (b == (byte)'\n')
                {
                    _rows++;
                }
            }

            inner.Write(buffer);
        }

        public override void WriteByte(byte value) => Write([value]);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer.AsSpan(offset, count));
            return Task.CompletedTask;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                owner.Files.Add((name, _rows, Convert.ToHexStringLower(_hash.GetHashAndReset())));
                _hash.Dispose();
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}

/// <summary>The management operations on a tenant (design 06, section 4).</summary>
internal sealed class GatewayAdministration(
    AuthorizationGate gate,
    GatewayAuditWriter audit,
    PrismGatewayBuilder builder,
    TenantSettingsValidator validator,
    TenantSettingsProvider settingsCache,
    ConnectionChecker checker,
    IUsageRecorder recorder,
    QuotaCounterCache counters,
    ModelClientCache clients,
    RateLimiting.RateLimiterRegistry rateLimits,
    RouteResolver routes,
    HostSourceCache hostSource,
    IOptionsMonitor<PrismGatewayOptions> options,
    PriceTable prices,
    TimeProvider time,
    ITenantSettingsStore? settingsStore = null,
    IQuotaStore? quotaStore = null,
    IUsageLedger? ledger = null) : IGatewayAdministration
{
    public async ValueTask<TenantSettingsVersion?> GetSettingsAsync(ClaimsPrincipal caller, string tenant, CancellationToken ct)
    {
        GatewayTenants.Validate(tenant);
        await gate.RequireAsync(caller, tenant, GatewayPermissions.SettingsRead, new GatewayResource("settings", tenant), ct);
        return await Settings().GetAsync(tenant, null, ct);
    }

    public async ValueTask<TenantSettingsVersion> UpdateSettingsAsync(ClaimsPrincipal caller, string tenant, TenantModelSettings settings, int expectedVersion, CancellationToken ct)
    {
        GatewayTenants.Validate(tenant);
        ArgumentNullException.ThrowIfNull(settings);
        await gate.RequireAsync(caller, tenant, GatewayPermissions.SettingsWrite, new GatewayResource("settings", tenant), ct);
        var store = Settings();
        var assignment = quotaStore is null ? null : await quotaStore.GetLimitsAsync(tenant, ct);
        await validator.ValidateAsync(tenant, settings, EffectiveQuotas.InForce(assignment, options.CurrentValue.Quotas.Defaults.ToQuotas()), ct);
        var previous = await store.GetAsync(tenant, null, ct);
        var details = new Dictionary<string, string>
        {
            ["fields"] = string.Join(",", ChangedFields(previous?.Settings ?? TenantModelSettings.Empty, settings)),
            ["old_version"] = (previous?.Version ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["new_version"] = (expectedVersion + 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        await audit.WriteRequiredAsync(caller, tenant, GatewayAuditActions.SettingsChange, "tenant", tenant, "success", details, ct);
        try
        {
            var written = await store.UpdateAsync(tenant, settings, expectedVersion, GatewayAuditWriter.Actor(caller).Id, ct);
            Invalidate(tenant);
            return written;
        }
        catch (Exception)
        {
            await audit.WriteBestEffortAsync(audit.Build(caller, tenant, GatewayAuditActions.SettingsChange, "tenant", tenant, "failure", details), ct);
            throw;
        }
    }

    public async ValueTask<QuotaSnapshot> GetQuotasAsync(ClaimsPrincipal caller, string tenant, CancellationToken ct)
    {
        GatewayTenants.Validate(tenant);
        await gate.RequireAsync(caller, tenant, GatewayPermissions.SettingsRead, new GatewayResource("quotas", tenant), ct);
        return await Quotas().GetUsageAsync(tenant, time.GetUtcNow(), ct);
    }

    public async ValueTask UpdateQuotasAsync(ClaimsPrincipal caller, string tenant, TenantQuotas quotas, CancellationToken ct)
    {
        GatewayTenants.Validate(tenant);
        ArgumentNullException.ThrowIfNull(quotas);
        await gate.RequireAsync(caller, tenant, GatewayPermissions.SettingsWrite, new GatewayResource("quotas", tenant), ct);
        var store = Quotas();
        if (quotas.TokensPerDay is < 0 || quotas.TokensPerMonth is < 0 || quotas.CostPerDay is < 0 || quotas.CostPerMonth is < 0)
        {
            throw new GatewayConfigurationException("A quota limit is negative. Use 0 or more; 0 refuses every call.");
        }

        if (quotas.CostPerDay is not null || quotas.CostPerMonth is not null)
        {
            var tenantSettings = (await settingsCache.GetAsync(tenant, ct)).Settings;
            var unpriced = TenantSettingsValidator.UnpricedModels(tenantSettings, options.CurrentValue, prices.Current).ToList();
            if (unpriced.Count > 0)
            {
                throw new GatewayConfigurationException($"A cost quota needs a price for every model the tenant may use; these have none: {string.Join(", ", unpriced)}.");
            }
        }

        var previous = await store.GetLimitsAsync(tenant, ct) ?? TenantQuotas.None;
        var changed = Enum.GetValues<QuotaKind>().Where(k => previous.Get(k) != quotas.Get(k))
            .ToDictionary(k => $"{k}", k => $"{previous.Get(k)?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none"}->{quotas.Get(k)?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none"}");
        await audit.WriteRequiredAsync(caller, tenant, GatewayAuditActions.QuotaChange, "tenant", tenant, "success", changed, ct);
        await store.SetLimitsAsync(tenant, quotas, GatewayAuditWriter.Actor(caller).Id, ct);
        counters.Invalidate(tenant);
    }

    public async ValueTask<ConnectionCheck> CheckConnectionAsync(ClaimsPrincipal caller, string tenant, string connection, CancellationToken ct)
    {
        GatewayTenants.Validate(tenant);
        await gate.RequireAsync(caller, tenant, GatewayPermissions.ConnectionsCheck, new GatewayResource("connection", connection), ct);
        var result = await checker.CheckAsync(tenant, connection, ct);
        await audit.WriteRequiredAsync(caller, tenant, GatewayAuditActions.ConnectionCheck, "connection", connection, result.ErrorCode is null ? "success" : "failure",
            new Dictionary<string, string> { ["result"] = result.ErrorCode ?? "ok" }, ct);
        return result;
    }

    public async ValueTask<TenantDeletion> DeleteTenantAsync(ClaimsPrincipal caller, string tenant, CancellationToken ct)
    {
        GatewayTenants.Validate(tenant);
        await gate.RequireAsync(caller, tenant, GatewayPermissions.TenantsDelete, new GatewayResource("tenant", tenant), ct);
        RequireStores();
        await audit.WriteRequiredAsync(caller, tenant, GatewayAuditActions.TenantDelete, "tenant", tenant, "success", null, ct);
        await recorder.FlushAsync(ct);
        var versions = settingsStore is null ? 0 : await settingsStore.DeleteAsync(tenant, ct);
        if (quotaStore is not null)
        {
            await quotaStore.SetLimitsAsync(tenant, TenantQuotas.None, GatewayAuditWriter.Actor(caller).Id, ct);
        }

        var usage = ledger is null ? default : await ledger.DeleteTenantAsync(tenant, ct);
        Invalidate(tenant);
        rateLimits.RemoveTenant(tenant);
        var deletion = new TenantDeletion(versions, usage);
        await audit.WriteBestEffortAsync(audit.Build(caller, tenant, GatewayAuditActions.TenantDelete, "tenant", tenant, "success", new Dictionary<string, string>
        {
            ["settings_versions"] = versions.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["records"] = usage.Records.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["daily_rows"] = usage.DailyRows.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["counters"] = usage.Counters.ToString(System.Globalization.CultureInfo.InvariantCulture),
        }), ct);
        return deletion;
    }

    public async ValueTask ExportTenantAsync(ClaimsPrincipal caller, string tenant, Stream destination, CancellationToken ct)
    {
        GatewayTenants.Validate(tenant);
        ArgumentNullException.ThrowIfNull(destination);
        await gate.RequireAsync(caller, tenant, GatewayPermissions.TenantsExport, new GatewayResource("tenant", tenant), ct);
        RequireStores();
        await audit.WriteRequiredAsync(caller, tenant, GatewayAuditActions.TenantExport, "tenant", tenant, "success", null, ct);
        await recorder.FlushAsync(ct);
        var began = time.GetUtcNow();
        ZipTenantExportWriter writer;
        using (var archive = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true))
        {
            writer = new ZipTenantExportWriter(archive);
            var versions = new List<IReadOnlyDictionary<string, object?>>();
            if (settingsStore is not null)
            {
                foreach (var info in (await settingsStore.ListVersionsAsync(tenant, int.MaxValue, ct)).Reverse())
                {
                    var version = await settingsStore.GetAsync(tenant, info.Version, ct);
                    versions.Add(new Dictionary<string, object?>
                    {
                        ["tenant_id"] = tenant,
                        ["version"] = info.Version,
                        ["settings"] = version is null ? null : JsonSerializer.SerializeToElement(version.Settings, TenantSettingsJson.Options),
                        ["changed_by"] = info.ChangedBy,
                        ["changed_at"] = info.ChangedAt.UtcDateTime.ToString("O"),
                    });
                }
            }

            await TenantExportFormat.WriteNdjsonAsync(writer, "tenant_settings.ndjson", versions, ct);
            var limits = quotaStore is null ? null : await quotaStore.GetLimitsAsync(tenant, ct);
            await TenantExportFormat.WriteNdjsonAsync(writer, "quotas.ndjson", Enum.GetValues<QuotaKind>()
                .Where(k => limits?.Get(k) is not null)
                .Select(k => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
                {
                    ["tenant_id"] = tenant, ["kind"] = WireNames.Quota(k), ["limit_value"] = limits!.Get(k)!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
                }), ct);
            if (ledger is not null)
            {
                await ledger.ExportTenantAsync(tenant, writer, ct);
            }

            var manifest = archive.CreateEntry("manifest.json");
            await using var stream = manifest.Open();
            await JsonSerializer.SerializeAsync(stream, new Dictionary<string, object?>
            {
                ["format"] = TenantExportFormat.FormatName,
                ["format_version"] = TenantExportFormat.FormatVersion,
                ["tenant"] = tenant,
                ["began_at"] = began.UtcDateTime.ToString("O"),
                ["ended_at"] = time.GetUtcNow().UtcDateTime.ToString("O"),
                ["gateway_version"] = typeof(GatewayAdministration).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
                ["files"] = writer.Files.Select(f => new Dictionary<string, object> { ["name"] = f.Name, ["rows"] = f.Rows, ["sha256"] = f.Sha256 }).ToList(),
            }, cancellationToken: ct);
        }

        await audit.WriteBestEffortAsync(audit.Build(caller, tenant, GatewayAuditActions.TenantExport, "tenant", tenant, "success",
            writer.Files.ToDictionary(f => f.Name, f => f.Rows.ToString(System.Globalization.CultureInfo.InvariantCulture))), ct);
    }

    private void Invalidate(string tenant)
    {
        settingsCache.Invalidate(tenant);
        routes.Invalidate(tenant);
        hostSource.Invalidate(tenant);
        counters.Invalidate(tenant);
        clients.EvictTenant(tenant);
    }

    private ITenantSettingsStore Settings() =>
        settingsStore is not null && builder.StoreMode != GatewayStoreMode.None ? settingsStore : throw UsageReader.NoStore();

    private IQuotaStore Quotas() =>
        quotaStore is not null && builder.StoreMode != GatewayStoreMode.None ? quotaStore : throw UsageReader.NoStore();

    private void RequireStores()
    {
        if (builder.StoreMode == GatewayStoreMode.None)
        {
            throw UsageReader.NoStore();
        }
    }

    private static IEnumerable<string> ChangedFields(TenantModelSettings before, TenantModelSettings after)
    {
        var a = JsonSerializer.SerializeToElement(before, TenantSettingsJson.Options);
        var b = JsonSerializer.SerializeToElement(after, TenantSettingsJson.Options);
        foreach (var property in b.EnumerateObject())
        {
            if (!a.TryGetProperty(property.Name, out var old) || old.GetRawText() != property.Value.GetRawText())
            {
                yield return property.Name;
            }
        }
    }
}
