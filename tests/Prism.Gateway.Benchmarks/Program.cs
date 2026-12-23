using System.Globalization;
using System.Text.Json;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Exporters.Json;
using BenchmarkDotNet.Running;

namespace Prism.Gateway.Benchmarks;

public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length >= 1 && args[0] == "--check-budgets")
        {
            var results = args.Length >= 2 ? args[1] : Path.Combine("BenchmarkDotNet.Artifacts", "results");
            var budgets = args.Length >= 3 ? args[2] : FindBudgets();
            return BudgetCheck.Run(results, budgets, Console.Out);
        }

        var config = DefaultConfig.Instance.AddExporter(JsonExporter.Full);
        BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args, config);
        return 0;
    }

    private static string FindBudgets()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Prism.Gateway.slnx")))
        {
            directory = directory.Parent;
        }

        return Path.Combine(directory?.FullName ?? ".", "build", "reference-deployment", "budgets.json");
    }
}

/// <summary>Compares the 95th percentile and the allocations of each benchmark with its budget. A result outside its budget fails (design 10, section 8).</summary>
public static class BudgetCheck
{
    public static int Run(string resultsFolder, string budgetsFile, TextWriter output)
    {
        using var budgetsDocument = JsonDocument.Parse(File.ReadAllText(budgetsFile));
        var budgets = budgetsDocument.RootElement.GetProperty("benchmarks").EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
        var reports = Directory.Exists(resultsFolder) ? Directory.GetFiles(resultsFolder, "*-report-full.json") : [];
        if (reports.Length == 0)
        {
            output.WriteLine($"No BenchmarkDotNet full JSON report in {resultsFolder}.");
            return 2;
        }

        var failures = 0;
        var checkedCount = 0;
        foreach (var report in reports)
        {
            using var document = JsonDocument.Parse(File.ReadAllText(report));
            foreach (var benchmark in document.RootElement.GetProperty("Benchmarks").EnumerateArray())
            {
                // BenchmarkDotNet's Type is the bare class name; the budgets name the class with its namespace.
                var key = benchmark.TryGetProperty("FullName", out var fullName) && fullName.GetString() is { Length: > 0 } full
                    ? full
                    : $"{benchmark.GetProperty("Namespace").GetString()}.{benchmark.GetProperty("Type").GetString()}.{benchmark.GetProperty("Method").GetString()}";
                if (!budgets.TryGetValue(key, out var budget))
                {
                    continue;
                }

                checkedCount++;
                var p95 = benchmark.GetProperty("Statistics").GetProperty("Percentiles").GetProperty("P95").GetDouble();
                var limit = budget.GetProperty("p95Nanoseconds").GetDouble();
                var ok = p95 <= limit;
                var line = $"{key}: p95 {Format(p95)} (budget {Format(limit)})";
                if (budget.TryGetProperty("allocatedBytes", out var bytesBudget) && benchmark.TryGetProperty("Memory", out var memory)
                    && memory.TryGetProperty("BytesAllocatedPerOperation", out var bytes) && bytes.ValueKind == JsonValueKind.Number)
                {
                    var allocated = bytes.GetDouble();
                    ok &= allocated <= bytesBudget.GetDouble();
                    line += $", allocated {allocated:N0} B (budget {bytesBudget.GetDouble():N0} B)";
                }

                output.WriteLine((ok ? "PASS " : "FAIL ") + line);
                failures += ok ? 0 : 1;
            }
        }

        output.WriteLine(checkedCount == 0 ? "No benchmark of the results has a budget." : $"{checkedCount} checked, {failures} outside budget.");
        return checkedCount == 0 ? 2 : failures == 0 ? 0 : 1;
    }

    private static string Format(double nanoseconds) => nanoseconds >= 1_000_000
        ? (nanoseconds / 1_000_000).ToString("F3", CultureInfo.InvariantCulture) + " ms"
        : (nanoseconds / 1_000).ToString("F2", CultureInfo.InvariantCulture) + " µs";
}
