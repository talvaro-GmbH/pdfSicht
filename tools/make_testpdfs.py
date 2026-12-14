"""Erzeugt Test-PDFs fuer PdfSicht in testdata/."""
import sys, os, fitz
out = sys.argv[1]
os.makedirs(out, exist_ok=True)

def page_text(page, title, n):
    page.insert_text((60, 80), title, fontsize=28, color=(0.1, 0.2, 0.6))
    page.insert_text((60, 120), f"Seite {n}", fontsize=18)
    for i in range(30):
        page.insert_text((60, 160 + i * 18), f"Zeile {i+1}: Der schnelle braune Fuchs springt über den faulen Hund. ÄÖÜ äöü ß", fontsize=11)
    r = page.rect
    page.draw_rect(fitz.Rect(20, 20, r.width - 20, r.height - 20), color=(0.8, 0.1, 0.1), width=2)

# 1) Mehrseitig, gemischte Seitengroessen und gedrehte Seiten
doc = fitz.open()
for n in range(1, 41):
    if n % 10 == 5:
        p = doc.new_page(width=842, height=595)  # A4 quer
    elif n % 10 == 7:
        p = doc.new_page(width=420, height=595)  # A5
    else:
        p = doc.new_page(width=595, height=842)  # A4
    page_text(p, "Mehrseitiges Testdokument", n)
    if n == 3:
        p.set_rotation(90)
doc.save(os.path.join(out, "mehrseitig.pdf"))

# 2) Formular mit ausgefuellten Feldern
doc = fitz.open(); p = doc.new_page()
p.insert_text((60, 80), "Formular", fontsize=24)
w = fitz.Widget(); w.field_name = "name"; w.field_type = fitz.PDF_WIDGET_TYPE_TEXT
w.rect = fitz.Rect(60, 120, 360, 145); w.field_value = "Max Mustermann"; p.add_widget(w)
w = fitz.Widget(); w.field_name = "ok"; w.field_type = fitz.PDF_WIDGET_TYPE_CHECKBOX
w.rect = fitz.Rect(60, 160, 80, 180); w.field_value = True; p.add_widget(w)
doc.save(os.path.join(out, "formular.pdf"))

# 3) Passwortgeschuetzt (Kennwort: geheim)
doc = fitz.open(); p = doc.new_page(); page_text(p, "Geschützt", 1)
doc.save(os.path.join(out, "passwort.pdf"), encryption=fitz.PDF_ENCRYPT_AES_256, user_pw="geheim", owner_pw="owner")

# 4) Kaputt / leer
open(os.path.join(out, "kaputt.pdf"), "wb").write(b"%PDF-1.7\nthis is not really a pdf\n")
open(os.path.join(out, "leer.pdf"), "wb").write(b"")

# 5) Grosses Plakat (A0) fuer Detailkacheln
doc = fitz.open(); p = doc.new_page(width=2384, height=3370)
for i in range(60):
    p.insert_text((80, 120 + i * 52), f"Plakat Zeile {i+1} – kleine Schrift muss beim Zoomen scharf bleiben", fontsize=10 + (i % 5) * 6)
doc.save(os.path.join(out, "plakat_a0.pdf"))

# 6) Viele Seiten
doc = fitz.open()
for n in range(1, 1001):
    p = doc.new_page(); p.insert_text((60, 80), f"Seite {n} von 1000", fontsize=30)
doc.save(os.path.join(out, "1000_seiten.pdf"))

# 7) Umlaute/Leerzeichen im Dateinamen
doc = fitz.open(); p = doc.new_page(); page_text(p, "Umlaut-Dateiname", 1)
doc.save(os.path.join(out, "Prüfung mit Leerzeichen äöü.pdf"))
# 8) Druckbeschraenkungen (Eigentuemer-Kennwort, ohne Benutzerkennwort zu oeffnen)
perm_all = fitz.PDF_PERM_ACCESSIBILITY | fitz.PDF_PERM_COPY | fitz.PDF_PERM_ANNOTATE | fitz.PDF_PERM_FORM | fitz.PDF_PERM_MODIFY
doc = fitz.open(); p = doc.new_page(); page_text(p, "Drucken verboten", 1)
doc.save(os.path.join(out, "keindruck.pdf"), encryption=fitz.PDF_ENCRYPT_AES_128, owner_pw="owner", permissions=perm_all)
doc = fitz.open(); p = doc.new_page(); page_text(p, "Nur niedrige Aufloesung", 1)
doc.save(os.path.join(out, "druck_niedrig.pdf"), encryption=fitz.PDF_ENCRYPT_AES_128, owner_pw="owner", permissions=perm_all | fitz.PDF_PERM_PRINT)
print("ok")
