using Microsoft.Extensions.AI;
using Prism.Gateway.Connections;

namespace Prism.Gateway.Pipeline;

/// <summary>Applies the defaults of a model and of its connection to a copy of the caller's options (design 02, section 4).
/// The caller's value wins, then the model's, then the connection's. The caller's options are never changed.</summary>
internal sealed class ParameterDefaults
{
    private readonly ModelParameters? _model;
    private readonly ModelParameters? _connection;
    private readonly bool _readsReasoning;

    public ParameterDefaults(ModelParameters? model, ModelParameters? connection, ModelDescriptor descriptor)
    {
        _model = model;
        _connection = connection;
        _readsReasoning = descriptor.Has(ModelCapabilities.Reasoning);
    }

    public static ParameterDefaults None(ModelDescriptor descriptor) => new(null, null, descriptor);

    public ChatOptions? Apply(ChatOptions? options)
    {
        var dropReasoning = !_readsReasoning && options?.Reasoning is not null;
        if (_model is null && _connection is null && options?.ModelId is null && !dropReasoning)
        {
            return options;
        }

        var copy = options?.Clone() ?? new ChatOptions();
        copy.ModelId = null;
        copy.Temperature ??= _model?.Temperature ?? _connection?.Temperature;
        copy.TopP ??= _model?.TopP ?? _connection?.TopP;
        copy.MaxOutputTokens ??= _model?.MaxOutputTokens ?? _connection?.MaxOutputTokens;
        copy.Seed ??= _model?.Seed ?? _connection?.Seed;
        if (copy.StopSequences is null || copy.StopSequences.Count == 0)
        {
            var stops = _model?.StopSequences ?? _connection?.StopSequences;
            copy.StopSequences = stops is null ? copy.StopSequences : [.. stops];
        }

        if (_readsReasoning)
        {
            if (copy.Reasoning?.Effort is null && ReasoningNames.Parse(_model?.ReasoningEffort ?? _connection?.ReasoningEffort) is { } effort)
            {
                copy.Reasoning = new ReasoningOptions { Effort = effort, Output = copy.Reasoning?.Output };
            }
        }
        else
        {
            copy.Reasoning = null; // a parameter the model does not read is dropped
        }

        foreach (var defaults in new[] { _model, _connection })
        {
            if (defaults is null)
            {
                continue;
            }

            foreach (var (key, value) in defaults.Additional)
            {
                copy.AdditionalProperties ??= [];
                copy.AdditionalProperties.TryAdd(key, value);
            }
        }

        return copy;
    }
}
