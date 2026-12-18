using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using static VppEasyBuilder.UiText;

namespace VppEasyBuilder
{
    /// <summary>
    /// One proposal from the driver's vpp_plan_change: a Blob area filter, or a single setting
    /// (Blob hard threshold, PMAlign accept threshold, Caliper contrast threshold). The driver
    /// validates and stages it; this class shows it, checks the trial files and replaces the project.
    /// </summary>
    internal sealed class ReviewedProposal : IDisposable
    {
        internal static readonly string[] Kinds = { "blob_area", "blob_threshold", "pmalign_accept", "caliper_contrast" };
        private readonly string source;
        private readonly JObject plan;
        private string? candidate;
        private JObject? report;
        internal bool Staged => report != null;
        internal string RunId => (string)report!["after"]!["run_id"]!;
        internal string Kind => (string)plan["kind"]!;
        private bool IsArea => Kind == "blob_area";

        internal ReviewedProposal(string file, string revision, JObject proposal)
        {
            source = Path.GetFullPath(file);
            plan = (JObject)proposal.DeepClone();
            string? kind = (string?)plan["kind"];
            bool shape = kind == "blob_area"
                ? plan["before"]?["area_measures"] is JArray && plan["after"]?["minimum_area"] != null
                : Array.IndexOf(Kinds, kind) > 0 && plan["before"]?["path"] != null && plan["before"]?["value"] != null
                    && plan["after"]?["value"] != null && (string?)plan["after"]?["path"] == (string?)plan["before"]?["path"];
            if (!shape || (string?)plan["request"]?["revision"] != revision || string.IsNullOrEmpty(revision)
                || plan["affected_bindings"] is not JArray)
                throw new InvalidDataException(Pick("Invalid or outdated proposal.", "Ungültiger oder veralteter Vorschlag."));
        }

        /// <summary>What the offline trial covers, for the review panel.</summary>
        internal string TrialScope => Kind switch
        {
            "pmalign_accept" => Pick("May change the pose used downstream. The trial runs only a PMAlign copy on its saved image, not the job.",
                "Kann die nachfolgend verwendete Lage ändern. Der Probelauf prüft nur eine PMAlign-Kopie mit dem gespeicherten Bild, nicht den Job."),
            "caliper_contrast" => Pick("May change downstream measurements. The trial runs only a Caliper copy on its saved image, not the job.",
                "Kann nachfolgende Messungen ändern. Der Probelauf prüft nur eine Caliper-Kopie mit dem gespeicherten Bild, nicht den Job."),
            _ => Pick("May change downstream decisions. The trial runs only the saved Blob image, not the job.",
                "Kann Folgeentscheidungen ändern. Der Probelauf prüft nur das gespeicherte Blob-Bild, nicht den Job.")
        };

        internal static string Fingerprint(string file)
        {
            using var stream = File.OpenRead(file);
            using var hash = SHA256.Create();
            return BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }

        private static string Number(JToken? value)
        {
            double n = value?.Value<double>() ?? throw new InvalidDataException("Missing measurement.");
            if (n == double.MaxValue) return Pick("no limit", "unbegrenzt");
            return n.ToString("R", CultureInfo.GetCultureInfo(German ? "de-DE" : "en-US"));
        }

        internal string Summary()
        {
            var req = plan["request"]!;
            var bindings = (JArray)plan["affected_bindings"]!;
            var destinations = bindings.Take(5).Select(b => $"{b["destination_id"]}.{b["destination_path"]}");
            string affected = bindings.Count == 0 ? "0" : string.Join(", ", destinations) + (bindings.Count > 5 ? " …" : "");
            if (!IsArea)
            {
                var before = plan["before"]!;
                var context = before["context"] as JObject;
                string conditions = context == null ? "" : string.Join(" · ", context.Properties()
                    .Where(p => p.Value.Type != JTokenType.Null).Select(p => $"{p.Name}: {Value(p.Value)}"));
                return $"{plan["tool_name"]} ({req["tool_id"]})\n"
                    + $"{before["path"]}: {Value(before["value"])} → {Value(plan["after"]!["value"])}\n"
                    + (conditions.Length > 0 ? conditions + "\n" : "")
                    + $"{Pick("Downstream bindings", "Abhängige Verknüpfungen")}: {affected}";
            }
            var old = plan["before"]!["area_measures"]!.First;
            var limit = plan["after"]!;
            var bounds = (string?)old?["mode"] == "Filter"
                ? $"{Number(old!["low"])} … {Number(old["high"])}"
                : Pick("no area filter", "kein Flächenfilter");
            string comparison = (string?)req["comparison"] == "gt" ? ">" : "≥";
            return $"{plan["tool_name"]} ({req["tool_id"]}) · {Pick("Space", "Koordinatensystem")}: {req["selected_space"]}\n"
                + $"{Pick("Before", "Bisher")}: {bounds}\n"
                + $"{Pick("Area", "Fläche")} {comparison} {Number(req["minimum_area"])} · {Pick("Upper limit", "Obergrenze")}: {Number(limit["high"])}\n"
                + $"{Pick("Downstream bindings", "Abhängige Verknüpfungen")}: {affected}";
        }

        // Numbers in the UI culture; booleans and enum names as sent.
        private static string Value(JToken? value) =>
            value?.Type is JTokenType.Float or JTokenType.Integer ? Number(value) : value?.ToString() ?? "";

        internal string Results()
        {
            if (report == null) throw new InvalidOperationException("No verification result.");
            string Values(JToken run)
            {
                var m = run["measurements"]!;
                string label, values;
                if (m["blobs"] is JArray blobs)
                {
                    label = "Blobs";
                    values = string.Join("; ", blobs.Take(12).Select(b => Number(b["area"])));
                }
                else
                {
                    label = Kind == "caliper_contrast" ? Pick("edges, score", "Kanten, Bewertung") : Pick("matches, score", "Treffer, Bewertung");
                    values = string.Join("; ", m["results"]!.Take(12).Select(r => Number(Math.Round(r["score"]!.Value<double>(), 3))));
                }
                var message = (string?)run["message"];
                return $"{run["result"]} · {m["count"]} {label}: {values}" + ((int)m["count"]! > 12 ? " …" : "")
                    + (string.IsNullOrWhiteSpace(message) ? "" : "\n" + message);
            }
            return $"{Pick("Before", "Vorher")}: {Values(report["before"]!)}\n"
                + $"{Pick("After", "Nachher")}: {Values(report["after"]!)}\n"
                + $"{Pick("Trial", "Probelauf")}: {RunId}";
        }

        internal async Task StageAsync(string driver)
        {
            if (candidate != null) throw new InvalidOperationException("Trial already staged.");
            candidate = Path.Combine(Path.GetDirectoryName(source)!, ".vpp-review-" + Guid.NewGuid().ToString("N") + ".vpp");
            using var worker = new Process { StartInfo = CopilotCli.StartInfo(driver, "--stage") };
            worker.Start();
            var stdout = worker.StandardOutput.ReadToEndAsync();
            var stderr = worker.StandardError.ReadToEndAsync();
            try
            {
                using (var writer = new StreamWriter(worker.StandardInput.BaseStream, new UTF8Encoding(false)))
                    await writer.WriteLineAsync(JsonConvert.SerializeObject(new { source, candidate, plan }));
                if (!await Task.Run(() => worker.WaitForExit(90000)))
                    throw new TimeoutException(Pick("Offline trial timed out.", "Zeitüberschreitung beim Probelauf."));
                var output = await stdout;
                var errors = await stderr;
                if (worker.ExitCode != 0) throw new InvalidOperationException(errors.Trim());
                var result = JObject.Parse(output);
                if ((string?)result["kind"] != Kind || (string?)result["revision"] != (string?)plan["request"]!["revision"] ||
                    (string?)result["staged_revision"] != Fingerprint(candidate) ||
                    (string?)result["record_revision"] != Fingerprint(candidate + ".record"))
                    throw new InvalidDataException(Pick("Trial files do not match.", "Die Prüfdateien stimmen nicht überein."));
                foreach (string phase in new[] { "before", "after" })
                {
                    var run = result[phase];
                    if ((bool?)run?["completed"] != true || (string?)run["result"] is not ("Accept" or "Warning" or "Reject") ||
                        !Guid.TryParse((string?)run["run_id"], out _) || (string?)run["exception"] != null ||
                        (run["measurements"]?[IsArea || Kind == "blob_threshold" ? "blobs" : "results"] is not JArray))
                        throw new InvalidDataException(Pick("Incomplete trial result.", "Unvollständiges Prüfergebnis."));
                }
                report = result;
            }
            finally
            {
                if (!worker.HasExited) { worker.Kill(); worker.WaitForExit(); }
            }
        }

        internal string EvidenceFile()
        {
            var file = candidate + ".record";
            if (!Staged || Fingerprint(file) != (string?)report!["record_revision"])
                throw new InvalidDataException(Pick("Run record changed.", "Der Ergebnisdatensatz wurde geändert."));
            return file;
        }

        internal UndoChange Commit()
        {
            if (candidate == null || report == null) throw new InvalidOperationException("No verified trial.");
            return Replace(source, (string)report["revision"]!, candidate, (string)report["staged_revision"]!);
        }

        internal static UndoChange Replace(string project, string revision, string staged, string stagedRevision)
        {
            string backup = project + "." + Guid.NewGuid().ToString("N") + ".bak";
            if (Fingerprint(staged) != stagedRevision || Fingerprint(project) != revision)
                throw new IOException(Pick("File changed. Reload and review again.", "Datei geändert. Neu laden und erneut prüfen."));
            File.Replace(staged, project, backup);
            // An external editor could have replaced the file between the check and Replace.
            if (Fingerprint(backup) != revision)
            {
                if (Fingerprint(project) == stagedRevision)
                    File.Replace(backup, project, null);
                throw new IOException(Pick("Concurrent edit detected. Check the project.", "Gleichzeitige Änderung erkannt. Projekt prüfen."));
            }
            return new UndoChange(project, backup, revision, stagedRevision);
        }

        public void Dispose()
        {
            if (candidate == null) return;
            File.Delete(candidate + ".record");
            File.Delete(candidate);
            candidate = null;
            report = null;
        }
    }

    internal sealed class UndoChange
    {
        internal string Backup { get; }
        private readonly string project, previous, committed;

        internal UndoChange(string file, string backup, string previousRevision, string committedRevision)
        {
            project = file;
            Backup = backup;
            previous = previousRevision;
            committed = committedRevision;
        }

        internal void Restore(string file)
        {
            if (!string.Equals(Path.GetFullPath(file), project, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(Pick("Different project.", "Anderes Projekt."));
            var replaced = ReviewedProposal.Replace(project, committed, Backup, previous);
            File.Delete(replaced.Backup);
        }
    }
}
