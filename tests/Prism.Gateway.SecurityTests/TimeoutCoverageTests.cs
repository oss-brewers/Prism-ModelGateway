using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Prism.Gateway.Configuration;
using Prism.Gateway.Diagnostics;
using Prism.Gateway.Stores.PostgreSql;

namespace Prism.Gateway.SecurityTests;

/// <summary>GW-NFR-REL-2: every call that leaves the process, or waits on an extension point, is bounded, and the published defaults are the real ones.</summary>
[Trait("Category", "Unit")]
public sealed partial class TimeoutCoverageTests
{
    // Interfaces of the abstractions whose async members the gateway does not call while serving: its own surfaces, which a caller bounds, and
    // in-process work.
    private static readonly Dictionary<Type, string> NotCalledOut = new()
    {
        [typeof(IModelGateway)] = "the gateway's own surface; the caller's deadline and token bound it",
        [typeof(IModelCatalogue)] = "the gateway's own surface, served from memory",
        [typeof(Management.IGatewayAdministration)] = "the gateway's own surface; each check beneath it has a row",
        [typeof(Management.IUsageReader)] = "the gateway's own surface over the ledger, whose row bounds it",
        [typeof(ITokenCounterProvider)] = "in-process counting",
        [typeof(ITokenCounter)] = "in-process counting",
    };

    [Fact]
    public void Each_default_of_the_inventory_is_the_default_of_its_option()
    {
        foreach (var row in TimeoutInventory.All.Where(r => r.Setting is not null))
        {
            Default(row.Setting!).Should().Be(row.Default, $"the inventory publishes {row.Default} for {row.Setting}");
        }
    }

    [Fact]
    public void Every_interface_of_the_abstractions_that_does_io_is_bounded_by_a_row()
    {
        var io = typeof(ModelRequest).Assembly.GetExportedTypes()
            .Where(t => t.IsInterface && t.GetMethods().Any(m => IsAsync(m.ReturnType)))
            .ToHashSet();
        var bounded = TimeoutInventory.All.SelectMany(r => r.Bounds).ToHashSet();

        io.Except(bounded).Except(NotCalledOut.Keys).Should().BeEmpty("each such interface needs a row in TimeoutInventory, or a reason in NotCalledOut");
        bounded.Should().OnlyContain(t => t.IsInterface, "a row bounds the calls of extension points; a synchronous one, such as the redactor, is bounded too");
        TimeoutInventory.All.Select(r => r.Name).Should().OnlyHaveUniqueItems();
        TimeoutInventory.All.Should().OnlyContain(r => r.Default > TimeSpan.Zero && r.OnTimeout.Length > 0);
    }

    [Fact]
    public void No_timeout_in_the_source_is_a_literal_outside_the_inventory_and_the_options()
    {
        var src = Path.Combine(RepositoryRoot(), "src");
        var offenders = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !f.Contains("Prism.Gateway.Testing", StringComparison.Ordinal) && !f.EndsWith("TimeoutInventory.cs", StringComparison.Ordinal))
            .SelectMany(f => File.ReadLines(f).Select((line, i) => (File: Path.GetRelativePath(src, f), Line: i + 1, Text: line)))
            .Where(l => LiteralTimeout().IsMatch(l.Text))
            .Select(l => $"{l.File}:{l.Line}: {l.Text.Trim()}")
            .ToList();
        offenders.Should().BeEmpty("a timeout comes from TimeoutInventory or from an option, so that the published inventory is complete");
    }

    [GeneratedRegex(@"(CancelAfter|WaitAsync)\(\s*TimeSpan\.From")]
    private static partial Regex LiteralTimeout();

    private static bool IsAsync(Type type) =>
        type == typeof(Task) || type == typeof(ValueTask) || (type.IsGenericType && type.GetGenericTypeDefinition() is var d
            && (d == typeof(Task<>) || d == typeof(ValueTask<>) || d == typeof(IAsyncEnumerable<>)));

    private static TimeSpan Default(string setting)
    {
        if (setting == "Prism:Gateway:Stores:PostgreSql:CommandTimeout")
        {
            return new PostgreSqlStoreOptions().CommandTimeout;
        }

        if (setting.StartsWith("Prism:Gateway:Retry:", StringComparison.Ordinal))
        {
            // The retry options are overrides; their defaults are those of the policy.
            return (TimeSpan)typeof(ModelRetryPolicy).GetProperty(setting["Prism:Gateway:Retry:".Length..])!.GetValue(new ModelRetryPolicy())!;
        }

        object current = new PrismGatewayOptions();
        foreach (var part in setting["Prism:Gateway:".Length..].Split(':'))
        {
            current = current.GetType().GetProperty(part, BindingFlags.Public | BindingFlags.Instance)?.GetValue(current)
                ?? throw new InvalidOperationException($"{setting} names no option.");
        }

        return (TimeSpan)current;
    }

    private static string RepositoryRoot([CallerFilePath] string source = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", ".."));
}
