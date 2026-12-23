"""Checks the implementation plan of Prism Gateway, and generates its traceability matrix and its status file.

Run:  python tools/prism-gateway-plan.py            (checks; writes implementation/09-traceability-matrix.md,
                                                     and implementation/STATUS.md when it does not exist)
      python tools/prism-gateway-plan.py --check    (checks only; exit code 1 when something is wrong)
      python tools/prism-gateway-plan.py --status   (also rewrites STATUS.md, which resets every row to "Not started")

The phase documents are the source: each work package states its requirements, what it depends on and its size.
The proving tests come from tools/prism-gateway-traceability.py, which design/11 is generated from.
"""
import importlib.util
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
IMPL = ROOT / "implementation"
ID = r"GW-(?:NFR-)?[A-Z]+-\d+"
WEEKS = {"S": 0.5, "M": 1, "L": 2, "XL": 3}
EXTERNAL = {
    "RAG-1.0": ("Prism-RAG 1.0 released: the code that is extracted, and the two kits frozen at that commit", "Built, in review; not released"),
    "AG-P1": ("Prism-Agents has reached phase 1 of its own plan, so that there is a consumer to build and test", "Specified, not built"),
    "PW-NODE": ("A release of Prism AI Workflow whose model node can take its client from a service", "Its node makes its own client"),
}
NOT_PLANNED = {"GW-RES-9": "A Could, not planned for 1.0: a connection that keeps failing is not rested (design 08, section 3)"}

spec = importlib.util.spec_from_file_location("trace", Path(__file__).with_name("prism-gateway-traceability.py"))
trace = importlib.util.module_from_spec(spec)
spec.loader.exec_module(trace)
key = lambda w: tuple(int(x) for x in w.split("."))


def main():
    problems = []
    reqs, section = [], ""
    for line in (ROOT / "requirements" / "system-requirements.md").read_text(encoding="utf-8").splitlines():
        if line.startswith("#"):
            section = re.sub(r"^#+ [\d.]+ ?", "", line).strip()
        m = re.match(rf"^\| ({ID}) \|(.*)\|\s*$", line)
        if m:
            cells = [c.strip() for c in m.group(2).split("|")]
            reqs.append(dict(id=m.group(1), prio=cells[-1] if cells[-1] in ("Must", "Should", "Could") else "Condition", section=section))
    known = {r["id"] for r in reqs}

    wps, phases, text = {}, {}, ""
    for doc in sorted(IMPL.glob("[0-9][0-9]-phase-*.md")):
        s = doc.read_text(encoding="utf-8")
        text += s
        m = re.match(r"# Phase (\d+) — (.+)", s)
        p = int(m.group(1))
        phases[p] = dict(title=m.group(2).strip(), doc=doc.name)
        mine = {}
        for h in re.finditer(r"^### WP-(\d+\.\d+) — (.+)\n\n\*\*Requirements:\*\* (.+?) · \*\*Depends on:\*\* (.+?) · \*\*Size:\*\* (\S+)$", s, flags=re.M):
            w, title, rq, dep, size = h.groups()
            if size not in WEEKS:
                problems.append(f"WP-{w} has the size {size}")
                continue
            ids = trace.expand(rq.split("; design")[0])
            mine[w] = wps[w] = dict(title=title.strip(), reqs=ids, dep=dep.strip(), size=size, doc=doc.name)
            if not w.startswith(f"{p}."):
                problems.append(f"WP-{w} is in the document of phase {p}")
        if len(mine) != len(re.findall(r"^### WP-", s, flags=re.M)):
            problems.append(f"{doc.name}: a work package heading could not be read")
        for w, v in mine.items():
            dep_cell = ", ".join(d.replace("WP-", "") for d in v["dep"].split(", "))
            if f"| {w} | {v['title']} | {v['size']} | {dep_cell} |" not in s:
                problems.append(f"WP-{w}: the table at the top of {doc.name} differs in title, size or dependencies")
        e = re.search(r"\*\*Effort\.\*\* ([\d.]+) engineer-weeks in (\d+) work packages", s)
        total = sum(WEEKS[v["size"]] for v in mine.values())
        if not e or float(e.group(1)) != total or int(e.group(2)) != len(mine):
            problems.append(f"{doc.name}: the effort line should read {total:g} engineer-weeks in {len(mine)} work packages")

    for w, v in wps.items():
        for d in re.split(r", ", v["dep"]):
            d = d.strip()
            if d in ("—", "all", "all of the above") or d in EXTERNAL:
                continue
            m = re.fullmatch(r"WP-(\d+\.\d+)", d)
            if not m or m.group(1) not in wps:
                problems.append(f"WP-{w} depends on {d}, which is neither a work package nor an external prerequisite")
            elif key(m.group(1)) >= key(w):
                problems.append(f"WP-{w} depends on the later WP-{m.group(1)}")
        for r in v["reqs"]:
            if r not in known:
                problems.append(f"WP-{w} cites {r}, which is not a requirement")
    by_req = {}
    for w, v in wps.items():
        for r in v["reqs"]:
            by_req.setdefault(r, []).append(w)
    for r in reqs:
        if r["id"] not in by_req and r["id"] not in NOT_PLANNED:
            problems.append(f"{r['id']} is delivered by no work package")
    missing = {}
    for rid, cell in trace.TESTS.items():
        for name in re.findall(r"`([A-Za-z][A-Za-z0-9.-]+)`", cell):
            if name not in text and name != "Microsoft.Extensions.AI":
                missing.setdefault(name, []).append(rid)
    for name, rids in sorted(missing.items()):
        problems.append(f"the proving test {name} ({', '.join(rids)}) is named in no phase document")

    total_w = sum(WEEKS[v["size"]] for v in wps.values())
    print(f"work packages: {len(wps)} | engineer-weeks: {total_w:g} | requirements: {len(reqs)} | problems: {len(problems)}")
    for p in sorted(phases):
        k = [v for w, v in wps.items() if w.startswith(f"{p}.")]
        print(f"  phase {p}: {len(k)} work packages, {sum(WEEKS[v['size']] for v in k):g} weeks")
    for p in problems:
        print("  ", p)
    if "--check" in sys.argv:
        sys.exit(1 if problems else 0)

    out = ["# 09 — Traceability Matrix", "",
           "Every requirement of the [system requirements](../requirements/system-requirements.md) is traced to the work packages that deliver it and to the tests that prove it. The proving tests are those of the [design's traceability matrix](../design/11-requirements-traceability.md), which also gives the design sections for each requirement. `./build.ps1 release-check` reads this file: it fails when a requirement has no row, when a Must names no work package, and when a named test is not found in the compiled test assemblies.",
           "",
           "This file is generated by `tools/prism-gateway-plan.py` from the phase documents. Edit a work package's **Requirements** line, not this file.",
           "",
           "**Reading the tables.** *Work packages* lists the packages that deliver the requirement, in order. A name in code type under *Proving tests* is a test class, a benchmark or a conformance suite. *Gate*, *Pipeline*, *Review* and *External* are verifications that are not tests of this component.",
           ""]
    order = []
    for r in reqs:
        if r["section"] not in order:
            order.append(r["section"])
    n = 0
    for sec in order:
        n += 1
        out += [f"## {n}. {sec}", "", "| Requirement | Priority | Work packages | Proving tests |", "|---|---|---|---|"]
        for r in [r for r in reqs if r["section"] == sec]:
            w = ", ".join(f"WP-{x}" for x in sorted(by_req.get(r["id"], []), key=key)) or "—"
            out.append(f"| {r['id']} | {r['prio']} | {w} | {trace.TESTS.get(r['id'], '—')} |")
        out.append("")
    n += 1
    out += [f"## {n}. Requirements with no work package", "", "| Requirement | Why |", "|---|---|"]
    out += [f"| {a} | {b} |" for a, b in NOT_PLANNED.items()] + [""]
    n += 1
    out += [f"## {n}. Work packages and what they deliver", "", "| Work package | Title | Size | Requirements |", "|---|---|---|---|"]
    for w, v in sorted(wps.items(), key=lambda kv: key(kv[0])):
        ids = sorted(v["reqs"], key=lambda i: (re.sub(r"\d+$", "", i), int(re.search(r"(\d+)$", i).group(1))))
        out.append(f"| [WP-{w}]({v['doc']}) | {v['title']} | {v['size']} | {', '.join(ids) or '—'} |")
    out.append("")
    (IMPL / "09-traceability-matrix.md").write_bytes("\n".join(out).encode("utf-8"))
    print("wrote 09-traceability-matrix.md")

    status = IMPL / "STATUS.md"
    if status.exists() and "--status" not in sys.argv:
        return
    st = ["# Implementation Status", "",
          "**Date:** 2026-12-23 · Nothing has been started.", "",
          "This file says where every work package of the [plan](README.md) stands. A work package is *Not started*, *In progress*, *In review* or *Done*. Whoever takes one sets its row. A deviation from the plan or from the design is logged in section 4, and the plan or the design is corrected in the same change.", "",
          "## 1. Summary", "", "| Phase | Work packages | Engineer-weeks | Not started | In progress | In review | Done |", "|---|---|---|---|---|---|---|"]
    for p in sorted(phases):
        k = [v for w, v in wps.items() if w.startswith(f"{p}.")]
        st.append(f"| {p} {phases[p]['title']} | {len(k)} | {sum(WEEKS[v['size']] for v in k):g} | {len(k)} | 0 | 0 | 0 |")
    st += [f"| **Total** | **{len(wps)}** | **{total_w:g}** | **{len(wps)}** | **0** | **0** | **0** |", "",
           "## 2. What must arrive from outside", "", "| Name | What it is | State on 2026-12-23 |", "|---|---|---|"]
    st += [f"| `{a}` | {b} | {c} |" for a, (b, c) in EXTERNAL.items()] + ["", "## 3. Work packages", ""]
    for p in sorted(phases):
        st += [f"### Phase {p} — {phases[p]['title']}", "", "| WP | Title | Size | Depends on | Status |", "|---|---|---|---|---|"]
        for w in sorted([w for w in wps if w.startswith(f"{p}.")], key=key):
            v = wps[w]
            st.append(f"| {w} | {v['title']} | {v['size']} | {v['dep'].replace('WP-', '')} | Not started |")
        st.append("")
    st += ["## 4. Deviations", "", "None yet. An entry gives the date, the work package, what the plan or the design said, what was done instead and why, and the change that corrected the document.", "",
           "## 5. Requirements that slipped", "", "None yet. A Should that moves to a later 1.x release is listed here with its reason, as release criterion 1 of the requirements asks.", ""]
    status.write_bytes("\n".join(st).encode("utf-8"))
    print("wrote STATUS.md")
    sys.exit(1 if problems else 0)


if __name__ == "__main__":
    main()
