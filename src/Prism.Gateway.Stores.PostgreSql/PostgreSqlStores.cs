using System.Globalization;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Prism.Gateway.Storage;
using Prism.Gateway.Usage;

namespace Prism.Gateway.Stores.PostgreSql;

/// <summary>The ledger on PostgreSQL (design 05, sections 4.1 and 5). Hand-written SQL with parameters; <c>WHERE tenant_id = …</c> is always written, and
/// row-level security is the second layer.</summary>
public sealed class PostgreSqlUsageLedger(GatewayDataSource source, TimeProvider time) : IUsageLedger, ITenantDirectory
{
    private const string Columns = "tenant_id, occurred_at, id, kind, connection, provider, model, input_tokens, output_tokens, cached_input_tokens, cache_write_tokens, " +
        "reasoning_tokens, units, cost, currency, price_version, outcome, error_code, attempts, duration_ms, feature, lane, run_id, session_id, user_id, agent, step, " +
        "resource_id, tags, trace_id, format_version";

    /// <inheritdoc />
    public async ValueTask<AppendResult> AppendAsync(string tenant, IReadOnlyList<UsageRecord> records, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(records);
        GatewayTenants.Validate(tenant);
        if (records.Any(r => !string.Equals(r.Tenant, tenant, StringComparison.Ordinal)))
        {
            throw new ArgumentException("Every record of an append names the tenant of the append.", nameof(records));
        }

        if (records.Count == 0)
        {
            return default;
        }

        return await Db.RunAsync(source, tenant, async session =>
        {
            const string sql = """
                WITH inserted AS (
                    INSERT INTO prism_gateway.usage_records (tenant_id, occurred_at, id, kind, connection, provider, model, input_tokens, output_tokens, cached_input_tokens,
                        cache_write_tokens, reasoning_tokens, units, cost, currency, price_version, outcome, error_code, attempts, duration_ms, feature, lane, run_id,
                        session_id, user_id, agent, step, resource_id, tags, format_version, trace_id, recorded_at)
                    SELECT $1, r.occurred_at, r.id, r.kind, r.connection, r.provider, r.model, r.input_tokens, r.output_tokens, r.cached_input_tokens, r.cache_write_tokens,
                        r.reasoning_tokens, r.units, r.cost, r.currency, r.price_version, r.outcome, r.error_code, r.attempts, r.duration_ms, r.feature, r.lane, r.run_id,
                        r.session_id, r.user_id, r.agent, r.step, r.resource_id, r.tags::jsonb, 1, r.trace_id, $2
                    FROM unnest($3::timestamptz[], $4::uuid[], $5::text[], $6::text[], $7::text[], $8::text[], $9::bigint[], $10::bigint[], $11::bigint[], $12::bigint[],
                        $13::bigint[], $14::bigint[], $15::numeric[], $16::text[], $17::text[], $18::text[], $19::text[], $20::integer[], $21::bigint[], $22::text[], $23::text[],
                        $24::text[], $25::text[], $26::text[], $27::text[], $28::integer[], $29::text[], $30::text[], $31::text[])
                        AS r (occurred_at, id, kind, connection, provider, model, input_tokens, output_tokens, cached_input_tokens, cache_write_tokens, reasoning_tokens, units,
                        cost, currency, price_version, outcome, error_code, attempts, duration_ms, feature, lane, run_id, session_id, user_id, agent, step, resource_id, tags, trace_id)
                    ON CONFLICT (tenant_id, occurred_at, id) DO NOTHING
                    RETURNING occurred_at, input_tokens + output_tokens AS tokens, cost
                ),
                amounts AS (
                    SELECT 'tokens_day' AS kind, (occurred_at AT TIME ZONE 'UTC')::date AS period_start, sum(tokens)::numeric AS used FROM inserted GROUP BY 2
                    UNION ALL
                    SELECT 'tokens_month', date_trunc('month', occurred_at AT TIME ZONE 'UTC')::date, sum(tokens)::numeric FROM inserted GROUP BY 2
                    UNION ALL
                    SELECT 'cost_day', (occurred_at AT TIME ZONE 'UTC')::date, sum(cost) FROM inserted WHERE cost IS NOT NULL GROUP BY 2
                    UNION ALL
                    SELECT 'cost_month', date_trunc('month', occurred_at AT TIME ZONE 'UTC')::date, sum(cost) FROM inserted WHERE cost IS NOT NULL GROUP BY 2
                ),
                counters AS (
                    INSERT INTO prism_gateway.quota_usage (tenant_id, kind, period_start, used, updated_at)
                    SELECT $1, kind, period_start, used, $2 FROM amounts ORDER BY kind, period_start
                    ON CONFLICT (tenant_id, kind, period_start) DO UPDATE SET used = prism_gateway.quota_usage.used + EXCLUDED.used, updated_at = EXCLUDED.updated_at
                    RETURNING 1
                )
                SELECT (SELECT count(*) FROM inserted)::int, (SELECT count(*) FROM counters)::int;
                """;
            await using var command = session.Command(sql, tenant, time.GetUtcNow(),
                Array(NpgsqlDbType.TimestampTz, records.Select(r => r.OccurredAt.UtcDateTime).ToArray()),
                Array(NpgsqlDbType.Uuid, records.Select(r => Guid.Parse(r.Id)).ToArray()),
                Array(NpgsqlDbType.Text, records.Select(r => WireNames.Kind(r.Kind)).ToArray()),
                Array(NpgsqlDbType.Text, records.Select(r => r.Connection).ToArray()),
                Array(NpgsqlDbType.Text, records.Select(r => r.Provider).ToArray()),
                Array(NpgsqlDbType.Text, records.Select(r => r.Model).ToArray()),
                Array(NpgsqlDbType.Bigint, records.Select(r => r.InputTokens).ToArray()),
                Array(NpgsqlDbType.Bigint, records.Select(r => r.OutputTokens).ToArray()),
                Array(NpgsqlDbType.Bigint, records.Select(r => r.CachedInputTokens).ToArray()),
                Array(NpgsqlDbType.Bigint, records.Select(r => r.CacheWriteTokens).ToArray()),
                Array(NpgsqlDbType.Bigint, records.Select(r => r.ReasoningTokens).ToArray()),
                Array(NpgsqlDbType.Bigint, records.Select(r => r.Units).ToArray()),
                Array(NpgsqlDbType.Numeric, records.Select(r => r.Cost).ToArray()),
                Array(NpgsqlDbType.Text, records.Select(r => r.Currency).ToArray()),
                Array(NpgsqlDbType.Text, records.Select(r => r.PriceVersion).ToArray()),
                Array(NpgsqlDbType.Text, records.Select(r => WireNames.Outcome(r.Outcome)).ToArray()),
                Array(NpgsqlDbType.Text, records.Select(r => r.ErrorCode).ToArray()),
                Array(NpgsqlDbType.Integer, records.Select(r => r.Attempts).ToArray()),
                Array(NpgsqlDbType.Bigint, records.Select(r => (long)r.Duration.TotalMilliseconds).ToArray()),
                Array(NpgsqlDbType.Text, records.Select(r => r.Feature).ToArray()),
                Array(NpgsqlDbType.Text, records.Select(r => WireNames.Lane(r.Lane)).ToArray()),
                Array(NpgsqlDbType.Text, records.Select(r => r.Tags.RunId).ToArray()),
                Array(NpgsqlDbType.Text, records.Select(r => r.Tags.SessionId).ToArray()),
                Array(NpgsqlDbType.Text, records.Select(r => r.Tags.UserId).ToArray()),
                Array(NpgsqlDbType.Text, records.Select(r => r.Tags.Agent).ToArray()),
                Array(NpgsqlDbType.Integer, records.Select(r => r.Tags.Step).ToArray()),
                Array(NpgsqlDbType.Text, records.Select(r => r.Tags.ResourceId).ToArray()),
                Array(NpgsqlDbType.Text, records.Select(r => r.Tags.Extra.Count == 0 ? null : JsonSerializer.Serialize(r.Tags.Extra)).ToArray()),
                Array(NpgsqlDbType.Text, records.Select(r => r.TraceId).ToArray()));
            await using var reader = await command.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            var appended = reader.GetInt32(0);
            return new AppendResult(appended, records.Count - appended);
        }, ct);
    }

    /// <inheritdoc />
    public async ValueTask<UsagePage> QueryAsync(string tenant, UsageQuery query, CancellationToken ct)
    {
        UsageAggregation.Validate(query);
        GatewayTenants.Validate(tenant);
        ct.ThrowIfCancellationRequested();
        return await Db.RunAsync(source, tenant, async session =>
        {
            var (where, parameters) = Filter(tenant, query.Filter);
            if (query.Cursor is not null)
            {
                var (at, id) = UsageAggregation.ReadCursor(query.Cursor);
                parameters.Add(at.UtcDateTime);
                parameters.Add(Guid.Parse(id));
                where += $" AND (occurred_at, id) < (${parameters.Count - 1}, ${parameters.Count})";
            }

            parameters.Add(query.PageSize + 1);
            await using var command = session.Command($"SELECT {Columns} FROM prism_gateway.usage_records WHERE {where} ORDER BY occurred_at DESC, id DESC LIMIT ${parameters.Count}", [.. parameters]);
            var records = await ReadRecordsAsync(command, ct);
            var next = records.Count > query.PageSize ? UsageAggregation.Cursor(records[query.PageSize - 1]) : null;
            return new UsagePage(records.Take(query.PageSize).ToList(), next);
        }, ct);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<UsageSum>> SumAsync(string tenant, UsageSumQuery query, CancellationToken ct)
    {
        UsageAggregation.Validate(query, acrossTenants: false);
        GatewayTenants.Validate(tenant);
        return await Db.RunAsync(source, tenant, session => source.SumsFromRollup ? HybridSumAsync(session, tenant, query, ct) : SumAsync(session, tenant, query, ct), ct);
    }

    private static readonly HashSet<UsageDimension> RollupDimensions =
        [UsageDimension.Tenant, UsageDimension.Day, UsageDimension.Kind, UsageDimension.Connection, UsageDimension.Model, UsageDimension.Feature, UsageDimension.Outcome];

    /// <summary>Sums whole days that ended more than 24 hours ago from <c>usage_daily</c> and the rest from <c>usage_records</c>, then adds the parts
    /// (design 04, section 7). The roll-up is read only for days inside the span it covers (<c>rollup_state</c>), and not at all when a record of those
    /// days was recorded after it last ran; a sum that filters or groups by a tag reads the records alone, since the roll-up has no tags. One statement
    /// decides and sums on the server, so the sum is one round trip (design 05, section 9).</summary>
    private async ValueTask<IReadOnlyList<UsageSum>> HybridSumAsync(TenantSession session, string tenant, UsageSumQuery query, CancellationToken ct)
    {
        var filter = query.Filter;
        var tags = filter.Tags;
        var tagged = tags.RunId is not null || tags.SessionId is not null || tags.UserId is not null || tags.Agent is not null || tags.ResourceId is not null
            || tags.Step is not null || tags.Extra.Count > 0;
        if (tagged || !query.GroupBy.All(RollupDimensions.Contains))
        {
            return await SumAsync(session, tenant, query, ct);
        }

        const string Bounds = "occurred_at >= $1 AND occurred_at < $2";
        var (where, parameters) = Filter(tenant, filter);
        var others = where[Bounds.Length..]; // the tenant and the dimension filters, which usage_daily holds too
        parameters.Add(tenant);
        var t = $"${parameters.Count}";
        parameters.Add(time.GetUtcNow().UtcDateTime.AddHours(-24));
        var dayAgo = $"${parameters.Count}";
        var records = query.GroupBy.Select(Expression).ToList();
        var daily = query.GroupBy.Select(d => d == UsageDimension.Day ? "to_char(day, 'YYYY-MM-DD')" : Expression(d)).ToList();
        string Select(List<string> dimensions) => string.Concat(dimensions.Select((d, i) => $"{d} AS d{i}, "));
        string GroupBy(List<string> dimensions, string currency) => string.Join(", ", dimensions.Append(currency));
        var outer = string.Concat(query.GroupBy.Select((_, i) => $"d{i}, "));
        const string RecordSums = "count(*)::numeric AS calls, sum(attempts)::numeric AS attempts, sum(input_tokens)::numeric AS input, sum(output_tokens)::numeric AS output, " +
            "sum(cached_input_tokens)::numeric AS cached, sum(cache_write_tokens)::numeric AS cache_write, sum(reasoning_tokens)::numeric AS reasoning, sum(units)::numeric AS units, " +
            "sum(cost) AS cost, count(*) FILTER (WHERE cost IS NULL)::numeric AS unpriced, sum(duration_ms)::numeric AS duration";
        var sql = $"""
            WITH state AS (SELECT first_since, covered_until FROM prism_gateway.rollup_state WHERE id = 1),
            span AS (
                SELECT CASE WHEN f = date_trunc('day', f AT TIME ZONE 'UTC') AT TIME ZONE 'UTC' THEN (f AT TIME ZONE 'UTC')::date ELSE (f AT TIME ZONE 'UTC')::date + 1 END AS first_day,
                    (least($2, covered_until, {dayAgo}) AT TIME ZONE 'UTC')::date AS end_day, covered_until
                FROM state, LATERAL (SELECT greatest($1, first_since) AS f) start
            ),
            rolled AS (
                SELECT first_day, end_day, first_day::timestamp AT TIME ZONE 'UTC' AS from_at, end_day::timestamp AT TIME ZONE 'UTC' AS to_at FROM span
                WHERE first_day < end_day AND NOT EXISTS (
                    SELECT 1 FROM prism_gateway.usage_records r WHERE r.tenant_id = {t} AND r.recorded_at >= span.covered_until
                        AND r.occurred_at >= span.first_day::timestamp AT TIME ZONE 'UTC' AND r.occurred_at < span.end_day::timestamp AT TIME ZONE 'UTC')
            ),
            parts AS (
                SELECT {Select(records)} coalesce(currency, '') AS cur, {RecordSums}
                FROM prism_gateway.usage_records WHERE {where} AND occurred_at < coalesce((SELECT from_at FROM rolled), $2)
                GROUP BY {GroupBy(records, "coalesce(currency, '')")}
                UNION ALL
                SELECT {Select(records)} coalesce(currency, ''), {RecordSums}
                FROM prism_gateway.usage_records WHERE {where} AND occurred_at >= (SELECT to_at FROM rolled)
                GROUP BY {GroupBy(records, "coalesce(currency, '')")}
                UNION ALL
                SELECT {Select(daily)} currency, sum(calls)::numeric, sum(attempts)::numeric, sum(input_tokens)::numeric, sum(output_tokens)::numeric,
                    sum(cached_input_tokens)::numeric, sum(cache_write_tokens)::numeric, sum(reasoning_tokens)::numeric, sum(units)::numeric, sum(cost),
                    coalesce(sum(calls) FILTER (WHERE currency = ''), 0)::numeric, sum(duration_ms)::numeric
                FROM prism_gateway.usage_daily WHERE day >= (SELECT first_day FROM rolled) AND day < (SELECT end_day FROM rolled){others}
                GROUP BY {GroupBy(daily, "currency")}
            )
            SELECT {outer} cur, sum(calls), sum(attempts), sum(input), sum(output), sum(cached), sum(cache_write), sum(reasoning), sum(units), sum(cost), sum(unpriced), sum(duration)
            FROM parts GROUP BY {outer} cur
            """;
        await using var command = session.Command(sql, [.. parameters]);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var sums = new List<UsageSum>();
        while (await reader.ReadAsync(ct))
        {
            var n = query.GroupBy.Count;
            var currency = reader.GetString(n);
            sums.Add(new UsageSum
            {
                Group = query.GroupBy.Select((d, i) => (d, Value: reader.IsDBNull(i) ? string.Empty : reader.GetString(i))).ToDictionary(x => x.d, x => x.Value),
                Calls = (long)reader.GetDecimal(n + 1),
                Attempts = (long)reader.GetDecimal(n + 2),
                InputTokens = (long)reader.GetDecimal(n + 3),
                OutputTokens = (long)reader.GetDecimal(n + 4),
                CachedInputTokens = (long)reader.GetDecimal(n + 5),
                CacheWriteTokens = (long)reader.GetDecimal(n + 6),
                ReasoningTokens = (long)reader.GetDecimal(n + 7),
                Units = (long)reader.GetDecimal(n + 8),
                Cost = reader.IsDBNull(n + 9) ? null : reader.GetDecimal(n + 9),
                Currency = currency.Length == 0 ? null : currency,
                UnpricedCalls = (long)reader.GetDecimal(n + 10),
                Duration = TimeSpan.FromMilliseconds((double)reader.GetDecimal(n + 11)),
            });
        }

        return Merge(sums, query.GroupBy);
    }

    /// <summary>Adds the sums of the same group and currency, in the order of the records path; an unknown cost stays unknown.</summary>
    internal static IReadOnlyList<UsageSum> Merge(IEnumerable<UsageSum> parts, IReadOnlyList<UsageDimension> groupBy) =>
        parts.GroupBy(s => string.Join('\u001f', groupBy.Select(d => s.Group.GetValueOrDefault(d) ?? string.Empty).Append(s.Currency ?? string.Empty)), StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new UsageSum
            {
                Group = g.First().Group,
                Calls = g.Sum(s => s.Calls),
                Attempts = g.Sum(s => s.Attempts),
                InputTokens = g.Sum(s => s.InputTokens),
                OutputTokens = g.Sum(s => s.OutputTokens),
                CachedInputTokens = g.Sum(s => s.CachedInputTokens),
                CacheWriteTokens = g.Sum(s => s.CacheWriteTokens),
                ReasoningTokens = g.Sum(s => s.ReasoningTokens),
                Units = g.Sum(s => s.Units),
                Cost = g.Any(s => s.Cost is not null) ? g.Sum(s => s.Cost ?? 0m) : null,
                Currency = g.First().Currency,
                UnpricedCalls = g.Sum(s => s.UnpricedCalls),
                Duration = TimeSpan.FromTicks(g.Sum(s => s.Duration.Ticks)),
            })
            .ToList();

    /// <summary>Sums in SQL, grouped by the dimensions and the currency; an unknown cost is left out and counted.</summary>
    internal static async ValueTask<IReadOnlyList<UsageSum>> SumAsync(TenantSession session, string? tenant, UsageSumQuery query, CancellationToken ct)
    {
        var (where, parameters) = Filter(tenant, query.Filter);
        var dimensions = query.GroupBy.Select(Expression).ToList();
        var select = string.Concat(dimensions.Select((d, i) => $"{d} AS d{i}, "));
        var groupBy = string.Join(", ", dimensions.Append("coalesce(currency, '')"));
        var sql = $"""
            SELECT {select} coalesce(currency, ''), count(*), sum(attempts), sum(input_tokens), sum(output_tokens), sum(cached_input_tokens), sum(cache_write_tokens),
                sum(reasoning_tokens), sum(units), sum(cost), count(*) FILTER (WHERE cost IS NULL), sum(duration_ms)
            FROM prism_gateway.usage_records WHERE {where} GROUP BY {groupBy} ORDER BY {groupBy}
            """;
        await using var command = session.Command(sql, [.. parameters]);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var sums = new List<UsageSum>();
        while (await reader.ReadAsync(ct))
        {
            var n = dimensions.Count;
            var currency = reader.GetString(n);
            sums.Add(new UsageSum
            {
                Group = query.GroupBy.Select((d, i) => (d, Value: reader.IsDBNull(i) ? string.Empty : reader.GetString(i))).ToDictionary(x => x.d, x => x.Value),
                Calls = reader.GetInt64(n + 1),
                Attempts = reader.GetInt64(n + 2),
                InputTokens = (long)reader.GetDecimal(n + 3),
                OutputTokens = (long)reader.GetDecimal(n + 4),
                CachedInputTokens = (long)reader.GetDecimal(n + 5),
                CacheWriteTokens = (long)reader.GetDecimal(n + 6),
                ReasoningTokens = (long)reader.GetDecimal(n + 7),
                Units = (long)reader.GetDecimal(n + 8),
                Cost = reader.IsDBNull(n + 9) ? null : reader.GetDecimal(n + 9),
                Currency = currency.Length == 0 ? null : currency,
                UnpricedCalls = reader.GetInt64(n + 10),
                Duration = TimeSpan.FromMilliseconds((double)reader.GetDecimal(n + 11)),
            });
        }

        return sums;
    }

    /// <inheritdoc />
    public async ValueTask<long> RemoveTagsAsync(string tenant, UsageTagFilter filter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);
        GatewayTenants.Validate(tenant);
        if (filter.IsEmpty)
        {
            throw new ArgumentException("Set at least one of UserId, SessionId and RunId.", nameof(filter));
        }

        return await Db.RunAsync(source, tenant, async session =>
        {
            await using var command = session.Command("""
                UPDATE prism_gateway.usage_records SET run_id = NULL, session_id = NULL, user_id = NULL, tags = NULL, trace_id = NULL
                WHERE tenant_id = $1 AND ($2::text IS NULL OR user_id = $2) AND ($3::text IS NULL OR session_id = $3) AND ($4::text IS NULL OR run_id = $4)
                """, tenant, Text(filter.UserId), Text(filter.SessionId), Text(filter.RunId));
            return (long)await command.ExecuteNonQueryAsync(ct);
        }, ct);
    }

    /// <inheritdoc />
    public async ValueTask<UsageRemoval> PurgeAsync(string tenant, DateTimeOffset recordsBefore, DateOnly dailyBefore, CancellationToken ct)
    {
        GatewayTenants.Validate(tenant);
        return await Db.RunAsync(source, tenant, async session =>
        {
            await using var command = session.Command("""
                WITH r AS (DELETE FROM prism_gateway.usage_records WHERE tenant_id = $1 AND occurred_at < $2 RETURNING 1),
                     d AS (DELETE FROM prism_gateway.usage_daily WHERE tenant_id = $1 AND day < $3 RETURNING 1),
                     c AS (DELETE FROM prism_gateway.quota_usage WHERE tenant_id = $1 AND
                           ((kind IN ('tokens_day', 'cost_day') AND period_start + 1 <= $4) OR (kind IN ('tokens_month', 'cost_month') AND (period_start + interval '1 month')::date <= $4))
                           RETURNING 1)
                SELECT (SELECT count(*) FROM r), (SELECT count(*) FROM d), (SELECT count(*) FROM c)
                """, tenant, recordsBefore.UtcDateTime, dailyBefore, DateOnly.FromDateTime(recordsBefore.UtcDateTime));
            await using var reader = await command.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            return new UsageRemoval(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
        }, ct);
    }

    /// <inheritdoc />
    public async ValueTask<UsageRemoval> DeleteTenantAsync(string tenant, CancellationToken ct)
    {
        GatewayTenants.Validate(tenant);
        return await Db.RunAsync(source, tenant, async session =>
        {
            await using var command = session.Command("""
                WITH r AS (DELETE FROM prism_gateway.usage_records WHERE tenant_id = $1 RETURNING 1),
                     d AS (DELETE FROM prism_gateway.usage_daily WHERE tenant_id = $1 RETURNING 1),
                     c AS (DELETE FROM prism_gateway.quota_usage WHERE tenant_id = $1 RETURNING 1)
                SELECT (SELECT count(*) FROM r), (SELECT count(*) FROM d), (SELECT count(*) FROM c)
                """, tenant);
            await using var reader = await command.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            return new UsageRemoval(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
        }, ct);
    }

    /// <inheritdoc />
    public async ValueTask ExportTenantAsync(string tenant, TenantExportWriter writer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(writer);
        GatewayTenants.Validate(tenant);
        var (records, daily, counters) = await Db.RunAsync(source, tenant, async session =>
        {
            await using var recordCommand = session.Command($"SELECT {Columns} FROM prism_gateway.usage_records WHERE tenant_id = $1 ORDER BY occurred_at, id", tenant);
            var recordRows = await ReadRecordsAsync(recordCommand, ct);
            var dailyRows = await RowsAsync(session.Command("SELECT * FROM prism_gateway.usage_daily WHERE tenant_id = $1 ORDER BY day", tenant), ct);
            var counterRows = await RowsAsync(session.Command("SELECT tenant_id, kind, period_start, used, warned_at FROM prism_gateway.quota_usage WHERE tenant_id = $1 ORDER BY period_start, kind", tenant), ct);
            return (recordRows, dailyRows, counterRows);
        }, ct);
        await TenantExportFormat.WriteNdjsonAsync(writer, "usage_records.ndjson", records.Select(TenantExportFormat.RecordRow), ct);
        await TenantExportFormat.WriteNdjsonAsync(writer, "usage_daily.ndjson", daily, ct);
        await TenantExportFormat.WriteNdjsonAsync(writer, "quota_usage.ndjson", counters, ct);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<string>> ListTenantsAsync(CancellationToken ct) =>
        await Db.RunScopeAsync(source, "system", async session =>
        {
            await using var command = session.Command("""
                SELECT tenant_id FROM prism_gateway.usage_records UNION SELECT tenant_id FROM prism_gateway.tenant_settings
                UNION SELECT tenant_id FROM prism_gateway.quota_usage ORDER BY 1
                """);
            var tenants = new List<string>();
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                tenants.Add(reader.GetString(0));
            }

            return (IReadOnlyList<string>)tenants;
        }, ct);

    internal static (string Where, List<object?> Parameters) Filter(string? tenant, UsageFilter filter)
    {
        var where = new StringBuilder("occurred_at >= $1 AND occurred_at < $2");
        var parameters = new List<object?> { filter.From.UtcDateTime, filter.To.UtcDateTime };
        void Add(string column, object? value)
        {
            if (value is null)
            {
                return;
            }

            parameters.Add(value);
            where.Append(CultureInfo.InvariantCulture, $" AND {column} = ${parameters.Count}");
        }

        if (tenant is not null)
        {
            Add("tenant_id", tenant);
        }

        Add("kind", filter.Kind is { } kind ? WireNames.Kind(kind) : null);
        Add("connection", filter.Connection);
        Add("model", filter.Model);
        Add("feature", filter.Feature);
        Add("outcome", filter.Outcome is { } outcome ? WireNames.Outcome(outcome) : null);
        Add("run_id", filter.Tags.RunId);
        Add("session_id", filter.Tags.SessionId);
        Add("user_id", filter.Tags.UserId);
        Add("agent", filter.Tags.Agent);
        Add("resource_id", filter.Tags.ResourceId);
        Add("step", filter.Tags.Step);
        foreach (var (key, value) in filter.Tags.Extra)
        {
            parameters.Add(key);
            parameters.Add(value);
            where.Append(CultureInfo.InvariantCulture, $" AND tags ->> ${parameters.Count - 1} = ${parameters.Count}");
        }

        return (where.ToString(), parameters);
    }

    private static string Expression(UsageDimension dimension) => dimension switch
    {
        UsageDimension.Tenant => "tenant_id",
        UsageDimension.Day => "to_char((occurred_at AT TIME ZONE 'UTC')::date, 'YYYY-MM-DD')",
        UsageDimension.Kind => "kind",
        UsageDimension.Connection => "connection",
        UsageDimension.Model => "model",
        UsageDimension.Feature => "feature",
        UsageDimension.Outcome => "outcome",
        UsageDimension.User => "coalesce(user_id, '')",
        UsageDimension.Session => "coalesce(session_id, '')",
        UsageDimension.Run => "coalesce(run_id, '')",
        UsageDimension.Agent => "coalesce(agent, '')",
        _ => "coalesce(resource_id, '')",
    };

    private static NpgsqlParameter Array(NpgsqlDbType type, Array values) => new() { NpgsqlDbType = NpgsqlDbType.Array | type, Value = values };

    private static NpgsqlParameter Text(string? value) => new() { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)value ?? DBNull.Value };

    private static async Task<List<UsageRecord>> ReadRecordsAsync(NpgsqlBatch command, CancellationToken ct)
    {
        var records = new List<UsageRecord>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            string? S(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
            var extra = S(28) is { } json ? JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? [] : new Dictionary<string, string>();
            var tags = new ModelCallTags
            {
                RunId = S(22), SessionId = S(23), UserId = S(24), Agent = S(25), Step = reader.IsDBNull(26) ? null : reader.GetInt32(26), ResourceId = S(27), Extra = extra,
            };
            records.Add(new UsageRecord
            {
                Tenant = reader.GetString(0),
                OccurredAt = new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc)),
                Id = reader.GetGuid(2).ToString(),
                Kind = WireNames.ParseKind(reader.GetString(3)),
                Connection = reader.GetString(4),
                Provider = reader.GetString(5),
                Model = reader.GetString(6),
                InputTokens = reader.GetInt64(7),
                OutputTokens = reader.GetInt64(8),
                CachedInputTokens = reader.GetInt64(9),
                CacheWriteTokens = reader.GetInt64(10),
                ReasoningTokens = reader.GetInt64(11),
                Units = reader.GetInt64(12),
                Cost = reader.IsDBNull(13) ? null : reader.GetDecimal(13),
                Currency = S(14),
                PriceVersion = S(15),
                Outcome = WireNames.ParseOutcome(reader.GetString(16)),
                ErrorCode = S(17),
                Attempts = reader.GetInt32(18),
                Duration = TimeSpan.FromMilliseconds(reader.GetInt64(19)),
                Feature = reader.GetString(20),
                Lane = reader.GetString(21) == "background" ? ModelLane.Background : ModelLane.Interactive,
                Tags = tags.RunId is null && tags.SessionId is null && tags.UserId is null && tags.Agent is null && tags.Step is null && tags.ResourceId is null && extra.Count == 0
                    ? ModelCallTags.None : tags,
                TraceId = S(29),
            });
            if (reader.GetInt16(30) > UsageRecord.CurrentFormatVersion)
            {
                // A reader ignores fields it does not know and refuses a format it cannot read (rolling upgrade, design 05 section 6).
                throw new GatewayUnavailableException($"A usage record is in format {reader.GetInt16(30)}, newer than this release reads ({UsageRecord.CurrentFormatVersion}). Upgrade the host.");
            }
        }

        return records;
    }

    private static async Task<List<IReadOnlyDictionary<string, object?>>> RowsAsync(NpgsqlBatch command, CancellationToken ct)
    {
        await using (command)
        {
            var rows = new List<IReadOnlyDictionary<string, object?>>();
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var row = new Dictionary<string, object?>();
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i) switch
                    {
                        decimal d => d.ToString(CultureInfo.InvariantCulture),
                        DateTime t => DateTime.SpecifyKind(t, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture),
                        DateOnly day => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        var v => v,
                    };
                }

                rows.Add(row);
            }

            return rows;
        }
    }
}

/// <summary>The quota store on PostgreSQL.</summary>
public sealed class PostgreSqlQuotaStore(GatewayDataSource source, TimeProvider time) : IQuotaStore
{
    /// <inheritdoc />
    public async ValueTask<TenantQuotas?> GetLimitsAsync(string tenant, CancellationToken ct)
    {
        GatewayTenants.Validate(tenant);
        var limits = await Db.RunAsync(source, tenant, async session =>
        {
            await using var command = session.Command(LimitsSql, tenant);
            await using var reader = await command.ExecuteReaderAsync(ct);
            return await ReadLimitsAsync(reader, ct);
        }, ct);
        return limits.Any ? limits : null;
    }

    /// <inheritdoc />
    public async ValueTask SetLimitsAsync(string tenant, TenantQuotas limits, string changedBy, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(limits);
        GatewayTenants.Validate(tenant);
        await Db.RunAsync(source, tenant, async session =>
        {
            // One batch, so one round trip and one transaction for the four kinds.
            await using var batch = session.Batch([.. Enum.GetValues<QuotaKind>().Select(kind => limits.Get(kind) is { } value
                ? ("""
                    INSERT INTO prism_gateway.quotas (tenant_id, kind, limit_value, updated_at, updated_by) VALUES ($1, $2, $3, $4, $5)
                    ON CONFLICT (tenant_id, kind) DO UPDATE SET limit_value = EXCLUDED.limit_value, updated_at = EXCLUDED.updated_at, updated_by = EXCLUDED.updated_by
                    """, new object?[] { tenant, WireNames.Quota(kind), value, time.GetUtcNow(), changedBy })
                : ("DELETE FROM prism_gateway.quotas WHERE tenant_id = $1 AND kind = $2", new object?[] { tenant, WireNames.Quota(kind) }))]);
            await batch.ExecuteNonQueryAsync(ct);
            return 0;
        }, ct);
    }

    /// <inheritdoc />
    public async ValueTask<QuotaSnapshot> GetUsageAsync(string tenant, DateTimeOffset at, CancellationToken ct)
    {
        GatewayTenants.Validate(tenant);
        return await Db.RunAsync(source, tenant, async session =>
        {
            var periods = Enum.GetValues<QuotaKind>().ToDictionary(k => k, k => UsageAggregation.PeriodStart(k, at));
            var found = new Dictionary<QuotaKind, (decimal Used, DateTimeOffset? Warned)>();
            // The limits and the counters in one batch: one round trip, the read a call can wait for (design 05, section 9).
            await using var command = session.Batch((LimitsSql, [tenant]), ("""
                SELECT kind, used, warned_at FROM prism_gateway.quota_usage
                WHERE tenant_id = $1 AND ((kind IN ('tokens_day', 'cost_day') AND period_start = $2) OR (kind IN ('tokens_month', 'cost_month') AND period_start = $3))
                """, [tenant, periods[QuotaKind.TokensPerDay], periods[QuotaKind.TokensPerMonth]]));
            TenantQuotas limits;
            await using (var reader = await command.ExecuteReaderAsync(ct))
            {
                limits = await ReadLimitsAsync(reader, ct);
                await reader.NextResultAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    found[WireNames.ParseQuota(reader.GetString(0))] = (reader.GetDecimal(1),
                        reader.IsDBNull(2) ? null : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc)));
                }
            }

            var counters = Enum.GetValues<QuotaKind>().Select(k => new QuotaCounter(k, periods[k], found.TryGetValue(k, out var f) ? f.Used : 0m, found.TryGetValue(k, out var w) ? w.Warned : null)).ToList();
            return new QuotaSnapshot(limits, counters, at);
        }, ct);
    }

    /// <inheritdoc />
    public async ValueTask<bool> MarkWarnedAsync(string tenant, QuotaKind kind, DateOnly periodStart, DateTimeOffset at, CancellationToken ct)
    {
        GatewayTenants.Validate(tenant);
        return await Db.RunAsync(source, tenant, async session =>
        {
            // The row is made if missing, then one conditional update: the caller that changed the row raises the warning. One batch, one round trip.
            object?[] parameters = [tenant, WireNames.Quota(kind), periodStart, at.UtcDateTime];
            await using var mark = session.Batch(
                ("INSERT INTO prism_gateway.quota_usage (tenant_id, kind, period_start, used, updated_at) VALUES ($1, $2, $3, 0, $4) ON CONFLICT DO NOTHING", parameters),
                ("UPDATE prism_gateway.quota_usage SET warned_at = $4 WHERE tenant_id = $1 AND kind = $2 AND period_start = $3 AND warned_at IS NULL RETURNING 1", parameters));
            return await mark.ExecuteScalarAsync(ct) is not null;
        }, ct);
    }

    private const string LimitsSql = "SELECT kind, limit_value FROM prism_gateway.quotas WHERE tenant_id = $1";

    private static async ValueTask<TenantQuotas> ReadLimitsAsync(NpgsqlDataReader reader, CancellationToken ct)
    {
        var values = new Dictionary<QuotaKind, decimal>();
        while (await reader.ReadAsync(ct))
        {
            values[WireNames.ParseQuota(reader.GetString(0))] = reader.GetDecimal(1);
        }

        return new TenantQuotas
        {
            TokensPerDay = values.TryGetValue(QuotaKind.TokensPerDay, out var a) ? (long)a : null,
            TokensPerMonth = values.TryGetValue(QuotaKind.TokensPerMonth, out var b) ? (long)b : null,
            CostPerDay = values.TryGetValue(QuotaKind.CostPerDay, out var c) ? c : null,
            CostPerMonth = values.TryGetValue(QuotaKind.CostPerMonth, out var d) ? d : null,
        };
    }
}

/// <summary>Versioned tenant settings on PostgreSQL. An update inserts the next version and fails on a stale expected version; the inserting transaction
/// announces the change with <c>NOTIFY</c> (design 05, section 4.5).</summary>
public sealed class PostgreSqlTenantSettingsStore(GatewayDataSource source, TimeProvider time) : ITenantSettingsStore
{
    /// <inheritdoc />
    public async ValueTask<TenantSettingsVersion?> GetAsync(string tenant, int? version, CancellationToken ct)
    {
        GatewayTenants.Validate(tenant);
        return await Db.RunAsync(source, tenant, async session =>
        {
            await using var command = version is null
                ? session.Command("SELECT version, settings::text, changed_by, changed_at, format_version FROM prism_gateway.tenant_settings WHERE tenant_id = $1 ORDER BY version DESC LIMIT 1", tenant)
                : session.Command("SELECT version, settings::text, changed_by, changed_at, format_version FROM prism_gateway.tenant_settings WHERE tenant_id = $1 AND version = $2", tenant, version.Value);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
            {
                return null;
            }

            if (reader.GetInt16(4) > TenantSettingsJson.FormatVersion)
            {
                throw new GatewayUnavailableException($"The stored settings are in format {reader.GetInt16(4)}, which this release cannot read. Upgrade the host.");
            }

            var settings = JsonSerializer.Deserialize<TenantModelSettings>(reader.GetString(1), TenantSettingsJson.Options) ?? TenantModelSettings.Empty;
            return new TenantSettingsVersion(tenant, reader.GetInt32(0), settings, reader.GetString(2), new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc)));
        }, ct);
    }

    /// <inheritdoc />
    public async ValueTask<TenantSettingsVersion> UpdateAsync(string tenant, TenantModelSettings settings, int expectedVersion, string changedBy, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        GatewayTenants.Validate(tenant);
        var at = time.GetUtcNow();
        try
        {
            var written = await Db.RunAsync(source, tenant, async session =>
            {
                // The insert and its notification in one statement: one round trip, and the notification only when a version was written.
                await using var command = session.Command("""
                    WITH written AS (
                        INSERT INTO prism_gateway.tenant_settings (tenant_id, version, settings, format_version, changed_by, changed_at)
                        SELECT $1, $2 + 1, $3::jsonb, $4, $5, $6
                        WHERE coalesce((SELECT max(version) FROM prism_gateway.tenant_settings WHERE tenant_id = $1), 0) = $2
                        RETURNING tenant_id)
                    SELECT pg_notify('prism_gateway_settings', tenant_id) FROM written
                    """, tenant, expectedVersion, JsonSerializer.Serialize(settings, TenantSettingsJson.Options), (short)TenantSettingsJson.FormatVersion, changedBy, at.UtcDateTime);
                var rows = 0;
                await using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    rows++;
                }

                return rows;
            }, ct);
            if (written == 1)
            {
                return new TenantSettingsVersion(tenant, expectedVersion + 1, settings, changedBy, at);
            }
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            // two writers with the same expected version meet on the primary key
        }

        throw new GatewayConfigurationException($"The settings of the tenant are no longer at version {expectedVersion}. Read them again and retry.", GatewayErrorCodes.SettingsVersionConflict);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<TenantSettingsVersionInfo>> ListVersionsAsync(string tenant, int limit, CancellationToken ct)
    {
        GatewayTenants.Validate(tenant);
        return await Db.RunAsync(source, tenant, async session =>
        {
            await using var command = session.Command("SELECT version, changed_by, changed_at FROM prism_gateway.tenant_settings WHERE tenant_id = $1 ORDER BY version DESC LIMIT $2",
                tenant, Math.Max(0, limit));
            var list = new List<TenantSettingsVersionInfo>();
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                list.Add(new TenantSettingsVersionInfo(reader.GetInt32(0), reader.GetString(1), new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc))));
            }

            return (IReadOnlyList<TenantSettingsVersionInfo>)list;
        }, ct);
    }

    /// <inheritdoc />
    public async ValueTask<int> DeleteAsync(string tenant, CancellationToken ct)
    {
        GatewayTenants.Validate(tenant);
        return await Db.RunAsync(source, tenant, async session =>
        {
            await using var command = session.Command("""
                WITH removed AS (DELETE FROM prism_gateway.tenant_settings WHERE tenant_id = $1 RETURNING 1)
                SELECT (SELECT count(*) FROM removed)::int, pg_notify('prism_gateway_settings', $1)
                """, tenant);
            return Convert.ToInt32(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        }, ct);
    }
}

/// <summary>Hears <c>NOTIFY prism_gateway_settings</c> on one connection and tells subscribers which tenant changed. A process that cannot listen relies on
/// the settings cache's expiry.</summary>
public sealed class PostgreSqlTenantSettingsChanges(GatewayDataSource source) : ITenantSettingsChanges, IAsyncDisposable
{
    private readonly List<Action<string>> _subscribers = [];
    private readonly CancellationTokenSource _stop = new();
    private Task? _listener;

    /// <inheritdoc />
    public IDisposable Subscribe(Action<string> onTenantChanged)
    {
        lock (_subscribers)
        {
            _subscribers.Add(onTenantChanged);
            _listener ??= Task.Run(ListenAsync);
        }

        return new Subscription(this, onTenantChanged);
    }

    private async Task ListenAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await using var connection = await source.DataSource.OpenConnectionAsync(_stop.Token);
                connection.Notification += (_, e) =>
                {
                    Action<string>[] subscribers;
                    lock (_subscribers)
                    {
                        subscribers = [.. _subscribers];
                    }

                    foreach (var subscriber in subscribers)
                    {
                        subscriber(e.Payload);
                    }
                };
                await using (var listen = new NpgsqlCommand("LISTEN prism_gateway_settings", connection))
                {
                    await listen.ExecuteNonQueryAsync(_stop.Token);
                }

                while (!_stop.IsCancellationRequested)
                {
                    await connection.WaitAsync(_stop.Token);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is NpgsqlException or System.Net.Sockets.SocketException or IOException)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None);
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (_listener is not null)
        {
            await _listener.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        _stop.Dispose();
    }

    private sealed class Subscription(PostgreSqlTenantSettingsChanges owner, Action<string> callback) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._subscribers)
            {
                owner._subscribers.Remove(callback);
            }
        }
    }
}

/// <summary>Sums across tenants under the management scope, on a session of its own (GW-TEN-8).</summary>
public sealed class PostgreSqlGatewayManagementReader(GatewayDataSource source) : IGatewayManagementReader
{
    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<UsageSum>> SumAsync(GatewayManagementScope scope, UsageSumQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        UsageAggregation.Validate(query, acrossTenants: true);
        return await Db.RunScopeAsync(source, "management", session => PostgreSqlUsageLedger.SumAsync(session, null, query, ct), ct);
    }
}

/// <summary>The store's own view of its health: it answers, its schema is supported, and partitions remain (design 07, section 6).</summary>
public sealed class PostgreSqlStoreHealthProbe(GatewayDataSource source, TimeProvider time) : IStoreHealthProbe
{
    /// <inheritdoc />
    public async ValueTask<StoreHealth> CheckAsync(CancellationToken ct)
    {
        try
        {
            await SchemaGuard.CheckAsync(source, refuseBypassRls: false, ct);
            await using var connection = await source.DataSource.OpenConnectionAsync(ct);
            await using var command = new NpgsqlCommand("""
                SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = 'prism_gateway' AND c.relname LIKE 'usage_records_y%' AND c.relname >= $1
                """, connection);
            var month = time.GetUtcNow().UtcDateTime;
            command.Parameters.Add(new NpgsqlParameter { Value = $"usage_records_y{month:yyyy}m{month:MM}" });
            var ahead = Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
            return ahead < 2 ? new StoreHealth(StoreHealthStatus.Degraded, "partitions.low") : new StoreHealth(StoreHealthStatus.Healthy, "store.ok");
        }
        catch (GatewayConfigurationException)
        {
            return new StoreHealth(StoreHealthStatus.Unhealthy, "schema.unsupported");
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or GatewayUnavailableException)
        {
            return new StoreHealth(StoreHealthStatus.Unhealthy, "store.unreachable");
        }
    }
}
