# Gabarit commun des documents PDF de Vigie (reportlab).
from xml.sax.saxutils import escape
from reportlab.lib.pagesizes import A4
from reportlab.lib.units import mm
from reportlab.lib import colors
from reportlab.lib.styles import ParagraphStyle
from reportlab.lib.enums import TA_LEFT
from reportlab.pdfbase import pdfmetrics
from reportlab.pdfbase.ttfonts import TTFont
from reportlab.platypus import (BaseDocTemplate, PageTemplate, Frame, Paragraph, Spacer, Table,
                                TableStyle, KeepTogether, PageBreak, CondPageBreak)

F = r"C:\Windows\Fonts"
for name, file in [("UI", "segoeui.ttf"), ("UI-B", "segoeuib.ttf"), ("UI-SB", "seguisb.ttf"),
                   ("UI-L", "segoeuil.ttf"), ("UI-I", "segoeuii.ttf"), ("Mono", "consola.ttf"), ("Mono-B", "consolab.ttf")]:
    pdfmetrics.registerFont(TTFont(name, F + "\\" + file))
from reportlab.pdfbase.pdfmetrics import registerFontFamily
registerFontFamily("UI", normal="UI", bold="UI-B", italic="UI-I", boldItalic="UI-B")

NAVY = colors.HexColor("#0B1220")
NAVY2 = colors.HexColor("#16213A")
INK = colors.HexColor("#1C2433")
DIM = colors.HexColor("#5B6576")
LINE = colors.HexColor("#E3E7EF")
CARD = colors.HexColor("#F4F6FB")
ACCENT = colors.HexColor("#2F7CF6")
ACCENT2 = colors.HexColor("#8B5CF6")
TEAL = colors.HexColor("#14B8A6")
GOOD = colors.HexColor("#16A34A")
GOODSOFT = colors.HexColor("#ECFDF3")
WARN = colors.HexColor("#D97706")
WARNSOFT = colors.HexColor("#FFF7E8")
BAD = colors.HexColor("#DC2626")
BADSOFT = colors.HexColor("#FEF1F1")
INFOSOFT = colors.HexColor("#EEF4FF")

W, H = A4
MX = 18 * mm
CW = W - 2 * MX

S = {
    "body": ParagraphStyle("body", fontName="UI", fontSize=9.6, leading=14.2, textColor=INK, alignment=TA_LEFT),
    "dim": ParagraphStyle("dim", fontName="UI", fontSize=8.6, leading=12, textColor=DIM),
    "lead": ParagraphStyle("lead", fontName="UI-L", fontSize=12.5, leading=18, textColor=INK),
    "kicker": ParagraphStyle("kicker", fontName="UI-SB", fontSize=8, leading=10, textColor=ACCENT),
    "h2": ParagraphStyle("h2", fontName="UI-B", fontSize=16, leading=20, textColor=INK, spaceAfter=2),
    "h3": ParagraphStyle("h3", fontName="UI-SB", fontSize=10.8, leading=14, textColor=INK),
    "cell": ParagraphStyle("cell", fontName="UI", fontSize=8.8, leading=12.2, textColor=INK),
    "cellb": ParagraphStyle("cellb", fontName="UI-SB", fontSize=8.8, leading=12.2, textColor=INK),
    "mono": ParagraphStyle("mono", fontName="Mono", fontSize=8, leading=11, textColor=colors.HexColor("#1E3A8A")),
    "num": ParagraphStyle("num", fontName="UI-B", fontSize=11, leading=13, textColor=colors.white, alignment=1),
    "th": ParagraphStyle("th", fontName="UI-SB", fontSize=8, leading=10, textColor=DIM),
}


def t(s):
    """Texte brut vers paragraphe reportlab, sans laisser passer de balise."""
    return escape(str(s or ""))


def P(text, style="body", raw=False):
    return Paragraph(text if raw else t(text), S[style] if isinstance(style, str) else style)


def section(num, title, kicker):
    return KeepTogether([Spacer(1, 7 * mm), P(f"{num:02d}  ·  {kicker.upper()}", "kicker"), Spacer(1, 1.5 * mm), P(title, "h2"),
                         Table([[""]], colWidths=[18 * mm], rowHeights=[2.2],
                               style=[("BACKGROUND", (0, 0), (-1, -1), ACCENT)], hAlign="LEFT"),
                         Spacer(1, 4 * mm)])


def callout(text_html, bg=INFOSOFT, bar=ACCENT, title=None):
    inner = []
    if title:
        inner.append(P(title, "h3"))
        inner.append(Spacer(1, 1.2 * mm))
    inner.append(Paragraph(text_html, S["body"]))
    tb = Table([["", inner]], colWidths=[1.6 * mm, CW - 1.6 * mm])
    tb.setStyle(TableStyle([("BACKGROUND", (0, 0), (0, 0), bar), ("BACKGROUND", (1, 0), (1, 0), bg),
                            ("LEFTPADDING", (1, 0), (1, 0), 10), ("RIGHTPADDING", (1, 0), (1, 0), 10),
                            ("TOPPADDING", (1, 0), (1, 0), 8), ("BOTTOMPADDING", (1, 0), (1, 0), 9),
                            ("LEFTPADDING", (0, 0), (0, 0), 0), ("RIGHTPADDING", (0, 0), (0, 0), 0),
                            ("VALIGN", (0, 0), (-1, -1), "TOP")]))
    return tb


def card(title, text):
    tb = Table([[[P(title, "h3"), Spacer(1, 1.2 * mm), P(text)]]], colWidths=[CW])
    tb.setStyle(TableStyle([("BACKGROUND", (0, 0), (-1, -1), CARD), ("BOX", (0, 0), (-1, -1), 0.4, LINE),
                            ("LEFTPADDING", (0, 0), (-1, -1), 11), ("RIGHTPADDING", (0, 0), (-1, -1), 11),
                            ("TOPPADDING", (0, 0), (-1, -1), 8), ("BOTTOMPADDING", (0, 0), (-1, -1), 10)]))
    return KeepTogether([tb, Spacer(1, 3 * mm)])


def steps(items):
    out = []
    for i, it in enumerate(items, 1):
        tb = Table([[P(str(i), "num"), [P(it["title"], "h3"), Spacer(1, 1 * mm), P(it["text"])]]],
                   colWidths=[9 * mm, CW - 9 * mm])
        tb.setStyle(TableStyle([("BACKGROUND", (0, 0), (0, 0), ACCENT if i % 2 else ACCENT2),
                                ("VALIGN", (0, 0), (0, 0), "MIDDLE"), ("VALIGN", (1, 0), (1, 0), "TOP"),
                                ("LEFTPADDING", (1, 0), (1, 0), 10), ("TOPPADDING", (1, 0), (1, 0), 2),
                                ("BOTTOMPADDING", (1, 0), (1, 0), 6),
                                ("LINEBELOW", (1, 0), (1, 0), 0.4, LINE)]))
        out.append(KeepTogether([tb, Spacer(1, 2.6 * mm)]))
    return out


def grid(header, rows, widths, mono_col=None):
    data = [[P(h, "th") for h in header]]
    for r in rows:
        data.append([c if isinstance(c, Paragraph) else P(c, "mono" if j == mono_col else ("cellb" if j == 0 and mono_col is None else "cell"))
                     for j, c in enumerate(r)])
    tb = Table(data, colWidths=[CW * w for w in widths], repeatRows=1)
    st = [("LINEBELOW", (0, 0), (-1, 0), 0.8, INK), ("VALIGN", (0, 0), (-1, -1), "TOP"),
          ("TOPPADDING", (0, 0), (-1, -1), 5), ("BOTTOMPADDING", (0, 0), (-1, -1), 5),
          ("LEFTPADDING", (0, 0), (-1, -1), 6), ("RIGHTPADDING", (0, 0), (-1, -1), 6)]
    for i in range(1, len(data)):
        if i % 2 == 0:
            st.append(("BACKGROUND", (0, i), (-1, i), CARD))
        st.append(("LINEBELOW", (0, i), (-1, i), 0.3, LINE))
    tb.setStyle(TableStyle(st))
    return tb


def marks(items, bar, bg):
    rows = [["", P(x)] for x in items]
    tb = Table(rows, colWidths=[1.4 * mm, CW - 1.4 * mm])
    st = [("LEFTPADDING", (1, 0), (1, -1), 9), ("TOPPADDING", (0, 0), (-1, -1), 5), ("BOTTOMPADDING", (0, 0), (-1, -1), 6),
          ("LEFTPADDING", (0, 0), (0, -1), 0), ("RIGHTPADDING", (0, 0), (0, -1), 0)]
    for i in range(len(rows)):
        st += [("BACKGROUND", (0, i), (0, i), bar), ("BACKGROUND", (1, i), (1, i), bg),
               ("LINEBELOW", (0, i), (-1, i), 2.2, colors.white)]
    tb.setStyle(TableStyle(st))
    return tb


def bullets(items, style="body"):
    return [Paragraph(t(x), ParagraphStyle("b", parent=S[style], leftIndent=11, bulletIndent=1, spaceAfter=2.5),
                      bulletText="•") for x in items]


def checklist(items):
    rows = []
    for x in items:
        box = Table([[""]], colWidths=[3.4 * mm], rowHeights=[3.4 * mm],
                    style=[("BOX", (0, 0), (-1, -1), 0.9, ACCENT)])
        rows.append([box, P(x)])
    tb = Table(rows, colWidths=[7 * mm, CW - 7 * mm])
    tb.setStyle(TableStyle([("VALIGN", (0, 0), (-1, -1), "TOP"), ("TOPPADDING", (0, 0), (-1, -1), 3.2),
                            ("BOTTOMPADDING", (0, 0), (-1, -1), 3.2), ("LEFTPADDING", (0, 0), (0, -1), 0),
                            ("LINEBELOW", (0, 0), (-1, -1), 0.3, LINE)]))
    return tb


class Doc(BaseDocTemplate):
    """Première page à bandeau, pages suivantes à en-tête discret, pied numéroté."""

    def __init__(self, path, title, kicker, tagline, chips, footer, band_h=78 * mm, **kw):
        super().__init__(path, pagesize=A4, title=title, author="Adrien Figueres", subject=tagline,
                         creator="Vigie — documentation", leftMargin=MX, rightMargin=MX, **kw)
        self.v_title, self.v_kicker, self.v_tagline, self.v_chips, self.v_footer = title, kicker, tagline, chips, footer
        self.band_h = band_h
        first = Frame(MX, 16 * mm, CW, H - band_h - 24 * mm, id="f1", leftPadding=0, rightPadding=0)
        rest = Frame(MX, 16 * mm, CW, H - 16 * mm - 20 * mm, id="f2", leftPadding=0, rightPadding=0)
        self.addPageTemplates([PageTemplate("first", [first], onPage=self._first, autoNextPageTemplate="rest"),
                               PageTemplate("rest", [rest], onPage=self._rest)])

    def _footer(self, c, n):
        c.setStrokeColor(LINE); c.setLineWidth(0.5)
        c.line(MX, 11 * mm, W - MX, 11 * mm)
        c.setFont("UI", 7.6); c.setFillColor(DIM)
        c.drawString(MX, 7 * mm, self.v_footer)
        c.drawRightString(W - MX, 7 * mm, f"{n}")

    def _first(self, c, d):
        c.saveState()
        bh = self.band_h
        c.setFillColor(NAVY); c.rect(0, H - bh, W, bh, stroke=0, fill=1)
        # Halo diagonal discret, en bandes superposées.
        for i in range(14):
            c.setFillColor(colors.Color(0.18 + i * 0.01, 0.35 + i * 0.012, 0.95, alpha=0.035))
            c.circle(W - 30 * mm, H - 8 * mm, 95 * mm - i * 6 * mm, stroke=0, fill=1)
        c.setFillColor(ACCENT); c.rect(0, H - bh, W * 0.42, 1.6, stroke=0, fill=1)
        c.setFillColor(ACCENT2); c.rect(W * 0.42, H - bh, W * 0.2, 1.6, stroke=0, fill=1)
        c.setFillColor(TEAL); c.rect(W * 0.62, H - bh, W * 0.38, 1.6, stroke=0, fill=1)
        c.setFillColor(colors.HexColor("#8FB4FF")); c.setFont("UI-SB", 8.5)
        c.drawString(MX, H - 17 * mm, "VIGIE")
        c.setFillColor(colors.HexColor("#7C8AA5")); c.setFont("UI", 8.5)
        c.drawString(MX + 12 * mm, H - 17 * mm, "·   " + self.v_kicker)
        c.setFillColor(colors.white); c.setFont("UI-B", 30 if len(self.v_title) < 22 else 24)
        c.drawString(MX, H - 36 * mm, self.v_title)
        c.setFillColor(colors.HexColor("#C9D3E6")); c.setFont("UI-L", 12)
        y = H - 46 * mm
        for line in wrap(self.v_tagline, "UI-L", 12, CW):
            c.drawString(MX, y, line); y -= 6 * mm
        x = MX; y = H - bh + 10 * mm
        for label, col in self.v_chips:
            w = pdfmetrics.stringWidth(label, "UI-SB", 8) + 9 * mm
            c.setFillColor(col); c.roundRect(x, y, w, 6.4 * mm, 3.2 * mm, stroke=0, fill=1)
            c.setFillColor(colors.white); c.setFont("UI-SB", 8)
            c.drawCentredString(x + w / 2, y + 2.1 * mm, label)
            x += w + 3 * mm
        self._footer(c, d.page)
        c.restoreState()

    def _rest(self, c, d):
        c.saveState()
        c.setFillColor(NAVY); c.rect(0, H - 4, W, 4, stroke=0, fill=1)
        c.setFont("UI-SB", 7.8); c.setFillColor(ACCENT)
        c.drawString(MX, H - 12 * mm, "VIGIE")
        c.setFont("UI", 7.8); c.setFillColor(DIM)
        c.drawString(MX + 10 * mm, H - 12 * mm, self.v_title)
        c.drawRightString(W - MX, H - 12 * mm, self.v_kicker)
        c.setStrokeColor(LINE); c.line(MX, H - 14.5 * mm, W - MX, H - 14.5 * mm)
        self._footer(c, d.page)
        c.restoreState()


def wrap(text, font, size, width):
    words, lines, cur = text.split(), [], ""
    for w_ in words:
        test = (cur + " " + w_).strip()
        if pdfmetrics.stringWidth(test, font, size) > width and cur:
            lines.append(cur); cur = w_
        else:
            cur = test
    if cur:
        lines.append(cur)
    return lines[:3]
