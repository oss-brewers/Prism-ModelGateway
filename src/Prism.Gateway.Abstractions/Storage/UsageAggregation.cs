using System.Globalization;
using System.Text;
using System.Text.Json;
using Prism.Gateway.Usage;

namespace Prism.Gateway.Storage;

/// <summary>Sums, keyset cursors and periods, shared by the in-memory stores and by adapters that want them.</summary>
public static class UsageAggregation
{
    /// <summary>The value of a record in a dimension.</summary>
    /// <param name="record">The record.</param>
    /// <param name="dimension">The dimension.</param>
    /// <returns>The value; empty when the record has none.</returns>
    public static string ValueOf(UsageRecord record, UsageDimension dimension)
    {
        ArgumentNullException.ThrowIfNull(record);
        return dimension switch
        {
            UsageDimension.Tenant => record.Tenant,
            UsageDimension.Day => DateOnly.FromDateTime(record.OccurredAt.UtcDateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            UsageDimension.Kind => WireNames.Kind(record.Kind),
            UsageDimension.Connection => record.Connection,
            UsageDimension.Model => record.Model,
            UsageDimension.Feature => record.Feature,
            UsageDimension.Outcome => WireNames.Outcome(record.Outcome),
            UsageDimension.User => record.Tags.UserId ?? string.Empty,
            UsageDimension.Session => record.Tags.SessionId ?? string.Empty,
            UsageDimension.Run => record.Tags.RunId ?? string.Empty,
            UsageDimension.Agent => record.Tags.Agent ?? string.Empty,
            UsageDimension.Resource => record.Tags.ResourceId ?? string.Empty,
            _ => string.Empty,
        };
    }

    /// <summary>One sum for each group. Unknown costs are left out of <c>Cost</c> and counted; currencies are never added together.</summary>
    /// <param name="records">The records.</param>
    /// <param name="groupBy">The dimensions.</param>
    /// <returns>The sums, ordered by their group.</returns>
    public static IReadOnlyList<UsageSum> Sum(IEnumerable<UsageRecord> records, IReadOnlyList<UsageDimension> groupBy)
    {
        ArgumentNullException.ThrowIfNull(groupBy);
        return records
            .GroupBy(r => string.Join("\u001f", groupBy.Select(d => ValueOf(r, d))) + "\u001e" + (r.Currency ?? string.Empty), StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g =>
            {
                var first = g.First();
                var priced = g.Where(r => r.Cost is not null).ToList();
                return new UsageSum
                {
                    Group = groupBy.ToDictionary(d => d, d => ValueOf(first, d)),
                    Calls = g.LongCount(),
                    Attempts = g.Sum(r => (long)r.Attempts),
                    InputTokens = g.Sum(r => r.InputTokens),
                    OutputTokens = g.Sum(r => r.OutputTokens),
                    CachedInputTokens = g.Sum(r => r.CachedInputTokens),
                    CacheWriteTokens = g.Sum(r => r.CacheWriteTokens),
                    ReasoningTokens = g.Sum(r => r.ReasoningTokens),
                    Units = g.Sum(r => r.Units),
                    Cost = priced.Count == 0 ? null : priced.Sum(r => r.Cost!.Value),
                    Currency = priced.Count == 0 ? null : first.Currency,
                    UnpricedCalls = g.LongCount(r => r.Cost is null),
                    Duration = TimeSpan.FromTicks(g.Sum(r => r.Duration.Ticks)),
                };
            })
            .ToList();
    }

    /// <summary>Validates a query: the page size and the range.</summary>
    /// <param name="query">The query.</param>
    public static void Validate(UsageQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.PageSize is < 1 or > UsageQuery.MaxPageSize)
        {
            throw new ArgumentOutOfRangeException(nameof(query), query.PageSize, $"A page holds from 1 to {UsageQuery.MaxPageSize} records.");
        }
    }

    /// <summary>Validates a sum query: <see cref="UsageDimension.Tenant"/> is valid across tenants only.</summary>
    /// <param name="query">The query.</param>
    /// <param name="acrossTenants">Whether the sum spans tenants.</param>
    public static void Validate(UsageSumQuery query, bool acrossTenants)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!acrossTenants && query.GroupBy.Contains(UsageDimension.Tenant))
        {
            throw new ArgumentException("The dimension Tenant is valid only in a sum across tenants.", nameof(query));
        }
    }

    /// <summary>The opaque cursor of a record: its time and its id.</summary>
    /// <param name="record">The last record of a page.</param>
    /// <returns>The cursor.</returns>
    public static string Cursor(UsageRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return Convert.ToBase64String(Encoding.UTF8.GetBytes($"{record.OccurredAt.UtcTicks}|{record.Id}"));
    }

    /// <summary>Reads a cursor.</summary>
    /// <param name="cursor">The cursor.</param>
    /// <returns>The time and the id.</returns>
    public static (DateTimeOffset OccurredAt, string Id) ReadCursor(string cursor)
    {
        try
        {
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(cursor)).Split('|', 2);
            return (new DateTimeOffset(long.Parse(parts[0], CultureInfo.InvariantCulture), TimeSpan.Zero), parts[1]);
        }
        catch (Exception ex) when (ex is FormatException or IndexOutOfRangeException or ArgumentException)
        {
            throw new ArgumentException("The cursor is not one this store issued.", nameof(cursor), ex);
        }
    }

    /// <summary>Whether a record comes after a cursor in the order newest first.</summary>
    /// <param name="record">The record.</param>
    /// <param name="cursor">The cursor.</param>
    /// <returns>Whether it belongs to a later page.</returns>
    public static bool IsAfter(UsageRecord record, (DateTimeOffset OccurredAt, string Id) cursor)
    {
        ArgumentNullException.ThrowIfNull(record);
        return record.OccurredAt < cursor.OccurredAt
            || (record.OccurredAt == cursor.OccurredAt && string.CompareOrdinal(record.Id, cursor.Id) < 0);
    }

    /// <summary>The start of the period of a quota kind that holds an instant, in UTC.</summary>
    /// <param name="kind">The kind.</param>
    /// <param name="at">The instant.</param>
    /// <returns>The first day of the period.</returns>
    public static DateOnly PeriodStart(QuotaKind kind, DateTimeOffset at)
    {
        var day = DateOnly.FromDateTime(at.UtcDateTime);
        return kind is QuotaKind.TokensPerDay or QuotaKind.CostPerDay ? day : new DateOnly(day.Year, day.Month, 1);
    }

    /// <summary>The start of the next period.</summary>
    /// <param name="kind">The kind.</param>
    /// <param name="at">The instant.</param>
    /// <returns>The instant the next period starts.</returns>
    public static DateTimeOffset NextPeriod(QuotaKind kind, DateTimeOffset at)
    {
        var start = PeriodStart(kind, at);
        var next = kind is QuotaKind.TokensPerDay or QuotaKind.CostPerDay ? start.AddDays(1) : start.AddMonths(1);
        return new DateTimeOffset(next.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
    }

    /// <summary>The amount a record adds to a counter of a kind: tokens are input plus output; cost where it is known.</summary>
    /// <param name="kind">The kind.</param>
    /// <param name="record">The record.</param>
    /// <returns>The amount.</returns>
    public static decimal Amount(QuotaKind kind, UsageRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return kind is QuotaKind.TokensPerDay or QuotaKind.TokensPerMonth ? record.QuotaTokens : record.Cost ?? 0m;
    }
}

/// <summary>The storage and wire names of enumerations: short snake-case text.</summary>
public static class WireNames
{
    /// <summary>The name of a kind.</summary>
    /// <param name="kind">The kind.</param>
    /// <returns>chat, embedding or rerank.</returns>
    public static string Kind(ModelKind kind) => kind switch { ModelKind.Embedding => "embedding", ModelKind.Rerank => "rerank", _ => "chat" };

    /// <summary>Reads a kind.</summary>
    /// <param name="name">The name.</param>
    /// <returns>The kind.</returns>
    public static ModelKind ParseKind(string name) => name switch { "embedding" => ModelKind.Embedding, "rerank" => ModelKind.Rerank, _ => ModelKind.Chat };

    /// <summary>The name of an outcome.</summary>
    /// <param name="outcome">The outcome.</param>
    /// <returns>succeeded, failed, cancelled or failed_over.</returns>
    public static string Outcome(UsageOutcome outcome) => outcome switch
    {
        UsageOutcome.Failed => "failed",
        UsageOutcome.Cancelled => "cancelled",
        UsageOutcome.FailedOver => "failed_over",
        _ => "succeeded",
    };

    /// <summary>Reads an outcome.</summary>
    /// <param name="name">The name.</param>
    /// <returns>The outcome.</returns>
    public static UsageOutcome ParseOutcome(string name) => name switch
    {
        "failed" => UsageOutcome.Failed,
        "cancelled" => UsageOutcome.Cancelled,
        "failed_over" => UsageOutcome.FailedOver,
        _ => UsageOutcome.Succeeded,
    };

    /// <summary>The name of a lane.</summary>
    /// <param name="lane">The lane.</param>
    /// <returns>interactive or background.</returns>
    public static string Lane(ModelLane lane) => lane == ModelLane.Background ? "background" : "interactive";

    /// <summary>The name of a quota kind.</summary>
    /// <param name="kind">The kind.</param>
    /// <returns>tokens_day, tokens_month, cost_day or cost_month.</returns>
    public static string Quota(QuotaKind kind) => kind switch
    {
        QuotaKind.TokensPerMonth => "tokens_month",
        QuotaKind.CostPerDay => "cost_day",
        QuotaKind.CostPerMonth => "cost_month",
        _ => "tokens_day",
    };

    /// <summary>Reads a quota kind.</summary>
    /// <param name="name">The name.</param>
    /// <returns>The kind.</returns>
    public static QuotaKind ParseQuota(string name) => name switch
    {
        "tokens_month" => QuotaKind.TokensPerMonth,
        "cost_day" => QuotaKind.CostPerDay,
        "cost_month" => QuotaKind.CostPerMonth,
        _ => QuotaKind.TokensPerDay,
    };
}

/// <summary>The rows of a tenant export: newline-delimited JSON under the column names of design 05, section 4.</summary>
public static class TenantExportFormat
{
    /// <summary>The format's name in the manifest.</summary>
    public const string FormatName = "prism-gateway-tenant-export";

    /// <summary>The format's version.</summary>
    public const int FormatVersion = 1;

    /// <summary>The row of a usage record. Costs and counters are decimal strings so that no reader rounds them.</summary>
    /// <param name="r">The record.</param>
    /// <returns>The row.</returns>
    public static Dictionary<string, object?> RecordRow(UsageRecord r)
    {
        ArgumentNullException.ThrowIfNull(r);
        return new Dictionary<string, object?>
        {
            ["tenant_id"] = r.Tenant,
            ["occurred_at"] = r.OccurredAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            ["id"] = r.Id,
            ["kind"] = WireNames.Kind(r.Kind),
            ["connection"] = r.Connection,
            ["provider"] = r.Provider,
            ["model"] = r.Model,
            ["input_tokens"] = r.InputTokens,
            ["output_tokens"] = r.OutputTokens,
            ["cached_input_tokens"] = r.CachedInputTokens,
            ["cache_write_tokens"] = r.CacheWriteTokens,
            ["reasoning_tokens"] = r.ReasoningTokens,
            ["units"] = r.Units,
            ["cost"] = r.Cost?.ToString(CultureInfo.InvariantCulture),
            ["currency"] = r.Currency,
            ["price_version"] = r.PriceVersion,
            ["outcome"] = WireNames.Outcome(r.Outcome),
            ["error_code"] = r.ErrorCode,
            ["attempts"] = r.Attempts,
            ["duration_ms"] = (long)r.Duration.TotalMilliseconds,
            ["feature"] = r.Feature,
            ["lane"] = WireNames.Lane(r.Lane),
            ["run_id"] = r.Tags.RunId,
            ["session_id"] = r.Tags.SessionId,
            ["user_id"] = r.Tags.UserId,
            ["agent"] = r.Tags.Agent,
            ["step"] = r.Tags.Step,
            ["resource_id"] = r.Tags.ResourceId,
            ["tags"] = r.Tags.Extra.Count == 0 ? null : r.Tags.Extra,
            ["trace_id"] = r.TraceId,
            ["format_version"] = UsageRecord.CurrentFormatVersion,
        };
    }

    /// <summary>Writes rows as newline-delimited JSON.</summary>
    /// <param name="writer">The export writer.</param>
    /// <param name="name">The file's name.</param>
    /// <param name="rows">The rows.</param>
    /// <param name="ct">Cancels the write.</param>
    /// <returns>The number of rows.</returns>
    public static async ValueTask<long> WriteNdjsonAsync(TenantExportWriter writer, string name, IEnumerable<IReadOnlyDictionary<string, object?>> rows, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(rows);
        await using var stream = await writer.OpenFileAsync(name, ct);
        long count = 0;
        foreach (var row in rows)
        {
            await JsonSerializer.SerializeAsync(stream, row, ExportJson.Options, ct);
            stream.WriteByte((byte)'\n');
            count++;
        }

        return count;
    }
}

internal static class ExportJson
{
    public static readonly JsonSerializerOptions Options = new() { WriteIndented = false };
}
