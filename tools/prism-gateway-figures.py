"""Generates the figures of the Prism Gateway architecture and design documents, in the style of the suite figures.

Run:  python tools/prism-gateway-figures.py            (from any folder; writes every figure)
      python tools/prism-gateway-figures.py context    (only the figures whose name contains the word)

Writes into architecture/images (the figures of architecture/prism-gateway-architecture.md) and
design/images (the figures of the design documents). Edit the content here rather than the SVG files.
"""
import sys
from pathlib import Path
from xml.sax.saxutils import escape

ROOT = Path(__file__).resolve().parent.parent
ARCH = ROOT / "architecture" / "images"
DESIGN = ROOT / "design" / "images"

FONT = "Segoe UI, -apple-system, Helvetica, Arial, sans-serif"
INK, MUTED, FAINT, LINE = "#111827", "#4B5563", "#6B7280", "#D1D5DB"
SEAM = "#374151"
RAG = dict(name="Prism-RAG", color="#6D28D9", tint="#F5F3FF")
AG = dict(name="Prism-Agents", color="#1D4ED8", tint="#EFF6FF")
WF = dict(name="Prism AI Workflow", color="#B45309", tint="#FFFBEB")
GW = dict(name="Prism Gateway", color="#0F766E", tint="#F0FDFA")
MAF = dict(name="Microsoft.Extensions.AI", color="#4B5563", tint="#F3F4F6")
EXT = dict(name="", color="#6B7280", tint="#FFFFFF")
GUARD = dict(name="", color="#B91C1C", tint="#FEF2F2")
OK = dict(name="", color="#047857", tint="#ECFDF5")
GWP, GWF, GWL = "#99F6E4", "#F7FEFC", "#CCFBF1"      # pill stroke and fill inside a gateway box; light ink on a gateway band


def tw(s, size=12.0):
    """Rough width of a string in a sans-serif face."""
    narrow = sum(1 for c in s if c in "ilI.,:;'|· ()[]!jtfr-")
    wide = sum(1 for c in s if c in "MWmw@")
    caps = sum(1 for c in s if c.isupper() and c not in "MWI")
    rest = len(s) - narrow - wide - caps
    return size * (0.545 * rest + 0.31 * narrow + 0.84 * wide + 0.66 * caps)


def wrap(s, width, size=12.0):
    """Greedy word wrap to a pixel width."""
    out, cur = [], ""
    for word in s.split():
        trial = (cur + " " + word).strip()
        if cur and tw(trial, size) > width:
            out.append(cur)
            cur = word
        else:
            cur = trial
    if cur:
        out.append(cur)
    return out


class Svg:
    def __init__(self, w, h, label, title=None):
        self.w, self.h, self.o = w, h, []
        self.add(f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 {w} {h}" width="{w}" height="{h}" '
                 f'font-family="{FONT}" role="img" aria-label="{escape(label, {chr(34): "&quot;"})}">')
        if title:
            self.add(f"<title>{escape(title)}</title>")
        markers = (("arr", SEAM), ("arrf", FAINT), ("arrb", AG["color"]), ("arrw", WF["color"]),
                   ("arrp", RAG["color"]), ("arrr", GUARD["color"]), ("arrg", OK["color"]), ("arrt", GW["color"]))
        self.add("<defs>" + "".join(
            f'<marker id="{i}" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="7" markerHeight="7" '
            f'orient="auto-start-reverse"><path d="M0 0L10 5L0 10z" fill="{c}"/></marker>' for i, c in markers) + "</defs>")
        self.add(f'<rect x="0" y="0" width="{w}" height="{h}" rx="18" fill="#FFFFFF" stroke="#E5E7EB"/>')

    # ------------------------------------------------------------ primitives
    def add(self, s):
        self.o.append(s)

    def text(self, x, y, s, size=12, fill=INK, weight="normal", anchor="start", style="", bg=None, mono=False):
        if bg:
            w = (len(s) * size * 0.61 if mono else tw(s, size)) + 10
            x0 = x - w / 2 if anchor == "middle" else (x - w + 5 if anchor == "end" else x - 5)
            self.add(f'<rect x="{x0:.1f}" y="{y - size:.1f}" width="{w:.1f}" height="{size + 6:.1f}" rx="3" fill="{bg}"/>')
        st = f' font-style="{style}"' if style else ""
        fam = ' font-family="Cascadia Mono, Consolas, Menlo, monospace"' if mono else ""
        self.add(f'<text x="{x:.1f}" y="{y:.1f}" font-size="{size}" fill="{fill}" font-weight="{weight}" '
                 f'text-anchor="{anchor}"{st}{fam}>{escape(s)}</text>')

    def lines(self, x, y, rows, size=12, fill=MUTED, leading=None, weight="normal", anchor="start", mono=False):
        """Several lines of text; returns the baseline after the last one."""
        leading = leading or size * 1.4
        for i, row in enumerate(rows):
            self.text(x, y + i * leading, row, size, fill, weight, anchor, mono=mono)
        return y + len(rows) * leading

    def para(self, x, y, s, width, size=12, fill=MUTED, leading=None, weight="normal"):
        return self.lines(x, y, wrap(s, width, size), size, fill, leading, weight)

    def caps(self, x, y, s, fill=FAINT, size=11, anchor="start"):
        self.add(f'<text x="{x:.1f}" y="{y:.1f}" font-size="{size}" fill="{fill}" font-weight="700" '
                 f'letter-spacing="1.3" text-anchor="{anchor}">{escape(s.upper())}</text>')

    def title(self, t, sub):
        self.text(36, 46, t, 22, INK, "700")
        self.text(36, 70, sub, 13.5, MUTED)

    def rect(self, x, y, w, h, fill="#FFFFFF", stroke=SEAM, rx=10, sw=1.5, dash=None, opacity=None):
        d = f' stroke-dasharray="{dash}"' if dash else ""
        op = f' opacity="{opacity}"' if opacity else ""
        st = f' stroke="{stroke}" stroke-width="{sw}"' if stroke else ""
        self.add(f'<rect x="{x:.1f}" y="{y:.1f}" width="{w:.1f}" height="{h:.1f}" rx="{rx}" fill="{fill}"{st}{d}{op}/>')

    def box(self, x, y, w, h, p, dash=None, rx=10):
        self.rect(x, y, w, h, p["tint"], p["color"], rx, 1.5, dash)

    def head(self, x, y, w, h, p, name, tag=None, size=16, band=40):
        """A product box with a solid header band; returns the y of the body."""
        self.rect(x, y, w, h, p["tint"], p["color"], 12, 1.5)
        self.add(f'<path d="M{x} {y + band} V{y + 12} a12 12 0 0 1 12 -12 H{x + w - 12} a12 12 0 0 1 12 12 V{y + band} Z" '
                 f'fill="{p["color"]}"/>')
        self.text(x + 18, y + band / 2 + size * 0.36, name, size, "#FFFFFF", "700")
        if tag:
            self.caps(x + w - 18, y + band / 2 + 4, tag, "#FFFFFF", 10.5, "end")
        return y + band

    def card(self, x, y, w, h, title, rows=(), p=EXT, tsize=13.5, rsize=11.5, dash=None, tcolor=None, center=False):
        """A plain box with a bold title and muted lines beneath."""
        self.rect(x, y, w, h, p["tint"], p["color"], 10, 1.5, dash)
        tc = tcolor or (p["color"] if p not in (EXT, MAF) else INK)
        if center:
            total = tsize + len(rows) * rsize * 1.4
            ty = y + (h - total) / 2 + tsize * 0.85
            self.text(x + w / 2, ty, title, tsize, tc, "700", "middle")
            self.lines(x + w / 2, ty + rsize * 1.55, rows, rsize, MUTED, anchor="middle")
        else:
            self.text(x + 14, y + 12 + tsize * 0.85, title, tsize, tc, "700")
            self.lines(x + 14, y + 12 + tsize * 0.85 + rsize * 1.6, rows, rsize, MUTED)

    def cardw(self, x, y, w, h, title, body, p=EXT, tsize=13.5, rsize=11.5, dash=None, tcolor=None):
        """A card whose body is one sentence, wrapped to the card."""
        self.card(x, y, w, h, title, wrap(body, w - 30, rsize), p, tsize, rsize, dash, tcolor)

    def pill(self, x, y, s, stroke=LINE, fill="#FFFFFF", color=INK, size=12, h=24, mono=False):
        w = (len(s) * size * 0.61 + 22) if mono else tw(s, size) + 22
        self.rect(x, y, w, h, fill, stroke, h / 2, 1)
        self.text(x + w / 2, y + h / 2 + size * 0.36, s, size, color, anchor="middle", mono=mono)
        return w

    def pills(self, x, y, width, items, stroke=LINE, fill="#FFFFFF", color=INK, size=12, h=24, gap=8, vgap=8, mono=False):
        """Flow layout of pills inside a width; returns the y below the last row."""
        cx, cy = x, y
        for s in items:
            w = (len(s) * size * 0.61 + 22) if mono else tw(s, size) + 22
            if cx > x and cx + w > x + width:
                cx, cy = x, cy + h + vgap
            self.pill(cx, cy, s, stroke, fill, color, size, h, mono)
            cx += w + gap
        return cy + h

    def line(self, x1, y1, x2, y2, dashed=False, color=SEAM, marker="arr", width=2, dash="7 5"):
        d = f' stroke-dasharray="{dash}"' if dashed else ""
        m = f' marker-end="url(#{marker})"' if marker else ""
        self.add(f'<line x1="{x1:.1f}" y1="{y1:.1f}" x2="{x2:.1f}" y2="{y2:.1f}" stroke="{color}" '
                 f'stroke-width="{width}"{d}{m}/>')

    def path(self, pts, dashed=False, color=SEAM, marker="arr", width=2, dash="7 5", start=None):
        """A polyline through points, with square corners."""
        d = "M" + " L".join(f"{x:.1f} {y:.1f}" for x, y in pts)
        ds = f' stroke-dasharray="{dash}"' if dashed else ""
        m = f' marker-end="url(#{marker})"' if marker else ""
        ms = f' marker-start="url(#{start})"' if start else ""
        self.add(f'<path d="{d}" fill="none" stroke="{color}" stroke-width="{width}" stroke-linejoin="round"{ds}{m}{ms}/>')

    def label(self, x, y, s, size=11.5, fill=MUTED, anchor="middle", bg="#FFFFFF", weight="normal", mono=False):
        self.text(x, y, s, size, fill, weight, anchor, bg=bg, mono=mono)

    def num(self, cx, cy, n, color=SEAM, r=10):
        self.add(f'<circle cx="{cx:.1f}" cy="{cy:.1f}" r="{r}" fill="{color}"/>')
        self.text(cx, cy + 4, str(n), 11, "#FFFFFF", "700", "middle")

    def person(self, cx, cy, color=SEAM):
        self.add(f'<circle cx="{cx}" cy="{cy - 6}" r="6" fill="none" stroke="{color}" stroke-width="2"/>')
        self.add(f'<path d="M{cx - 10} {cy + 12} q0 -10 10 -10 q10 0 10 10" fill="none" stroke="{color}" stroke-width="2"/>')

    def cyl(self, cx, top, w, h, name, sub=None, fill="#F3F4F6", stroke=SEAM, size=15):
        l = cx - w / 2
        self.add(f'<path d="M{l} {top + 14} V{top + h} a{w / 2} 14 0 0 0 {w} 0 V{top + 14}" fill="{fill}" stroke="{stroke}" stroke-width="1.5"/>')
        self.add(f'<ellipse cx="{cx}" cy="{top + 14}" rx="{w / 2}" ry="14" fill="#E5E7EB" stroke="{stroke}" stroke-width="1.5"/>')
        self.text(cx, top + 50, name, size, INK, "700", "middle")
        if sub:
            self.text(cx, top + 68, sub, 11.5, MUTED, anchor="middle")

    def swatch(self, x, y, p, name, size=12):
        self.rect(x, y - 12, 16, 16, p["tint"], p["color"], 4, 1.5)
        self.text(x + 24, y, name, size, INK)
        return x + 24 + tw(name, size) + 26

    def control(self, cx, cy, h=28):
        """The mark of a control that every crossing of a boundary passes."""
        self.add(f'<rect x="{cx - 5:.1f}" y="{cy - h / 2:.1f}" width="10" height="{h}" rx="3" fill="#FFFFFF" '
                 f'stroke="{GUARD["color"]}" stroke-width="1.5"/>')

    def vtext(self, x, y, s, size=11.5, fill=MUTED, weight="normal"):
        """Text that reads upwards, centred on a point."""
        self.add(f'<text x="{x:.1f}" y="{y:.1f}" font-size="{size}" fill="{fill}" font-weight="{weight}" '
                 f'transform="rotate(-90 {x:.1f} {y:.1f})" text-anchor="middle">{escape(s)}</text>')

    def save(self, folder, name):
        self.add("</svg>")
        folder.mkdir(parents=True, exist_ok=True)
        path = folder / name
        open(path, "w", encoding="utf-8", newline="\n").write("\n".join(self.o) + "\n")
        print("wrote", path)


# ---------------------------------------------------------------- sequence diagrams
def sequence(folder, name, label, title, sub, lanes, steps, lane_w=200, left=118, notes=(), bands=(), footer=None, width=None):
    """Draws a sequence diagram.

    lanes:  [(name, palette, is_person)]
    steps:  [(from, to, text, is_reply)] with lane indexes; from == to draws a self call. A step may carry a fifth
            item, the gap in pixels before the next step.
    bands:  [(after_step, text, fill, ink)] a shaded band in the gap after a step; give that step a wide gap.
    notes:  [(step, lane, text)] small notes to the right of a lifeline at a step.
    """
    X = [left + i * lane_w for i in range(len(lanes))]
    Y, y = [], 172
    for st in steps:
        Y.append(y)
        gap = st[4] if len(st) > 4 else (56 if st[0] == st[1] else 44)
        y += gap
    H = Y[-1] + (104 if footer else 70)
    W = width or (X[-1] + left)
    s = Svg(W, H, label, title)
    s.title(title, sub)
    for after, text, fill, ink in bands:
        b0, b1 = Y[after - 1] + 18, Y[after] - 30
        s.rect(26, b0, W - 52, b1 - b0, fill, None, 10)
        s.text(W / 2, (b0 + b1) / 2 + 4, text, 12.5, ink, "600", "middle")
    for (lname, p, actor), x in zip(lanes, X):
        s.line(x, 128, x, H - (70 if footer else 36), dashed=True, color=LINE, marker=None, width=1.5)
        hw = min(lane_w - 20, 176)
        if p in (EXT, MAF):
            s.rect(x - hw / 2, 92, hw, 40, "#FFFFFF", "#9CA3AF", 10, 1.2)
            if actor:
                s.person(x - hw / 2 + 26, 112, SEAM)
                s.text(x + 12, 117, lname, 13, INK, "600", "middle")
            else:
                s.text(x, 117, lname, 13, INK, "600", "middle")
        else:
            s.rect(x - hw / 2, 92, hw, 40, p["color"], None, 10)
            s.text(x, 117, lname, 13, "#FFFFFF", "700", "middle")
    for n, st in enumerate(steps, 1):
        a, b, text, reply = st[:4]
        y = Y[n - 1]
        lw = tw(text, 12.3)
        if a == b:
            x = X[a] + 4
            s.add(f'<path d="M{x} {y} h44 v22 h-42" fill="none" stroke="{SEAM}" stroke-width="2" marker-end="url(#arr)"/>')
            gx, ty = x + 58, y + 15
        else:
            d = 1 if b > a else -1
            x1, x2 = X[a] + d * 3, X[b] - d * 4
            s.line(x1, y, x2, y, dashed=reply)
            gx, ty = (x1 + x2) / 2 - (lw + 26) / 2, y - 10
        s.text(gx + 26, ty, text, 12.3, INK, bg="#FFFFFF")
        s.num(gx + 10, ty - 4.5, n)
    for step, lane, text in notes:
        s.text(X[lane] + 12, Y[step - 1] + 18, text, 11.3, MUTED, style="italic", bg="#FFFFFF")
    if footer:
        fy = H - 34
        s.line(36, fy - 4, 76, fy - 4)
        s.text(84, fy, "call", 12, MUTED)
        s.line(126, fy - 4, 166, fy - 4, dashed=True)
        s.text(174, fy, "reply", 12, MUTED)
        s.text(W - 36, fy, footer, 12, INK, "600", "end")
    s.save(folder, name)


# ================================================================ architecture figures

# ---------------------------------------------------------------- figure 1: system context
def context():
    W, H = 1340, 936
    s = Svg(W, H, "Prism Gateway in its setting: a set of libraries inside one host process, asked for models by Prism-RAG, "
            "Prism-Agents, Prism AI Workflow and the host's own code; it reaches Anthropic, OpenAI and compatible endpoints "
            "and Ollama through provider packages, keeps its ledger in the schema prism_gateway of PostgreSQL, is given a "
            "secret provider, an authorizer, an endpoint guard, a redactor, an audit sink and a connection source by the "
            "host, and emits telemetry that an optional backend can receive.", "Prism Gateway: system context")
    s.title("Prism Gateway in its setting",
            "A set of libraries inside a host process. Every Prism product asks it for a model, and it is the one path from a deployment to a provider.")

    # ---- the host process
    hx, hy, hw, hh = 36, 104, 850, 568
    s.rect(hx, hy, hw, hh, "#FAFAFB", "#9CA3AF", 14, 1.5, "7 5")
    s.caps(hx + 20, hy + 26, "Host process · .NET generic host")
    s.text(hx + hw - 20, hy + 26, "one registration of the gateway, shared by every consumer in the process", 11.5, MUTED, anchor="end")

    # consumers
    cons = [(RAG, "Prism-RAG", "chat, embedding and reranking models; ingestion in the background lane"),
            (AG, "Prism-Agents", "a chat client for each step, under its own decorators and its run budget"),
            (WF, "Prism AI Workflow", "the client of its model node"),
            (EXT, "The host's own code", "application code, and the optional server package for callers over HTTP")]
    cw = (hw - 40 - 3 * 14) / 4
    cy, ch = hy + 40, 92
    cxs = []
    for i, (p, name, body) in enumerate(cons):
        x = hx + 20 + i * (cw + 14)
        cxs.append(x + cw / 2)
        s.cardw(x, cy, cw, ch, name, body, p, rsize=11.3)

    # the gateway
    gx, gy, gw, gh = hx + 20, cy + ch + 36, hw - 40, 236
    for x in cxs:
        s.line(x, cy + ch + 2, x, gy - 3)
    s.text(cxs[0] + 10, cy + ch + 23, "ModelRequest: tenant, target, use", 11.3, MUTED)
    s.text(cxs[2] + 10, cy + ch + 23, "a ready client comes back", 11.3, MUTED)
    by = s.head(gx, gy, gw, gh, GW, "Prism Gateway", "one path to every model")
    s.text(gx + 18, by + 27, "Resolve a request to a client, apply the tenant's policy, and record what every call used.", 13, INK, style="italic")
    yb = s.pills(gx + 18, by + 42, gw - 36,
                 ["Request API", "Catalogue and capabilities", "Routes and defaults", "Chat pipeline", "Embedding pipeline", "Reranking",
                  "Retry and fallback", "Rate limits and lanes", "Usage and cost", "Quotas", "Tenant settings",
                  "Credentials and client cache", "Telemetry", "Stores", "Testing and conformance"], GW["color"], size=12)
    s.text(gx + 18, yb + 24, "Libraries, Apache-2.0. A client from the gateway is a client of Microsoft.Extensions.AI: an IChatClient or an IEmbeddingGenerator.",
           11.5, MUTED)

    # what it is given, and what it is built on
    ry, rh = gy + gh + 28, 116
    iw = 520
    s.rect(gx, ry, iw, rh, "#FFFFFF", EXT["color"], 10, 1.5)
    s.text(gx + 14, ry + 24, "Given by the host", 13.5, INK, "700")
    s.text(gx + 142, ry + 24, "an interface for each; every one has a default, and the defaults fail closed", 11.3, MUTED)
    s.pills(gx + 14, ry + 38, iw - 28, ["secret provider", "authorizer", "endpoint guard", "redactor", "audit sink",
                                       "connection source", "usage sinks"], "#9CA3AF", size=11.5, h=24, gap=6, vgap=8)
    mx, mw = gx + iw + 14, gw - iw - 14
    s.card(mx, ry, mw, rh, "Microsoft.Extensions.AI", ["the model interfaces: IChatClient and", "IEmbeddingGenerator, their options and",
                                                         "content types, the OpenTelemetry clients"], MAF, rsize=11.3)
    s.line(gx + iw / 2, gy + gh + 2, gx + iw / 2, ry - 3)
    s.text(gx + iw / 2 + 10, gy + gh + 19, "asks", 11.3, MUTED)
    s.line(mx + mw / 2, gy + gh + 2, mx + mw / 2, ry - 3)
    s.text(mx + mw / 2 + 10, gy + gh + 19, "built on", 11.3, MUTED)

    # ---- PostgreSQL, below the host
    cx = hx + hw / 2
    pg = hy + hh + 40
    s.cyl(cx, pg, 440, 106, "PostgreSQL", "optional: the ledger, the quota counters and tenants' settings")
    s.pill(cx - 78, pg + 80, "schema prism_gateway", GW["color"], "#FFFFFF", GW["color"], 11, 21, mono=True)
    s.line(cx, hy + hh + 2, cx, pg - 3)
    s.text(cx + 12, hy + hh + 25, "SQL, through the PostgreSQL store package", 11.3, MUTED)

    # ---- outside the process
    ex, ew = 966, 338
    s.card(ex, cy, ew, ch, "Callers that are not .NET", ["optional: any client of OpenAI's API, served by", "the host through the server package"], EXT, dash="6 4")
    my = cy + ch / 2
    s.line(ex - 3, my, gx + gw + 4, my, dashed=True, color=FAINT, marker="arrf")
    s.label((hx + hw + ex) / 2, my - 7, "HTTP", 11.3)

    s.caps(ex, gy - 12, "Reached through provider packages")
    provs = [("Anthropic", ["chat models", "through the vendor's SDK"]),
             ("OpenAI and compatible endpoints", ["chat and embedding models; any endpoint that", "speaks OpenAI's protocol, with its declared quirks"]),
             ("Ollama", ["chat and embedding models", "the option for models that run locally"])]
    ph = (gh - 2 * 10) / 3
    for i, (name, rows) in enumerate(provs):
        y = gy + i * (ph + 10)
        s.card(ex, y, ew, ph, name, rows, EXT, tsize=13, rsize=11.3)
        s.line(gx + gw + 2, y + ph / 2, ex - 4, y + ph / 2)
        s.label((hx + hw + ex) / 2, y + ph / 2 - 7, "model calls", 11.3)
    s.text(ex, gy + gh + 20, "A third party adds a provider as a package of its own.", 11.5, MUTED)

    ty = ry + (rh - 78) / 2
    s.card(ex, ty, ew, 78, "Telemetry backend", ["optional: an OpenTelemetry exporter that the", "operator configures; nothing is sent otherwise"], EXT, dash="6 4")
    s.line(hx + hw + 2, ty + 39, ex - 4, ty + 39, dashed=True, color=FAINT, marker="arrf")
    s.label((hx + hw + ex) / 2, ty + 32, "OTLP", 11.3)

    # ---- footer
    fy = H - 62
    s.line(36, fy - 4, 76, fy - 4)
    s.text(84, fy, "in process, or the service's own protocol", 12, MUTED)
    s.line(330, fy - 4, 370, fy - 4, dashed=True, color=FAINT, marker="arrf")
    s.text(378, fy, "optional", 12, MUTED)
    x = s.swatch(470, fy, GW, "Prism Gateway")
    x = s.swatch(x, fy, RAG, "Prism-RAG")
    x = s.swatch(x, fy, AG, "Prism-Agents")
    x = s.swatch(x, fy, WF, "Prism AI Workflow")
    s.swatch(x, fy, MAF, "Microsoft")
    s.text(36, fy + 32, "The core packages depend on Microsoft.Extensions.AI alone: no Agent Framework package and no Prism product. "
           "Each provider's SDK and the PostgreSQL driver arrive in a package of their own.", 12, MUTED)
    s.save(ARCH, "prism-gateway-context.svg")


# ---------------------------------------------------------------- figure 2: layers
def layers():
    W, H = 1340, 1022
    s = Svg(W, H, "Layers of Prism Gateway: on top what a consumer keeps, its own decorators and its unit of work; then what "
            "Prism Gateway adds, the request API and catalogue, the chat, embedding and reranking pipelines, usage, cost and "
            "quotas, tenancy and policy, and shared services; then what Microsoft.Extensions.AI supplies, the model "
            "interfaces, their options and content types and the OpenTelemetry clients; and at the bottom the ports, each "
            "with the adapters that ship for it.", "Prism Gateway: layers")
    s.title("Layers: what a consumer keeps, what Prism Gateway adds, what the framework supplies",
            "Prism Gateway is a pipeline of decorators around the model interfaces of Microsoft.Extensions.AI, and a set of ports. It declares no interface where the framework has one.")
    L, R = 36, W - 36
    IW = R - L

    # ---- what a consumer keeps
    s.caps(L, 112, "What a consumer keeps")
    keeps = [("Its own decorators", "above the client it was given, in the usual way of Microsoft.Extensions.AI: a journal, a budget, a cache"),
             ("Its unit of work", "a run, an ingestion job, a workflow node: its limits, its totals and its record of each response"),
             ("The tool loop", "the function-invoking client, and the policy on tool calls. The gateway invokes no tools"),
             ("Its configuration checks", "it asks the catalogue what a model can do when its own configuration is built")]
    ew = (IW - 3 * 16) / 4
    for i, (name, body) in enumerate(keeps):
        s.cardw(L + i * (ew + 16), 124, ew, 78, name, body, EXT, tsize=13, rsize=11.3)

    # ---- what the gateway adds
    cy, ch = 232, 384
    by = s.head(L, cy, IW, ch, GW, "Prism Gateway core", "Prism.Gateway · Prism.Gateway.Abstractions")
    s.line(L + IW / 2, 204, L + IW / 2, cy - 3)
    s.text(L + IW / 2 + 12, 222, "asks for a client, and calls it", 11.3, MUTED)
    cols = [
        ("Request API and catalogue", "how a consumer asks, and what it can learn before it asks",
         ["one call for a ready client", "a model, a route or a default", "feature, lane and tags", "a deadline", "descriptors and capabilities",
          "the models of a connection", "token counting", "a cost estimate", "usage on every response"]),
        ("Chat, embedding and reranking pipelines", "around every model call, as decorators of the framework's clients",
         ["quota", "fallback over a route", "usage metering", "retry with backoff", "redaction", "a span for each attempt",
          "model metadata", "rate limits and lanes", "batching of embeddings", "error mapping"]),
        ("Usage, cost and quotas", "one ledger for the deployment, whichever product made the call",
         ["a usage record, without content", "price table and its version", "recorder: a bounded channel", "the ledger", "daily roll-up",
          "usage sinks", "quotas by day and month", "a warning at 80%", "retention and forgetting"]),
    ]
    cw = (IW - 40 - 2 * 16) / 3
    for i, (name, sub, items) in enumerate(cols):
        x = L + 20 + i * (cw + 16)
        s.rect(x, by + 16, cw, 172, "#FFFFFF", GW["color"], 10, 1.2)
        s.text(x + 14, by + 40, name, 14, GW["color"], "700")
        s.text(x + 14, by + 58, sub, 11.3, MUTED)
        s.pills(x + 14, by + 70, cw - 24, items, GWP, GWF, INK, 11.3, 22, 6, 6)
    sy = by + 202
    hw2 = (IW - 40 - 16) / 2
    rows2 = [
        ("Tenancy and policy", "the tenant is named in every request; a tenant's settings can only narrow",
         ["tenant settings, versioned", "permitted connections and models", "a tenant's own credentials", "routes and defaults for a tenant",
          "content capture and retention", "management services with named permissions", "deletion and export"]),
        ("Shared services", "used by every pipeline",
         ["resolution of a request", "client cache, keyed by tenant", "credential cache", "errors with stable codes",
          "options, validated at start-up", "health checks", "telemetry: spans, metrics, logs", "in-memory stores"]),
    ]
    for i, (name, sub, items) in enumerate(rows2):
        x = L + 20 + i * (hw2 + 16)
        s.rect(x, sy, hw2, 128, "#FFFFFF", GW["color"], 10, 1.2)
        s.text(x + 14, sy + 24, name, 14, GW["color"], "700")
        s.text(x + 28 + tw(name, 14) * 1.06, sy + 24, sub, 11.3, MUTED)
        s.pills(x + 14, sy + 36, hw2 - 24, items, GWP, GWF, INK, 11.3, 22, 6, 6)

    # ---- the framework
    fy = cy + ch + 34
    FH = 84
    s.rect(L, fy, IW, FH, MAF["tint"], MAF["color"], 12, 1.5)
    s.text(L + 18, fy + 28, "Microsoft.Extensions.AI", 15, INK, "700")
    s.text(L + 200, fy + 28, "supplies the model interfaces. A model from the gateway is one of them, and works wherever they are accepted", 11.8, MUTED)
    s.pills(L + 18, fy + 44, IW - 36,
            ["IChatClient", "IEmbeddingGenerator", "ChatOptions", "EmbeddingGenerationOptions", "content types",
             "OpenTelemetryChatClient", "OpenTelemetryEmbeddingGenerator"],
            "#9CA3AF", "#FFFFFF", INK, 11, 22, 6, 6, mono=True)
    s.line(L + IW / 2, cy + ch + 2, L + IW / 2, fy - 3)
    s.text(L + IW / 2 + 12, cy + ch + 21, "decorates, and returns", 11.3, MUTED)

    # ---- ports
    py = fy + FH + 46
    PH = 166
    s.caps(L, py - 10, "Ports, and the adapters that ship for each")
    ports = [
        ("IModelProvider", True, "models of each kind", ["Anthropic", "OpenAI and compatible", "Ollama", "scripted fake, for tests"], False, 250),
        ("Store interfaces", False, "the ledger, quota counters, settings", ["in memory, in the core", "PostgreSQL, in a package", "none at all: a supported mode"], False, 290),
        ("ITokenCounter", True, "counts tokens for a model", ["approximate, in the core", "exact, in the Tokenizers package"], False, 270),
        ("Host interfaces", False, "supplied by the host; each has a default that fails closed",
         ["ISecretProvider", "IGatewayAuthorizer", "IEndpointGuard", "IRedactor", "IGatewayAuditSink", "IConnectionSource", "IUsageSink"], True, 0),
    ]
    x = L
    for name, mono, sub, adapters, flow, pw in ports:
        pw = pw or (R - x)
        s.rect(x, py, pw, PH, "#FFFFFF", SEAM, 10, 1.5)
        s.text(x + 14, py + 26, name, 12.5 if mono else 13.5, INK, "700", mono=mono)
        s.text(x + 14, py + 45, sub, 11.2, MUTED)
        if flow:
            s.pills(x + 14, py + 60, pw - 28, adapters, LINE, "#F9FAFB", INK, 10.8, 22, 6, 6, mono=True)
        else:
            yy = py + 60
            for a in adapters:
                s.pill(x + 14, yy, a, LINE, "#F9FAFB", INK, 11.3, 21)
                yy += 25
        x += pw + 12

    s.text(L, H - 28, "Dependencies point down. The core references Microsoft.Extensions.AI and no adapter. Only the host's composition root "
           "names a provider or a store package.", 12, MUTED)
    s.save(ARCH, "prism-gateway-layers.svg")


# ---------------------------------------------------------------- figure 3: packages
def packages():
    W, H = 1340, 1070
    s = Svg(W, H, "The packages of Prism Gateway and the direction of their dependencies: the three Prism products reference "
            "the two core packages; a host application names the provider and store packages it wants; those packages, and "
            "the testing, conformance, command-line, server and tokenizer packages, reference the core; the core references "
            "Microsoft.Extensions.AI and nothing else.", "Prism Gateway: packages")
    s.title("Packages, and the direction of their dependencies",
            "Products reference the core. A host application names the adapters it wants. Adapters reference the abstractions, and nothing points up.")
    L, R = 36, W - 36
    IW = R - L

    # ---- consumers and the composition root
    s.caps(L, 108, "Consumers, and the composition root")
    ty0, th = 118, 78
    prods = [(RAG, "Prism-RAG", "chat, embeddings, reranking"), (AG, "Prism-Agents", "a chat client for each step"),
             (WF, "Prism AI Workflow", "the client of its model node")]
    pw = 200
    for i, (p, name, body) in enumerate(prods):
        s.card(L + i * (pw + 12), ty0, pw, th, name, [body], p, rsize=11.3)
    hx = L + 3 * (pw + 12) + 8
    s.rect(hx, ty0, R - hx, th, "#FFFFFF", SEAM, 10, 1.5)
    s.text(hx + 16, ty0 + 24, "Your host application", 13.5, INK, "700")
    s.lines(hx + 16, ty0 + 43, ["its composition root is the only place that names a provider or a store package:",
                                "it calls AddPrismGateway once, then one builder method for each package it uses"], 11.5, MUTED, 16.5)

    # ---- adapters and tooling
    ax0 = L + 60
    aw_all = R - ax0
    cy, ch = 236, 366
    s.rect(ax0, cy, aw_all, ch, "#FAFAFB", "#E5E7EB", 12, 1)
    hcx = hx + (R - hx) / 2
    s.line(hcx, ty0 + th + 2, hcx, cy - 3)
    s.label(hcx + 12, ty0 + th + 24, "references the packages it uses", 11.3, anchor="start")
    s.caps(ax0 + 16, cy + 26, "Adapters: one package for each outside dependency")
    ay, AH = cy + 38, 150
    adapters = [
        ("Anthropic", "IModelProvider: chat", [".Providers.Anthropic"], "Anthropic, the vendor's SDK"),
        ("OpenAI and compatible endpoints", "IModelProvider: chat, embeddings", [".Providers.OpenAI"], "OpenAI, the vendor's SDK, and Microsoft.Extensions.AI.OpenAI"),
        ("Ollama", "IModelProvider: chat, embeddings", [".Providers.Ollama"], "OllamaSharp"),
        ("Stores", "the three store interfaces", [".Stores.PostgreSql"], "Npgsql, and the SQL migrations"),
    ]
    aw = (aw_all - 32 - 3 * 12) / 4
    for i, (name, port, pk, brings) in enumerate(adapters):
        x = ax0 + 16 + i * (aw + 12)
        s.rect(x, ay, aw, AH, "#FFFFFF", GW["color"], 10, 1.5)
        s.text(x + 12, ay + 25, name, 13.5, GW["color"], "700")
        s.text(x + 12, ay + 43, port, 11.2, MUTED)
        yy = ay + 55
        for k in pk:
            s.pill(x + 12, yy, k, GWP, GWF, INK, 11, 22, mono=True)
            yy += 27
        s.caps(x + 12, ay + AH - 42, "brings", FAINT, 9.5)
        s.lines(x + 12, ay + AH - 26, wrap(brings, aw - 22, 11), 11, MUTED, 14)

    ty = ay + AH + 18
    s.caps(ax0 + 16, ty + 12, "Tooling and optional packages")
    s.text(R - 16, ty + 12, "Two stated exceptions: .Conformance uses .Testing, and .Cli uses .Stores.PostgreSql.", 11.3, MUTED, anchor="end")
    ty += 24
    tools = [
        ("Testing", "test a consumer with no network; prove a provider or a store", [".Testing", ".Conformance"]),
        ("Operations", "migrate, check a connection, report usage; serve over HTTP", [".Cli · Should", ".Server · Should"]),
        ("Token counting", "exact counters; the core ships an approximate one", [".Tokenizers · Should"]),
    ]
    tw3 = (aw_all - 32 - 2 * 12) / 3
    for i, (name, sub, pk) in enumerate(tools):
        x = ax0 + 16 + i * (tw3 + 12)
        s.rect(x, ty, tw3, 112, "#FFFFFF", GW["color"], 10, 1.5)
        s.text(x + 12, ty + 25, name, 13.5, GW["color"], "700")
        s.text(x + 12, ty + 43, sub, 11.2, MUTED)
        s.pills(x + 12, ty + 56, tw3 - 24, pk, GWP, GWF, INK, 11, 22, 6, 6, mono=True)

    # ---- the core
    ky, KW, KH = cy + ch + 44, 800, 236
    kx = L
    s.line(ax0 + 340, cy + ch + 2, ax0 + 340, ky - 3)
    s.label(ax0 + 352, cy + ch + 27, "reference the abstractions, and the engine only where they must", 11.3, anchor="start")
    by = s.head(kx, ky, KW, KH, GW, "Prism Gateway core", "no provider SDK · no database driver · no web framework")
    ex, ew = kx + 20, KW - 40
    s.rect(ex, by + 14, ew, 78, "#FFFFFF", GW["color"], 10, 1.2)
    s.text(ex + 14, by + 38, "PrismAI.Gateway", 13, GW["color"], "700", mono=True)
    s.lines(ex + 14, by + 58, ["the engine: the pipelines and their decorators, the catalogue, the client cache, the usage recorder,",
                               "quotas, the in-memory stores, the approximate token counter and health checks"], 11.3, MUTED, 16)
    s.line(kx + KW / 2, by + 94, kx + KW / 2, by + 117)
    s.rect(ex, by + 120, ew, 62, "#FFFFFF", GW["color"], 10, 1.2)
    s.text(ex + 14, by + 144, "PrismAI.Gateway.Abstractions", 13, GW["color"], "700", mono=True)
    s.text(ex + 14, by + 164, "every interface and record of the design, and the error model with its stable codes", 11.3, MUTED)

    # the products reference the core, past the adapters
    px = L + 30
    s.path([(px, ty0 + th + 2), (px, ky - 3)])
    for i in (1, 2):
        xx = L + i * (pw + 12) + pw / 2
        s.path([(xx, ty0 + th + 2), (xx, ty0 + th + 20), (px, ty0 + th + 20)], marker=None)
    s.vtext(px + 18, (cy + ky) / 2, "the products reference the core, and no adapter", 11.3)

    # ---- the framework
    fy, FH = ky + KH + 44, 88
    s.line(kx + KW / 2, ky + KH + 2, kx + KW / 2, fy - 3)
    s.label(kx + KW / 2 + 12, ky + KH + 27, "stable releases only", 11.3, anchor="start")
    s.rect(kx, fy, KW, FH, MAF["tint"], MAF["color"], 12, 1.5)
    s.text(kx + 18, fy + 28, "Microsoft.Extensions.AI, and the .NET hosting abstractions", 14.5, INK, "700")
    s.pills(kx + 18, fy + 44, KW - 36, ["Microsoft.Extensions.AI", "Microsoft.Extensions.AI.Abstractions", ".NET hosting abstractions"],
            "#9CA3AF", "#FFFFFF", INK, 11, 22, 6, 6, mono=True)

    # ---- beside the core
    sx, sw = kx + KW + 20, R - kx - KW - 20
    total = fy + FH - ky
    h1, h2 = 104, 104
    h3 = total - h1 - h2 - 2 * 14
    side = [
        ("The smallest host references", EXT, None, ["PrismAI.Gateway", "PrismAI.Gateway.Providers.*"],
         "a working gateway with the in-memory stores and connections from configuration; a model provider is the only outside service", h1),
        ("A deployment that keeps a ledger adds", EXT, None, ["PrismAI.Gateway.Stores.PostgreSql", "PrismAI.Gateway.Cli"],
         "the tool's migrate command applies the migrations under the owner role; a suite migrator can apply the same set", h2),
        ("Never referenced by a gateway package", GUARD, "6 4", ["Microsoft.Agents.AI.*", "PrismAI.Agents.*", "PrismAI.RAG.*", "PrismAI.Workflow.*"],
         "nor any preview package: an architecture test fails the build when a dependency points the wrong way", h3),
    ]
    yy = ky
    for name, p, dash, pk, note, hh in side:
        s.rect(sx, yy, sw, hh, p["tint"], SEAM if p is EXT else p["color"], 10, 1.5, dash)
        s.text(sx + 14, yy + 25, name, 13, INK if p is EXT else p["color"], "700")
        py2 = s.pills(sx + 14, yy + 36, sw - 28, pk, LINE if p is EXT else "#FCA5A5", "#F9FAFB" if p is EXT else "#FFFFFF", INK, 10.5, 22, 6, 6, mono=True)
        s.lines(sx + 14, py2 + 19, wrap(note, sw - 28, 11.2), 11.2, MUTED, 15)
        yy += hh + 14

    s.text(L, H - 26, "Names are shortened: .Cli is PrismAI.Gateway.Cli. An unmarked package is required for 1.0. Should: expected in 1.0, "
           "and may slip to a later 1.x release with a recorded reason.", 12, MUTED)
    s.save(ARCH, "prism-gateway-packages.svg")


# ---------------------------------------------------------------- figure 4: anatomy of a call
CHAT_ROWS = [
    # number, name, short note, kind: request | cached | optional | framework | provider
    ("1", "QuotaChatClient", "refuses when a quota is used up", "request"),
    ("2", "FallbackChatClient", "only for a route of several models", "request-optional"),
    ("3", "UsageMeteringChatClient", "a usage record for each model tried", "request"),
    ("4", "RetryChatClient", "backoff, within the deadline", "cached"),
    ("5", "RedactionChatClient", "optional: rewrites outbound text", "optional"),
    ("6", "OpenTelemetryChatClient", "a span for each attempt", "framework"),
    ("7", "ModelMetadataChatClient", "names the provider and the model", "cached"),
    ("8", "RateLimitingChatClient", "optional: waits or refuses, by lane", "optional"),
    ("9", "the provider's client", "the SDK's client, with errors mapped", "provider"),
]


def call_anatomy():
    W, H = 1340, 846
    s = Svg(W, H, "Anatomy of a call through Prism Gateway in three parts. Resolve: the target becomes a route, each model a "
            "connection and a descriptor, the tenant's policy and the required capabilities are checked, the credential is "
            "fetched and the cached pipeline is found or built. Call: the request passes the nine decorators of the chat "
            "pipeline to the provider, and each streamed update flows straight back. Account: a usage record goes through "
            "the recorder into the ledger with the quota counters, and the usage of the call returns to the caller with "
            "the response. A refusal can happen at resolution, at the quota or at a rate limit, before any provider is called.",
            "Prism Gateway: anatomy of a call")
    s.title("Anatomy of a call: resolve, call, account",
            "A consumer asks for a client, calls it, and receives the usage with the response. Every refusal of the gateway happens before a provider is called.")
    L, R = 36, W - 36
    IW = R - L

    # ---- the consumer
    CY, CH = 104, 52
    s.rect(L, CY, IW, CH, "#FFFFFF", SEAM, 10, 1.5)
    s.text(L + 18, CY + 31, "A consumer", 14, INK, "700")
    s.text(L + 112, CY + 31, "Prism-Agents, Prism-RAG, Prism AI Workflow or the host's own code. Its own decorators sit above the client that the gateway returns.", 11.8, MUTED)

    PY, PH = 212, 432
    P1X, P1W = L, 292
    sx, sw = L + P1W + 24, 616
    P3X = sx + sw + 24
    P3W = R - P3X

    def phase(x, w, n, name, sub):
        s.rect(x, PY, w, PH, GW["tint"], GW["color"], 12, 1.5)
        s.num(x + 24, PY + 27, n, GW["color"], 11)
        s.text(x + 44, PY + 32, name, 14.5, GW["color"], "700")
        s.text(x + 18, PY + 56, sub, 11.3, MUTED)

    def bullet(x, y):
        s.add(f'<circle cx="{x}" cy="{y - 4}" r="2.6" fill="{GW["color"]}"/>')

    # ---- 1 resolve
    phase(P1X, P1W, 1, "Resolve", "the request becomes a client for this call")
    steps1 = [("the tenant is named", "an empty tenant is refused", "red"),
              ("the target becomes a route", "route.unknown", "code"),
              ("each model: a connection, a descriptor", "connection.unknown · model.unknown", "code"),
              ("the tenant's policy: what it may use", "model.not_permitted", "code"),
              ("the capabilities the request requires", "model.capability_missing", "code"),
              ("a tenant's endpoint passes the guard", "endpoint.blocked", "code"),
              ("the credential, by its reference", None, None),
              ("the cached pipeline, found or built", None, None),
              ("a check that cannot be evaluated", "gateway.unavailable", "code"),
              ("the result: a thin client for this call", "decorators 1 to 3 around the cached part", "muted")]
    y = PY + 84
    for text, note, style in steps1:
        bullet(P1X + 24, y)
        s.text(P1X + 36, y, text, 11.6, INK)
        if style == "code":
            s.text(P1X + 36, y + 15, note, 10.3, GUARD["color"], mono=True)
        elif style == "red":
            s.text(P1X + 36, y + 15, note, 11, GUARD["color"])
        elif style == "muted":
            s.text(P1X + 36, y + 15, note, 10.8, MUTED)
        y += 36 if note else 24

    # ---- 2 call
    by = s.head(sx, PY, sw, PH, GW, "", "the chat pipeline, outermost first")
    s.add(f'<circle cx="{sx + 26}" cy="{PY + 20}" r="11" fill="#FFFFFF"/>')
    s.text(sx + 26, PY + 24, "2", 11, GW["color"], "700", "middle")
    s.text(sx + 46, PY + 26, "Call", 16, "#FFFFFF", "700")
    rx, rw, rh, rg = sx + 76, sw - 96, 30, 5
    s.caps(rx, by + 24, "Made for each request", GW["color"], 10.5)
    s.text(rx + 182, by + 24, "they carry the tenant, the use, the tags and the deadline", 11, MUTED)
    ry = by + 34
    rows_y = []
    for i, (n, name, note, kind) in enumerate(CHAT_ROWS):
        if i == 3:
            ry += 18
            s.caps(rx, ry, "Cached", GW["color"], 10.5)
            s.text(rx + 66, ry, "built once for a tenant, a connection, a model and a credential version; no state of a call", 11, MUTED)
            ry += 10
        dash = "6 4" if "optional" in kind else None
        if kind == "framework":
            fill, stroke, ink = MAF["tint"], MAF["color"], INK
        elif kind == "provider":
            fill, stroke, ink = "#FFFFFF", SEAM, INK
        elif kind.startswith("request"):
            fill, stroke, ink = "#FFFFFF" if dash else GWL, GW["color"], GW["color"]
        else:
            fill, stroke, ink = "#FFFFFF", GW["color"], GW["color"]
        s.rect(rx, ry, rw, rh, fill, stroke, 8, 1.4, dash)
        s.num(rx + 18, ry + rh / 2, n, stroke, 9)
        s.text(rx + 36, ry + 19.5, name, 11.5, ink, "700", mono=(kind != "provider"))
        s.text(rx + 208, ry + 19.5, note, 11, MUTED)
        rows_y.append(ry + rh / 2)
        ry += rh + rg
    s.text(rx + rw - 10, rows_y[0] + 4, "quota.exceeded", 10.3, GUARD["color"], anchor="end", mono=True)
    s.text(rx + rw - 10, rows_y[7] + 4, "model.rate_limited", 10.3, GUARD["color"], anchor="end", mono=True)
    top, bot = rows_y[0] - 12, rows_y[8] + 12
    s.line(sx + 20, top, sx + 20, bot)
    s.vtext(sx + 34, (top + bot) / 2, "the request", 11)
    s.line(sx + 48, bot, sx + 48, top, dashed=True, color=FAINT, marker="arrf", dash="5 4")
    s.vtext(sx + 62, (top + bot) / 2, "each streamed update, forwarded at once", 11)

    # ---- 3 account
    phase(P3X, P3W, 3, "Account", "what the call used, and where that goes")
    steps3 = [("one UsageRecord for each model tried", "tokens as the provider reported them, the outcome, the attempts; no content"),
              ("cost, from the price table in effect", "no price: the cost is unknown, never zero"),
              ("ModelCallUsage, on the response", "in a stream, on the last update"),
              ("the recorder: a bounded channel", "when it is full a call waits at most 50 ms, then the record is dropped and counted"),
              ("a flush every 2 s, or at 100 records", "in the background, off the path of the call"),
              ("the ledger and the quota counters", "written in one transaction for each tenant"),
              ("then each usage sink", "best effort: a sink that fails affects no call"),
              ("an hourly roll-up", "fills the daily sums that reports read")]
    y = PY + 84
    for text, note in steps3:
        bullet(P3X + 24, y)
        s.text(P3X + 36, y, text, 11.6, INK)
        y = s.lines(P3X + 36, y + 15, wrap(note, P3W - 54, 10.8), 10.8, MUTED, 14) + 9

    # ---- between the parts
    s.line(P1X + P1W + 2, PY + 100, sx - 3, PY + 100)
    s.line(sx + sw + 2, rows_y[2], P3X - 3, rows_y[2])
    ay = CY + CH
    a1, a2, a3, a4 = P1X + 60, sx + 140, sx + 420, P3X + P3W / 2
    s.line(a1, ay + 2, a1, PY - 3)
    s.text(a1 + 10, ay + 33, "asks for a client: GetChatClientAsync(request)", 11.3, MUTED)
    s.line(a2, ay + 2, a2, PY - 3)
    s.text(a2 + 10, ay + 33, "calls it, once or as a stream", 11.3, MUTED)
    s.line(a3, PY - 2, a3, ay + 3, dashed=True, color=FAINT, marker="arrf", dash="5 4")
    s.text(a3 + 10, ay + 33, "updates, as they arrive", 11.3, MUTED)
    s.line(a4, PY - 2, a4, ay + 3, dashed=True, color=GW["color"], marker="arrt", dash="5 4")
    s.text(a4 - 10, ay + 33, "ModelCallUsage, with the response", 11.3, GW["color"], "600", "end")

    # ---- beneath
    y0 = PY + PH + 34
    s.rect(P1X, y0, P1W, 92, GUARD["tint"], GUARD["color"], 10, 1.2)
    s.text(P1X + 16, y0 + 25, "Refused before any provider is called", 12.5, GUARD["color"], "700")
    s.lines(P1X + 16, y0 + 45, wrap("Each code in red is raised at that point. No provider is called, and no usage record is made.", P1W - 34, 11.2),
            11.2, MUTED, 15.5)
    pcx = rx + rw / 2
    s.rect(rx, y0, rw, 58, "#FFFFFF", SEAM, 10, 1.5)
    s.text(pcx, y0 + 25, "Model provider", 13, INK, "700", "middle")
    s.text(pcx, y0 + 44, "Anthropic · OpenAI and compatible endpoints · Ollama", 11.3, MUTED, anchor="middle")
    s.path([(pcx, PY + PH + 3), (pcx, y0 - 3)], start="arr")
    s.text(pcx + 12, PY + PH + 22, "over TLS, with the credential of the tenant's connection", 11.3, MUTED)
    dcx = P3X + P3W / 2
    s.cyl(dcx, y0 - 6, 250, 78, "PostgreSQL", "schema prism_gateway", size=14)
    s.line(dcx, PY + PH + 2, dcx, y0 - 9)

    s.text(L, H - 28, "A failure after these points is a provider's. It is retried at one level only, the gateway's; then the next model of the route "
           "is tried, never after the first update of a stream.", 12, MUTED)
    s.save(ARCH, "prism-gateway-call.svg")


# ---------------------------------------------------------------- figure 6: deployment shapes
def deployment():
    W, H = 1340, 806
    s = Svg(W, H, "Four deployment shapes of Prism Gateway: embedded in one product, with in-memory stores or none; one "
            "process that holds several Prism products with one registration of the gateway and PostgreSQL, which is the "
            "suite's Minimal profile; several processes that share one ledger in PostgreSQL; and, as an option, a host of "
            "its own that serves chat and embeddings over HTTP in OpenAI's form.", "Prism Gateway: deployment shapes")
    s.title("Deployment shapes", "The same libraries in all four. No shape adds a service that a deployment must run, and the fourth is optional.")
    L = 36
    cw, gap, ch = 305, 16, 598
    cols = [L + i * (cw + gap) for i in range(4)]
    heads = [("1", "Embedded in one product", "development, tests, a product used alone"),
             ("2", "One process, several products", "the suite's Minimal profile"),
             ("3", "Several processes, one ledger", "the suite's Standard and Scale profiles"),
             ("4", "A host of its own, over HTTP", "optional: for callers that are not .NET")]
    for x, (n, name, sub) in zip(cols, heads):
        s.rect(x, 100, cw, ch, "#FAFAFB", "#D1D5DB", 14, 1.2)
        s.num(x + 28, 130, n, GW["color"], 13)
        s.text(x + 50, 135, name, 15, INK, "700")
        s.text(x + 22, 160, sub, 12, MUTED)
    iw = cw - 44

    def proc(x, y, w, h, name, count, pills, stack=False):
        if stack:
            s.rect(x + 8, y + 8, w, h, "#FFFFFF", "#9CA3AF", 10, 1.2)
        s.rect(x, y, w, h, "#FFFFFF", SEAM, 10, 1.5)
        s.text(x + 14, y + 24, name, 13, INK, "700")
        if count:
            s.text(x + w - 14, y + 24, count, 11.5, MUTED, anchor="end")
        yy = y + 36
        for label, p in pills:
            s.pill(x + 14, yy, label, p["color"] if p is not EXT else LINE, p["tint"] if p is not EXT else "#F9FAFB", INK, 11.5, 22)
            yy += 26

    def provider(x, y, w, h=44, text="Model provider"):
        s.rect(x, y, w, h, "#FFFFFF", SEAM, 10, 1.5)
        s.text(x + w / 2, y + h / 2 + 4.5, text, 12.5, INK, "600", "middle")

    def database(cx, y, w=150):
        s.cyl(cx, y, w, 88, "PostgreSQL", None, size=13.5)
        s.pill(cx - 55.6, y + 62, "prism_gateway", GW["color"], "#FFFFFF", GW["color"], 11, 20, mono=True)

    def packages_(x, rows):
        s.text(x + 22, 612, "Packages", 12, INK, "700")
        s.lines(x + 22, 632, rows, 11, MUTED, 16, mono=True)

    PY0, PH0 = 182, 148

    # ---- 1 embedded
    x = cols[0]
    proc(x + 22, PY0, iw, PH0, "Host process", "one",
         [("your application, or one product", EXT), ("Prism Gateway core", GW), ("a provider package", GW), ("in-memory stores, or no store", GW)])
    provider(x + 22, 386, iw, 50, "Model provider, or the scripted fake")
    s.line(x + cw / 2, PY0 + PH0 + 2, x + cw / 2, 383)
    s.para(x + 22, 476, "No service besides a model provider. Usage goes to the caller and to the registered sinks. With the in-memory "
           "stores a quota holds within the process, and is lost at a restart.", iw, 12, MUTED, 17)
    packages_(x, ["PrismAI.Gateway", "PrismAI.Gateway.Providers.*", "PrismAI.Gateway.Testing (the fake)"])

    # ---- 2 one process, several products
    x = cols[1]
    proc(x + 22, PY0, iw, PH0, "Host process", "one",
         [("Prism-RAG", RAG), ("Prism-Agents", AG), ("Prism AI Workflow", WF), ("Prism Gateway: one registration", GW)])
    database(x + 22 + 75, 366)
    provider(x + 22 + 164, 386, iw - 164, 50, "Provider")
    s.line(x + 97, PY0 + PH0 + 2, x + 97, 364)
    s.line(x + 22 + 164 + (iw - 164) / 2, PY0 + PH0 + 2, x + 22 + 164 + (iw - 164) / 2, 383)
    s.para(x + 22, 496, "One registration, one set of connections, one ledger. A second call of AddPrismGateway adds nothing, "
           "and a tenant's quota counts the calls of every product.", iw, 12, MUTED, 17)
    packages_(x, ["+ PrismAI.Gateway.Stores.PostgreSql", "+ PrismAI.Gateway.Cli (migrate)"])

    # ---- 3 several processes
    x = cols[2]
    proc(x + 22, PY0, iw - 8, PH0 - 8, "Host process", "two or more",
         [("one product, or several", EXT), ("Prism Gateway", GW), ("its own caches and rate limits", GW)], stack=True)
    database(x + 22 + 75, 366)
    provider(x + 22 + 164, 386, iw - 164, 50, "Provider")
    s.line(x + 97, PY0 + PH0 + 2, x + 97, 364)
    s.line(x + 22 + 164 + (iw - 164) / 2, PY0 + PH0 + 2, x + 22 + 164 + (iw - 164) / 2, 383)
    s.para(x + 22, 496, "Shared through PostgreSQL: the ledger, the quota counters and tenants' settings. Kept in each process: "
           "caches, rate-limit buckets and the recorder's channel.", iw, 12, MUTED, 17)
    packages_(x, ["the same packages", "in every process"])

    # ---- 4 a host of its own
    x = cols[3]
    s.rect(x + 22, PY0, iw, 40, "#FFFFFF", "#9CA3AF", 10, 1.2, "6 4")
    s.text(x + cw / 2, PY0 + 25, "Any client of OpenAI's API", 12.5, INK, "600", "middle")
    s.line(x + cw / 2, PY0 + 42, x + cw / 2, PY0 + 67)
    s.text(x + cw / 2 + 10, PY0 + 59, "HTTP, with streaming", 11, MUTED)
    proc(x + 22, PY0 + 70, iw, 122, "Gateway host", "one or more",
         [("the server package", GW), ("the host's authentication", EXT), ("Prism Gateway core", GW)])
    database(x + 22 + 75, 396)
    provider(x + 22 + 164, 416, iw - 164, 50, "Provider")
    s.line(x + 97, PY0 + 194, x + 97, 394)
    s.line(x + 22 + 164 + (iw - 164) / 2, PY0 + 194, x + 22 + 164 + (iw - 164) / 2, 413)
    s.para(x + 22, 526, "Chat and embeddings in the form of OpenAI's API, under the same policy. The tenant comes from the "
           "caller's credential.", iw, 12, MUTED, 17)
    packages_(x, ["+ PrismAI.Gateway.Server (Should)", "+ a reference image (Could)"])

    fy = H - 62
    x = s.swatch(L, fy, GW, "Prism Gateway")
    x = s.swatch(x, fy, RAG, "Prism-RAG")
    x = s.swatch(x, fy, AG, "Prism-Agents")
    s.swatch(x, fy, WF, "Prism AI Workflow")
    s.text(L, fy + 28, "A consumer's code is the same in all four: it asks IModelGateway for a client. The step from one shape to the next is a "
           "change of packages and configuration.", 12, MUTED)
    s.save(ARCH, "prism-gateway-deployment.svg")


# ---------------------------------------------------------------- figure 7: tenancy and trust boundaries
def trust():
    W, H = 1340, 818
    s = Svg(W, H, "Trust boundaries of Prism Gateway and the control on each: a consumer names the tenant in every request; "
            "inside the host process every client, cache entry, rate-limit bucket and counter is held for one tenant; a "
            "call to a provider carries the tenant's credential over TLS, and a tenant's own endpoint passes the endpoint "
            "guard; PostgreSQL enforces the tenant with row-level security under a role that cannot change the schema; "
            "telemetry carries no content unless two switches are on; and a management caller needs a named permission "
            "and is audited.", "Prism Gateway: tenancy and trust boundaries")
    s.title("Tenancy and trust boundaries",
            "Six boundaries, each with a named control. Every call, connection, usage record and quota belongs to exactly one tenant.")

    def marker(n, cx, cy):
        s.control(cx, cy)
        s.num(cx, cy - 26, n, GUARD["color"], 9)

    # ---- inbound
    s.caps(36, 118, "Inbound")
    hx, hy, hw, hh = 362, 104, 450, 494
    iw = 262
    # 1 a consumer
    s.card(36, 132, iw, 60, "A consumer", ["a product's own code, in the process"], EXT, tsize=13)
    s.line(36 + iw / 2, 193, 36 + iw / 2, 209)
    s.card(36, 212, iw, 92, "The tenant, in every request", ["no ambient tenant, and no caller on the", "model API; a request that names no", "tenant is refused"], GW, tsize=13)
    s.line(36 + iw + 2, 258, hx - 4, 258)
    marker(1, (36 + iw + hx) / 2, 258)
    # 6 a management caller
    s.card(36, 394, iw, 76, "A management caller", ["a person or a service that the host", "has authenticated"], EXT, tsize=13)
    s.line(36 + iw / 2, 471, 36 + iw / 2, 487)
    s.card(36, 490, iw, 108, "A named permission", ["checked through IGatewayAuthorizer for", "each operation; across tenants only", "with a permission of its own; a refusal", "is audited"], GW, tsize=13)
    s.line(36 + iw + 2, 544, hx - 4, 544)
    marker(6, (36 + iw + hx) / 2, 544)

    # ---- the host process
    s.rect(hx, hy, hw, hh, GW["tint"], GW["color"], 14, 1.5)
    s.caps(hx + 20, hy + 26, "Host process · trusted code", GW["color"])
    s.rect(hx + 20, hy + 40, hw - 40, 64, "#FFFFFF", GW["color"], 10, 1.2)
    s.text(hx + 34, hy + 64, "The request", 13.5, GW["color"], "700")
    s.text(hx + 34, hy + 84, "tenant · feature · lane · tags · deadline", 11.8, MUTED)
    s.text(hx + hw - 34, hy + 64, "stated by the consumer, every time", 11.3, MUTED, anchor="end", style="italic")

    s.num(hx + 30, hy + 130, 2, GUARD["color"], 9)
    s.text(hx + 46, hy + 134, "Tenant to tenant: held for one, never shared", 12.5, INK, "700")
    s.pills(hx + 20, hy + 148, hw - 40, ["provider client and its credential", "cached pipeline", "rate-limit bucket", "quota counters",
                                        "settings and policy", "usage records"], GWP, "#FFFFFF", INK, 11.5, 22, 6, 6)
    s.text(hx + 20, hy + 256, "Checked before any provider is called", 12.5, INK, "700")
    s.pills(hx + 20, hy + 268, hw - 40, ["permitted connections and models", "capabilities", "the endpoint guard", "quota", "rate limit"],
            GWP, "#FFFFFF", INK, 11.5, 22, 6, 6)
    s.rect(hx + 20, hy + 338, hw - 40, 62, GUARD["tint"], GUARD["color"], 10, 1.2)
    s.text(hx + 34, hy + 362, "Fail closed", 13, GUARD["color"], "700")
    s.text(hx + 34, hy + 382, "a tenant check, a policy or a quota that cannot be evaluated refuses", 11.5, MUTED)
    s.rect(hx + 20, hy + 412, hw - 40, 62, "#FFFFFF", "#9CA3AF", 10, 1.2)
    s.text(hx + 34, hy + 436, "Settings only narrow", 13, INK, "700")
    s.text(hx + 34, hy + 456, "a tenant's setting cannot permit what the deployment forbids", 11.5, MUTED)

    # ---- outbound boundaries
    ex, ew = 936, 368
    s.caps(ex, 118, "Boundaries and their controls")
    rows = [
        (3, "Model provider", EXT, None, ["prompts and responses cross, under the credential of", "the tenant's connection, fetched when it is needed;",
                                          "TLS unless a connection says otherwise"]),
        (3, "A tenant's own endpoint", GUARD, "6 4", ["an endpoint from a tenant's settings passes the", "endpoint guard, under the rules of the suite contract;",
                                                      "with no guard registered it is refused"]),
        (4, "PostgreSQL", EXT, None, ["the tenant on every store call; a session setting and", "row-level security on every tenant-owned table;",
                                      "an application role that cannot change the schema"]),
        (5, "Telemetry and logs", EXT, "6 4", ["identifiers, counts and durations only; content only", "when the operator and the tenant both turn capture on;",
                                               "a credential never appears"]),
    ]
    ch_, y = 96, 132
    pitch = (hy + hh - 132 - ch_) / 3
    for n, name, p, dash, lines_ in rows:
        s.card(ex, y, ew, ch_, name, lines_, p, tsize=13, dash=dash)
        s.line(hx + hw + 2, y + ch_ / 2, ex - 4, y + ch_ / 2, color=GUARD["color"] if p is GUARD else SEAM, marker="arrr" if p is GUARD else "arr")
        marker(n, (hx + hw + ex) / 2, y + ch_ / 2)
        y += pitch

    # ---- audit strip
    ay = 622
    s.rect(36, ay, W - 72, 84, "#FFFFFF", SEAM, 12, 1.5)
    s.text(56, ay + 28, "Audited", 14, INK, "700")
    s.text(56, ay + 48, "through IGatewayAuditSink, into the", 11.5, MUTED)
    s.text(56, ay + 64, "deployment's one audit trail", 11.5, MUTED)
    s.pills(300, ay + 14, W - 72 - 280, ["every change of a tenant's settings", "every change of prices", "every refused authorisation",
                                        "every operation that spans tenants"], LINE, "#F9FAFB", INK, 11.5, 22, 6, 6)
    s.text(300, ay + 62, "Never written anywhere: a credential. The gateway keeps no audit store of its own, and sends data to the configured providers only.", 11.5, MUTED)

    fy = H - 60
    s.control(41, fy - 4, 20)
    s.text(56, fy, "a control that every crossing passes", 12, MUTED)
    s.swatch(300, fy, GUARD, "refused unless a guard that the host supplies allows it")
    s.text(36, fy + 28, "The numbers are the rows of the boundary table in the architecture document. The controls have the same shapes as in "
           "Prism-Agents, so one class of a host can serve both.", 12, MUTED)
    s.save(ARCH, "prism-gateway-trust-boundaries.svg")


# ================================================================ design figures

# ---------------------------------------------------------------- design 04: the path of a usage record
def usage_flow():
    W, H = 1280, 812
    s = Svg(W, H, "The path of a usage record: the metering decorator, the recorder's bounded channel, the flush into the "
            "ledger with the quota counters in one transaction, the sinks, and the daily roll-up", "Prism Gateway: the path of a usage record")
    s.title("The path of a usage record",
            "Steps 1 to 5 are in the caller's call and perform no I/O in the usual case. Steps 6 to 8 are behind the channel, so a slow ledger holds no call up.")

    def step(x, y, w, h, n, name, body, mono=True, p=GW, fill="#FFFFFF"):
        s.rect(x, y, w, h, fill, p["color"], 10, 1.5)
        if n:
            s.num(x + 22, y + 24, n, p["color"], 10)
        s.text(x + (40 if n else 14), y + 28.5, name, 11.8 if mono else 13, p["color"] if p is GW else INK, "700", mono=mono)
        s.lines(x + 14, y + 52, wrap(body, w - 28, 11.2), 11.2, MUTED, 15.2)

    ZX, ZW = 206, W - 36 - 206
    AY, AH = 136, 190
    BY, BH = 356, 342
    s.rect(ZX, AY, ZW, AH, GW["tint"], GW["color"], 14, 1.2)
    s.caps(ZX + 18, AY + 23, "In the caller's call", GW["color"])
    s.rect(ZX, BY, ZW, BH, "#FAFAFB", "#9CA3AF", 14, 1.2, "7 5")
    s.caps(ZX + 18 + 216 + 26, BY + 23, "Behind the channel · background services")

    # ---- the caller's call
    cy, chh = AY + 36, 138
    x1, w1 = ZX + 18, 216
    x2, w2 = x1 + w1 + 26, 216
    x3, w3 = x2 + w2 + 26, 246
    x4, w4 = x3 + w3 + 26, 246
    step(x1, cy, w1, chh, 1, "QuotaChatClient", "admits the call or refuses it, from counters at most 5 s old and what this process has not yet flushed")
    step(x2, cy, w2, chh, 2, "The pipeline", "decorators 4 to 9, to the provider and back. A failure is metered too, if a provider was reached", mono=False)
    step(x3, cy, w3, chh, 3, "UsageMeteringChatClient", "builds one UsageRecord for each model that was tried, and derives its cost from the price table in effect")
    step(x4, cy, w4, chh, 5, "IUsageRecorder", "puts the record on a bounded channel. It never throws, and waits at most 50 ms for room; then the record is dropped and counted")
    my = cy + chh / 2
    for a, b in ((x1 + w1, x2), (x2 + w2, x3), (x3 + w3, x4)):
        s.line(a + 2, my, b - 4, my)

    # the caller, and what it receives
    kx, kw, ky, kh = 36, 150, cy + 26, 86
    s.rect(kx, ky, kw, kh, "#FFFFFF", SEAM, 10, 1.5)
    s.text(kx + kw / 2, ky + 30, "The caller", 13.5, INK, "700", "middle")
    s.lines(kx + kw / 2, ky + 50, ["a consumer's call", "of the client"], 11.2, MUTED, 15, anchor="middle")
    s.line(kx + kw + 2, my, x1 - 4, my)
    c3 = x3 + w3 / 2
    ry = 112
    s.path([(c3, cy - 2), (c3, ry), (kx + kw / 2, ry), (kx + kw / 2, ky - 4)], color=GW["color"], marker="arrt")
    lx = 300
    s.label(lx + 26, ry + 4, "ModelCallUsage, attached to the response: the caller has its usage whether or not the record reaches the ledger",
            11.5, GW["color"], anchor="start", weight="600")
    s.num(lx + 8, ry, 4, GW["color"], 10)

    # ---- the channel
    c4 = x4 + w4 / 2
    qy = (AY + AH + BY) / 2
    s.line(c4, cy + chh + 2, c4, qy - 13, marker=None)
    qw = 112
    s.rect(c4 - qw / 2, qy - 11, qw, 22, "#FFFFFF", GW["color"], 6, 1.5)
    for i in range(1, 7):
        s.add(f'<line x1="{c4 - qw / 2 + i * 16:.1f}" y1="{qy - 11}" x2="{c4 - qw / 2 + i * 16:.1f}" y2="{qy + 11}" stroke="{GWP}" stroke-width="1.5"/>')
    s.text(c4 - qw / 2 - 12, qy + 4, "the bounded channel: 10,000 records", 11.3, MUTED, anchor="end")

    # ---- behind the channel
    r2y, r2h = BY + 58, 112
    step(x4, r2y, w4, r2h, 6, "UsageFlushService", "takes up to 100 records, or flushes when the oldest is 2 s old; groups them by tenant")
    s.line(c4, qy + 13, c4, r2y - 3)
    lx0, lw = x2, x3 + w3 - x2
    step(lx0, r2y, lw, r2h, None, "IUsageLedger.AppendAsync(tenant, records)",
         "writes the records and adds their amounts to the tenant's four quota counters, in one transaction for each tenant. "
         "A record it already holds is skipped, so a retried flush counts nothing twice")
    s.line(x4 - 2, r2y + r2h / 2, lx0 + lw + 4, r2y + r2h / 2)

    # the tables
    tx, tww = x1, w1
    ty0, th0 = BY + 16, BH - 32
    s.rect(tx, ty0, tww, th0, MAF["tint"], MAF["color"], 10, 1.2)
    s.caps(tx + 14, ty0 + 20, "PostgreSQL", MUTED, 9.5)

    def table(y, name, note):
        s.rect(tx + 12, y, tww - 24, 44, "#FFFFFF", SEAM, 8, 1.3)
        s.text(tx + 24, y + 19, name, 11.5, INK, "700", mono=True)
        s.text(tx + 24, y + 35, note, 10.6, MUTED)
        return y + 22

    q_y = table(r2y + 4, "quota_usage", "four counters for each tenant")
    u_y = table(r2y + 64, "usage_records", "append-only, a partition a month")
    d_y = table(ty0 + th0 - 58, "usage_daily", "sums for a tenant and a day")
    s.line(lx0 - 2, q_y, tx + tww - 8, q_y)
    s.line(lx0 - 2, u_y, tx + tww - 8, u_y)
    # quota counters back to admission
    fx = x1 + 150
    s.line(fx, q_y - 24, fx, cy + chh + 4, dashed=True, color=GW["color"], marker="arrt", dash="5 4")
    s.text(fx + 12, qy + 4, "IQuotaStore.GetUsageAsync, cached for at most 5 s", 11.3, GW["color"], "600")

    # sinks and roll-up
    r3y, r3h = r2y + r2h + 48, 96
    step(x4, r3y, w4, r3h, 7, "Each IUsageSink", "receives the batch once, through its own queue and task. Best effort: a failure is counted")
    s.line(c4, r2y + r2h + 2, c4, r3y - 3)
    step(lx0, r3y, lw, r3h, 8, "UsageRollupService", "every hour, on one instance at a time: for each tenant and day with new records it "
         "recomputes the day's rows of usage_daily. Reports read the roll-up, and never compete with appends")
    rx_ = tx + tww / 2 + 40
    s.line(rx_, u_y + 24, rx_, d_y - 25)
    s.line(lx0 - 2, r3y + 22, rx_ + 2, r3y + 22, marker=None, color=FAINT, width=1.5)

    # ---- notes
    ny = BY + BH + 22
    notes = [("Never fails a call", "Recording delays a call by at most 50 ms. A record that cannot be written is counted in prism.gateway.usage.dropped."),
             ("What a crash loses", "At most one flush interval, two seconds by default. An ordered shutdown flushes everything that waits."),
             ("With no store", "The flush hands batches straight to the sinks. The caller still receives its usage, and quotas are off.")]
    nw = (W - 72 - 2 * 16) / 3
    for i, (name, body) in enumerate(notes):
        x = 36 + i * (nw + 16)
        s.rect(x, ny, nw, 76, "#FFFFFF", "#D1D5DB", 10, 1.2)
        s.text(x + 14, ny + 24, name, 12.5, INK, "700")
        s.lines(x + 14, ny + 43, wrap(body, nw - 28, 11.2), 11.2, MUTED, 15)
    s.save(DESIGN, "usage-flow.svg")


# ---------------------------------------------------------------- design 05: the tables of prism_gateway
def data_model():
    W, H = 1280, 838
    s = Svg(W, H, "The tables of the schema prism_gateway: usage records, the daily roll-up, quotas, quota usage, tenant settings "
            "and schema information", "Prism Gateway: the tables of prism_gateway")
    s.title("The tables of prism_gateway",
            "Six tables, in a schema of their own in the database that the other Prism products use. There are no foreign keys: the tables are joined by the tenant and by time.")
    L = 36
    s.rect(L, 100, W - 72, 590, "#FAFAFB", "#D1D5DB", 14, 1.2)
    s.caps(L + 20, 124, "PostgreSQL · schema prism_gateway")
    LED = dict(color=GW["color"], tint=GW["tint"])
    QUO = dict(color=WF["color"], tint=WF["tint"])
    SET = dict(color=RAG["color"], tint=RAG["tint"])
    SYS = dict(color=MAF["color"], tint=MAF["tint"])

    def table(x, y, w, h, name, p, behind, sub, key, groups, dash=None):
        s.rect(x, y, w, h, "#FFFFFF", p["color"], 10, 1.5, dash)
        s.add(f'<path d="M{x} {y + 34} V{y + 10} a10 10 0 0 1 10 -10 H{x + w - 10} a10 10 0 0 1 10 10 V{y + 34} Z" fill="{p["tint"]}" '
              f'stroke="{p["color"]}" stroke-width="1.5"{" stroke-dasharray=" + chr(34) + dash + chr(34) if dash else ""}/>')
        s.text(x + 14, y + 22.5, name, 13, p["color"] if p is not SYS else INK, "700", mono=True)
        s.text(x + w - 14, y + 22, behind, 10.8, MUTED, anchor="end")
        yy = s.lines(x + 14, y + 53, wrap(sub, w - 28, 11.2), 11.2, MUTED, 15)
        yy += 4
        s.caps(x + 14, yy, "key", p["color"] if p is not SYS else MUTED, 9.2)
        yy = s.lines(x + 14, yy + 16, key, 10.6, INK, 14.5, weight="700", mono=True) + 6
        for label, cols in groups:
            s.caps(x + 14, yy, label, FAINT, 9.2)
            yy = s.lines(x + 14, yy + 15, cols, 10.6, MUTED, 14.5, mono=True) + 6
        return yy

    # usage_records
    ux, uy, uw, uh = L + 20, 140, 408, 538
    table(ux, uy, uw, uh, "usage_records", LED, "IUsageLedger",
          "One row for each model call that reached a provider. Partitioned by month on occurred_at. Append-only: only the tags can be cleared.",
          ["tenant_id · occurred_at · id"],
          [("the model", ["kind · connection · provider · model"]),
           ("tokens, as the provider reported them", ["input_tokens · output_tokens · cached_input_tokens", "cache_write_tokens · reasoning_tokens · units"]),
           ("cost", ["cost · currency · price_version"]),
           ("outcome", ["outcome · error_code · attempts · duration_ms"]),
           ("use", ["feature · lane"]),
           ("tags, which forgetting clears", ["run_id · session_id · user_id · agent · resource_id", "step · tags · format_version · trace_id"]),
           ("written", ["recorded_at"]),
           ("partitions", ["one for each month, and a default partition"]),
           ("indexes", ["the key; run_id, session_id and user_id where set;", "recorded_at, as a block-range index"])])

    # usage_daily
    dx, dy, dw, dh = ux + uw + 72, 140, 340, 262
    table(dx, dy, dw, dh, "usage_daily", LED, "IUsageLedger",
          "Sums of a tenant's usage for a day. Derived: it can be rebuilt from the records. It names no user, session or run.",
          ["tenant_id · day · kind · connection · provider", "model · feature · outcome · currency"],
          [("sums", ["calls · attempts · the five token counts", "units · duration_ms · cost"]),
           ("written", ["updated_at"]),
           ("filled by", ["UsageRollupService, every hour"])])

    # quota_usage
    qx, qy, qw, qh = dx, dy + dh + 60, dw, 216
    table(qx, qy, qw, qh, "quota_usage", LED, "IUsageLedger writes, IQuotaStore reads",
          "A tenant's counters: tokens and cost used in a day and in a month. Written by an append and by nothing else.",
          ["tenant_id · kind · period_start"],
          [("columns", ["used · warned_at · updated_at"])])

    # quotas
    ax, aw = dx + dw + 72, W - 36 - 20 - (dx + dw + 72)
    ay, ah = qy, 216
    table(ax, ay, aw, ah, "quotas", QUO, "IQuotaStore",
          "The limits that the operator assigned to a tenant. Without a row the deployment's default applies.",
          ["tenant_id · kind"],
          [("columns", ["limit_value · updated_at · updated_by"]),
           ("kinds", ["tokens_day · tokens_month", "cost_day · cost_month"])])

    # tenant_settings
    sx_, sy_, sw_, sh_ = ax, 140, aw, 166
    table(sx_, sy_, sw_, sh_, "tenant_settings", SET, "ITenantSettingsStore",
          "Every version of a tenant's settings. A row is never updated.",
          ["tenant_id · version"],
          [("columns", ["settings · format_version", "changed_by · changed_at"])])

    # schema_info
    ix, iy, iw_, ih = ax, sy_ + sh_ + 14, aw, 82
    s.rect(ix, iy, iw_, ih, "#FFFFFF", SYS["color"], 10, 1.5, "6 4")
    s.text(ix + 14, iy + 23, "schema_info", 13, INK, "700", mono=True)
    s.text(ix + iw_ - 14, iy + 22, "the migrator", 10.8, MUTED, anchor="end")
    s.text(ix + 14, iy + 43, "The schema's version. Not tenant-owned.", 11.2, MUTED)
    s.caps(ix + 14, iy + 64, "key", MUTED, 9.2)
    s.text(ix + 46, iy + 64, "component", 10.6, INK, "700", mono=True)
    s.text(ix + 132, iy + 64, "version · script", 10.6, MUTED, mono=True)

    # how they relate
    def link(x1, x2, y, color, marker, above, below):
        s.line(x1, y, x2, y, color=color, marker=marker)
        mx = (min(x1, x2) + max(x1, x2)) / 2
        for i, row in enumerate(reversed(above)):
            s.text(mx, y - 11 - i * 14, row, 10.8, INK, anchor="middle")
        for i, row in enumerate(below):
            s.text(mx, y + 20 + i * 14, row, 10.8, INK, anchor="middle")

    link(ux + uw + 2, dx - 4, dy + 120, GW["color"], "arrt", ["rolled up"], ["every hour"])
    link(ux + uw + 2, qx - 4, qy + 100, GW["color"], "arrt", ["counted in"], ["the same", "transaction"])
    link(ax - 2, qx + qw + 4, ay + 100, WF["color"], "arrw", ["the limit"], ["a counter", "is held to"])

    # rules
    ry = 708
    s.rect(L, ry, W - 72, 74, "#FFFFFF", SEAM, 12, 1.5)
    s.text(L + 18, ry + 26, "Every tenant-owned table", 12.5, INK, "700")
    s.text(L + 18, ry + 46, "all but schema_info", 11.3, MUTED)
    s.pills(L + 208, ry + 12, W - 72 - 226, ["tenant_id first in the key", "row-level security, enabled and forced", "four policies, one for each command",
                                           "prism.tenant_id and prism.scope, local to a transaction", "no prompt, no response, no credential in any column",
                                           "owned by prism_gateway_owner", "prism_gateway_app cannot change the schema"],
            LINE, "#F9FAFB", INK, 11.3, 22, 6, 6)
    fy = H - 26
    x = s.swatch(L, fy, LED, "the ledger")
    x = s.swatch(x, fy, QUO, "quota limits")
    x = s.swatch(x, fy, SET, "tenant settings")
    s.swatch(x, fy, SYS, "not tenant-owned")
    s.save(DESIGN, "data-model.svg")


# ---------------------------------------------------------------- design 02, 03 and 06: stacks of numbered rows
def stack(name, label, title, sub, top, groups, bottom, right_head, notes=(), W=1180):
    """A figure made of numbered rows in captioned groups, with a card above and a card below.

    top, bottom: (title, text, palette) or None.   groups: [(caption, palette, [(name, body, right)])]
    """
    RH, GAP, PAD = 52, 8, 34
    n_rows = sum(len(g[2]) for g in groups)
    H = 100 + (74 if top else 0) + sum(PAD + len(g[2]) * (RH + GAP) + 10 for g in groups) + 22 * (len(groups) - 1) \
        + (84 if bottom else 0) + (104 if notes else 0) + 28
    s = Svg(W, H, label, "Prism Gateway: " + title[0].lower() + title[1:])
    s.title(title, sub)
    L, RW = 36, W - 72
    y = 100
    cx = L + 58

    def endcard(y, item):
        t, text, p = item
        s.rect(L, y, RW, 56, p["tint"], p["color"], 10, 1.5)
        s.text(L + 18, y + 24, t, 13.5, INK if p in (EXT, MAF) else p["color"], "700")
        s.text(L + 18, y + 43, text, 11.5, MUTED)

    if top:
        endcard(y, top)
        s.line(cx, y + 58, cx, y + 72)
        y += 74
    n = 0
    for gi, (caption, p, rows) in enumerate(groups):
        gh = PAD + len(rows) * (RH + GAP) + 10
        s.rect(L, y, RW, gh, p["tint"], p["color"], 14, 1.2, None if p is GW else "7 5")
        s.caps(L + 18, y + 22, caption, p["color"] if p is GW else MUTED)
        s.caps(L + RW - 18, y + 22, right_head, FAINT, 9.5, "end")
        ry = y + PAD
        for (rname, body, right) in rows:
            n += 1
            s.rect(L + 14, ry, RW - 28, RH, "#FFFFFF", GW["color"] if p is GW else SEAM, 9, 1.4)
            s.num(L + 38, ry + RH / 2, n, GW["color"] if p is GW else SEAM, 10)
            mono = rname[0].isupper() and " " not in rname
            s.text(L + 58, ry + RH / 2 + 4.5, rname, 12 if mono else 12.8, GW["color"] if p is GW else INK, "700", mono=mono)
            rows_ = wrap(body, RW - 28 - 300 - 270, 11.2)[:2]
            s.lines(L + 318, ry + (RH - len(rows_) * 15) / 2 + 11.5, rows_, 11.2, MUTED, 15)
            rr = wrap(right, 236, 10.8)[:2]
            s.lines(L + RW - 28, ry + (RH - len(rr) * 14) / 2 + 11, rr, 10.8, INK, 14, anchor="end")
            ry += RH + GAP
        y += gh
        if gi < len(groups) - 1:
            s.line(cx, y + 2, cx, y + 18)
            y += 22
    if bottom:
        s.line(cx, y + 2, cx, y + 24)
        endcard(y + 28, bottom)
        y += 84
    if notes:
        ny = y + 20
        nw = (RW - 16 * (len(notes) - 1)) / len(notes)
        for i, (t, body) in enumerate(notes):
            x = L + i * (nw + 16)
            s.rect(x, ny, nw, 76, "#FFFFFF", "#D1D5DB", 10, 1.2)
            s.text(x + 14, ny + 24, t, 12.5, INK, "700")
            s.lines(x + 14, ny + 43, wrap(body, nw - 28, 11.2)[:2], 11.2, MUTED, 15)
    s.save(DESIGN, name)


def chat_pipeline():
    stack("chat-pipeline.svg",
          "The chat pipeline of Prism Gateway as a stack of chat-client decorators between a consumer and a provider's client: "
          "quota, fallback, usage metering, retry, redaction, telemetry, model metadata, rate limiting",
          "The chat pipeline", "Outermost first. A call goes down the stack and its response comes back up; a streamed update is forwarded before anything else is done with it.",
          ("A consumer's own decorators", "Outside the gateway. Prism-Agents: FunctionInvokingChatClient, StepJournalChatClient, ContextStrategyChatClient, BudgetChatClient.", EXT),
          [("Made for each request · carries the tenant, the use, the tags and the deadline", GW, [
              ("QuotaChatClient", "Refuses the call when one of the tenant's quotas is used up, from counters at most 5 s old.", "GW-QTA-1, GW-QTA-2"),
              ("FallbackChatClient", "Present only when the resolved route has more than one model. Tries the next model after a failure that may pass.", "GW-RES-3"),
              ("UsageMeteringChatClient", "One usage record for each model that was tried. Attaches ModelCallUsage to the response.", "GW-USE-1, GW-API-9")]),
           ("Cached by ModelClientCache · for a tenant, a connection, a model, a credential version and a capture choice", GW, [
              ("RetryChatClient", "Retries a transient failure with backoff and jitter, within the timeouts and the deadline.", "GW-RES-1, GW-RES-2, GW-API-8"),
              ("RedactionChatClient", "Optional. Rewrites outbound text through the registered IRedactor.", "GW-SEC-6"),
              ("OpenTelemetryChatClient", "The decorator of Microsoft.Extensions.AI: a span and metrics for each attempt.", "GW-OBS-1"),
              ("ModelMetadataChatClient", "Names the provider and the model where a provider's client does not; reports a stream that was cut off.", "GW-RES-7"),
              ("RateLimitingChatClient", "Optional. Requests and tokens a minute for one tenant on one connection; the two lanes.", "GW-RES-5"),
              ("The provider's client", "The SDK's IChatClient under the package's error-mapping decorator. The SDK's own retries are off.", "GW-PRV-6, GW-PRV-7")])],
          ("The provider", "Anthropic, OpenAI, an endpoint that speaks OpenAI's protocol, or an Ollama server.", MAF),
          "requirements",
          notes=[("No state of a call below the line", "Decorators 4 to 9 are built once and shared by every call of the same tenant, connection and model."),
                 ("One level of retry", "Only decorator 4 retries. A consumer reads Retryable on the exception and does not retry again."),
                 ("Nothing is buffered", "No decorator collects a stream. The usage arrives on the last update.")])


def embedding_pipeline():
    stack("embedding-pipeline.svg",
          "The embedding pipeline: quota, usage metering, retry, telemetry, model metadata, rate limiting, batching, and the provider's generator",
          "The embedding pipeline", "Outermost first. There is no fallback, because the vectors of two models cannot be compared, and no redaction.",
          ("A consumer", "Prism-RAG's ingestion asks in the background lane; its retrieval asks in the interactive lane.", EXT),
          [("Made for each request", GW, [
              ("QuotaEmbeddingGenerator", "Refuses the request when one of the tenant's quotas is used up.", "GW-QTA-1"),
              ("UsageMeteringEmbeddingGenerator", "One usage record for the request, whatever the number of batches beneath.", "GW-USE-1")]),
           ("Cached by ModelClientCache", GW, [
              ("RetryEmbeddingGenerator", "Retries a transient failure of one batch, within the timeouts and the deadline.", "GW-RES-1"),
              ("OpenTelemetryEmbeddingGenerator", "The decorator of Microsoft.Extensions.AI: a span and metrics for each attempt.", "GW-OBS-1"),
              ("ModelMetadataEmbeddingGenerator", "Names the provider, the model and the dimensions.", "GW-CAT-1"),
              ("RateLimitingEmbeddingGenerator", "Optional. The same buckets as chat calls on the connection; a background call waits.", "GW-RES-5"),
              ("BatchingEmbeddingGenerator", "Splits the inputs into requests of at most 128 inputs or 100,000 tokens, and joins the vectors in order.", "GW-PRV-9"),
              ("The provider's generator", "The SDK's IEmbeddingGenerator under the package's error-mapping decorator.", "GW-PRV-6")])],
          ("The provider", "OpenAI, an endpoint that speaks OpenAI's protocol, or an Ollama server.", MAF),
          "requirements")


def resolution():
    stack("resolution.svg",
          "From a request to a client: the target is resolved to a route, each model to a connection and a descriptor, the tenant's "
          "policy is checked, the credential is fetched, and the cached pipeline is found or built",
          "From a request to a client", "Every step that can refuse does so here, before any provider is called. The usual case is a lookup in two caches.",
          ("ModelRequest", "Tenant · Target (a model, a route or the default of a kind) · Use · Fallbacks · Requires · Deadline", EXT),
          [("IModelGateway.GetChatClientAsync", GW, [
              ("The tenant and its settings", "An empty tenant is refused. The tenant's settings are read from a cache that a change invalidates.", "gateway.unavailable"),
              ("The target becomes a route", "A model is a route of one. A route name or a default is looked up for the tenant, then for the deployment. Fallbacks are appended.", "route.unknown"),
              ("Each model: connection and descriptor", "The connection comes from the tenant, the host's source or the deployment. The descriptor comes from the catalogue.", "connection.unknown, model.unknown"),
              ("The tenant's policy", "Permitted connections and models, then the capabilities that the request requires.", "model.not_permitted, model.capability_missing"),
              ("The credential and the endpoint", "The secret is fetched for the tenant and kept for its maximum age. A tenant's endpoint passes the guard.", "endpoint.blocked"),
              ("ModelClientCache", "Finds or builds decorators 4 to 9 for the tenant, the connection, the model, the credential version and the capture choice.", "—"),
              ("The request's own decorators", "Quota, fallback where the route has more than one model, and usage metering are made around the cached parts.", "—")])],
          ("An IChatClient for this request", "Thin, and cheap to ask for at every call. The same steps yield an embedding generator or a reranker.", GW),
          "refused with",
          notes=[("Refused at once", "An exception from the request for a client, not from the first call."),
                 ("Fail closed", "Settings or a policy that cannot be read refuse the request with gateway.unavailable."),
                 ("No shared client", "A key always holds the tenant. Two tenants never share a provider's client.")])


def tenant_isolation():
    stack("tenant-isolation.svg",
          "Layers of tenant isolation in Prism Gateway: the tenant in every request, per-tenant clients and counters, store interfaces "
          "that require a tenant, the database session setting, row-level security, and database roles",
          "Layers of isolation", "Each layer holds if the one above it fails. The first three are in code, and the last three are in the database.",
          None,
          [("In the process", GW, [
              ("The tenant in every request", "ModelRequest.Tenant is required and is never read from an ambient place. An empty tenant is refused.", "GW-TEN-1"),
              ("Per-tenant clients and counters", "A provider's client, a cache entry, a rate-limit bucket and a quota counter are keyed by the tenant.", "GW-TEN-3"),
              ("Store interfaces require a tenant", "Every operation of a store takes the tenant as its first argument. An architecture test checks it.", "GW-TEN-4")]),
           ("In PostgreSQL", MAF, [
              ("The session setting", "prism.tenant_id and prism.scope are set for one transaction, and are gone when it ends.", "GW-TEN-4"),
              ("Row-level security", "Enabled and forced on every tenant-owned table, with one policy for each command.", "GW-TEN-4, GW-TEN-5"),
              ("Database roles", "prism_gateway_app cannot change the schema or bypass a policy. Only prism_gateway_owner migrates.", "GW-STO-3")])],
          None,
          "requirements",
          notes=[("Proved by a suite", "TCK-GATEWAY-TENANCY attempts reads and writes across tenants on every store adapter."),
                 ("Across tenants", "Only a management operation with its own permission reads more than one tenant, and it is audited."),
                 ("Single-tenant hosts", "One tenant named default. The same layers apply, with nothing to configure.")])


FIGURES = [context, layers, packages, call_anatomy, deployment, trust, usage_flow, data_model,
           chat_pipeline, embedding_pipeline, resolution, tenant_isolation]

if __name__ == "__main__":
    want = [a.lower() for a in sys.argv[1:]]
    for f in FIGURES:
        if not want or any(w in f.__name__ for w in want):
            f()
