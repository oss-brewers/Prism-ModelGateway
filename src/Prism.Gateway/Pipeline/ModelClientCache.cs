using System.Collections.Concurrent;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Prism.Gateway.Configuration;
using Prism.Gateway.Connections;
using Prism.Gateway.Diagnostics;
using Prism.Gateway.Resolution;
using Prism.Gateway.Tenancy;

namespace Prism.Gateway.Pipeline;

/// <summary>The key of a cached pipeline. The tenant is always part of it (GW-TEN-3).</summary>
internal readonly record struct ModelClientKey(
    string Tenant, ModelKind Kind, string Connection, string ConnectionVersion, string Model, bool CaptureContent, int SettingsVersion);

/// <summary>The cache of decorators 4 to 9 over a provider's client (design 03, section 4). It is the only caller of a provider's factory.</summary>
internal sealed class ModelClientCache : IDisposable
{
    private readonly ConcurrentDictionary<ModelClientKey, Lazy<Task<Entry>>> _entries = new();
    private readonly ConnectionContextFactory _contexts;
    private readonly PipelineFactory _pipelines;
    private readonly IOptionsMonitor<PrismGatewayOptions> _options;
    private readonly TimeProvider _time;
    private readonly GatewayTelemetry _telemetry;
    private readonly ILogger _logger;
    private int _acquires;

    public ModelClientCache(ConnectionContextFactory contexts, PipelineFactory pipelines, IOptionsMonitor<PrismGatewayOptions> options, TimeProvider time,
        GatewayTelemetry telemetry, ILogger<ModelClientCache> logger, TenantSettingsProvider settings)
    {
        _contexts = contexts;
        _pipelines = pipelines;
        _options = options;
        _time = time;
        _telemetry = telemetry;
        _logger = logger;
        settings.TenantChanged += EvictTenant;
    }

    /// <summary>The number of entries.</summary>
    public int Count => _entries.Count;

    /// <summary>How many times a provider's factory was called, for tests.</summary>
    public int Builds => _builds;

    private int _builds;

    public ValueTask<Lease<IChatClient>> AcquireChatAsync(string tenant, EffectiveTenantSettings settings, ResolvedModel model, CancellationToken ct) =>
        AcquireAsync<IChatClient>(tenant, settings, model, ModelKind.Chat, ct);

    public ValueTask<Lease<IEmbeddingGenerator<string, Embedding<float>>>> AcquireEmbeddingAsync(string tenant, EffectiveTenantSettings settings, ResolvedModel model, CancellationToken ct) =>
        AcquireAsync<IEmbeddingGenerator<string, Embedding<float>>>(tenant, settings, model, ModelKind.Embedding, ct);

    public ValueTask<Lease<IReranker>> AcquireRerankerAsync(string tenant, EffectiveTenantSettings settings, ResolvedModel model, CancellationToken ct) =>
        AcquireAsync<IReranker>(tenant, settings, model, ModelKind.Rerank, ct);

    public void Evict(ModelClientKey key)
    {
        if (_entries.TryRemove(key, out var lazy))
        {
            Retire(lazy);
        }
    }

    public void EvictTenant(string tenant)
    {
        foreach (var key in _entries.Keys.Where(k => k.Tenant == tenant))
        {
            Evict(key);
        }
    }

    public IReadOnlyList<ModelClientKey> Keys => _entries.Keys.ToList();

    private async ValueTask<Lease<T>> AcquireAsync<T>(string tenant, EffectiveTenantSettings settings, ResolvedModel model, ModelKind kind, CancellationToken ct)
        where T : class
    {
        var capture = _pipelines.CaptureContent(settings);
        var key = new ModelClientKey(tenant, kind, model.Connection.Name, model.Connection.Definition.Version, model.Reference.Model, capture, settings.Version);
        if (Interlocked.Increment(ref _acquires) % 256 == 0)
        {
            Sweep();
        }

        while (true)
        {
            var lazy = _entries.GetOrAdd(key, k => new Lazy<Task<Entry>>(() => BuildAsync(k, settings, model, capture)));
            Entry entry;
            try
            {
                entry = await lazy.Value.WaitAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                _entries.TryRemove(new KeyValuePair<ModelClientKey, Lazy<Task<Entry>>>(key, lazy)); // a failed build is not cached
                throw;
            }

            var now = _time.GetUtcNow();
            if (now - entry.CredentialAt >= _options.CurrentValue.Secrets.MaxAge)
            {
                // The credential is at its maximum age: fetch it again. An unchanged version keeps the provider's client.
                var context = await _contexts.CreateAsync(tenant, model.Connection, ct);
                if (context.Credential?.Version is { } version && version == entry.CredentialVersion)
                {
                    entry.CredentialAt = now;
                }
                else
                {
                    Evict(key);
                    continue;
                }
            }

            if (!entry.TryAcquire())
            {
                continue; // retired meanwhile
            }

            entry.LastUsed = now;
            return new Lease<T>((T)entry.Pipeline, key, entry);
        }
    }

    private async Task<Entry> BuildAsync(ModelClientKey key, EffectiveTenantSettings settings, ResolvedModel model, bool capture)
    {
        var context = await _contexts.CreateAsync(key.Tenant, model.Connection, CancellationToken.None);
        object pipeline = key.Kind switch
        {
            ModelKind.Chat => _pipelines.BuildChat(context, model, settings, capture),
            ModelKind.Embedding => _pipelines.BuildEmbedding(context, model, settings, capture),
            _ => _pipelines.BuildReranker(context, model, settings),
        };
        Interlocked.Increment(ref _builds);
        RemoveOlderVersions(key);
        _telemetry.ClientsCached.Add(1);
        Log.ClientBuilt(_logger, model.Reference.ToString(), key.Tenant);
        var now = _time.GetUtcNow();
        return new Entry(pipeline, context.Credential?.Version, now) { LastUsed = now };
    }

    private void RemoveOlderVersions(ModelClientKey key)
    {
        foreach (var other in _entries.Keys.Where(k => k != key && k.Tenant == key.Tenant && k.Kind == key.Kind && k.Connection == key.Connection && k.Model == key.Model
                     && (k.SettingsVersion != key.SettingsVersion || k.ConnectionVersion != key.ConnectionVersion)))
        {
            Evict(other);
        }
    }

    /// <summary>Removes idle entries and, past the maximum count, the ones used longest ago.</summary>
    internal void Sweep()
    {
        var tenancy = _options.CurrentValue.Tenancy;
        var now = _time.GetUtcNow();
        var built = _entries.Where(e => e.Value.IsValueCreated && e.Value.Value.IsCompletedSuccessfully)
            .Select(e => (e.Key, Entry: e.Value.Value.GetAwaiter().GetResult())).ToList();
        foreach (var (key, entry) in built.Where(e => now - e.Entry.LastUsed >= tenancy.ClientIdleExpiry))
        {
            Evict(key);
        }

        var excess = _entries.Count - tenancy.MaxCachedClients;
        if (excess > 0)
        {
            foreach (var (key, _) in built.Where(e => _entries.ContainsKey(e.Key)).OrderBy(e => e.Entry.LastUsed).Take(excess))
            {
                Evict(key);
            }
        }
    }

    private void Retire(Lazy<Task<Entry>> lazy)
    {
        if (lazy.IsValueCreated && lazy.Value.IsCompletedSuccessfully)
        {
            lazy.Value.GetAwaiter().GetResult().Retire();
            _telemetry.ClientsCached.Add(-1);
        }
    }

    public void Dispose()
    {
        foreach (var key in _entries.Keys)
        {
            Evict(key);
        }
    }

    /// <summary>A cached pipeline. It is disposed once it was retired and the calls that hold it have ended.</summary>
    internal sealed class Entry(object pipeline, string? credentialVersion, DateTimeOffset credentialAt)
    {
        private int _leases;
        private int _retired;

        public object Pipeline { get; } = pipeline;
        public string? CredentialVersion { get; } = credentialVersion;
        public DateTimeOffset CredentialAt { get; set; } = credentialAt;
        public DateTimeOffset LastUsed { get; set; }
        public bool IsDisposed { get; private set; }

        public bool TryAcquire()
        {
            if (Volatile.Read(ref _retired) == 1)
            {
                return false;
            }

            Interlocked.Increment(ref _leases);
            if (Volatile.Read(ref _retired) == 1)
            {
                Release();
                return false;
            }

            return true;
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _leases) == 0 && Volatile.Read(ref _retired) == 1)
            {
                DisposePipeline();
            }
        }

        public void Retire()
        {
            if (Interlocked.Exchange(ref _retired, 1) == 0 && Volatile.Read(ref _leases) == 0)
            {
                DisposePipeline();
            }
        }

        private void DisposePipeline()
        {
            if (IsDisposed)
            {
                return;
            }

            IsDisposed = true;
            (Pipeline as IDisposable)?.Dispose();
        }
    }

    /// <summary>A call's hold on a cached pipeline.</summary>
    internal sealed class Lease<T>(T value, ModelClientKey key, Entry entry) : IDisposable
    {
        private int _released;

        public T Value { get; } = value;
        public ModelClientKey Key { get; } = key;
        public Entry Entry { get; } = entry;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                Entry.Release();
            }
        }
    }
}
