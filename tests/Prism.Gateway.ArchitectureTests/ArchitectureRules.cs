using System.Reflection;
using System.Xml.Linq;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Prism.Gateway.Hosting;
using Prism.Gateway.Storage;

namespace Prism.Gateway.ArchitectureTests;

/// <summary>The solution as data: the source projects and the references each may have (document 00, section 3).</summary>
public static class SolutionModel
{
    public static string Root { get; } = FindRoot();

    /// <summary>For each project, the prefixes of assemblies it may reference beyond System, Microsoft.Extensions and netstandard.</summary>
    public static IReadOnlyDictionary<string, string[]> Allowed { get; } = new Dictionary<string, string[]>
    {
        ["Prism.Gateway.Abstractions"] = [],
        ["Prism.Gateway"] = ["Prism.Gateway.Abstractions"],
        ["Prism.Gateway.Providers.Anthropic"] = ["Prism.Gateway.Abstractions", "Anthropic"],
        ["Prism.Gateway.Providers.OpenAI"] = ["Prism.Gateway.Abstractions", "OpenAI", "System.ClientModel"],
        ["Prism.Gateway.Providers.Ollama"] = ["Prism.Gateway.Abstractions", "OllamaSharp"],
        ["Prism.Gateway.Stores.PostgreSql"] = ["Prism.Gateway.Abstractions", "Npgsql"],
        ["Prism.Gateway.Tokenizers"] = ["Prism.Gateway.Abstractions", "Microsoft.ML.Tokenizers"],
        ["Prism.Gateway.Testing"] = ["Prism.Gateway.Abstractions", "Prism.Gateway"],
        ["Prism.Gateway.Conformance"] = ["Prism.Gateway.Abstractions", "Prism.Gateway.Testing", "Prism.Gateway", "xunit", "AwesomeAssertions"],
        ["Prism.Gateway.Server"] = ["Prism.Gateway.Abstractions", "Prism.Gateway", "Microsoft.AspNetCore", "Microsoft.Net.Http.Headers"],
        ["Prism.Gateway.Cli"] = ["Prism.Gateway", "System.CommandLine", "Npgsql"],
    };

    /// <summary>Assemblies the core and the abstractions may never reference (GW-PLT-3).</summary>
    public static readonly string[] ForbiddenInCore = ["Anthropic", "OpenAI", "OllamaSharp", "Npgsql", "Microsoft.AspNetCore", "Microsoft.Agents", "Microsoft.EntityFrameworkCore", "Polly", "Prism.Agents", "Prism.Rag", "Prism.Workflows"];

    public static IEnumerable<(string Project, AssemblyName[] References)> Built()
    {
        foreach (var project in Allowed.Keys)
        {
            var path = Path.Combine(Root, "src", project, "bin", "Debug", "net10.0", project + ".dll");
            if (File.Exists(path))
            {
                yield return (project, AssemblyName.GetAssemblyName(path) is { } _ ? Load(path).GetReferencedAssemblies() : []);
            }
        }
    }

    public static Assembly[] Inspected { get; } =
    [
        typeof(IModelGateway).Assembly, typeof(GatewayServiceCollectionExtensions).Assembly, typeof(Providers.Anthropic.AnthropicModelProvider).Assembly,
        typeof(Providers.OpenAI.OpenAIModelProvider).Assembly, typeof(Providers.Ollama.OllamaModelProvider).Assembly,
        typeof(Stores.PostgreSql.PostgreSqlUsageLedger).Assembly, typeof(Tokenizers.TiktokenCounterProvider).Assembly,
    ];

    private static Assembly Load(string path) => System.Runtime.Loader.AssemblyLoadContext.Default.Assemblies.FirstOrDefault(a => !a.IsDynamic && string.Equals(a.Location, path, StringComparison.OrdinalIgnoreCase))
        ?? new System.Runtime.Loader.AssemblyLoadContext(path, isCollectible: true).LoadFromAssemblyPath(path);

    private static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Prism.Gateway.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("The solution root was not found.");
    }
}

/// <summary>Enumerates the public surface, for the signature rules.</summary>
public static class PublicSurface
{
    public static IEnumerable<Type> Types(Assembly assembly) => assembly.GetExportedTypes();

    public static IEnumerable<MethodInfo> Methods(Assembly assembly) =>
        Types(assembly).SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Where(m => !m.IsSpecialName);
}

[Trait("Category", "Unit")]
public sealed class PackageDependencyRuleTests
{
    private static bool Platform(string name) => name is "netstandard" or "mscorlib" || name.StartsWith("System", StringComparison.Ordinal) || name.StartsWith("Microsoft.Extensions", StringComparison.Ordinal)
        || name.StartsWith("Microsoft.Bcl", StringComparison.Ordinal) || name.StartsWith("Microsoft.Win32", StringComparison.Ordinal);

    [Fact]
    public void Each_project_references_only_what_its_row_allows()
    {
        var built = SolutionModel.Built().ToList();
        built.Should().NotBeEmpty();
        foreach (var (project, references) in built)
        {
            var allowed = SolutionModel.Allowed[project];
            foreach (var reference in references.Select(r => r.Name!).Where(n => !Platform(n)))
            {
                allowed.Should().Contain(a => reference == a || reference.StartsWith(a + ".", StringComparison.Ordinal) || (a == "xunit" && reference.StartsWith("xunit", StringComparison.Ordinal)),
                    $"{project} references {reference}");
            }
        }
    }

    [Fact]
    public void The_core_and_the_abstractions_reference_no_provider_sdk_database_driver_web_framework_agent_framework_or_prism_product()
    {
        foreach (var (project, references) in SolutionModel.Built().Where(b => b.Project is "Prism.Gateway" or "Prism.Gateway.Abstractions"))
        {
            references.Select(r => r.Name!).Should().NotContain(n => SolutionModel.ForbiddenInCore.Any(f => n.StartsWith(f, StringComparison.Ordinal)), project);
        }
    }

    [Fact]
    public void Provider_and_store_packages_do_not_reference_one_another()
    {
        var adapters = new[] { "Prism.Gateway.Providers.Anthropic", "Prism.Gateway.Providers.OpenAI", "Prism.Gateway.Providers.Ollama", "Prism.Gateway.Stores.PostgreSql", "Prism.Gateway.Tokenizers" };
        foreach (var (project, references) in SolutionModel.Built().Where(b => adapters.Contains(b.Project)))
        {
            references.Select(r => r.Name!).Should().NotContain(n => adapters.Contains(n) && n != project).And.NotContain("Prism.Gateway", $"{project} references the abstractions only");
        }
    }
}

[Trait("Category", "Unit")]
public sealed class FrameworkAbstractionRuleTests
{
    [Fact]
    public void No_public_interface_stands_in_for_a_chat_client_or_an_embedding_generator()
    {
        foreach (var type in SolutionModel.Inspected.SelectMany(PublicSurface.Types).Where(t => t.IsInterface))
        {
            type.GetMethods().Select(m => m.Name).Should().NotContain(["GetResponseAsync", "GetStreamingResponseAsync", "GenerateAsync"], type.FullName);
        }
    }

    [Fact]
    public void A_chat_model_is_an_IChatClient_and_an_embedding_model_an_IEmbeddingGenerator_in_every_public_signature()
    {
        typeof(IModelGateway).GetMethod(nameof(IModelGateway.GetChatClientAsync))!.ReturnType.GetGenericArguments().Single().Should().Be<IChatClient>();
        typeof(IModelGateway).GetMethod(nameof(IModelGateway.GetEmbeddingGeneratorAsync))!.ReturnType.GetGenericArguments().Single().Should().Be<IEmbeddingGenerator<string, Embedding<float>>>();
        typeof(Providers.IChatModelProvider).GetMethod("CreateChatClient")!.ReturnType.Should().Be<IChatClient>();
    }
}

[Trait("Category", "Unit")]
public sealed class PreviewDependencyRuleTests
{
    [Fact]
    public void No_packable_project_references_a_prerelease_package()
    {
        var props = XDocument.Load(Path.Combine(SolutionModel.Root, "Directory.Packages.props"));
        var versions = props.Descendants("PackageVersion").ToDictionary(e => e.Attribute("Include")!.Value, e => e.Attribute("Version")!.Value);
        foreach (var project in Directory.GetFiles(Path.Combine(SolutionModel.Root, "src"), "*.csproj", SearchOption.AllDirectories))
        {
            foreach (var package in XDocument.Load(project).Descendants("PackageReference").Select(e => e.Attribute("Include")!.Value))
            {
                if (versions.TryGetValue(package, out var version) && !version.StartsWith('$'))
                {
                    version.Should().NotContain("-", $"{Path.GetFileName(project)} references {package} {version}");
                }
            }
        }
    }

    [Fact]
    public void No_type_marked_experimental_is_in_a_public_signature()
    {
        static bool Experimental(Type t) => t.GetCustomAttributes(false).Any(a => a.GetType().Name == "ExperimentalAttribute") || t.IsGenericType && t.GetGenericArguments().Any(Experimental);
        foreach (var method in SolutionModel.Inspected.SelectMany(PublicSurface.Methods))
        {
            Experimental(method.ReturnType).Should().BeFalse($"{method.DeclaringType}.{method.Name}");
            method.GetParameters().Any(p => Experimental(p.ParameterType)).Should().BeFalse($"{method.DeclaringType}.{method.Name}");
        }
    }
}

[Trait("Category", "Unit")]
public sealed class AsyncSignatureRuleTests
{
    [Fact]
    public void Every_public_member_that_returns_a_task_or_an_asynchronous_sequence_takes_a_cancellation_token_last()
    {
        static bool Async(Type t) => typeof(Task).IsAssignableFrom(t) || t == typeof(ValueTask) || (t.IsGenericType && (t.GetGenericTypeDefinition() == typeof(ValueTask<>) || t.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>)));
        var exempt = new[] { "DisposeAsync", "StartAsync", "StopAsync" };
        foreach (var method in SolutionModel.Inspected.SelectMany(PublicSurface.Methods).Where(m => Async(m.ReturnType) && !exempt.Contains(m.Name)))
        {
            var last = method.GetParameters().LastOrDefault();
            (last?.ParameterType == typeof(CancellationToken)).Should().BeTrue($"{method.DeclaringType!.FullName}.{method.Name} takes a cancellation token as its last parameter (GW-PLT-7)");
        }
    }
}

[Trait("Category", "Unit")]
public sealed class ExtensionPointReplacementTests
{
    [Fact]
    public void Every_extension_point_is_registered_so_that_a_hosts_registration_replaces_it()
    {
        foreach (var type in new[] { typeof(ISecretProvider), typeof(IGatewayAuthorizer), typeof(IEndpointGuard), typeof(IGatewayAuditSink), typeof(IUsageLedger), typeof(IQuotaStore), typeof(ITenantSettingsStore), typeof(IGatewayManagementReader) })
        {
            var services = new ServiceCollection();
            var mine = NSubstitute.Substitute.For([type], []);
            services.AddSingleton(type, mine);
            services.AddPrismGateway();
            using var provider = services.BuildServiceProvider();
            provider.GetRequiredService(type).Should().BeSameAs(mine, type.Name);
        }
    }

    [Fact]
    public void Providers_sinks_redactors_and_token_counters_are_added_by_the_host()
    {
        var builder = new ServiceCollection().AddPrismGateway();
        builder.AddModelProvider(NSubstitute.Substitute.For<Providers.IModelProvider>()).UseRedactor<NoRedactor>().AddUsageSink(NSubstitute.Substitute.For<IUsageSink>());
        builder.Services.AddSingleton(NSubstitute.Substitute.For<ITokenCounterProvider>());
        builder.Services.Should().Contain(d => d.ServiceType == typeof(IRedactor)).And.Contain(d => d.ServiceType == typeof(IUsageSink)).And.Contain(d => d.ServiceType == typeof(ITokenCounterProvider));
    }

    private sealed class NoRedactor : IRedactor
    {
        public string Redact(string text, RedactionContext context) => text;
    }
}

[Trait("Category", "Unit")]
public sealed class TenantArgumentRuleTests
{
    [Fact]
    public void Every_operation_of_a_store_interface_takes_the_tenant_first_or_a_management_scope()
    {
        foreach (var method in new[] { typeof(IUsageLedger), typeof(IQuotaStore), typeof(ITenantSettingsStore) }.SelectMany(t => t.GetMethods()))
        {
            var first = method.GetParameters()[0];
            (first.ParameterType, first.Name).Should().Be((typeof(string), "tenant"), $"{method.DeclaringType!.Name}.{method.Name}");
        }

        typeof(IGatewayManagementReader).GetMethods().Should().OnlyContain(m => m.GetParameters()[0].ParameterType == typeof(GatewayManagementScope));
        typeof(ITenantDirectory).GetMethods().Should().ContainSingle("the one other read across tenants lists identifiers for background work, and is not on a store interface");
    }
}

[Trait("Category", "Unit")]
public sealed class SingleFactoryCallerRuleTests
{
    [Fact]
    public void Only_the_client_cache_calls_a_providers_factory()
    {
        var core = Path.Combine(SolutionModel.Root, "src", "Prism.Gateway");
        var callers = Directory.GetFiles(core, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(f => File.ReadAllText(f) is var text && (text.Contains(".CreateChatClient(", StringComparison.Ordinal) || text.Contains(".CreateEmbeddingGenerator(", StringComparison.Ordinal) || text.Contains(".CreateReranker(", StringComparison.Ordinal)))
            .Select(Path.GetFileName).ToList();
        callers.Should().BeEquivalentTo(["PipelineFactory.cs"], "the pipeline factory is called by ModelClientCache alone (rule 8 of design 01, section 3)");
        File.ReadAllText(Path.Combine(core, "Pipeline", "ModelClientCache.cs")).Should().Contain("_pipelines.BuildChat(");
        Directory.GetFiles(core, "*.cs", SearchOption.AllDirectories).Where(f => !f.EndsWith("ModelClientCache.cs", StringComparison.Ordinal) && !f.Contains("obj", StringComparison.Ordinal))
            .Should().NotContain(f => File.ReadAllText(f).Contains("_pipelines.Build", StringComparison.Ordinal));
    }

    [Fact]
    public void The_banned_symbol_file_is_applied_to_every_source_project()
    {
        var targets = File.ReadAllText(Path.Combine(SolutionModel.Root, "Directory.Build.targets"));
        targets.Should().Contain("Microsoft.CodeAnalysis.BannedApiAnalyzers").And.Contain("BannedSymbols.txt").And.Contain("IsGatewaySource");
        File.ReadAllText(Path.Combine(SolutionModel.Root, "BannedSymbols.txt")).Should().Contain("DateTime.UtcNow").And.Contain("HttpClient.#ctor").And.Contain("T:System.Console");
    }
}
