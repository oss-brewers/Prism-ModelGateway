# Prism Gateway — Implementation Plan

**Status:** Draft 0.1 · **Date:** 2026-12-23 · **Builds:** version 1.0 · **Requirements:** draft 0.1 · **Design:** draft 0.1

This folder is the low-level, executable plan for building Prism Gateway. It turns the [requirements](../requirements/system-requirements.md), the [architecture](../architecture/prism-gateway-architecture.md) and the [design](../design/README.md) into **work packages**. Each names the code to write (projects, types, members), the tests to write first (test classes and cases), the coverage it must reach, the commands that verify it, and the conditions under which it is done.

The plan contains no product source code. It is written so that an engineer, or a coding agent, can pick up any work package whose dependencies are complete and execute it without taking a design decision. Where the plan and the design disagree, the design holds, and the disagreement is logged in [STATUS.md](STATUS.md) and corrected here.

Nothing in this plan has been started. Version 1.0 is built by extraction from the model gateway of Prism-RAG (decision G8): about a third of the work packages start from code that exists there, and each of those says so, names what it starts from, and has the kit that the code passed in Prism-RAG as its first test.

## Documents

| # | Document | Content |
|---|---|---|
| 00 | [Solution structure and bootstrap](00-solution-structure-and-bootstrap.md) | Repository layout, every project and its references, build files, bootstrap commands, build targets, coverage, the pipeline |
| 01 | [Phase 0 — Foundations and proofs](01-phase-0-foundations.md) | Repository, pipeline and gates, the contracts, architecture rules, the probe of `Microsoft.Extensions.AI`, the first slice of the testing package, extraction spikes |
| 02 | [Phase 1 — Asking for a model](02-phase-1-asking-for-a-model.md) | Connections, the catalogue, routes and resolution, the client cache, the chat pipeline, parameters, capability checks, retry, fallback and the deadline, rate limiting, embeddings, reranking, token counting |
| 03 | [Phase 2 — Providers](03-phase-2-providers.md) | The conformance package and its three suites, the Anthropic, OpenAI and Ollama packages, the connection check, a third party's provider |
| 04 | [Phase 3 — Usage, cost and quotas](04-phase-3-usage-cost-and-quotas.md) | The usage record and metering, prices and cost, the recorder, store interfaces and in-memory stores, reading usage and sinks, quotas, the mode with no store |
| 05 | [Phase 4 — Tenancy and storage](05-phase-4-tenancy-and-storage.md) | Tenants and their settings, the PostgreSQL schema and stores, the tenant isolation suite, retention, forgetting, deletion and export, rolling upgrade |
| 06 | [Phase 5 — Security and management](06-phase-5-security-and-management.md) | Secrets and the endpoint guard, redaction and content capture, management operations and authorisation, audit, failing closed |
| 07 | [Phase 6 — Observability, hosting and tooling](07-phase-6-observability-hosting-and-tooling.md) | Telemetry, health checks, the command-line tool, the server package and its reference host, record and replay, samples, documentation |
| 08 | [Phase 7 — Adoption and release](08-phase-7-adoption-and-release.md) | The three products on the gateway, performance, the matrices, parity, the security review, release engineering and the release check |
| 09 | [Traceability matrix](09-traceability-matrix.md) | Requirement → work package → proving tests (generated) |
| — | [Implementation status](STATUS.md) | Where every work package stands, and the log of deviations from this plan |

`extraction-record.md` is written by work package 0.7 and completed by 7.6. It does not exist yet.

## How to execute a work package

Every work package follows the same loop. The commands are defined in document 00, section 6, and are run from the folder `Prism-Gateway`.

| Step | Action | Command |
|---|---|---|
| 1 | Confirm that everything under **Depends on** is merged, and that an external prerequisite it names has arrived. Set the work package to *In progress* in [STATUS.md](STATUS.md) | — |
| 2 | Where the work package is an extraction: move the code and its tests in a commit of their own, and make the moved tests pass with no change but namespaces, identifiers and error types | `./build.ps1 test-parity` → green |
| 3 | Create the test classes listed under **Tests**, with every listed case as a failing test | `./build.ps1 test-unit -Project <test project>` → red |
| 4 | Create the types listed under **Code**, and implement until the tests pass. Refactor, and add the cases that implementing brought to light | → green |
| 5 | Run the tiers named under **Verify** | `./build.ps1 <targets>` |
| 6 | Check coverage for the projects touched, and the checks that guard the whole solution | `./build.ps1 coverage-gate -Projects <projects>`; `./build.ps1 verify` |
| 7 | Update the work package's row in [STATUS.md](STATUS.md). Log any deviation there, and correct the plan or the design in the same change. Regenerate the matrix | `./build.ps1 status` |
| 8 | Open a pull request from a branch of the work package. Its pipeline must be green before it is merged | — |

A work package is **done** when its own "Done when" list holds *and* the definition of done in [`../design/10-test-strategy-and-conformance.md`](../design/10-test-strategy-and-conformance.md), section 12, holds.

## Work package format

```
### WP-p.n — Title
Requirements · Depends on · Size (S ≤ 3 days, M ≤ 1 week, L ≤ 2 weeks, XL ≤ 3 weeks, for one engineer)
Code        project → types and members to create; for an extraction, what it starts from
Tests       test project → test class → cases (written first)
Coverage    thresholds for the projects touched
Verify      build targets to run
Done when   observable conditions
```

Type and member names are normative: they are the design's. A test class that the [traceability matrix of the design](../design/11-requirements-traceability.md) names keeps that name. Private helpers, the arrangement of files within a folder and internal names are the implementer's, within the conventions of document 00.

The phase documents are the source of the plan. `tools/prism-gateway-plan.py` reads them, checks that every requirement has a work package, that every proving test of the design is named, and that titles, sizes, dependencies and effort lines agree, and generates the matrix and the status file.

## Phases and milestones

```mermaid
flowchart LR
    P0[Phase 0\nFoundations and proofs] --> P1[Phase 1\nAsking for a model]
    P1 --> P2[Phase 2\nProviders]
    P1 --> P3[Phase 3\nUsage, cost and quotas]
    P3 --> P4[Phase 4\nTenancy and storage]
    P2 --> P5[Phase 5\nSecurity and management]
    P4 --> P5
    P3 --> P6[Phase 6\nObservability, hosting, tooling]
    P5 --> P6
    P6 --> P7[Phase 7\nAdoption and release]
    P7 --> R((Version 1.0))
```

| Milestone | Reached when | Demonstrates | Unblocks |
|---|---|---|---|
| **M0 — Contracts** | End of phase 0 | A pull request runs every gate. The abstractions and the testing package are on the local feed. The framework behaves as the design assumes. Each part has been lifted out of Prism-RAG | Prism-Agents' testing package (its WP-0.7) |
| **M1 — A call through the pipeline** | End of phase 1 | Chat, embedding and reranking calls pass the full pipeline to a scripted provider: retry, fallback, the deadline, rate limits | — |
| **M2 — Three providers, proved** | End of phase 2 | Anthropic, OpenAI, compatible endpoints and Ollama pass the suites, and the kits they passed in Prism-RAG | A real model for every consumer |
| **M3 — Accounted for** | End of phase 3 | Every call has a usage record with its cost, the caller has its usage, and a quota refuses before a provider is called | Prism-Agents' model access (its WP-1.4) |
| **M4 — Tenant-safe at rest** | End of phase 4 | Two tenants share one database and neither can see the other. The ledger survives a restart and an upgrade | Prism-Agents' deletion of a tenant's data |
| **M5 — Governed** | End of phase 5 | No credential or content where it does not belong. Management is authorised and audited. Every check fails closed | — |
| **M6 — Operable** | End of phase 6 | An operator can see it, migrate it and report on it. A caller that is not .NET can use it | — |
| **M7 — Version 1.0** | End of phase 7 | Every release criterion of the requirements is checked by a script or a signed record | A suite release |

Phases 2 and 3 can run side by side after phase 1, and phase 4 beside phase 2. The critical path for Prism-Agents is M0 and then M3: its plan names a released gateway as a prerequisite, and until there is a release it takes the packages of those milestones from the local feed.

## What must arrive from outside

| Name in the plan | What it is | First needed by |
|---|---|---|
| `RAG-1.0` | Prism-RAG 1.0 released: the code that is extracted, and the two kits frozen at that commit | WP-0.7, and through it every extraction. WP-7.2 |
| `AG-P1` | Prism-Agents has reached phase 1 of its own plan, so that there is a consumer to build and test | WP-7.1 |
| `PW-NODE` | A release of Prism AI Workflow whose model node can take its client from a service | WP-7.3 |

Until `RAG-1.0` arrives, phase 0 can proceed without work package 0.7, and the work packages that are extractions can start from a tagged pre-release of Prism-RAG, with parity repeated at its release. The work packages that are new (prices, quotas, tenancy, the stores, management, the server package) do not depend on it at all.

The gateway's own release does not wait for the other products to finish adopting it. Release criterion 4 of the requirements asks that Prism-Agents builds and passes its suites on the gateway; work package 7.1 says how that criterion is met while Prism-Agents has little code.

## Indicative effort

Sizes in engineer-weeks, for engineers who know .NET, taking S as half a week, M as one, L as two and XL as three. They size the plan. They are not commitments, and they do not include the work in the other three components.

| Phase | Work packages | Engineer-weeks |
|---|---|---|
| 0 Foundations and proofs | 7 | 5.5 |
| 1 Asking for a model | 13 | 14 |
| 2 Providers | 7 | 8 |
| 3 Usage, cost and quotas | 7 | 10.5 |
| 4 Tenancy and storage | 6 | 9.5 |
| 5 Security and management | 5 | 5.5 |
| 6 Observability, hosting and tooling | 8 | 9.5 |
| 7 Adoption and release | 8 | 9 |
| **Total** | **61** | **71.5** |

With a team of three, and phases 2 to 4 overlapping, that is about seven months of calendar time, allowing for integration and review. Dropping the server package (work packages 6.4 and 6.5, three weeks) is the one large saving, and depends on open question 6 of the requirements.

| Kind of work package | Count | Examples |
|---|---|---|
| Extraction: starts from Prism-RAG's code | 18 | The decorators, the client cache, the three providers, the two kits, token counting, the usage channel, the test doubles |
| Rewritten: the behaviour is kept and the code is new | 2 | Retry and timeouts; the PostgreSQL stores |
| New | 41 | Connections and resolution, prices and cost, quotas, tenancy and settings, the store suites, management, audit, the server package, the tool, the release |

## Staffing shape

| Stream | Phases | Skills |
|---|---|---|
| Engine | 0, 1, 3 | `Microsoft.Extensions.AI`, streaming, concurrency, resilience |
| Providers | 2 | The vendors' SDKs and wire protocols, conformance testing |
| Data and tenancy | 4, 5 | PostgreSQL, row-level security, migrations, security controls |
| Hosting and release | 6, 7 | OpenTelemetry, ASP.NET Core, release engineering, performance testing |

## Rules that apply to every work package

1. **Tests first**, in the tier stated. No real provider and no internet in the tiers of a pull request.
2. **The framework is used, not rebuilt.** A model is an `IChatClient` or an `IEmbeddingGenerator`. The gateway loops over nothing and invokes no tool. A work package that finds itself writing a tool loop has left the design.
3. **The tenant is an argument.** Every request and every store operation names it. No code reads a tenant from an ambient place, and nothing that holds a credential is shared between tenants.
4. **One level of retry.** Only `RetryChatClient` and its counterparts retry a model call. A provider package that retries fails its suite.
5. **Recording never fails a call.** Nothing on the path of a call awaits the ledger, a sink or an exporter.
6. **Every check fails closed.** A work package that adds a check adds the test in which the check throws and the test in which it times out.
7. **Every extraction proves parity first.** A part moved from Prism-RAG passes the tests it passed there before anything is added to it, and the extraction record says what was replaced.
8. **Every new member of an extension point** comes with a case in its conformance suite and an in-memory or scripted implementation.
9. **Every new table** with a tenant gets its four row-level policies in the same migration, and is covered by the isolation suite.
10. **Every new option** is validated at start-up, with an error that names the key and the fix.
11. **No credential and no content** in a log, a span, a metric, a usage record, an audit record or an exception message. A work package that handles either adds its case to the capture tests.
12. **Every new name** that an operator sees (an error code, a metric, a span attribute, a log event, a permission, an audit action, a configuration key) goes into its committed list, and the list's test passes.
