namespace Prism.Gateway.Usage;

/// <summary>One model call that reached a provider (design 04, section 2). It has no field that could hold content (GW-USE-6).</summary>
public sealed record UsageRecord
{
    /// <summary>The format this record is written in, for rolling upgrades.</summary>
    public const int CurrentFormatVersion = 1;

    /// <summary>A version 7 UUID, made by the metering decorator.</summary>
    public required string Id { get; init; }

    /// <summary>The tenant.</summary>
    public required string Tenant { get; init; }

    /// <summary>Chat, embedding or rerank.</summary>
    public required ModelKind Kind { get; init; }

    /// <summary>The connection.</summary>
    public required string Connection { get; init; }

    /// <summary>The provider's id, such as <c>anthropic</c>.</summary>
    public required string Provider { get; init; }

    /// <summary>The model.</summary>
    public required string Model { get; init; }

    /// <summary>Every input token, the two cache counts included.</summary>
    public long InputTokens { get; init; }

    /// <summary>Every output token, reasoning included.</summary>
    public long OutputTokens { get; init; }

    /// <summary>The part of the input read from the provider's cache.</summary>
    public long CachedInputTokens { get; init; }

    /// <summary>The part of the input written to it.</summary>
    public long CacheWriteTokens { get; init; }

    /// <summary>The part of the output that was reasoning.</summary>
    public long ReasoningTokens { get; init; }

    /// <summary>A reranker: the documents scored; otherwise 0.</summary>
    public long Units { get; init; }

    /// <summary>Null when the model has no price.</summary>
    public decimal? Cost { get; init; }

    /// <summary>Null when <see cref="Cost"/> is null.</summary>
    public string? Currency { get; init; }

    /// <summary>The version of the price table in effect.</summary>
    public string? PriceVersion { get; init; }

    /// <summary>How the call ended.</summary>
    public required UsageOutcome Outcome { get; init; }

    /// <summary>The stable code of the failure.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>Attempts sent to the provider.</summary>
    public required int Attempts { get; init; }

    /// <summary>From the start of the call to its end, backoff included.</summary>
    public required TimeSpan Duration { get; init; }

    /// <summary>When the call ended, in UTC.</summary>
    public required DateTimeOffset OccurredAt { get; init; }

    /// <summary>The feature.</summary>
    public required string Feature { get; init; }

    /// <summary>The lane.</summary>
    public required ModelLane Lane { get; init; }

    /// <summary>The caller's tags.</summary>
    public ModelCallTags Tags { get; init; } = ModelCallTags.None;

    /// <summary>The trace, in its 32-character form.</summary>
    public string? TraceId { get; init; }

    /// <summary>The tokens that count against a quota: input plus output.</summary>
    public long QuotaTokens => InputTokens + OutputTokens;
}

/// <summary>How a call ended.</summary>
public enum UsageOutcome
{
    /// <summary>The response was returned, or the stream read to its end.</summary>
    Succeeded,

    /// <summary>The call failed after its retries and no other model will be tried.</summary>
    Failed,

    /// <summary>The caller cancelled, or stopped reading.</summary>
    Cancelled,

    /// <summary>The call failed and the next model of the route was tried.</summary>
    FailedOver,
}

/// <summary>Hands usage records to the ledger without holding a call up (design 04, section 5).</summary>
public interface IUsageRecorder
{
    /// <summary>Never throws, and never waits longer than <c>MaxWait</c>.</summary>
    /// <param name="record">The record.</param>
    /// <param name="ct">Cancels the wait.</param>
    /// <returns>False when the record was dropped.</returns>
    ValueTask<bool> RecordAsync(UsageRecord record, CancellationToken ct);

    /// <summary>What this process has accepted for the tenant and the tenant's counters do not yet show.</summary>
    /// <param name="tenant">The tenant.</param>
    /// <param name="now">The present, for the periods.</param>
    /// <returns>The pending amounts.</returns>
    PendingUsage GetPending(string tenant, DateTimeOffset now);

    /// <summary>Appends everything that is waiting.</summary>
    /// <param name="ct">Cancels the flush.</param>
    /// <returns>A task.</returns>
    Task FlushAsync(CancellationToken ct);
}

/// <summary>Amounts recorded by this process and not yet in the tenant's counters.</summary>
/// <param name="TokensToday">Tokens in the current UTC day.</param>
/// <param name="TokensThisMonth">Tokens in the current UTC month.</param>
/// <param name="CostToday">Cost in the current UTC day.</param>
/// <param name="CostThisMonth">Cost in the current UTC month.</param>
public readonly record struct PendingUsage(long TokensToday, long TokensThisMonth, decimal CostToday, decimal CostThisMonth);

/// <summary>Which records a read covers.</summary>
public sealed record UsageFilter
{
    /// <summary>Inclusive.</summary>
    public required DateTimeOffset From { get; init; }

    /// <summary>Exclusive.</summary>
    public required DateTimeOffset To { get; init; }

    /// <summary>A kind.</summary>
    public ModelKind? Kind { get; init; }

    /// <summary>A connection.</summary>
    public string? Connection { get; init; }

    /// <summary>A model.</summary>
    public string? Model { get; init; }

    /// <summary>A feature.</summary>
    public string? Feature { get; init; }

    /// <summary>An outcome.</summary>
    public UsageOutcome? Outcome { get; init; }

    /// <summary>Every tag that is set must match.</summary>
    public ModelCallTags Tags { get; init; } = ModelCallTags.None;

    /// <summary>Whether a record matches. Stores may use it; it states the semantics.</summary>
    /// <param name="record">The record.</param>
    /// <returns>Whether it matches.</returns>
    public bool Matches(UsageRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return record.OccurredAt >= From && record.OccurredAt < To
            && (Kind is null || record.Kind == Kind)
            && (Connection is null || string.Equals(record.Connection, Connection, StringComparison.Ordinal))
            && (Model is null || string.Equals(record.Model, Model, StringComparison.Ordinal))
            && (Feature is null || string.Equals(record.Feature, Feature, StringComparison.Ordinal))
            && (Outcome is null || record.Outcome == Outcome)
            && TagMatches(Tags.RunId, record.Tags.RunId)
            && TagMatches(Tags.SessionId, record.Tags.SessionId)
            && TagMatches(Tags.UserId, record.Tags.UserId)
            && TagMatches(Tags.Agent, record.Tags.Agent)
            && TagMatches(Tags.ResourceId, record.Tags.ResourceId)
            && (Tags.Step is null || record.Tags.Step == Tags.Step)
            && Tags.Extra.All(kv => record.Tags.Extra.TryGetValue(kv.Key, out var v) && string.Equals(v, kv.Value, StringComparison.Ordinal));
    }

    private static bool TagMatches(string? wanted, string? actual) =>
        wanted is null || string.Equals(wanted, actual, StringComparison.Ordinal);
}

/// <summary>A page of records, newest first.</summary>
/// <param name="Filter">Which records.</param>
public sealed record UsageQuery(UsageFilter Filter)
{
    /// <summary>The largest page.</summary>
    public const int MaxPageSize = 1000;

    /// <summary>At most 1,000.</summary>
    public int PageSize { get; init; } = 100;

    /// <summary><see cref="UsagePage.NextCursor"/> of the page before.</summary>
    public string? Cursor { get; init; }
}

/// <summary>A page of records.</summary>
/// <param name="Records">Newest first.</param>
/// <param name="NextCursor">Null on the last page.</param>
public sealed record UsagePage(IReadOnlyList<UsageRecord> Records, string? NextCursor);

/// <summary>Sums of usage, grouped.</summary>
/// <param name="Filter">Which records.</param>
/// <param name="GroupBy">The dimensions of a group.</param>
public sealed record UsageSumQuery(UsageFilter Filter, IReadOnlyList<UsageDimension> GroupBy);

/// <summary>A dimension of a sum.</summary>
public enum UsageDimension
{
    /// <summary>The tenant; valid across tenants only.</summary>
    Tenant,

    /// <summary>The UTC day.</summary>
    Day,

    /// <summary>The kind.</summary>
    Kind,

    /// <summary>The connection.</summary>
    Connection,

    /// <summary>The model.</summary>
    Model,

    /// <summary>The feature.</summary>
    Feature,

    /// <summary>The outcome.</summary>
    Outcome,

    /// <summary>The user tag.</summary>
    User,

    /// <summary>The session tag.</summary>
    Session,

    /// <summary>The run tag.</summary>
    Run,

    /// <summary>The agent tag.</summary>
    Agent,

    /// <summary>The resource tag.</summary>
    Resource,
}

/// <summary>The sum of one group.</summary>
public sealed record UsageSum
{
    /// <summary>The group's values.</summary>
    public required IReadOnlyDictionary<UsageDimension, string> Group { get; init; }

    /// <summary>Calls.</summary>
    public long Calls { get; init; }

    /// <summary>Attempts.</summary>
    public long Attempts { get; init; }

    /// <summary>Input tokens.</summary>
    public long InputTokens { get; init; }

    /// <summary>Output tokens.</summary>
    public long OutputTokens { get; init; }

    /// <summary>Cached input tokens.</summary>
    public long CachedInputTokens { get; init; }

    /// <summary>Cache-write tokens.</summary>
    public long CacheWriteTokens { get; init; }

    /// <summary>Reasoning tokens.</summary>
    public long ReasoningTokens { get; init; }

    /// <summary>Units.</summary>
    public long Units { get; init; }

    /// <summary>The sum of the costs that are known; null when none is.</summary>
    public decimal? Cost { get; init; }

    /// <summary>The currency of <see cref="Cost"/>. Currencies are never added together.</summary>
    public string? Currency { get; init; }

    /// <summary>Calls whose cost is unknown, and so not in <see cref="Cost"/>.</summary>
    public long UnpricedCalls { get; init; }

    /// <summary>The sum of durations.</summary>
    public TimeSpan Duration { get; init; }
}

/// <summary>Which records forgetting clears. At least one value must be set; all that are set must match.</summary>
public sealed record UsageTagFilter
{
    /// <summary>The user.</summary>
    public string? UserId { get; init; }

    /// <summary>The session.</summary>
    public string? SessionId { get; init; }

    /// <summary>The run.</summary>
    public string? RunId { get; init; }

    /// <summary>Whether no value is set.</summary>
    public bool IsEmpty => UserId is null && SessionId is null && RunId is null;

    /// <summary>Whether a record matches.</summary>
    /// <param name="record">The record.</param>
    /// <returns>Whether it matches.</returns>
    public bool Matches(UsageRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return !IsEmpty
            && (UserId is null || string.Equals(record.Tags.UserId, UserId, StringComparison.Ordinal))
            && (SessionId is null || string.Equals(record.Tags.SessionId, SessionId, StringComparison.Ordinal))
            && (RunId is null || string.Equals(record.Tags.RunId, RunId, StringComparison.Ordinal));
    }
}
