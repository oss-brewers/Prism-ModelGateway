"""Generates design/11-requirements-traceability.md of Prism Gateway, and checks the design against the requirements.

Run:  python tools/prism-gateway-traceability.py            (writes the document)
      python tools/prism-gateway-traceability.py --check    (checks only; exit code 1 when something is missing)

For each requirement it finds the design sections that cite its identifier, and takes the proving tests from the
table below. The test class names are those of design/10-test-strategy-and-conformance.md: a name that this file
uses and that document does not is reported.
"""
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
DESIGN = ROOT / "design"
ID = r"GW-(?:NFR-)?[A-Z]+-\d+"

TESTS = {
    "GW-PLT-1": "`FrameworkAbstractionRuleTests`, `ConsumerDecoratorTests`",
    "GW-PLT-2": "`FrameworkAbstractionRuleTests`",
    "GW-PLT-3": "`PackageDependencyRuleTests`",
    "GW-PLT-4": "`PreviewDependencyRuleTests`",
    "GW-PLT-5": "Pipeline: the `Microsoft.Extensions.AI` version matrix, lowest and highest",
    "GW-PLT-6": "`HostIntegrationTests`, `OptionsValidationTests`",
    "GW-PLT-7": "`AsyncSignatureRuleTests`",
    "GW-PLT-8": "`SuiteContractNamesTests`",
    "GW-PLT-9": "Review: the extraction record of 08, section 6",
    "GW-PLT-10": "`ExtractionParityTests`: `TCK-MODEL-CHAT` and `TCK-MODEL-EMBED` as they stood in Prism-RAG",
    "GW-PLT-11": "`ExtensionsAiProbeTests`",
    "GW-PLT-12": "`SharedRegistrationTests`",
    "GW-API-1": "`ModelGatewayResolutionTests`",
    "GW-API-2": "`ModelRequestTests`, `TenantRequiredTests`",
    "GW-API-3": "`ModelRequestTests`, `RateLimitingChatClientTests`",
    "GW-API-4": "`ClientCacheTests`, `RequestCostBenchmark`",
    "GW-API-5": "`ModelParameterTests`",
    "GW-API-6": "`StreamingForwardTests`, `StreamingLatencyBenchmark`",
    "GW-API-7": "`ConsumerDecoratorTests`",
    "GW-API-8": "`DeadlineTests`",
    "GW-API-9": "`ModelCallUsageTests`",
    "GW-API-10": "`RouteResolutionTests`, `FallbackChatClientTests`",
    "GW-API-11": "`DefaultModelTests`",
    "GW-PRV-1": "`TCK-MODEL-CHAT` for Anthropic, OpenAI, a compatible endpoint and Ollama",
    "GW-PRV-2": "`ThirdPartyProviderSampleTests`, `PackageDependencyRuleTests`",
    "GW-PRV-3": "`ConnectionDefinitionTests`",
    "GW-PRV-4": "`ConnectionPrecedenceTests`",
    "GW-PRV-5": "`ConnectionSourceTests`",
    "GW-PRV-6": "`ErrorMappingTests`, `TCK-MODEL-CHAT`",
    "GW-PRV-7": "`SdkRetryDisabledTests`, `TCK-MODEL-CHAT`",
    "GW-PRV-8": "`ConnectionCheckTests`",
    "GW-PRV-9": "`TCK-MODEL-EMBED` for OpenAI, a compatible endpoint and Ollama; `BatchingEmbeddingGeneratorTests`",
    "GW-PRV-10": "`TCK-MODEL-CHAT`, `TCK-MODEL-EMBED`; Pipeline: the conformance matrix",
    "GW-PRV-11": "`RerankPipelineTests`, `TCK-MODEL-RERANK`",
    "GW-CAT-1": "`ModelDescriptorTests`",
    "GW-CAT-2": "`CatalogueSourcesTests`",
    "GW-CAT-3": "`CatalogueTests`",
    "GW-CAT-4": "`CapabilityCheckTests`",
    "GW-CAT-5": "`CatalogueTests`",
    "GW-CAT-6": "`TokenCounterTests`",
    "GW-RES-1": "`RetryChatClientTests`",
    "GW-RES-2": "`TimeoutTests`",
    "GW-RES-3": "`FallbackChatClientTests`",
    "GW-RES-4": "`EmbeddingNoFallbackTests`",
    "GW-RES-5": "`RateLimitingChatClientTests`",
    "GW-RES-6": "`RetryLevelTests`, `SdkRetryDisabledTests`",
    "GW-RES-7": "`TruncatedStreamTests`, `TCK-MODEL-CHAT`",
    "GW-RES-8": "`PromptCacheUsageTests`",
    "GW-RES-9": "None: not planned for 1.0",
    "GW-USE-1": "`UsageMeteringChatClientTests`",
    "GW-USE-2": "`PriceTableTests`, `CostTests`",
    "GW-USE-3": "`PriceVersionTests`",
    "GW-USE-4": "`SingleLedgerTests`, `TCK-GATEWAY-STORE`",
    "GW-USE-5": "`UsageRecorderTests`, `UsageRecordingBenchmark`",
    "GW-USE-6": "`UsageRecordShapeTests`",
    "GW-USE-7": "`UsageReaderTests`, `TCK-GATEWAY-STORE`",
    "GW-USE-8": "`UsageSinkTests`",
    "GW-USE-9": "`UsageRetentionTests`",
    "GW-QTA-1": "`QuotaChatClientTests`",
    "GW-QTA-2": "`QuotaChatClientTests`, `TwoInstanceTests`",
    "GW-QTA-3": "`QuotaWarningTests`",
    "GW-QTA-4": "`QuotaAcrossProductsTests`",
    "GW-TEN-1": "`TenantRequiredTests`",
    "GW-TEN-2": "`TenantSettingsTests`, `SettingsNarrowingTests`",
    "GW-TEN-3": "`TenantClientIsolationTests`",
    "GW-TEN-4": "`TenantArgumentRuleTests`, `RowLevelSecurityTests`, `TCK-GATEWAY-TENANCY`",
    "GW-TEN-5": "`TCK-GATEWAY-TENANCY` in memory and on PostgreSQL",
    "GW-TEN-6": "`TenantDeletionTests`, `TenantExportTests`",
    "GW-TEN-7": "`TenantSettingsReloadTests`",
    "GW-TEN-8": "`CrossTenantOperationTests`, `AuditCoverageTests`",
    "GW-SEC-1": "`SecretCaptureTests`",
    "GW-SEC-2": "`SecretRotationTests`",
    "GW-SEC-3": "`EndpointGuardTests`",
    "GW-SEC-4": "`TransportSecurityTests`",
    "GW-SEC-5": "`ContentCaptureTests`",
    "GW-SEC-6": "`RedactionTests`",
    "GW-SEC-7": "`AuthorizationMatrixTests`",
    "GW-SEC-8": "`AuditCoverageTests`",
    "GW-SEC-9": "`FailClosedTests`",
    "GW-SEC-10": "`EgressInventoryTests`",
    "GW-STO-1": "`TCK-GATEWAY-STORE` in memory and on PostgreSQL",
    "GW-STO-2": "`PostgreSqlOnlyDeploymentTests`",
    "GW-STO-3": "`MigrationTests`, `SchemaGuardTests`, `DatabaseRoleTests`",
    "GW-STO-4": "`RollingUpgradeTests`",
    "GW-STO-5": "`NoStoreModeTests`",
    "GW-OBS-1": "`TelemetryShapeTests`",
    "GW-OBS-2": "`MetricNamesTests`",
    "GW-OBS-3": "`LogScopeTests`",
    "GW-OBS-4": "`HealthCheckTests`",
    "GW-EXT-1": "`ExtensionPointReplacementTests`",
    "GW-EXT-2": "Gate: the public-API baseline",
    "GW-EXT-3": "`ErrorCatalogueTests`, `ErrorMappingTests`",
    "GW-EXT-4": "`ConformanceKitSelfTests`",
    "GW-EXT-5": "`OptionsValidationTests`",
    "GW-TST-1": "`ScriptedChatClientTests`, `HashEmbeddingGeneratorTests`",
    "GW-TST-2": "`CassetteTests`",
    "GW-TST-3": "`TestDoublesTests`",
    "GW-SRV-1": "`ServerChatRouteTests`, `ServerEmbeddingRouteTests`, `OpenAiClientCompatibilityTests`",
    "GW-SRV-2": "`ServerTenantResolutionTests`",
    "GW-SRV-3": "`ServerManagementRouteTests`, `AuthorizationMatrixTests`",
    "GW-SRV-4": "`ReferenceHostImageTests`",
    "GW-DX-1": "`EmbeddedGatewayTests`",
    "GW-DX-2": "Review; Gate: the documentation build",
    "GW-DX-3": "`QuickStartSampleTests`",
    "GW-DX-4": "`CliTests`",
    "GW-ADP-1": "External: the architecture rule and the suites of Prism-Agents, run on the gateway",
    "GW-ADP-2": "External: the architecture rule and the suites of Prism-RAG, on both paths",
    "GW-ADP-3": "External: the architecture rule of Prism AI Workflow",
    "GW-ADP-4": "Pipeline: the suite build against one version of the gateway",
    "GW-NFR-PERF-1": "`CallOverheadBenchmark`",
    "GW-NFR-PERF-2": "`StreamingLatencyBenchmark`",
    "GW-NFR-PERF-3": "`ConcurrentCallsTests`",
    "GW-NFR-PERF-4": "`UsageRecordingBenchmark`",
    "GW-NFR-REL-1": "`OptionalComponentFailureTests`",
    "GW-NFR-REL-2": "`TimeoutCoverageTests`",
    "GW-NFR-REL-3": "`UsageLossTests`",
    "GW-NFR-SCL-1": "`TwoInstanceTests`",
    "GW-NFR-SCL-2": "`TenantFairnessLoadTests`",
    "GW-NFR-SEC-1": "Gate: signatures, the bill of materials and the vulnerability scan",
    "GW-NFR-SEC-2": "Review: the published security policy",
    "GW-NFR-MNT-1": "Gate: line coverage of the core packages",
    "GW-NFR-MNT-2": "Gate: documentation comments on every public member",
    "GW-NFR-MNT-3": "Pipeline: the .NET version matrix",
    "GW-NFR-PRT-1": "Pipeline: the platform matrix",
    "GW-NFR-LIC-1": "Review; Gate: the licence expression of every package",
    "GW-NFR-LIC-2": "Gate: the licence allow-list",
    "GW-NFR-LIC-3": "Gate: the generated third-party notices",
}

DECISIONS = [
    ("G1", "Model access is a component of its own, which every Prism product uses", "Taken", "ADR-001"),
    ("G2", "A set of libraries that a product embeds; an HTTP host is optional", "Proposed", "ADR-002, ADR-016"),
    ("G3", "Built on `Microsoft.Extensions.AI`; no dependency on Agent Framework or on a Prism product", "Proposed", "ADR-003, ADR-014"),
    ("G4", "Chat and embeddings in 1.0; reranking expected; speech and document recognition later", "Proposed", "ADR-015"),
    ("G5", "Anthropic, OpenAI, endpoints that speak OpenAI's protocol, and Ollama", "Proposed", "ADR-017"),
    ("G6", "Multi-tenant by design, with the tenant of the suite contract", "Proposed", "ADR-006, ADR-007"),
    ("G7", "One ledger for the deployment; PostgreSQL is the default durable store", "Proposed", "ADR-010, ADR-011, ADR-013, ADR-018"),
    ("G8", "Version 1.0 is extracted from Prism-RAG's model gateway", "Proposed", "ADR-005, ADR-008, ADR-009"),
    ("G9", "Apache License 2.0, and the names of the suite contract", "Proposed", "ADR-004"),
]

QUESTIONS = [
    (1, "Is the gateway a fourth product with a release of its own, or released with one of the three?", "A release of its own, named by a suite release", "07, section 10; 08, section 10"),
    (2, "Is reranking in version 1.0?", "Yes, as a Should: the interface and its pipeline are specified, and no provider package of 1.0 offers a reranking model", "02, section 10; 03, section 9"),
    (3, "Where do a tenant's connections live when Prism-RAG is the host?", "In Prism-RAG's own tables, supplied through `IConnectionSource`", "03, section 2; 08, section 8"),
    (4, "Is losing up to two seconds of usage records on a crash acceptable?", "Yes: the recorder is buffered, and the bound is configurable", "04, section 5"),
    (5, "Is a rate limit that is kept for each process enough for 1.0?", "Yes, and the documentation says what follows with several instances", "02, section 8; 07, section 9"),
    (6, "Is the HTTP form in version 1.0?", "Specified as a Should, in a package of its own that nothing else depends on", "07, section 7"),
    (7, "Does the audit trail stay with Prism-Agents?", "Yes: the gateway writes through `IGatewayAuditSink` and keeps no audit store", "06, section 10"),
]


def expand(text):
    """Every requirement identifier in a text, with ranges such as 'GW-API-3 to GW-API-8' expanded."""
    found = set()
    for pre, a, b in re.findall(r"(GW-(?:NFR-)?[A-Z]+)-(\d+) to GW-(?:NFR-)?[A-Z]+-(\d+)", text):
        found |= {f"{pre}-{n}" for n in range(int(a), int(b) + 1)}
    return found | set(re.findall(ID, text))


def main():
    check_only = "--check" in sys.argv
    reqs, section = [], ""
    for line in (ROOT / "requirements" / "system-requirements.md").read_text(encoding="utf-8").splitlines():
        if line.startswith("#"):
            section = re.sub(r"^#+ [\d.]+ ?", "", line).strip()
        m = re.match(rf"^\| ({ID}) \|(.*)\|\s*$", line)
        if m:
            cells = [c.strip() for c in m.group(2).split("|")]
            prio = cells[-1] if cells[-1] in ("Must", "Should", "Could") else "Condition"
            reqs.append(dict(id=m.group(1), prio=prio, section=section))
    known = {r["id"] for r in reqs}

    cites = {}
    names_in_10 = (DESIGN / "10-test-strategy-and-conformance.md").read_text(encoding="utf-8")
    for doc in sorted(DESIGN.glob("[0-9][0-9]-*.md")):
        num = doc.name[:2]
        if num == "11":
            continue
        sec = ""
        for line in doc.read_text(encoding="utf-8").splitlines():
            m = re.match(r"^## (\d+)\. ", line) or re.match(r"^## (ADR-\d+)", line)
            if m:
                sec = m.group(1)
            for rid in expand(line):
                cites.setdefault(rid, {}).setdefault(num, [])
                if sec and sec not in cites[rid][num]:
                    cites[rid][num].append(sec)

    def where(rid):
        parts = []
        for num, secs in sorted(cites.get(rid, {}).items()):
            if num == "09":
                parts.append("09 " + ", ".join(secs[:2]))
            else:
                parts.append(f"{num} §" + ", §".join(secs[:3]) if secs else num)
        return "; ".join(parts) or "—"

    problems = []
    for r in reqs:
        if r["id"] not in TESTS:
            problems.append(f"{r['id']} has no proving test")
        if not [n for n in cites.get(r["id"], {}) if n != "09"]:
            problems.append(f"{r['id']} is cited by no design document")
    for rid in TESTS:
        if rid not in known:
            problems.append(f"{rid} is in the table of tests and is not a requirement")
    for rid in sorted(set(cites) - known):
        problems.append(f"{rid} is cited by the design and is not a requirement")
    for rid, cell in TESTS.items():
        for name in re.findall(r"`([A-Za-z][A-Za-z0-9.-]+)`", cell):
            if name not in names_in_10 and name != "Microsoft.Extensions.AI":
                problems.append(f"{name} ({rid}) is not named in design 10")
    print(f"requirements: {len(reqs)} | problems: {len(problems)}")
    for p in problems:
        print("  ", p)
    if check_only:
        sys.exit(1 if problems else 0)

    count = {p: sum(1 for r in reqs if r["prio"] == p) for p in ("Must", "Should", "Could", "Condition")}
    out = ["# 11 — Requirements Traceability", "",
           "This document traces every requirement of the [system requirements](../requirements/system-requirements.md) to the design sections that satisfy it and to the tests that prove it. It also lists the decisions with their records, the open questions with what the design assumes for each, and the requirements that may slip.",
           "",
           "It is generated by `tools/prism-gateway-traceability.py` from the requirements, from the identifiers that the design documents cite, and from the table of proving tests in that script. Edit the script, not this file.",
           "",
           f"The requirements hold {len(reqs)} identifiers: {count['Must']} Must, {count['Should']} Should, {count['Could']} Could, and {count['Condition']} conditions on the three products and on the suite.",
           "",
           "**Reading the tables.** *Design* gives the documents by number, with the sections that cite the requirement: `02 §5` is [02](02-call-pipeline.md), section 5, and `09 ADR-008` is a decision record. A name in code type under *Proving tests* is a test class, a benchmark or a conformance suite of [10](10-test-strategy-and-conformance.md). *Gate*, *Pipeline*, *Review* and *External* are verifications that are not tests of this component. Nothing is built: a proving test is the test that will prove the requirement, not one that has run.",
           ""]
    order = []
    for r in reqs:
        if r["section"] not in order:
            order.append(r["section"])
    n = 0
    for sec in order:
        n += 1
        out += [f"## {n}. {sec}", "", "| Requirement | Priority | Design | Proving tests |", "|---|---|---|---|"]
        for r in [r for r in reqs if r["section"] == sec]:
            out.append(f"| {r['id']} | {r['prio']} | {where(r['id'])} | {TESTS.get(r['id'], '—')} |")
        out.append("")
    n += 1
    out += [f"## {n}. Decisions", "", "G1 was taken by the owner on 2026-12-22. The others are positions that the requirements propose, and the design follows them.", "",
            "| Decision | Position | Status | Records in [09](09-architecture-decision-records.md) |", "|---|---|---|---|"]
    out += [f"| {a} | {b} | {c} | {d} |" for a, b, c, d in DECISIONS] + [""]
    n += 1
    out += [f"## {n}. Open questions", "", "Each is open in section 13 of the requirements. The design had to assume an answer to be complete, and states it here so that the owner can overturn it.", "",
            "| # | Question | What the design assumes | Where |", "|---|---|---|---|"]
    out += [f"| {a} | {b} | {c} | {d} |" for a, b, c, d in QUESTIONS] + [""]
    n += 1
    out += [f"## {n}. Requirements that may slip", "", "A Should may move to a later 1.x release with a recorded reason, and a Could is not planned for 1.0. The design specifies every Should, so that none slips for want of a design.", "",
            "| Requirement | Priority | Design | Note |", "|---|---|---|---|"]
    notes = {"GW-RES-8": "Reported where a provider reports it. The gateway sets no cache hint of its own in 1.0",
             "GW-RES-9": "Not designed. Fallback and the interactive lane cover the need in 1.0",
             "GW-SRV-4": "Specified as a reference host; built only if the server package is in 1.0",
             "GW-PRV-11": "Depends on open question 2", "GW-SRV-1": "Depends on open question 6", "GW-SRV-2": "Depends on open question 6", "GW-SRV-3": "Depends on open question 6"}
    for r in reqs:
        if r["prio"] in ("Should", "Could"):
            out.append(f"| {r['id']} | {r['prio']} | {where(r['id'])} | {notes.get(r['id'], '')} |")
    out.append("")
    n += 1
    out += [f"## {n}. What the design adds to the requirements", "", "The design had to settle points that the requirements leave open. Each is a proposal to the owner, and none changes an identifier.", "",
            "| # | Point | Where | Proposal for the requirements |", "|---|---|---|---|",
            "| 1 | A failed call that reached a provider has a usage record, with the outcome and the error code | 04, section 2 | Say so in GW-USE-1, which now reads as if only a completed call were recorded |",
            "| 2 | A request for an embedding generator with fallback models is refused | 03, section 7 | Add it to GW-RES-4 |",
            "| 3 | A fallback model that the tenant may not use refuses the request, and is not dropped | 03, section 3 | Add a sentence to GW-API-10 |",
            "| 4 | Usage records can forget a user, a session and a run while the tenant's sums stay whole | 04, section 11 | A new requirement in section 7.5. Prism-Agents asks for it as GWY-9 |",
            "| 5 | GW-SEC-7 names a change of prices among the operations that need a permission, and no operation of 1.0 changes a price: the table is configuration | 06, section 5 | Reword GW-SEC-7, or add a management operation for prices |",
            "| 6 | The tenant of an HTTP request comes from the credential through an interface that the host implements | 07, section 7 | Name the interface in GW-SRV-2 |",
            "| 7 | The circuit breaker that Prism-RAG's gateway has is not carried over | 08, section 3 | Confirm that GW-RES-9 stays a Could |",
            "| 8 | Reference models for the Ollama suites are named | 10, section 7 | Confirm the names in GW-PRV-10 |",
            ""]
    (DESIGN / "11-requirements-traceability.md").write_bytes("\n".join(out).encode("utf-8"))
    print("wrote", DESIGN / "11-requirements-traceability.md")
    sys.exit(1 if problems else 0)


if __name__ == "__main__":
    main()
