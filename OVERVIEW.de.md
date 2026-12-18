# VisionPro Copilot – Überblick

[English](OVERVIEW.md) · [中文版](OVERVIEW.zh-CN.md)

**Ein KI-Assistent, der Bildverarbeitungsingenieuren hilft, Cognex-VisionPro-Prüfungen aufzubauen und anzupassen – einfach indem man beschreibt, was man möchte.**

---

## Das Problem

Eine VisionPro-Prüfung einzurichten ist viel Handarbeit: sich durch QuickBuild klicken, unter Hunderten verschachtelter Einstellungen den richtigen Parameter finden, Tools miteinander verbinden und C#-Skripte schreiben. Vieles davon ist Routine – erfordert aber trotzdem einen erfahrenen Ingenieur und viel Zeit.

## Was der Copilot macht

Öffnen Sie ein VisionPro-Projekt (`.vpp`) und beschreiben Sie die Aufgabe auf Deutsch oder Englisch. Die Oberfläche verwendet die Windows-Anzeigesprache (Deutsch, sonst Englisch). Der Assistent liest den gespeicherten Stand. Er darf weder den Job starten noch das Original überschreiben.

**Beispiel:**

> **Sie:** Behalte in „Fleck“ nur Blobs mit einer Fläche von mindestens 50,5 im gewählten Koordinatensystem.
>
> **Copilot:** Der vorgeschlagene Flächenfilter schließt 50,5 ein. „Größer als 50,5“ würde diesen Wert ausschließen. Die Pixelgrenze für die Bereinigung bleibt unverändert.

Wählen Sie **Offline prüfen**. Der Treiber vergleicht die bisherige und die neue Einstellung mit dem gespeicherten Eingangsbild des Blob-Tools. Vergleichen Sie Anzahl, Flächen und Ergebnisbild. Erst **Speichern** ersetzt die Datei und legt eine Sicherung an. **Abbrechen** verwirft die Kopie. **Rückgängig** stellt die letzte Version wieder her, solange die Datei nicht anderweitig geändert wurde.

Was Sie den Assistenten fragen können:

- **Erklären** eines bestehenden Projekts – was jedes Tool macht und wie die Tools verbunden sind
- **Flächenfilter prüfen** – Mindestfläche eines vorhandenen Blob-Tools ändern, ohne die Obergrenze oder andere Filter zu ersetzen
- **Verknüpfungen und Skripte untersuchen** – Ein- und Ausgänge, Ausführungsreihenfolge und mögliche Fehler erklären
- **Ergebnisse ansehen** – ein Ergebnisbild an den Assistenten senden und fragen, warum ein Teil als n.i.O. bewertet wurde

Der VisionPro-Editor bleibt im selben Fenster sichtbar, sodass Sie jederzeit sehen, was der Assistent geändert hat.

## So funktioniert es (kurz)

```
   Sie  ──►  Copilot-App  ──►  KI-Modell  ──►  VisionPro-Treiber  ──►  Ihr .vpp-Projekt
                 ▲                                  │
                 └────────── aktualisiertes Projekt ◄┘
```

1. **Die App** zeigt Ihr VisionPro-Projekt und ein Chatfenster.
2. **Das KI-Modell** versteht Ihre Anfrage und entscheidet, was zu tun ist.
3. **Der Treiber** trennt die Analyse vom ausdrücklich freigegebenen Probelauf.
4. **Die lokale Hilfe** liefert die Fundstellen für API-Signaturen und Anleitungen.

## Warum man ihm vertrauen kann

- **Erst prüfen, dann handeln.** Der Assistent muss sich die tatsächlichen Projekteinstellungen ansehen, bevor er etwas ändert, und VisionPro-Funktionen in der offiziellen Dokumentation nachschlagen, bevor er sie verwendet.
- **Keine Freigabe per Chat.** Nur im Prüfbereich der Anwendung können Sie einen Probelauf oder das Speichern bestätigen.
- **Konfliktschutz.** Änderungen im Editor oder an der Datei verhindern das automatische Überschreiben.

## Was Sie benötigen

- Einen Windows-PC mit installiertem und lizenziertem **Cognex VisionPro**
- Die Copilot-Anwendung und den zugehörigen Treiber
- **GitHub Copilot CLI**, angemeldet mit einem Konto mit Copilot-Zugriff

## Aktueller Stand

Die Freigabefunktion unterstützt vier Änderungen an vorhandenen Tools: Mindestfläche und fester Schwellenwert (Blob), Annahmeschwelle (PMAlign) und Kontrastschwelle (Caliper). Eine Änderung wird abgelehnt, wenn der Parameter im aktuellen Modus des Tools nicht wirkt oder über eine Verknüpfung gesetzt wird. Andere Änderungen werden im Chat erläutert, nicht ausgeführt. Ein Probelauf mit einem Einzelbild ersetzt keine Abnahme des gesamten Jobs.

## Gut zu wissen

- **Verwenden Sie eine vertrauenswürdige Arbeitskopie.** Beim Öffnen können eingebettete VisionPro-Skripte initialisiert werden.
- **Daten verlassen Ihren PC.** Ihre Anfragen, die Projektstruktur und gesendete Bilder werden an ein Cloud-KI-Modell übertragen. Bitte klären Sie vor der Nutzung vertraulicher Produktionsdaten die Freigabe mit der Informationssicherheit.
- **Deutsche Suchbegriffe** wie „Mindestfläche“ und „Schwellenwert“ sind möglich. API-Namen bleiben unverändert.

---

Technische Details (Architektur, Build-Anleitung, Tool-Referenz) finden Sie in der [README.md](README.md) (Englisch).
