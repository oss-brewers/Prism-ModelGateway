# 00 — Solution Structure and Bootstrap

> **Revised 2026-12-23** for the deviations of work package 0.1 ([STATUS.md](STATUS.md), section 4): the SDK roll-forward, the package versions, the analysis level, types per file, and the test tooling. Also: the coverage collector and its licence exception (WP-0.2); Agent Framework 1.29.0 as a test-only reference (WP-1.5).

This document fixes what every work package relies on: where the code lives, which projects exist and what each may reference, the build files, the commands, the test tiers, the coverage gates and the pipeline. Work package 0.1 creates what sections 2 to 5 describe, and work package 0.2 creates what sections 6 to 9 describe.

Sources: [design 01](../design/01-solution-structure-and-contracts.md) (names, packages, dependency rules, conventions), [design 10](../design/10-test-strategy-and-conformance.md) (tiers, tooling, gates, the pipeline) and the [architecture document](../architecture/prism-gateway-architecture.md), section 9 (the pinned stack).

## 1. Prerequisites

| Item | Version | Needed for |
|---|---|---|
| .NET SDK | 10.0.400, pinned by `global.json` with `rollForward: latestPatch` | Everything |
| PowerShell | 7.4 or later | `build.ps1`, on Windows, Linux and macOS |
| A container engine | Docker Engine 27 or later, or Podman 5 or later | The integration, security and conformance tiers on PostgreSQL and Ollama |
| PostgreSQL | 15, 16, 17 and 18, as containers | The store suites. No local installation is needed |
| Ollama | Current release, as a container, with the two reference models | The Ollama provider's suites |
| Git | 2.45 or later | The API baseline and the changed-lines coverage gate |

The unit, component, samples and in-memory conformance tiers need the SDK only. No tier of a pull request needs a credential of a model provider.

## 2. Where the code lives

Prism Gateway is a folder of the suite's one repository. Its solution is rooted in the folder `Prism-Gateway`, beside its `requirements`, `architecture`, `design` and `implementation` folders.

```
Prism-Gateway/
  Prism.Gateway.slnx
  global.json  nuget.config  Directory.Build.props  Directory.Build.targets  Directory.Packages.props
  .editorconfig  BannedSymbols.txt  build.ps1
  build/            coverage.runsettings  licences.allow.json  api/  stryker-config.json  reference-deployment/  release/
  src/
    Prism.Gateway.Abstractions/         Prism.Gateway/
    Prism.Gateway.Providers.Anthropic/  Prism.Gateway.Providers.OpenAI/   Prism.Gateway.Providers.Ollama/
    Prism.Gateway.Stores.PostgreSql/    Prism.Gateway.Tokenizers/
    Prism.Gateway.Testing/              Prism.Gateway.Conformance/
    Prism.Gateway.Cli/                  Prism.Gateway.Server/             Prism.Gateway.Host/
  tests/
    <one test project for each source project>
    Prism.Gateway.ArchitectureTests/    Prism.Gateway.Probe/              Prism.Gateway.ParityTests/
    Prism.Gateway.IntegrationTests/     Prism.Gateway.SecurityTests/
    Prism.Gateway.Benchmarks/           Prism.Gateway.SampleTests/
  samples/          QuickStart/  MultiTenant/  ThirdPartyProvider/  UsageReport/  OverHttp/
  tools/            prism-gateway-figures.py  prism-gateway-traceability.py  prism-gateway-plan.py
```

The pipeline's definition lives where the suite's repository keeps its pipelines, and is filtered to changes under `Prism-Gateway/`. The gateway references no project of another component. The other components consume it as packages: until it is published, the pipeline packs it into a local feed that their builds read.

## 3. Projects and their references

A project may reference only what its row allows. Work package 0.4 turns this table into architecture tests.

### 3.1 Source projects

| Project (package `PrismAI.Gateway.*`) | Created by | May reference |
|---|---|---|
| `Prism.Gateway.Abstractions` | WP-0.3 | `Microsoft.Extensions.AI.Abstractions`; the .NET hosting, options, logging and health-check abstractions |
| `Prism.Gateway` (the core) | WP-0.3 | Abstractions; `Microsoft.Extensions.AI`; `Microsoft.Extensions.Options`, `.Hosting.Abstractions` |
| `Prism.Gateway.Providers.Anthropic` | WP-2.3 | Abstractions; `Anthropic` |
| `Prism.Gateway.Providers.OpenAI` | WP-2.4 | Abstractions; `OpenAI`, `Microsoft.Extensions.AI.OpenAI` |
| `Prism.Gateway.Providers.Ollama` | WP-2.5 | Abstractions; `OllamaSharp` |
| `Prism.Gateway.Stores.PostgreSql` | WP-4.2 | Abstractions; `Npgsql` |
| `Prism.Gateway.Tokenizers` | WP-1.13 | Abstractions; `Microsoft.ML.Tokenizers` |
| `Prism.Gateway.Testing` | WP-0.6 | Abstractions, the core; `Microsoft.Extensions.TimeProvider.Testing` |
| `Prism.Gateway.Conformance` | WP-2.1 | Abstractions, `Prism.Gateway.Testing`; `xunit.v3.extensibility.core`, `AwesomeAssertions`. The scripted endpoint is an `HttpMessageHandler` of its own, not WireMock.Net |
| `Prism.Gateway.Cli` | WP-6.3 | Abstractions, the core, `Prism.Gateway.Stores.PostgreSql`, the three provider packages |
| `Prism.Gateway.Server` | WP-6.4 | Abstractions, the core; ASP.NET Core |
| `Prism.Gateway.Host` (the reference host; an application, not a package) | WP-6.5 | Everything above |

A test project may reference Microsoft Agent Framework (1.29.0, the suite's pin) to prove the clients work in an agent. No source project references Microsoft Agent Framework, an object-relational mapper, an HTTP resilience library or a package of a Prism product (GW-PLT-3).

### 3.2 Test projects

| Project | Tiers | Notes |
|---|---|---|
| `Prism.Gateway.Abstractions.Tests`, `Prism.Gateway.Tests` | Unit, Component | The component tier uses `GatewayTestHost` |
| `<provider>.Tests`, `Prism.Gateway.Stores.PostgreSql.Tests`, `Prism.Gateway.Server.Tests`, `Prism.Gateway.Cli.Tests`, `Prism.Gateway.Testing.Tests`, `Prism.Gateway.Tokenizers.Tests` | Unit, Component, Conformance | A provider's test project derives the conformance classes for its provider |
| `Prism.Gateway.Conformance.Tests` | Conformance | Every suite on the in-memory implementations and the scripted provider; the kit's self-tests |
| `Prism.Gateway.ArchitectureTests` | Unit | Reflection over the built assemblies, and inspection of the sources |
| `Prism.Gateway.Probe` | Unit | References `Microsoft.Extensions.AI` and nothing of the gateway |
| `Prism.Gateway.ParityTests` | Unit, Conformance | The kits and tests of Prism-RAG, frozen at the commit of its release 1.0 |
| `Prism.Gateway.IntegrationTests` | Integration, Conformance | PostgreSQL, a scripted HTTP endpoint, Ollama, through Testcontainers |
| `Prism.Gateway.SecurityTests` | Security | Isolation, capture of secrets and content, the endpoint guard, transport |
| `Prism.Gateway.Benchmarks` | Perf | BenchmarkDotNet and the load driver |
| `Prism.Gateway.SampleTests` | Samples | Builds and runs each sample with the scripted model |

## 4. Build files

| File | Content |
|---|---|
| `global.json` | SDK 10.0.400 with `rollForward: latestPatch`; `Microsoft.Testing.Platform` as the test runner |
| `Directory.Build.props` | `TargetFramework` `net10.0`; nullable on; `TreatWarningsAsErrors`; `AnalysisLevel` latest-recommended, with each suppression and its reason in `.editorconfig`; `GenerateDocumentationFile` with a missing comment as an error under `src/`; deterministic builds; `PackageLicenseExpression` `Apache-2.0`; Source Link; `InternalsVisibleTo` for each project's test project only |
| `Directory.Build.targets` | `Microsoft.CodeAnalysis.BannedApiAnalyzers`, `Microsoft.CodeAnalysis.PublicApiAnalyzers` under `src/`; the notices target |
| `Directory.Packages.props` | Central package management with transitive pinning; the versions of the architecture document, section 9 |
| `BannedSymbols.txt` | `new HttpClient()`, `new SocketsHttpHandler()` and `new Socket()` outside the transport; `DateTime.Now`, `DateTime.UtcNow`, `Stopwatch.GetTimestamp` outside the clock; `Console.*`; `Task.Result`, `Task.Wait`, `Thread.Sleep`; `Environment.GetEnvironmentVariable` outside composition (rule 7 of design 01, section 3) |
| `build/licences.allow.json` | Apache-2.0, MIT, BSD-2-Clause, BSD-3-Clause, ISC, PostgreSQL (GW-NFR-LIC-2) |
| `build/api/*.txt` | The shipped and unshipped public API of each packable project (GW-EXT-2) |

## 5. Bootstrap

Work package 0.1 runs these once, from `Prism-Gateway/`, and commits the result.

```
dotnet new sln --format slnx --name Prism.Gateway
dotnet new classlib -o src/Prism.Gateway.Abstractions
dotnet new classlib -o src/Prism.Gateway
dotnet new xunit3   -o tests/Prism.Gateway.Abstractions.Tests
dotnet new xunit3   -o tests/Prism.Gateway.Tests
dotnet new xunit3   -o tests/Prism.Gateway.ArchitectureTests
dotnet sln add (Get-ChildItem -Recurse -Filter *.csproj)
dotnet new tool-manifest
dotnet tool install dotnet-reportgenerator-globaltool --version 5.6.1
dotnet tool install dotnet-stryker --version 5.1.0
```

Every other project is created by the work package that section 3 names.

## 6. Build targets

`build.ps1 <target> [-Project <name>] [-Projects <names>]` is the one entry point, for a developer and for the pipeline.

| Target | What it does |
|---|---|
| `restore`, `build`, `format` | Restore in locked mode; build with warnings as errors; `dotnet format --verify-no-changes` |
| `test-unit`, `test-component`, `test-samples` | The tiers that need nothing |
| `test-conformance` | Every suite in memory; with `-Integration`, on PostgreSQL 15 to 18 and on the provider packages over the scripted endpoint and Ollama |
| `test-integration`, `test-security` | The tiers that need a container engine |
| `test-parity` | `Prism.Gateway.ParityTests` |
| `bench` | The Perf tier, against the budgets of design 10, section 8 |
| `probe` | Runs the probe and compares its summary with the recorded one for the pinned version |
| `architecture`, `api-baseline`, `licences` | The gates of the same names |
| `coverage-gate`, `mutation` | The thresholds of section 8 |
| `verify` | `format`, `build`, `architecture`, `api-baseline`, `licences` |
| `pack-local` | Packs every packable project into `build/local-feed`, for the other components of the suite |
| `release-check` | The release criteria (work package 7.8) |
| `status` | Regenerates `STATUS.md` rows and the traceability matrix, and fails when a work package or a requirement has no row |

## 7. Test tiers

Every test carries the trait `Category`. The tiers, what each needs and when each runs are in [design 10](../design/10-test-strategy-and-conformance.md), section 2: Unit, Component, Conformance, Integration, Security, Perf, Samples, Release and Live.

## 8. Coverage and mutation

Coverage is collected by `Microsoft.Testing.Extensions.CodeCoverage`, which is under Microsoft's proprietary licence terms. The licence gate allows it in test projects only and fails if a shipped project uses it. The owner approved this exception on 2026-12-23.

| Scope | Lines | Mutation score |
|---|---|---|
| `Prism.Gateway.Abstractions`, `Prism.Gateway` ("core thresholds") | At least 80%, counted over the unit, component and in-memory conformance tiers (GW-NFR-MNT-1). The plan aims at 90% | At least 70% for retry, fallback, the rate limiter, quota arithmetic, cost and the narrowing rule |
| Provider, store, server, tool and tokenizer projects ("adapter thresholds") | At least 70% | — |
| Changed lines of a pull request | At least 90% | — |

## 9. The pipeline

| Stage | Trigger | Steps |
|---|---|---|
| Pull request | A change under `Prism-Gateway/` | `restore`, `verify`, `probe`, `test-unit`, `test-component`, `test-conformance`, `test-samples`, `test-parity`, `test-integration` for changed projects, `coverage-gate`, `status` |
| Nightly | Schedule | Everything in full; `test-conformance -Integration`; `test-security`; `mutation`; the `Microsoft.Extensions.AI` version matrix; `pack-local` |
| Weekly | Schedule | `bench` on the reference deployment; the platform and .NET matrices |
| Release | A tag | Everything above; packing, signing, the bill of materials, the vulnerability scan; `release-check` |

## 10. Conventions

- One public type per file, except closely related types that are read together (the error model, the store contracts, the options), which share one. Namespaces follow folders under `Prism.Gateway.*`.
- Every asynchronous method takes a `CancellationToken` as its last parameter. Time comes from `TimeProvider`.
- The tenant is the first argument of every store operation and a member of every request. No code reads a tenant from an ambient place.
- Options are bound under `Prism:Gateway:` and validated at start-up. An invalid option fails start-up with a `GatewayConfigurationException` that names the key and the fix.
- A failure that crosses a public boundary is a `ModelException` with a code from the catalogue. Only the client cache calls a provider's factory.
- A test class name ends in `Tests`, a benchmark in `Benchmark`. A test class that the [design's traceability matrix](../design/11-requirements-traceability.md) names keeps that name.
- A branch is named `gw-wp-<p>.<n>-<slug>`, and a pull request delivers one work package or a stated slice of one.
- Code that is moved from Prism-RAG arrives in a commit of its own, with its tests, before any commit that changes it.
