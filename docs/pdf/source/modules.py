# Un PDF par module, depuis docs-content/<id>.json.
import json, os, sys
from vdoc import *

ORDER = ["socle", "home", "triage", "arsenal", "debloat", "clean", "disks", "files", "network", "system",
         "virt", "security", "firewall", "events", "report", "account", "settings", "domain"]
SRC = os.path.join(os.path.dirname(__file__), "contenus")
OUT = sys.argv[1]
FOOT = "Vigie 1.1.0  ·  Documentation technique des modules  ·  novembre 2026"


def plan_color(plan):
    p = plan.lower()
    return GOOD if p.startswith("gratuite") and "pro" not in p else ACCENT2 if p in ("pro", "ad windows hosting") else TEAL


def build(num, m):
    name = f"{num:02d}-{m['id']}.pdf"
    chips = [("MODULE " + f"{num:02d}" if m["id"] != "socle" else "TRANSVERSE", NAVY2),
             ("Offre : " + m.get("plan", "—"), plan_color(m.get("plan", ""))),
             (f"{len(m.get('files', []))} fichiers clés", colors.HexColor("#334155"))]
    doc = Doc(os.path.join(OUT, name), m["title"], "Documentation du module" if m["id"] != "socle" else "Documentation transverse",
              m.get("tagline", ""), chips, FOOT)
    st = [P("EN BREF", "kicker"), Spacer(1, 2 * mm), P(m["summary"], "lead"), Spacer(1, 2 * mm)]
    n = 1
    if m.get("fundamentals"):
        st.append(CondPageBreak(62 * mm)); st.append(section(n, "Les fondamentaux", "Comprendre avant d'agir")); n += 1
        st += [card(f["title"], f["text"]) for f in m["fundamentals"]]
    if m.get("how_it_works"):
        st.append(CondPageBreak(62 * mm)); st.append(section(n, "Comment ça marche", "Le parcours des données")); n += 1
        st += steps(m["how_it_works"])
    if m.get("files"):
        st.append(CondPageBreak(62 * mm)); st.append(section(n, "Les fichiers", "Où se trouve le code")); n += 1
        st.append(grid(["FICHIER", "RÔLE"], [(f["path"], f["role"]) for f in m["files"]], [0.38, 0.62], mono_col=0))
    if m.get("system_calls"):
        st.append(CondPageBreak(62 * mm)); st.append(section(n, "Ce que Vigie demande à Windows", "Commandes, API et services")); n += 1
        st.append(grid(["APPEL", "POURQUOI"], [(c["what"], c["why"]) for c in m["system_calls"]], [0.38, 0.62], mono_col=0))
    if m.get("safeguards"):
        st.append(CondPageBreak(62 * mm)); st.append(section(n, "Garde-fous", "Ce qui protège la machine et l'utilisateur")); n += 1
        st.append(marks(m["safeguards"], GOOD, GOODSOFT))
    if m.get("limits"):
        st.append(CondPageBreak(62 * mm)); st.append(section(n, "Limites connues", "Ce que le module ne fait pas")); n += 1
        st.append(marks(m["limits"], WARN, WARNSOFT))
    if m.get("glossary"):
        st.append(CondPageBreak(62 * mm)); st.append(section(n, "Glossaire", "Les mots du module")); n += 1
        st.append(grid(["TERME", "DÉFINITION"], [(g["term"], g["def"]) for g in m["glossary"]], [0.26, 0.74]))
    doc.build(st)
    return name


if __name__ == "__main__":
    os.makedirs(OUT, exist_ok=True)
    only = sys.argv[2:] or ORDER
    for i, mid in enumerate(ORDER):
        if mid not in only:
            continue
        p = os.path.join(SRC, mid + ".json")
        if not os.path.exists(p):
            print("manquant :", mid); continue
        print("écrit :", build(i, json.load(open(p, encoding="utf-8"))))
