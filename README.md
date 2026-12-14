# PdfSicht – leichtgewichtiger PDF-Viewer für Windows

Portable WPF-Anwendung (.NET 10, C#): **eine EXE, etwa 8 MB**, keine Installation nötig. Das Rendering
übernimmt [PDFium](https://pdfium.googlesource.com/pdfium/), die PDF-Engine von Chrome.

## Funktionen

- Jede PDF-Datei wird in einem **eigenen Fenster** angezeigt (Doppelklick im Explorer, Kommandozeile oder Drag & Drop).
- **Fensterposition wird gemerkt**: Position, Größe und Maximiert-Zustand beim Schließen, auch bei angedockten Fenstern (Snap) (in `HKCU\Software\PdfSicht\Window`). Neue Fenster
  öffnen dort, liegt dort schon ein PdfSicht-Fenster, versetzt. Ist der Monitor nicht mehr vorhanden, wird das Fenster auf einen sichtbaren Bildschirm geholt.
- **Automatisches Neuladen**: Wird die geöffnete PDF-Datei von einem anderen Programm neu geschrieben
  (z. B. LaTeX, Reporting, „Als PDF speichern“), übernimmt PdfSicht die Änderung. Scrollposition und Zoom bleiben dabei erhalten.
  Die Datei wird **nie gesperrt**: PdfSicht liest sie komplett in den Speicher.
  Ist die Datei gerade erst halb geschrieben, bleibt die alte Version sichtbar, bis die nächste Änderung kommt.
- Fortlaufendes Scrollen, ganze Seite (Standard beim Öffnen) / Seitenbreite / 10–800 % Zoom (Strg+Mausrad, auch Touchpad-Pinch),
  Drehen, Vollbild, Verschieben mit der Maus, Seitensprung.
- Scharfe Darstellung bei jeder Bildschirmskalierung (Per-Monitor-DPI). Bei starkem Zoom werden nur
  die sichtbaren Ausschnitte in voller Auflösung gerendert (auch A0-Pläne bei 800 %).
- Kennwortgeschützte PDFs, Formularfelder samt eingetragener Werte, gedrehte Seiten, gemischte Seitenformate.
- Große Dokumente (1000+ Seiten): Gerendert werden nur die Seiten in der Nähe des sichtbaren Bereichs.
- **Drucken** (Strg+P) mit eigenem Druckdialog nach dem Vorbild von Acrobat Reader und Word:
  - Drucker samt **Eigenschaften** des Druckertreibers, Kopien (sortiert/unsortiert), Graustufen.
  - Seitenbereich: alle, aktuelle Seite oder z. B. `1-3, 5, 8-`; nur gerade/ungerade Seiten, umgekehrte Reihenfolge.
  - Seitengröße: *Anpassen*, *Tatsächliche Größe*, *Übergroße Seiten verkleinern* (Standard) oder eigener Maßstab in %.
  - 1, 2, 4, 6, 9 oder 16 Seiten pro Blatt, optional mit Rahmen; Ausrichtung automatisch (querformatige Seiten werden
    passend gedreht), Hoch- oder Querformat; Papierformat; beidseitiger Druck (lange/kurze Kante), wenn der Drucker es kann.
  - **Vorschau** jedes Druckblatts mit bedruckbarem Bereich des Druckers.
  - Gedruckt wird als Vektorgrafik direkt über PDFium (scharfe Schrift, kleine Druckaufträge); Formularfelder und
    druckbare Kommentare werden mitgedruckt. Für Problemfälle gibt es *Als Bild drucken* (300 dpi).
  - Bei „Microsoft Print to PDF“ & Co. fragt PdfSicht selbst nach dem Dateinamen. Die geöffnete Datei kann dabei nicht überschrieben werden.
  - Druckbeschränkungen des Dokuments werden beachtet (kein Druck bzw. nur 150 dpi).
  - Drucker und Optionen werden für das nächste Mal gemerkt (`HKCU\Software\PdfSicht\Print`).

Bewusst nicht enthalten, damit das Tool schlank bleibt: Textauswahl und Suche, Bearbeiten, Lesezeichen- oder Miniaturleiste.

## Bauen

Voraussetzung: .NET 10 SDK.

```powershell
.\publish.ps1                    # -> dist\win-x64\PdfSicht.exe (benötigt die .NET 10 Desktop Runtime)
.\publish.ps1 -SelfContained     # -> dist\win-x64-standalone\PdfSicht.exe (läuft ohne installiertes .NET, deutlich größer)
.\publish.ps1 -Runtime win-arm64 # für ARM-Geräte
```

Entwicklung: `dotnet build` bzw. `dotnet run --project src\PdfSicht -- datei.pdf`.

## Mit PDF-Dateien verknüpfen

1. `PdfSicht.exe` an ihren endgültigen Ort kopieren (z. B. `C:\Tools\PdfSicht\`).
2. Verknüpfung anlegen, mit einer der beiden Möglichkeiten:
   - im Programm: **⋯ › Mit PDF-Dateien verknüpfen …**, oder
   - per Kommandozeile: `PdfSicht.exe --register`
3. Windows lässt Programme sich nicht selbst als Standard festlegen. PdfSicht öffnet deshalb die
   Einstellungen unter *Standard-Apps*. Dort für `.pdf` **PdfSicht** auswählen. Alternativ: Rechtsklick auf eine PDF-Datei ›
   *Öffnen mit* › *Andere App auswählen* › PdfSicht › *Immer*.

Die Registrierung erfolgt nur für den aktuellen Benutzer (HKCU) und braucht keine Administratorrechte.
Entfernen: **⋯ › PDF-Verknüpfung entfernen** oder `PdfSicht.exe --unregister`.
Wird die EXE verschoben, die Registrierung einfach erneut ausführen.

Kommandozeile:

```
PdfSicht.exe [Datei.pdf ...]     jede Datei in einem eigenen Fenster
PdfSicht.exe --register          .pdf-Verknüpfung anlegen   (mit --quiet ohne Meldung)
PdfSicht.exe --unregister        .pdf-Verknüpfung entfernen (mit --quiet ohne Meldung)
PdfSicht.exe --render in.pdf out.png [Seite] [Breite]
                                 Seite als PNG exportieren (ohne Fenster; Exit-Code 0 = ok,
                                 2 = nicht lesbar, 3 = kennwortgeschützt, 4 = Renderfehler)
```

## Tastenkürzel

| Taste | Funktion |
|---|---|
| Strg+O / Strg+N / Strg+W | Öffnen / neues Fenster / Fenster schließen |
| Strg+P | Drucken (im Dialog: Bild ↑/↓ blättert die Vorschau, Enter druckt, Esc bricht ab) |
| F5 | Neu laden (passiert bei Dateiänderungen automatisch) |
| F11, Esc | Vollbild an / aus |
| Bild ↑/↓, ←/→, Leertaste | Blättern |
| Pos1 / Ende | Anfang / Ende |
| Strg+G | Gehe zu Seite |
| Strg++ / Strg+− / Strg+Mausrad | Zoom |
| Strg+0 / Strg+1 / Strg+2 | Ganze Seite / 100 % / Seitenbreite |
| Strg+R (Umschalt: gegen den Uhrzeigersinn) | Drehen |
| F1 | Übersicht der Tastenkürzel |

## Aufbau

```
src/PdfSicht/
  Pdfium/PdfiumNative.cs     P/Invoke-Deklarationen (pdfium.dll aus NuGet bblanchon.PDFium.Win32)
  Pdfium/PdfiumThread.cs     ein eigener Thread für alle PDFium-Aufrufe (PDFium ist nicht threadsicher)
  Pdfium/PdfiumDocument.cs   Dokument aus dem Speicher laden, Seiten(-ausschnitte) rendern
  PdfView.cs                 virtualisierte Seitenansicht (Layout in Gerätepixeln, Render-Queue, Zoom, Detailkacheln)
  MainWindow.xaml(.cs)       Fenster, Toolbar, Laden, Auto-Reload (FileSystemWatcher), Drag & Drop
  PrintWindow.xaml(.cs)      Druckdialog mit Vorschau
  Printing/PrintLayout.cs    Seitenbereich, Skalierung, Ausrichtung, Seiten pro Blatt (reine Logik)
  Printing/PrintJob.cs       Druckauftrag: GDI-Druckerkontext, Kopien, Duplex-Leerseiten, Abbruch
  Printing/Printer.cs        Drucker abfragen (Papierformate, Duplex, Farbe, Ränder), DEVMODE, Treiberdialog
  Printing/PrintNative.cs    P/Invoke winspool/gdi32
  FileAssociation.cs         Registrierung als .pdf-Handler (HKCU)
tests/PdfSicht.Harness/      Test-Harness: Engine-, Druck-, Registry- und UI-Szenarien (Snapshots des eigenen Fensters)
tools/                       Skripte für Icon und Test-PDFs (Python: Pillow, PyMuPDF)
```

Tests ausführen:

```powershell
python tools\make_testpdfs.py testdata
dotnet build tests\PdfSicht.Harness
$env:HARNESS_MODE="unit"; $env:HARNESS_DATA="testdata"; tests\PdfSicht.Harness\bin\Debug\net10.0-windows\PdfSicht.Harness.exe
```

Die Drucktests senden echte Druckaufträge, aber ausschließlich an „Microsoft Print to PDF“ (Ausgabe in
`%TEMP%\PdfSichtPrintTest`), und prüfen das erzeugte PDF. Andere Drucker werden nur abgefragt, nie bedruckt.
Den Druckdialog testen UI-Skripte, z. B.:

```powershell
$env:HARNESS_MODE="ui"; $env:HARNESS_OUT="out"
$env:HARNESS_SCRIPT="open:testdata\mehrseitig.pdf;wait:800;printdlg;dlgset:persheet=4;dlgexpect:sheets=10;dlgsnap:druck;dlgprint:out\druck.pdf|10"
tests\PdfSicht.Harness\bin\Debug\net10.0-windows\PdfSicht.Harness.exe
```

## Lizenzen

PDFium: BSD-3-Clause / Apache-2.0 (© The PDFium Authors). Binärpaket: bblanchon/pdfium-binaries (MIT).
