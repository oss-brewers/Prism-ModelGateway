# Implementation Status

**Date:** 2026-12-23 · Nothing has been started.

This file says where every work package of the [plan](README.md) stands. A work package is *Not started*, *In progress*, *In review* or *Done*. Whoever takes one sets its row. A deviation from the plan or from the design is logged in section 4, and the plan or the design is corrected in the same change.

## 1. Summary

| Phase | Work packages | Engineer-weeks | Not started | In progress | In review | Done |
|---|---|---|---|---|---|---|
| 0 Foundations and proofs | 7 | 5.5 | 7 | 0 | 0 | 0 |
| 1 Asking for a model | 13 | 14 | 13 | 0 | 0 | 0 |
| 2 Providers | 7 | 8 | 7 | 0 | 0 | 0 |
| 3 Usage, cost and quotas | 7 | 10.5 | 7 | 0 | 0 | 0 |
| 4 Tenancy and storage | 6 | 9.5 | 6 | 0 | 0 | 0 |
| 5 Security and management | 5 | 5.5 | 5 | 0 | 0 | 0 |
| 6 Observability, hosting and tooling | 8 | 9.5 | 8 | 0 | 0 | 0 |
| 7 Adoption and release | 8 | 9 | 8 | 0 | 0 | 0 |
| **Total** | **61** | **71.5** | **61** | **0** | **0** | **0** |

## 2. What must arrive from outside

| Name | What it is | State on 2026-12-23 |
|---|---|---|
| `RAG-1.0` | Prism-RAG 1.0 released: the code that is extracted, and the two kits frozen at that commit | Built, in review; not released |
| `AG-P1` | Prism-Agents has reached phase 1 of its own plan, so that there is a consumer to build and test | Specified, not built |
| `PW-NODE` | A release of Prism AI Workflow whose model node can take its client from a service | Its node makes its own client |

## 3. Work packages

### Phase 0 — Foundations and proofs

| WP | Title | Size | Depends on | Status |
|---|---|---|---|---|
| 0.1 | Repository, solution and build files | S | — | Not started |
| 0.2 | The pipeline and its gates | M | 0.1 | Not started |
| 0.3 | Abstractions: requests, errors, options and composition | M | 0.1 | Not started |
| 0.4 | Architecture rules | S | 0.3 | Not started |
| 0.5 | The probe of Microsoft.Extensions.AI | S | 0.1 | Not started |
| 0.6 | The testing package, first slice | M | 0.3 | Not started |
| 0.7 | Extraction spikes | M | 0.1, RAG-1.0 | Not started |

### Phase 1 — Asking for a model

| WP | Title | Size | Depends on | Status |
|---|---|---|---|---|
| 1.1 | The provider interface, connections and their sources | M | 0.3 | Not started |
| 1.2 | The catalogue and descriptors | M | 1.1 | Not started |
| 1.3 | Routes, defaults and resolution | M | 1.2 | Not started |
| 1.4 | The client cache and the transport | L | 1.3 | Not started |
| 1.5 | The chat pipeline: order, context and streaming | L | 1.4, 0.7 | Not started |
| 1.6 | Parameters | S | 1.5 | Not started |
| 1.7 | Capability checks | S | 1.5 | Not started |
| 1.8 | Retry and timeouts | L | 1.5 | Not started |
| 1.9 | Fallback and the deadline | M | 1.8 | Not started |
| 1.10 | Rate limiting and lanes | M | 1.5 | Not started |
| 1.11 | The embedding pipeline | M | 1.8, 1.10 | Not started |
| 1.12 | Reranking | S | 1.8 | Not started |
| 1.13 | Token counting | S | 1.2 | Not started |

### Phase 2 — Providers

| WP | Title | Size | Depends on | Status |
|---|---|---|---|---|
| 2.1 | The conformance package and the chat suite | L | 1.5, 1.8 | Not started |
| 2.2 | The embedding and reranking suites | M | 2.1, 1.11, 1.12 | Not started |
| 2.3 | The Anthropic provider | M | 2.1, 0.7 | Not started |
| 2.4 | The OpenAI provider and compatible endpoints | L | 2.2, 0.7 | Not started |
| 2.5 | The Ollama provider | M | 2.2, 0.7 | Not started |
| 2.6 | The connection check | S | 2.3 | Not started |
| 2.7 | A third party's provider | S | 2.1 | Not started |

### Phase 3 — Usage, cost and quotas

| WP | Title | Size | Depends on | Status |
|---|---|---|---|---|
| 3.1 | The usage record and metering | L | 1.5, 1.9, 1.11 | Not started |
| 3.2 | Prices and cost | M | 3.1 | Not started |
| 3.3 | The recorder | L | 3.1 | Not started |
| 3.4 | Store interfaces and the in-memory stores | L | 3.3 | Not started |
| 3.5 | Reading usage, and sinks | M | 3.4 | Not started |
| 3.6 | Quotas and warnings | L | 3.4 | Not started |
| 3.7 | With no store | S | 3.5, 3.6 | Not started |

### Phase 4 — Tenancy and storage

| WP | Title | Size | Depends on | Status |
|---|---|---|---|---|
| 4.1 | Tenants and their settings | L | 3.4 | Not started |
| 4.2 | The PostgreSQL schema, migrations and roles | L | 3.4 | Not started |
| 4.3 | The PostgreSQL stores | XL | 4.2 | Not started |
| 4.4 | The tenant isolation suite | M | 4.3, 4.1 | Not started |
| 4.5 | Retention, forgetting, deletion and export | M | 4.3 | Not started |
| 4.6 | Rolling upgrade | S | 4.3 | Not started |

### Phase 5 — Security and management

| WP | Title | Size | Depends on | Status |
|---|---|---|---|---|
| 5.1 | Secrets and the endpoint guard | M | 1.4, 4.1 | Not started |
| 5.2 | Redaction and content capture | M | 1.5, 4.1 | Not started |
| 5.3 | Management operations and authorisation | L | 3.5, 4.5, 2.6 | Not started |
| 5.4 | Audit | S | 5.3 | Not started |
| 5.5 | Failing closed, and what leaves the deployment | M | 5.1, 5.3 | Not started |

### Phase 6 — Observability, hosting and tooling

| WP | Title | Size | Depends on | Status |
|---|---|---|---|---|
| 6.1 | Traces, metrics and logs | L | 3.1, 1.9, 1.10 | Not started |
| 6.2 | Health checks | S | 4.3, 2.6 | Not started |
| 6.3 | The command-line tool | M | 5.3, 4.2 | Not started |
| 6.4 | The server package: model routes | L | 3.6, 5.2 | Not started |
| 6.5 | The server package: management routes and the reference host | M | 6.4, 5.3 | Not started |
| 6.6 | Record and replay | S | 0.6 | Not started |
| 6.7 | Samples and the quick start | S | 2.3, 3.5 | Not started |
| 6.8 | Documentation | L | all of the above | Not started |

### Phase 7 — Adoption and release

| WP | Title | Size | Depends on | Status |
|---|---|---|---|---|
| 7.1 | Prism-Agents on the gateway | M | 3.1, 0.6, AG-P1 | Not started |
| 7.2 | Prism-RAG's adapter and its source of connections | L | 5.3, RAG-1.0 | Not started |
| 7.3 | Prism AI Workflow's model node | S | 3.1, PW-NODE | Not started |
| 7.4 | Performance on the reference deployment | L | 4.3, 6.4 | Not started |
| 7.5 | The conformance, version and platform matrices | M | 2.5, 4.4 | Not started |
| 7.6 | Parity and the extraction record | S | 0.7, 2.5, 6.1 | Not started |
| 7.7 | The security review | M | 5.5, 4.4 | Not started |
| 7.8 | Release engineering and the release check | M | 0.2, all | Not started |

## 4. Deviations

None yet. An entry gives the date, the work package, what the plan or the design said, what was done instead and why, and the change that corrected the document.

## 5. Requirements that slipped

None yet. A Should that moves to a later 1.x release is listed here with its reason, as release criterion 1 of the requirements asks.
