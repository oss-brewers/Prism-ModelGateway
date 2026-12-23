using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Prism.Gateway.Configuration;
using Prism.Gateway.Diagnostics;
using Prism.Gateway.Hosting;
using Prism.Gateway.Management;

namespace Prism.Gateway.Usage;

/// <summary>A model's prices per million tokens (design 04, section 4).</summary>
/// <param name="InputPerMillion">Uncached input.</param>
/// <param name="OutputPerMillion">Output.</param>
/// <param name="CachedInputPerMillion">Cached input; the input price when not given.</param>
/// <param name="CacheWritePerMillion">Cache writes; the input price when not given.</param>
/// <param name="PerThousandUnits">Units; nothing when not given.</param>
public sealed record ModelPrice(decimal InputPerMillion, decimal OutputPerMillion, decimal CachedInputPerMillion, decimal CacheWritePerMillion, decimal PerThousandUnits)
{
    internal static ModelPrice From(ModelPriceOptions o) => new(
        o.InputPerMillion ?? 0m,
        o.OutputPerMillion ?? 0m,
        o.CachedInputPerMillion ?? o.InputPerMillion ?? 0m,
        o.CacheWritePerMillion ?? o.InputPerMillion ?? 0m,
        o.PerThousandUnits ?? 0m);
}

/// <summary>The price table in effect: its prices, its currency and its version (GW-USE-2, GW-USE-3).</summary>
public sealed class PriceTableSnapshot
{
    internal PriceTableSnapshot(string currency, IReadOnlyDictionary<string, ModelPrice> prices)
    {
        Currency = currency;
        Prices = prices;
        Version = ComputeVersion(currency, prices);
    }

    /// <summary>The currency of every price and cost.</summary>
    public string Currency { get; }

    /// <summary>Prices by <c>connection/model</c>.</summary>
    public IReadOnlyDictionary<string, ModelPrice> Prices { get; }

    /// <summary>The first 16 hexadecimal characters of the SHA-256 of the table's canonical form.</summary>
    public string Version { get; }

    /// <summary>The price of a model, or null.</summary>
    /// <param name="model">The model.</param>
    /// <returns>The price.</returns>
    public ModelPrice? Find(ModelRef model) => Prices.GetValueOrDefault(model.ToString());

    /// <summary>The canonical form: the currency, then every entry in ordinal order with its five prices in invariant format.</summary>
    internal static string ComputeVersion(string currency, IReadOnlyDictionary<string, ModelPrice> prices)
    {
        var canonical = new StringBuilder(currency);
        foreach (var (key, price) in prices.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            canonical.Append('\n').Append(key);
            foreach (var value in new[] { price.InputPerMillion, price.CachedInputPerMillion, price.CacheWritePerMillion, price.OutputPerMillion, price.PerThousandUnits })
            {
                canonical.Append('|').Append(value.ToString("0.############", CultureInfo.InvariantCulture));
            }
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())))[..16];
    }
}

/// <summary>Keeps the price table, read through <see cref="IOptionsMonitor{TOptions}"/> so that a change applies to the next call.
/// A reloaded table with an invalid entry is rejected whole, and the change of a table is audited as <c>prices.change</c>.</summary>
public sealed class PriceTable : IDisposable
{
    private readonly ILogger _logger;
    private readonly IGatewayAuditSink _audit;
    private readonly TimeProvider _time;
    private readonly IDisposable? _subscription;
    private PriceTableSnapshot _current;

    /// <summary>Creates the table.</summary>
    /// <param name="options">The gateway's options.</param>
    /// <param name="audit">The audit sink, for <c>prices.change</c>.</param>
    /// <param name="time">The clock.</param>
    /// <param name="logger">The logger.</param>
    public PriceTable(IOptionsMonitor<PrismGatewayOptions> options, IGatewayAuditSink audit, TimeProvider time, ILogger<PriceTable> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _logger = logger;
        _audit = audit;
        _time = time;
        _current = Build(options.CurrentValue) ?? new PriceTableSnapshot(options.CurrentValue.Currency, new Dictionary<string, ModelPrice>());
        Log.PricesChanged(_logger, _current.Version, _current.Prices.Count);
        _subscription = options.OnChange(Reload);
    }

    /// <summary>The table in effect.</summary>
    public PriceTableSnapshot Current => Volatile.Read(ref _current);

    private PriceTableSnapshot? Build(PrismGatewayOptions options)
    {
        var errors = options.Prices.SelectMany(p => PriceRules.Validate(p.Key, p.Value)).ToList();
        if (errors.Count > 0)
        {
            Log.PricesRejected(_logger, string.Join(" ", errors));
            return null;
        }

        return new PriceTableSnapshot(_current?.Currency ?? options.Currency,
            options.Prices.ToDictionary(p => p.Key, p => ModelPrice.From(p.Value), StringComparer.Ordinal));
    }

    private void Reload(PrismGatewayOptions options)
    {
        var next = Build(options);
        var previous = Current;
        if (next is null || next.Version == previous.Version)
        {
            return;
        }

        Volatile.Write(ref _current, next);
        Log.PricesChanged(_logger, next.Version, next.Prices.Count);
        var changed = previous.Prices.Keys.Union(next.Prices.Keys, StringComparer.Ordinal)
            .Where(k => !Equals(previous.Prices.GetValueOrDefault(k), next.Prices.GetValueOrDefault(k)))
            .Order(StringComparer.Ordinal);
        _ = WriteAuditAsync(new GatewayAuditRecord
        {
            Tenant = GatewayTenants.System,
            At = _time.GetUtcNow(),
            ActorKind = "system",
            ActorId = GatewayTenants.System,
            Action = GatewayAuditActions.PricesChange,
            TargetKind = "prices",
            TargetId = "price-table",
            Outcome = "success",
            Details = new Dictionary<string, string>
            {
                ["old_version"] = previous.Version,
                ["new_version"] = next.Version,
                ["keys"] = string.Join(",", changed),
            },
        });
    }

    private async Task WriteAuditAsync(GatewayAuditRecord record)
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                await _audit.WriteAsync(record, CancellationToken.None);
                return;
            }
            catch (Exception ex) when (attempt == 3)
            {
                Log.AuditFailed(_logger, ex, record.Action);
            }
            catch (Exception)
            {
                // tried again
            }
        }
    }

    /// <summary>Stops watching configuration.</summary>
    public void Dispose() => _subscription?.Dispose();
}

/// <summary>Cost from the four counts and the four prices (design 04, section 4).</summary>
public static class CostCalculator
{
    private const decimal Million = 1_000_000m;

    /// <summary>The cost of a call, rounded half to even to six places; null when there is no price.</summary>
    /// <param name="price">The model's price, or null.</param>
    /// <param name="inputTokens">Every input token.</param>
    /// <param name="cachedInputTokens">The cached part of the input.</param>
    /// <param name="cacheWriteTokens">The cache-write part of the input.</param>
    /// <param name="outputTokens">Every output token.</param>
    /// <param name="units">Units, for a reranker.</param>
    /// <returns>The cost, or null.</returns>
    public static decimal? Compute(ModelPrice? price, long inputTokens, long cachedInputTokens, long cacheWriteTokens, long outputTokens, long units = 0)
    {
        if (price is null)
        {
            return null;
        }

        var uncached = Math.Max(0, inputTokens - cachedInputTokens - cacheWriteTokens);
        var cost = (uncached * price.InputPerMillion
                    + cachedInputTokens * price.CachedInputPerMillion
                    + cacheWriteTokens * price.CacheWritePerMillion
                    + outputTokens * price.OutputPerMillion) / Million
                   + units * price.PerThousandUnits / 1000m;
        return Math.Round(cost, 6, MidpointRounding.ToEven);
    }
}
