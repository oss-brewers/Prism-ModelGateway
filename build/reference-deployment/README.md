# The reference deployment

Every performance budget of Prism Gateway refers to one deployment, defined as code so that a number always means the same thing (design 10, section 8).

| Part | Definition | State |
|---|---|---|
| The host | One process on 4 virtual processors and 8 GB, Linux x64, the gateway embedded and the server package mapped | To come |
| The store | PostgreSQL 17 on 4 virtual processors and 16 GB, on a separate machine in the same network | To come |
| The provider | The scripted HTTP endpoint on a third machine: answers after 200 ms, streams 50 updates at 20 ms intervals | To come |
| The load | 100 tenants, three models, 80% chat and 20% embeddings, 20% of chat calls streamed | To come |

## What exists now

- **`tests/Prism.Gateway.Benchmarks`**: BenchmarkDotNet benchmarks that run in one process on any machine. They use the in-memory stores and a provider client that answers at once, so they measure the gateway alone:
  - `CallOverheadBenchmark`
  - `StreamingLatencyBenchmark`
  - `RequestCostBenchmark`
  - `UsageRecordingBenchmark`
- **`budgets.json`**: the budgets, by benchmark. Each benchmark checks the 95th percentile, and the request cost also checks allocations.
- **`tests/Prism.Gateway.PerfTests`**: load tests tagged `Category=Perf`, each under a minute:
  - `ConcurrentCallsTests`: 1,000 calls waiting on a provider, the thread count, and memory returning to its baseline.
  - `TenantFairnessLoadTests`: a quiet tenant's overhead while another runs at its rate limit and quota.

```powershell
dotnet run -c Release --project tests/Prism.Gateway.Benchmarks -- --filter '*' --job short
dotnet run -c Release --project tests/Prism.Gateway.Benchmarks -- --check-budgets BenchmarkDotNet.Artifacts/results
tests/Prism.Gateway.PerfTests/bin/Debug/net11.0/Prism.Gateway.PerfTests.exe
```

`--check-budgets` exits with 1 when a benchmark is outside its budget, so the weekly pipeline can block a release on it. The measures that need PostgreSQL on its own machine (`UsageRecordingBenchmark` and `StoreTimeBudgetTests` with PostgreSQL) wait for the deployment above.

## The store's time budget

`StoreTimeBudgetTests`, in the integration tests, check design 05 section 9 in two ways:

- **Round trips:** a proxy counts each operation's round trips on the wire. These checks run in the integration tier on every machine, and each operation must take exactly one.
- **Times:** the 95th percentile of each operation. These checks are tagged `Category=Perf`. They enforce the budgets only on this deployment, with `PRISM_GATEWAY_REFERENCE_DEPLOYMENT=1` set; elsewhere they skip and print what they measured. A PostgreSQL container on a developer machine is not the reference deployment.
