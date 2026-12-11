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

Bewusst nicht enthalten, damit das Tool schlank bleibt: Textauswahl und Suche, Drucken, Bearbeiten, Lesezeichen- oder Miniaturleiste.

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
  FileAssociation.cs         Registrierung als .pdf-Handler (HKCU)
tests/PdfSicht.Harness/      Test-Harness: Engine-, Registry- und UI-Szenarien (Snapshots des eigenen Fensters)
tools/                       Skripte für Icon und Test-PDFs (Python: Pillow, PyMuPDF)
```

Tests ausführen:

```powershell
python tools\make_testpdfs.py testdata
dotnet build tests\PdfSicht.Harness
$env:HARNESS_MODE="unit"; $env:HARNESS_DATA="testdata"; tests\PdfSicht.Harness\bin\Debug\net10.0-windows\PdfSicht.Harness.exe
```

## Lizenzen

PDFium: BSD-3-Clause / Apache-2.0 (© The PDFium Authors). Binärpaket: bblanchon/pdfium-binaries (MIT).
