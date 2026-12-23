using System.Collections.Concurrent;

namespace Prism.Gateway.RateLimiting;

/// <summary>A bucket whose capacity is the limit of one minute. It refills continuously at a sixtieth of the limit each second and
/// starts full. A balance can fall below zero after a reconciliation (design 02, section 8).</summary>
internal sealed class TokenBucket
{
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private double _capacity;
    private double _balance;
    private long _last;

    public TokenBucket(double perMinute, TimeProvider time)
    {
        _time = time;
        _capacity = perMinute;
        _balance = perMinute;
        _last = time.GetTimestamp();
    }

    public double Capacity
    {
        get
        {
            lock (_lock)
            {
                return _capacity;
            }
        }
    }

    public double Balance
    {
        get
        {
            lock (_lock)
            {
                Refill();
                return _balance;
            }
        }
    }

    /// <summary>How long until <paramref name="amount"/> can be taken. An amount larger than the bucket is admitted when the bucket is full.</summary>
    public TimeSpan WaitFor(double amount)
    {
        lock (_lock)
        {
            Refill();
            var need = Math.Min(amount, _capacity);
            if (_balance >= need)
            {
                return TimeSpan.Zero;
            }

            var perSecond = _capacity / 60d;
            return TimeSpan.FromSeconds((need - _balance) / perSecond);
        }
    }

    public void Take(double amount)
    {
        lock (_lock)
        {
            Refill();
            _balance -= amount;
        }
    }

    /// <summary>Adds back (positive) or takes more (negative), never above the capacity.</summary>
    public void Adjust(double amount)
    {
        lock (_lock)
        {
            Refill();
            _balance = Math.Min(_capacity, _balance + amount);
        }
    }

    /// <summary>A change of a limit moves the rate and the capacity, and keeps the balance.</summary>
    public void SetLimit(double perMinute)
    {
        lock (_lock)
        {
            Refill();
            _capacity = perMinute;
            _balance = Math.Min(_balance, perMinute);
        }
    }

    private void Refill()
    {
        var now = _time.GetTimestamp();
        var elapsed = _time.GetElapsedTime(_last, now);
        _last = now;
        if (elapsed > TimeSpan.Zero)
        {
            _balance = Math.Min(_capacity, _balance + elapsed.TotalSeconds * _capacity / 60d);
        }
    }
}

/// <summary>The two balances of one tenant on one connection.</summary>
internal sealed class RateLimitBuckets(TokenBucket? requests, TokenBucket? tokens)
{
    private int _interactiveWaiting;

    public TokenBucket? Requests { get; set; } = requests;
    public TokenBucket? Tokens { get; set; } = tokens;
    public int InteractiveWaiting => Volatile.Read(ref _interactiveWaiting);
    public void EnterInteractiveWait() => Interlocked.Increment(ref _interactiveWaiting);
    public void LeaveInteractiveWait() => Interlocked.Decrement(ref _interactiveWaiting);
}

/// <summary>The buckets of the process, keyed by tenant and then connection. A bucket is never shared between tenants (GW-TEN-3).
/// A pipeline that is built again finds the same buckets.</summary>
internal sealed class RateLimiterRegistry(TimeProvider time)
{
    private readonly ConcurrentDictionary<(string Tenant, string Connection), RateLimitBuckets> _buckets = new();

    public RateLimitBuckets Get(string tenant, string connection, int? requestsPerMinute, long? tokensPerMinute)
    {
        var buckets = _buckets.GetOrAdd((tenant, connection), _ => new RateLimitBuckets(
            requestsPerMinute is { } r ? new TokenBucket(r, time) : null,
            tokensPerMinute is { } t ? new TokenBucket(t, time) : null));
        lock (buckets)
        {
            buckets.Requests = Update(buckets.Requests, requestsPerMinute);
            buckets.Tokens = Update(buckets.Tokens, tokensPerMinute);
        }

        return buckets;
    }

    public int Count => _buckets.Count;

    public void RemoveTenant(string tenant)
    {
        foreach (var key in _buckets.Keys.Where(k => k.Tenant == tenant))
        {
            _buckets.TryRemove(key, out _);
        }
    }

    private TokenBucket? Update(TokenBucket? bucket, double? limit)
    {
        if (limit is null)
        {
            return null;
        }

        if (bucket is null)
        {
            return new TokenBucket(limit.Value, time);
        }

        if (Math.Abs(bucket.Capacity - limit.Value) > double.Epsilon)
        {
            bucket.SetLimit(limit.Value);
        }

        return bucket;
    }
}
