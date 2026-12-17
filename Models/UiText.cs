using System.Globalization;

namespace VppEasyBuilder
{
    public static class UiText
    {
        public static bool German => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "de";
        public static string Pick(string english, string german) => German ? german : english;

        public static string Open => Pick("Open VPP…", "VPP öffnen…");
        public static string Model => Pick("Model", "Modell");
        public static string Records => Pick("Records", "Ergebnisse");
        public static string Refresh => Pick("Refresh", "Aktualisieren");
        public static string Preview => Pick("Preview", "Vorschau");
        public static string SendImage => Pick("Send to AI", "An KI senden");
        public static string Ready => Pick("Ready", "Bereit");
        public static string Welcome => Pick("Load a VPP to begin.", "Öffnen Sie zunächst ein VPP-Projekt.");
        public static string Hint => Pick("Enter to send, Shift+Enter for a new line", "Eingabe zum Senden, Umschalt+Eingabe für eine neue Zeile");
        public static string Reset => Pick("Reset", "Zurücksetzen");
        public static string Send => Pick("Send", "Senden");
        public static string Review => Pick("Review change", "Änderung prüfen");
        public static string Undo => Pick("Undo", "Rückgängig");
        public static string Settings => Pick("Settings", "Einstellungen");
        public static string Browse => Pick("Browse…", "Durchsuchen…");
        public static string Cancel => Pick("Cancel", "Abbrechen");
        public static string Save => Pick("Save", "Speichern");
        public static string Models => Pick("Refresh models", "Modelle aktualisieren");
        public static string ModelLabel => Pick("GitHub Copilot model", "GitHub Copilot-Modell");
        public static string ModelHint => Pick(
            "Refresh the list or enter a model ID. Leave empty for the CLI default. Changes apply to the next message.",
            "Liste aktualisieren oder Modell-ID eingeben. Leer lassen für den CLI-Standard. Gilt ab der nächsten Nachricht.");
        public static string CliLabel => Pick("GitHub Copilot CLI executable (optional)", "GitHub Copilot CLI – Programmdatei (optional)");
        public static string CliHint => Pick(
            "Run copilot login once, then refresh models. Leave blank for automatic detection, including npm installs.",
            "Einmal „copilot login“ ausführen, dann Modelle aktualisieren. Leer lassen für die automatische Suche einschließlich npm.");
        public static string DriverLabel => Pick("VppDriver.exe path (optional)", "Pfad zu VppDriver.exe (optional)");
        public static string DriverHint => Pick(
            "Leave empty to detect the driver in the driver folder or beside the app.",
            "Leer lassen, um den Treiber im Ordner „driver“ oder neben der Anwendung zu suchen.");
        public static string TestHint => Pick("Refresh models to check GitHub Copilot access.", "Modelle aktualisieren, um den Zugriff auf GitHub Copilot zu prüfen.");
    }
}
