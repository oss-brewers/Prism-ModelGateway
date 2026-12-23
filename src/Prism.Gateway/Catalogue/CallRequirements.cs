using Microsoft.Extensions.AI;

namespace Prism.Gateway.Catalogue;

/// <summary>Reads what a call needs from its messages and options, by the table of design 03, section 6.</summary>
internal static class CallRequirements
{
    public static ModelCapabilities Of(IEnumerable<ChatMessage> messages, ChatOptions? options, bool streaming)
    {
        var needs = streaming ? ModelCapabilities.Streaming : ModelCapabilities.None;
        if (options is not null)
        {
            if (options.Tools?.Any(t => t is AIFunctionDeclaration) == true)
            {
                needs |= ModelCapabilities.Tools;
            }

            if (options.AllowMultipleToolCalls == true)
            {
                needs |= ModelCapabilities.ParallelToolCalls;
            }

            if (options.ResponseFormat is ChatResponseFormatJson { Schema: not null })
            {
                needs |= ModelCapabilities.StructuredOutput;
            }

            if (options.AdditionalProperties?.ContainsKey(GatewayKeys.PromptCacheHint) == true)
            {
                needs |= ModelCapabilities.PromptCaching;
            }
        }

        foreach (var message in messages)
        {
            foreach (var content in message.Contents)
            {
                needs |= content switch
                {
                    DataContent data when data.HasTopLevelMediaType("image") => ModelCapabilities.ImageInput,
                    UriContent uri when uri.HasTopLevelMediaType("image") => ModelCapabilities.ImageInput,
                    DataContent => ModelCapabilities.FileInput,
                    UriContent => ModelCapabilities.FileInput,
                    HostedFileContent => ModelCapabilities.FileInput,
                    _ => ModelCapabilities.None,
                };
            }
        }

        return needs;
    }

    /// <summary>The first capability that a model lacks, or <see cref="ModelCapabilities.None"/>.</summary>
    public static ModelCapabilities FirstMissing(ModelDescriptor model, ModelCapabilities needs)
    {
        var missing = needs & ~model.Capabilities;
        if (missing == ModelCapabilities.None)
        {
            return ModelCapabilities.None;
        }

        foreach (var flag in Enum.GetValues<ModelCapabilities>())
        {
            if (flag != ModelCapabilities.None && missing.HasFlag(flag))
            {
                return flag;
            }
        }

        return missing;
    }

    /// <summary>Throws <see cref="ModelCapabilityException"/> when the model lacks something the call needs.</summary>
    public static void Check(ModelDescriptor model, ModelCapabilities needs)
    {
        var missing = FirstMissing(model, needs);
        if (missing != ModelCapabilities.None)
        {
            throw new ModelCapabilityException(model.Reference, missing);
        }
    }

    /// <summary>An embedding size the model cannot produce is refused.</summary>
    public static void CheckDimensions(ModelDescriptor model, EmbeddingGenerationOptions? options)
    {
        if (options?.Dimensions is not { } wanted || model.EmbeddingDimensions is null)
        {
            return;
        }

        if (wanted != model.EmbeddingDimensions && !model.ShortenedDimensions.Contains(wanted))
        {
            throw new ModelCapabilityException(model.Reference, ModelCapabilities.None,
                $"The model '{model.Reference}' does not produce vectors of {wanted} dimensions; it produces {model.EmbeddingDimensions}" +
                (model.ShortenedDimensions.Count > 0 ? $" and can shorten to {string.Join(", ", model.ShortenedDimensions)}." : "."));
        }
    }
}
