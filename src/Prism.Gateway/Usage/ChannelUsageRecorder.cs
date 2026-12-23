using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Prism.Gateway.Configuration;
using Prism.Gateway.Diagnostics;
using Prism.Gateway.Hosting;
using Prism.Gateway.Storage;

namespace Prism.Gateway.Usage;

/// <summary>Lets the quota check count this process's records exactly once: in the pending amount until the tenant's counters were read
/// after the flush that appended them had committed (design 04, section 9.2).</summary>
internal interface IPendingUsageTracker
{
    long CommitSequence { get; }

    void Acknowledge(string tenant, long sequence);
}

/// <summary>The default recorder: a bounded channel that a call writes to without I/O, flushed in the background by
/// <see cref="UsageFlushService"/> (design 04, section 5). <see cref="RecordAsync"/> never throws.</summary>
internal sealed class ChannelUsageRecorder : IUsageRecorder, IPendingUsageTracker, IDisposable
{
    private readonly Channel<UsageRecord> _channel;
    private readonly IUsageLedger? _ledger;
    private readonly UsageSinkDispatcher _sinks;
    private readonly UsageOptions _options;
    private readonly TimeProvider _time;
    private readonly GatewayTelemetry _telemetry;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, Dictionary<string, PendingEntry>> _pending = new(StringComparer.Ordinal);
    private Func<bool>? _pendingWanted;

    /// <summary>Called by the quota gate: pending amounts are kept only while it answers true, since only its counter reads acknowledge them. Without it a
    /// committed record is forgotten at once, so a deployment with a ledger and no quotas keeps nothing per record.</summary>
    internal void TrackPendingWhile(Func<bool> wanted) => Volatile.Write(ref _pendingWanted, wanted);

    /// <summary>The pending entries held, for tests.</summary>
    internal int PendingCount => _pending.Values.Sum(e => { lock (e) { return e.Count; } });

    private bool PendingWanted => Volatile.Read(ref _pendingWanted)?.Invoke() == true;
    private readonly ConcurrentDictionary<string, Task> _tenantChains = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _appendGate;
    private readonly SemaphoreSlim _flushLock = new(1, 1);
    private TaskCompletionSource _batchReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _commitSequence;
    private long _lastDropWarning = long.MinValue;
    private int _stopped;
    private DateTimeOffset? _oldestWaiting;

    public ChannelUsageRecorder(IOptions<PrismGatewayOptions> options, UsageSinkDispatcher sinks, TimeProvider time, GatewayTelemetry telemetry,
        ILogger<ChannelUsageRecorder> logger, IUsageLedger? ledger = null)
    {
        _options = options.Value.Usage;
        _ledger = ledger;
        _sinks = sinks;
        _time = time;
        _telemetry = telemetry;
        _logger = logger;
        _appendGate = new SemaphoreSlim(_options.FlushConcurrency);
        _channel = Channel.CreateBounded<UsageRecord>(new BoundedChannelOptions(_options.Capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
        });
    }

    public bool HasLedger => _ledger is not null;

    public long CommitSequence => Interlocked.Read(ref _commitSequence);

    /// <summary>Records waiting in the channel.</summary>
    public int Waiting => _channel.Reader.Count;

    /// <summary>When the last append failed and was being retried, for the store's health check.</summary>
    public DateTimeOffset? LedgerFailingSince { get; private set; }

    /// <summary>The last time records were dropped, for the store's health check.</summary>
    public DateTimeOffset? LastDropAt { get; private set; }

    public async ValueTask<bool> RecordAsync(UsageRecord record, CancellationToken ct)
    {
        try
        {
            if (record?.Tenant is null)
            {
                Drop(1, "invalid");
                return false; // refused here, before the channel, so that a flush never meets it
            }

            if (Volatile.Read(ref _stopped) == 1)
            {
                Drop(1, "shutdown");
                return false;
            }

            AddPending(record);
            if (!_channel.Writer.TryWrite(record))
            {
                using var wait = new CancellationTokenSource(_options.MaxWait, _time);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, wait.Token);
                var written = false;
                try
                {
                    while (!written && await _channel.Writer.WaitToWriteAsync(linked.Token))
                    {
                        written = _channel.Writer.TryWrite(record);
                    }
                }
                catch (OperationCanceledException)
                {
                    // fall through: dropped
                }

                if (!written)
                {
                    RemovePending([record]);
                    Drop(1, "channel_full");
                    return false;
                }
            }

            _oldestWaiting ??= _time.GetUtcNow();
            if (_channel.Reader.Count >= _options.BatchSize)
            {
                _batchReady.TrySetResult();
            }

            return true;
        }
        catch (Exception)
        {
            return false; // never throws into a call
        }
    }

    public PendingUsage GetPending(string tenant, DateTimeOffset now)
    {
        if (!_pending.TryGetValue(tenant, out var entries))
        {
            return default;
        }

        var day = DateOnly.FromDateTime(now.UtcDateTime);
        long tokensToday = 0, tokensMonth = 0;
        decimal costToday = 0, costMonth = 0;
        lock (entries)
        {
            foreach (var e in entries.Values)
            {
                if (e.Day.Year != day.Year || e.Day.Month != day.Month)
                {
                    continue;
                }

                tokensMonth += e.Tokens;
                costMonth += e.Cost;
                if (e.Day == day)
                {
                    tokensToday += e.Tokens;
                    costToday += e.Cost;
                }
            }
        }

        return new PendingUsage(tokensToday, tokensMonth, costToday, costMonth);
    }

    public void Acknowledge(string tenant, long sequence)
    {
        if (_pending.TryGetValue(tenant, out var entries))
        {
            lock (entries)
            {
                foreach (var id in entries.Values.Where(e => e.CommittedAt != 0 && e.CommittedAt <= sequence).Select(e => e.Id).ToList())
                {
                    entries.Remove(id);
                }
            }
        }
    }

    public async Task FlushAsync(CancellationToken ct)
    {
        await ProcessAsync(drainAll: true, ct);
        await Task.WhenAll(_tenantChains.Values).WaitAsync(ct);
    }

    /// <summary>Waits until the sinks have taken every batch handed to them.</summary>
    public Task DrainSinksAsync(CancellationToken ct) => _sinks.DrainAsync(ct);

    /// <summary>Waits until a batch is ready by size or by age.</summary>
    internal async Task WaitForBatchAsync(CancellationToken ct)
    {
        if (_batchReady.Task.IsCompleted && _channel.Reader.Count < _options.BatchSize)
        {
            _batchReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        await _channel.Reader.WaitToReadAsync(ct);
        var oldest = _oldestWaiting ??= _time.GetUtcNow();
        while (_channel.Reader.Count < _options.BatchSize)
        {
            var remaining = oldest + _options.FlushInterval - _time.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                return;
            }

            var ready = _batchReady.Task;
            await Task.WhenAny(ready, Task.Delay(remaining, _time, ct));
            ct.ThrowIfCancellationRequested();
            if (ready.IsCompleted)
            {
                _batchReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return;
            }
        }
    }

    /// <summary>Takes batches from the channel and starts their appends, one chain for each tenant.</summary>
    internal async Task ProcessAsync(bool drainAll, CancellationToken ct)
    {
        await _flushLock.WaitAsync(ct);
        try
        {
            do
            {
                var batch = new List<UsageRecord>(_options.BatchSize);
                while (batch.Count < _options.BatchSize && _channel.Reader.TryRead(out var record))
                {
                    batch.Add(record);
                }

                _oldestWaiting = _channel.Reader.Count > 0 ? _time.GetUtcNow() : null;
                if (batch.Count == 0)
                {
                    break;
                }

                var start = _time.GetTimestamp();
                if (_ledger is null)
                {
                    RemovePending(batch);
                    _sinks.Enqueue(batch);
                }
                else
                {
                    foreach (var group in batch.GroupBy(r => r.Tenant, StringComparer.Ordinal))
                    {
                        var records = group.ToList();
                        _ = _tenantChains.AddOrUpdate(group.Key,
                            _ => AppendAsync(group.Key, records),
                            (_, previous) => ChainAsync(previous, group.Key, records));
                    }
                }

                _telemetry.FlushDuration.Record(_time.GetElapsedTime(start).TotalSeconds);
            }
            while (drainAll || _channel.Reader.Count >= _options.BatchSize);
        }
        finally
        {
            _flushLock.Release();
        }
    }

    /// <summary>Stops accepting records; later records are dropped with the reason <c>shutdown</c>.</summary>
    internal void Stop() => Interlocked.Exchange(ref _stopped, 1);

    /// <summary>Counts the records that a shutdown could not write.</summary>
    internal long CountUnwritten()
    {
        long lost = 0;
        while (_channel.Reader.TryRead(out _))
        {
            lost++;
        }

        if (lost > 0)
        {
            Drop(lost, "shutdown");
        }

        return lost;
    }

    private async Task ChainAsync(Task previous, string tenant, List<UsageRecord> records)
    {
        try
        {
            await previous;
        }
        catch
        {
            // the previous append handled its own failure
        }

        await AppendAsync(tenant, records);
    }

    /// <summary>Appends one tenant's records, retrying with a delay that doubles from one second to thirty, then drops and counts.
    /// The batch reaches the sinks whether or not the append succeeded.</summary>
    private async Task AppendAsync(string tenant, List<UsageRecord> records)
    {
        await _appendGate.WaitAsync();
        try
        {
            var delay = TimeSpan.FromSeconds(1);
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await _ledger!.AppendAsync(tenant, records, CancellationToken.None);
                    MarkCommitted(tenant, records);
                    LedgerFailingSince = null;
                    break;
                }
                catch (Exception ex)
                {
                    LedgerFailingSince ??= _time.GetUtcNow();
                    if (attempt >= _options.AppendRetries)
                    {
                        RemovePending(records);
                        Drop(records.Count, "ledger_failed");
                        Log.LedgerFailed(_logger, ex, tenant, attempt, records.Count);
                        break;
                    }

                    await Task.Delay(delay, _time);
                    delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, TimeSpan.FromSeconds(30).Ticks));
                }
            }
        }
        finally
        {
            _appendGate.Release();
        }

        _sinks.Enqueue(records);
    }

    private void AddPending(UsageRecord record)
    {
        if (!PendingWanted)
        {
            return;
        }

        var entries = _pending.GetOrAdd(record.Tenant, _ => new Dictionary<string, PendingEntry>(StringComparer.Ordinal));
        lock (entries)
        {
            entries[record.Id] = new PendingEntry(record.Id, DateOnly.FromDateTime(record.OccurredAt.UtcDateTime), record.QuotaTokens, record.Cost ?? 0m);
        }
    }

    private void MarkCommitted(string tenant, List<UsageRecord> records)
    {
        var sequence = Interlocked.Increment(ref _commitSequence);
        if (!_pending.TryGetValue(tenant, out var entries))
        {
            return;
        }

        var keep = PendingWanted; // with no gate to acknowledge them, committed records are forgotten here
        lock (entries)
        {
            foreach (var record in records)
            {
                if (!keep)
                {
                    entries.Remove(record.Id);
                }
                else if (entries.TryGetValue(record.Id, out var e))
                {
                    e.CommittedAt = sequence;
                }
            }
        }
    }

    private void RemovePending(IEnumerable<UsageRecord> records)
    {
        foreach (var group in records.GroupBy(r => r.Tenant, StringComparer.Ordinal))
        {
            if (_pending.TryGetValue(group.Key, out var entries))
            {
                lock (entries)
                {
                    foreach (var record in group)
                    {
                        entries.Remove(record.Id);
                    }
                }
            }
        }
    }

    private void Drop(long count, string reason)
    {
        _telemetry.UsageDropped.Add(count, new KeyValuePair<string, object?>("reason", reason));
        LastDropAt = _time.GetUtcNow();
        var now = _time.GetTimestamp();
        var last = Interlocked.Read(ref _lastDropWarning);
        if (last == long.MinValue || _time.GetElapsedTime(last, now) >= TimeSpan.FromMinutes(1))
        {
            Interlocked.Exchange(ref _lastDropWarning, now);
            Log.UsageDropped(_logger, count, reason);
        }
    }

    public void Dispose()
    {
        _appendGate.Dispose();
        _flushLock.Dispose();
    }

    private sealed class PendingEntry(string id, DateOnly day, long tokens, decimal cost)
    {
        public string Id { get; } = id;
        public DateOnly Day { get; } = day;
        public long Tokens { get; } = tokens;
        public decimal Cost { get; } = cost;
        public long CommittedAt { get; set; }
    }
}

/// <summary>The hosted service that flushes the recorder, and drains it on an ordered shutdown (GW-NFR-REL-3).</summary>
internal sealed class UsageFlushService(ChannelUsageRecorder recorder, IOptions<PrismGatewayOptions> options, TimeProvider time, ILogger<UsageFlushService> logger,
    PrismGatewayBuilder builder) : IHostedLifecycleService, IDisposable
{
    private readonly CancellationTokenSource _stopping = new();
    private Task? _loop;

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var quotas = builder.StoreMode == GatewayStoreMode.None ? "off" : "on";
        Log.RecorderStarted(logger, recorder.HasLedger ? builder.StoreMode.ToString() : "none", quotas);
        _loop = Task.Run(() => RunAsync(_stopping.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync();
        if (_loop is not null)
        {
            try
            {
                await _loop.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // stopping
            }
        }
    }

    /// <summary>The final flush runs after every hosted service has stopped, so the records of their calls are in the channel.</summary>
    public async Task StoppedAsync(CancellationToken cancellationToken)
    {
        recorder.Stop();
        using var timeout = new CancellationTokenSource(options.Value.Usage.ShutdownTimeout, time);
        long lost = 0;
        try
        {
            await recorder.FlushAsync(timeout.Token);
            await recorder.DrainSinksAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            lost = recorder.CountUnwritten();
        }

        Log.RecorderStopped(logger, lost);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await recorder.WaitForBatchAsync(ct);
                await recorder.ProcessAsync(drainAll: false, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "The usage flush loop failed; it continues.");
            }
        }
    }

    public void Dispose() => _stopping.Dispose();
}

/// <summary>Hands batches to each sink through a bounded queue and a task of its own. A sink that throws or stalls loses its own batches,
/// which are counted, and affects neither a call nor the ledger nor another sink (GW-USE-8, GW-NFR-REL-1).</summary>
internal sealed class UsageSinkDispatcher : IAsyncDisposable, IDisposable
{
    private readonly List<SinkWorker> _workers;

    public UsageSinkDispatcher(IEnumerable<IUsageSink> sinks, IOptions<PrismGatewayOptions> options, TimeProvider time, GatewayTelemetry telemetry, ILogger<UsageSinkDispatcher> logger)
    {
        var usage = options.Value.Usage;
        _workers = sinks.Select(s => new SinkWorker(s, usage, time, telemetry, logger)).ToList();
    }

    public int Count => _workers.Count;

    public void Enqueue(IReadOnlyList<UsageRecord> batch)
    {
        foreach (var worker in _workers)
        {
            worker.Enqueue(batch);
        }
    }

    public Task DrainAsync(CancellationToken ct) => Task.WhenAll(_workers.Select(w => w.DrainAsync(ct)));

    public async ValueTask DisposeAsync()
    {
        foreach (var worker in _workers)
        {
            await worker.DisposeAsync();
        }
    }

    public void Dispose()
    {
        foreach (var worker in _workers)
        {
            worker.Complete();
        }
    }

    private sealed class SinkWorker : IAsyncDisposable
    {
        private readonly IUsageSink _sink;
        private readonly UsageOptions _options;
        private readonly TimeProvider _time;
        private readonly GatewayTelemetry _telemetry;
        private readonly ILogger _logger;
        private readonly Channel<IReadOnlyList<UsageRecord>> _queue;
        private readonly Task _task;
        private int _inFlight;

        public SinkWorker(IUsageSink sink, UsageOptions options, TimeProvider time, GatewayTelemetry telemetry, ILogger logger)
        {
            _sink = sink;
            _options = options;
            _time = time;
            _telemetry = telemetry;
            _logger = logger;
            _queue = Channel.CreateBounded<IReadOnlyList<UsageRecord>>(new BoundedChannelOptions(options.SinkQueueCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
            _task = Task.Run(RunAsync);
        }

        public void Enqueue(IReadOnlyList<UsageRecord> batch)
        {
            Interlocked.Increment(ref _inFlight);
            if (!_queue.Writer.TryWrite(batch))
            {
                Interlocked.Decrement(ref _inFlight);
                Dropped(batch.Count, null);
            }
        }

        public async Task DrainAsync(CancellationToken ct)
        {
            while (Volatile.Read(ref _inFlight) > 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(5), ct);
            }
        }

        private async Task RunAsync()
        {
            await foreach (var batch in _queue.Reader.ReadAllAsync())
            {
                try
                {
                    await WriteAsync(batch);
                }
                finally
                {
                    Interlocked.Decrement(ref _inFlight);
                }
            }
        }

        private async Task WriteAsync(IReadOnlyList<UsageRecord> batch)
        {
            var delay = TimeSpan.FromSeconds(1);
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    using var timeout = new CancellationTokenSource(_options.SinkTimeout, _time);
                    await _sink.WriteAsync(batch, timeout.Token).AsTask().WaitAsync(_options.SinkTimeout, _time);
                    return;
                }
                catch (Exception ex)
                {
                    if (attempt >= _options.SinkRetries)
                    {
                        Dropped(batch.Count, ex);
                        return;
                    }

                    await Task.Delay(delay, _time);
                    delay *= 2;
                }
            }
        }

        private void Dropped(int count, Exception? error)
        {
            _telemetry.UsageDropped.Add(count, new KeyValuePair<string, object?>("reason", "sink_failed"), new KeyValuePair<string, object?>("prism.gateway.sink", _sink.Name));
            Log.SinkFailed(_logger, error, _sink.Name, count);
        }

        public void Complete() => _queue.Writer.TryComplete();

        public async ValueTask DisposeAsync()
        {
            _queue.Writer.TryComplete();
            await _task.WaitAsync(TimeoutInventory.SinkDrain).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
