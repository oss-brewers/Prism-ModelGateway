# Phase 7 — Adoption and release

**Goal.** Version 1.0: the three Prism products reach models through the gateway and through nothing else; the budgets hold on the reference deployment; every release criterion of [section 10 of the requirements](../requirements/system-requirements.md) is checked by a script or by a signed record; and the packages and their evidence are produced by the pipeline.

**Milestone.** M7 — Version 1.0.

**Effort.** 9 engineer-weeks in 8 work packages.

**Entry criteria.** Phases 0 to 6 are complete, less any Should that the owner has let slip with a recorded reason. Work packages 7.1 to 7.3 change code in the other components: they are listed here because the gateway's release depends on them, and each is carried out in its own component under that component's plan.

**Exit criteria.**

1. `./build.ps1 release-check` passes on a release candidate built by the pipeline from a tag.
2. Prism-Agents builds against the candidate packages and passes its own suites, and an architecture rule in each product fails the build when a model client is made anywhere but through the gateway.
3. The performance budgets hold on the reference deployment, with the report attached to the release.
4. The security review has no open finding of high severity.
5. No test is skipped for a missing prerequisite.

| WP | Title | Size | Depends on |
|---|---|---|---|
| 7.1 | Prism-Agents on the gateway | M | 3.1, 0.6, AG-P1 |
| 7.2 | Prism-RAG's adapter and its source of connections | L | 5.3, RAG-1.0 |
| 7.3 | Prism AI Workflow's model node | S | 3.1, PW-NODE |
| 7.4 | Performance on the reference deployment | L | 4.3, 6.4 |
| 7.5 | The conformance, version and platform matrices | M | 2.5, 4.4 |
| 7.6 | Parity and the extraction record | S | 0.7, 2.5, 6.1 |
| 7.7 | The security review | M | 5.5, 4.4 |
| 7.8 | Release engineering and the release check | M | 0.2, all |

---

### WP-7.1 — Prism-Agents on the gateway

**Requirements:** GW-ADP-1; design 08 §7 · **Depends on:** WP-3.1, WP-0.6, AG-P1 · **Size:** M

**Code** — in Prism-Agents, under its own plan (its work packages 0.7 and 1.4); here, `samples/` and the pipeline

| Item | Responsibility |
|---|---|
| What Prism-Agents does | Obtains a chat client for each step with the tenant, the target, the fallbacks, the requirements, the deadline and the four tags; keeps `StepJournalChatClient`, `ContextStrategyChatClient` and `BudgetChatClient` above it; reads `ModelCallUsage` into its step; registers its guard, redactor, secret provider, audit store and authoriser behind the gateway's host interfaces |
| What the gateway supplies for it | The contracts and the testing package from milestone M0; usage on the response from M3; `RemoveTagsAsync` for forgetting from M4 |
| `ConsumerContractTests` | A test project in the gateway that exercises exactly the calls Prism-Agents makes, in the shape of design 08 §7: a function-invoking client and three consumer decorators above a gateway client, with tags and a deadline. It guards the consumer's contract inside the gateway's own pull-request pipeline |
| The downstream job | A pipeline job that packs the gateway, builds Prism-Agents against those packages and runs its unit, component and conformance tiers |
| The architecture rule | In Prism-Agents: a test fails the build when one of its types makes an `IChatClient` other than by wrapping one from `IModelGateway` |

**Tests** — `tests/Prism.Gateway.Tests`; Prism-Agents' own suites

| Test class | Tier | Cases |
|---|---|---|
| `ConsumerContractTests` | Component | the usage is readable above a function-invoking client · tags and the deadline of each step reach the record and the span · a consumer's decorators see one call for one answer, across retries and a fallback · one class can implement a host interface of both components |
| External: the architecture rule and the suites of Prism-Agents, run on the gateway | Pipeline | the downstream job is green on the release candidate |

Until Prism-Agents has code, release criterion 4 of the requirements is met by `ConsumerContractTests` and by Prism-Agents' testing package alone, and the release note says so.

**Coverage:** core thresholds · **Verify:** `test-component`; the downstream job

**Done when:** exit criterion 2 holds for Prism-Agents.

---

### WP-7.2 — Prism-RAG's adapter and its source of connections

**Requirements:** GW-ADP-2; design 08 §8 · **Depends on:** WP-5.3, RAG-1.0 · **Size:** L

**Code** — in Prism-RAG, under its own plan, after its release 1.0

| Item | Responsibility |
|---|---|
| `GatewayModelResolver` | Prism-RAG's `IModelResolver` over `IModelGateway`, so that its call sites do not change: the workspace becomes the tenant, a null model the default of its kind, its three-part reference a `connection/model` reference |
| `WorkspaceConnectionSource` | An `IConnectionSource` over Prism-RAG's own tables: a provider instance is a connection of origin `Host`, an enabled model a descriptor, a default model a default, a model group a route |
| The secret provider | Prism-RAG's secret store registered as `ISecretProvider` |
| Two releases | In the first, both paths exist behind a setting, the old one is the default, and Prism-RAG's suites run on both. In the next, the gateway is the only path, and the module's pipeline, resolver and plugins are removed |
| The architecture rule | Prism-RAG's existing rule, that model clients are obtained only from the model resolver, now holds through the adapter |
| In the gateway | `ConnectionSourceConformance`: an abstract test class in the conformance package for an implementation of `IConnectionSource`, so that Prism-RAG's source is proved against a published contract |

**Tests** — `src/Prism.Gateway.Conformance`; Prism-RAG's own suites

| Test class | Tier | Cases |
|---|---|---|
| `ConnectionSourceConformance` | Conformance | a connection is found by name and listed · a changed connection has a new `Version` · models, a route and a default · another tenant's connections are never returned · run in the gateway against an in-memory source |
| External: the architecture rule and the suites of Prism-RAG, on both paths | Pipeline | green on both paths in the first release, and on the one path in the next |

**Coverage:** n/a in the gateway beyond the suite · **Verify:** `test-conformance`; Prism-RAG's pipeline

**Done when:** Prism-RAG's suites pass on the gateway path. Removing the old path is Prism-RAG's own release, and is not a criterion of the gateway's version 1.0.

---

### WP-7.3 — Prism AI Workflow's model node

**Requirements:** GW-ADP-3; design 08 §9 · **Depends on:** WP-3.1, PW-NODE · **Size:** S

**Code** — in Prism AI Workflow, under its own plan

| Item | Responsibility |
|---|---|
| The model node | Takes an `IModelGateway`, and asks for a client with the instance's tenant, the feature `workflow.node`, and the instance and the node as tags |
| Pricing | The node's own price table receives no new entry. Cost on a node's record is read from `ModelCallUsage`. The table is removed one release later |
| No gateway registered | The node fails at start-up with an error that says to call `AddPrismGateway` |
| The architecture rule | A test fails the build when the workflow packages make a model client other than through `IModelGateway` |

**Tests** — Prism AI Workflow's own suites

| Test class | Tier | Cases |
|---|---|---|
| External: the architecture rule of Prism AI Workflow | Pipeline | green on the release that adopts the gateway |

**Coverage:** n/a · **Verify:** Prism AI Workflow's pipeline

**Done when:** a workflow's model call is in the gateway's ledger with its instance as a tag.

---

### WP-7.4 — Performance on the reference deployment

**Requirements:** GW-NFR-PERF-1, GW-NFR-PERF-2, GW-NFR-PERF-3, GW-NFR-SCL-2; design 10 §8; design 07 §11 · **Depends on:** WP-4.3, WP-6.4 · **Size:** L

**Code** — `tests/Prism.Gateway.Benchmarks`, `build/reference-deployment/`

| Item | Responsibility |
|---|---|
| The reference deployment | The deployment of design 10 §8 as code: one host, PostgreSQL 17 on a separate machine, the scripted HTTP endpoint with a fixed latency on a third, and the load of 100 tenants |
| The load driver | Built on the scripted provider: sustained calls at a set concurrency, with a set share streamed, for a set time |
| The report | Budgets, results, the environment and the commit, as a file attached to the release and compared with the report before it |

**Tests** — `tests/Prism.Gateway.Benchmarks`

| Test class | Tier | Cases |
|---|---|---|
| `CallOverheadBenchmark` | Perf | the time of a chat call outside the provider, in process, with the in-memory store: at most 2 ms at the 95th percentile |
| `StreamingLatencyBenchmark` | Perf | the time from an update's arrival to its delivery: at most 1 ms at the 95th percentile |
| `ConcurrentCallsTests` | Perf | 1,000 calls waiting on the provider in one process all complete · the thread count does not grow with the calls · memory returns to its baseline |
| `TenantFairnessLoadTests` | Perf | a quiet tenant's overhead while another tenant runs at its rate limit and its quota: at most 10% more at the 95th percentile |
| `UsageRecordingBenchmark`, `StoreTimeBudgetTests`, `RequestCostBenchmark` | Perf | on the reference deployment (adds to WP-3.3, WP-4.3 and WP-1.4) |

**Coverage:** n/a · **Verify:** `bench`

**Done when:** exit criterion 3 holds; the weekly pipeline runs the benchmarks and a result outside its budget blocks a release.

---

### WP-7.5 — The conformance, version and platform matrices

**Requirements:** GW-PRV-10, GW-PLT-5, GW-NFR-MNT-3, GW-NFR-PRT-1; design 10 §10 · **Depends on:** WP-2.5, WP-4.4 · **Size:** M

**Code** — the pipeline

| Matrix | Cells |
|---|---|
| Conformance | `TCK-MODEL-CHAT` for the three provider packages and the two forms of a compatible endpoint; `TCK-MODEL-EMBED` for OpenAI, a compatible endpoint and Ollama; `TCK-MODEL-RERANK` on the scripted provider; `TCK-GATEWAY-STORE` and `TCK-GATEWAY-TENANCY` in memory and on PostgreSQL 15 to 18 (GW-PRV-10) |
| `Microsoft.Extensions.AI` | The lowest and the highest version of the supported range: the probe, the unit and component tiers, the in-memory conformance tier (GW-PLT-5) |
| .NET | Every version that Microsoft supports when the release ships (GW-NFR-MNT-3) |
| Platform | Windows, Linux x64, Linux arm64 and macOS; and a Linux container (GW-NFR-PRT-1) |
| Live | One recorded run of the provider suites against each vendor, with real credentials, by hand, before a release |

**Tests** — the pipeline

| Test class | Tier | Cases |
|---|---|---|
| Pipeline: the conformance matrix | Conformance | every cell green on the release candidate; the result table is generated into the documentation |
| Pipeline: the `Microsoft.Extensions.AI` version matrix, lowest and highest | Unit, Component | green at both ends of the range |
| Pipeline: the .NET version matrix; Pipeline: the platform matrix | Unit, Component, Conformance | green in every cell |

**Coverage:** n/a · **Verify:** the nightly and weekly pipelines; `test-conformance -Integration`

**Done when:** release criteria 2 and 3 of the requirements hold on a candidate.

---

### WP-7.6 — Parity and the extraction record

**Requirements:** GW-PLT-9, GW-PLT-10; design 08 §6 · **Depends on:** WP-0.7, WP-2.5, WP-6.1 · **Size:** S

**Code** — `tests/Prism.Gateway.ParityTests`, `implementation/extraction-record.md`

| Item | Responsibility |
|---|---|
| `ExtractionParityTests`, final | Every extracted part passes the kit and the tests it passed in Prism-RAG, frozen at the commit of its release 1.0, on the shipped code |
| The superseded list | A frozen test that a deliberate difference invalidates is marked as superseded with the requirement that asked for the difference. The known ones are those of design 08 §6 |
| The extraction record, final | For each part of design 08 §2 and §3: what moved, what was rewritten and why, what was left behind. Reviewed and signed (GW-PLT-9) |

**Tests** — `tests/Prism.Gateway.ParityTests`

| Test class | Tier | Cases |
|---|---|---|
| `ExtractionParityTests` | Conformance | every frozen kit and test passes, or is on the superseded list with its reason · the frozen folder is unchanged since work package 0.7, by a hash check (adds to WP-0.7) |
| Review: the extraction record of 08, section 6 | Review | the record is complete, and every rewrite has a reason |

**Coverage:** n/a · **Verify:** `test-parity`

**Done when:** release criterion 5 of the requirements holds.

---

### WP-7.7 — The security review

**Requirements:** GW-NFR-SEC-2; design 10 §9; design 06 §13 · **Depends on:** WP-5.5, WP-4.4 · **Size:** M

**Code** — `tests/Prism.Gateway.SecurityTests`, `SECURITY.md`, `build/release/records/`

| Item | Responsibility |
|---|---|
| The threat model review | Each threat of design 06 §13 is walked against the built component: its control, the test that proves the control, and the residual risk. Carried out by a reviewer who did not build the control, on credentials, tenancy and the guard on tenants' endpoints first |
| The full security tier | Everything tagged Security, on the release candidate |
| The security policy | How to report a vulnerability through a private channel, the supported versions, the response times (GW-NFR-SEC-2) |
| The record | Findings with their severity and their closure, signed, stored with the release |

**Tests** — `tests/Prism.Gateway.SecurityTests`

| Test class | Tier | Cases |
|---|---|---|
| The Security tier | Security | `SecretCaptureTests`, `EndpointGuardTests`, `TransportSecurityTests`, `ContentCaptureTests`, `FailClosedTests`, `EgressInventoryTests`, `TenantClientIsolationTests` and `TCK-GATEWAY-TENANCY`, on the candidate |
| Review: the published security policy | Review | the policy is published and names a private channel |

**Coverage:** n/a · **Verify:** `test-security`

**Done when:** exit criterion 4 holds, which is release criterion 6 of the requirements.

---

### WP-7.8 — Release engineering and the release check

**Requirements:** GW-NFR-SEC-1, GW-NFR-LIC-1, GW-NFR-LIC-2, GW-NFR-LIC-3, GW-ADP-4, GW-EXT-2; design 10 §10, §11; design 07 §10 · **Depends on:** WP-0.2, all · **Size:** M

**Code** — the release pipeline, `build/release/`, `build.ps1 release-check`

| Item | Responsibility |
|---|---|
| Versioning | Semantic versions from tags. The API baseline moves from unshipped to shipped at a release, and a breaking change needs a major version (GW-EXT-2) |
| Packing and signing | Every packable project, with symbols, Source Link, a README and the licence expression, reproducible from the tag. Packages are signed, and the pipeline verifies the signatures before it publishes |
| The bill of materials and the scan | One bill of materials for each package and for the image. A known high or critical vulnerability in a dependency blocks the release (GW-NFR-SEC-1) |
| Licences | The allow-list gate on the final graph, and `THIRD-PARTY-NOTICES.txt` regenerated and included (GW-NFR-LIC-1 to GW-NFR-LIC-3) |
| One version for the suite | A suite release names one version of the gateway. A pipeline job builds all three products against the candidate, and the release is not published unless it is green (GW-ADP-4) |
| `release-check` | For every row of the [traceability matrix](09-traceability-matrix.md): each named test class exists in the compiled assemblies and passed; each gate and matrix has its recorded result; each review has a signed record. Then one scripted check for each release criterion of the requirements, as design 10 §11 lists them. A Should with no passing verification needs an entry in the list of slipped requirements, with its reason |
| The release report | Each criterion, its evidence and its result, generated and attached to the release |

**Tests** — the release pipeline; `build/tests` (Pester)

| Test class | Tier | Cases |
|---|---|---|
| Gate: signatures, the bill of materials and the vulnerability scan | Release | an unsigned package is refused · a package with a known vulnerable dependency is refused · every artefact has its bill of materials |
| Gate: the licence expression of every package; Gate: the licence allow-list; Gate: the generated third-party notices | Release | every package declares `Apache-2.0` · no dependency outside the allow-list · the notices are current |
| Gate: the public-API baseline | Release | the shipped baseline equals the candidate's public API |
| Pipeline: the suite build against one version of the gateway | Release | the three products build and pass against the candidate |
| `ReleaseCheck.Tests.ps1` | Unit | a Must with no passing test fails · a named test class that does not exist fails · a missing review record fails · a skipped test fails · a slipped Should without a reason fails · a complete candidate passes |

**Coverage:** n/a · **Verify:** `release-check`; the release pipeline on a candidate tag

**Done when:** exit criteria 1 and 5 hold; a tag produces signed, reproducible packages with their evidence, with no manual step but the approval to publish.
