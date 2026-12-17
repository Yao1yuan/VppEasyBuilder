using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Cognex.VisionPro;
using Cognex.VisionPro.QuickBuild;

namespace VppEasyBuilder
{
    /// <summary>
    /// One image node discovered while walking an ICogRecord (run-record) tree.
    /// <see cref="Path"/> is the dotted RecordKey path (e.g. "CogToolBlock1.OutputImage"),
    /// matching the way VisionPro's own record dropdowns address nodes.
    /// </summary>
    public sealed class CogRecordImage
    {
        public string Path { get; }
        public string Annotation { get; }

        /// <summary>
        /// The record node whose Content is the image. Kept (rather than just the bare
        /// ICogImage) so it can be handed to a CogRecordDisplay, which composites the image
        /// together with its graphic subrecords (blob boundaries, calipers, fixtures, ...).
        /// </summary>
        public ICogRecord Record { get; }

        /// <summary>The raw, un-annotated image pixels (from the record, or a direct property pull).</summary>
        public ICogImage Image => (Record?.Content as ICogImage) ?? _directImage;

        private readonly ICogImage _directImage;

        public CogRecordImage(string path, string annotation, ICogRecord record)
        {
            Path = path ?? "";
            Annotation = annotation ?? "";
            Record = record;
        }

        /// <summary>
        /// Image pulled straight off a tool property (e.g. CogInputImageTool.InputImage) rather than
        /// from a run-record tree. Has no ICogRecord, so it renders as the raw image (no graphics
        /// overlay) — used as a fallback when last-run-record image recording is disabled on the tool.
        /// </summary>
        public CogRecordImage(string path, string annotation, ICogImage image)
        {
            Path = path ?? "";
            Annotation = annotation ?? "";
            Record = null;
            _directImage = image;
        }

        /// <summary>Text shown in the dropdown.</summary>
        public string Display => string.IsNullOrEmpty(Annotation) ? Path : $"{Path}  —  {Annotation}";

        public override string ToString() => Display;
    }

    /// <summary>
    /// Walks the run-record tree (<see cref="ICogTool.CreateLastRunRecord"/>) of every
    /// top-level tool in a loaded VPP and collects all nodes whose Content is an ICogImage.
    /// Pure read-only traversal — never mutates the VPP.
    /// </summary>
    public static class RecordImageCollector
    {
        public static List<CogRecordImage> FromTrial(object evidence, string runId)
        {
            var records = new List<CogRecordImage>();
            if (evidence is ICogRecord root) Walk(root, runId, records);
            else if (evidence is ICogImage image)
                records.Add(new CogRecordImage(runId, UiText.Pick("Raw", "Original"), image));
            if (records.Count == 0)
                throw new InvalidOperationException(UiText.Pick("No trial image available.", "Kein Bild für den Probelauf verfügbar."));
            if (records[0].Record != null)
                records.Add(new CogRecordImage(records[0].Path, UiText.Pick("Raw", "Original"), records[0].Image));
            return records;
        }

        public static List<CogRecordImage> Collect(object vppRoot)
        {
            var sink = new List<CogRecordImage>();
            if (vppRoot == null) return sink;

            var roots = new List<KeyValuePair<string, ICogTool>>(RootTools(vppRoot));
            bool prefixWithLabel = roots.Count > 1;

            foreach (var entry in roots)
            {
                ICogRecord record;
                try
                {
                    // Reflects the tool's last-run state; throws / returns null if never run.
                    record = entry.Value.CreateLastRunRecord();
                }
                catch
                {
                    continue;
                }
                if (record == null) continue;

                string seed = prefixWithLabel ? entry.Key : "";
                Walk(record, seed, sink);
            }

            // Fallback: when the run-record tree yielded nothing (record image recording is off, as in
            // QuickBuild jobs that only keep the InputImage on the CogInputImageTool), pull live images
            // straight off the tools' image properties. Loses graphic overlays but reliably shows pixels.
            if (sink.Count == 0)
            {
                foreach (var entry in roots)
                    ScanToolImages(entry.Key, entry.Value, sink, 0);
            }

            return sink;
        }

        /// <summary>
        /// Recursively pulls every <see cref="ICogImage"/>-typed property (InputImage, OutputImage, …)
        /// off a tool and its children (ToolGroup/ToolBlock <c>Tools</c>). Reflection-based so it works
        /// for any container type without a hard assembly dependency. Depth-guarded; de-dups by image.
        /// </summary>
        private static void ScanToolImages(string path, object tool, List<CogRecordImage> sink, int depth)
        {
            if (tool == null || depth > 8) return;

            foreach (PropertyInfo p in tool.GetType().GetProperties())
            {
                if (!p.CanRead || p.GetIndexParameters().Length > 0) continue;
                if (!typeof(ICogImage).IsAssignableFrom(p.PropertyType)) continue;

                ICogImage img = null;
                try { img = p.GetValue(tool) as ICogImage; } catch { /* some props throw if not run */ }
                if (img == null) continue;
                if (sink.Exists(r => ReferenceEquals(r.Image, img))) continue;

                sink.Add(new CogRecordImage($"{path}.{p.Name}", "", img));
            }

            foreach (KeyValuePair<string, object> child in ChildTools(tool))
                ScanToolImages(child.Key, child.Value, sink, depth + 1);
        }

        /// <summary>
        /// Yields child tools of a ToolGroup/ToolBlock. Tries a "Tools" collection first, then any
        /// CogToolCollection-typed property; enumerates it via IEnumerable, or — for Cognex
        /// collections that only expose Count + an indexer — by integer index.
        /// </summary>
        private static IEnumerable<KeyValuePair<string, object>> ChildTools(object tool)
        {
            object collection = ReadProp(tool, "Tools");
            if (collection == null)
            {
                // Fall back to the first property whose type name looks like a tool collection.
                foreach (PropertyInfo p in tool.GetType().GetProperties())
                {
                    if (p.GetIndexParameters().Length > 0) continue;
                    if (p.PropertyType.Name.IndexOf("ToolCollection", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    collection = ReadProp(tool, p.Name);
                    if (collection != null) break;
                }
            }
            if (collection == null) yield break;

            foreach (object item in Enumerate(collection))
            {
                if (item is ICogTool || (item != null && item.GetType().GetProperty("RunStatus") != null))
                    yield return new KeyValuePair<string, object>(ChildName(item), item);
            }
        }

        private static object ReadProp(object obj, string name)
        {
            PropertyInfo p = obj.GetType().GetProperty(name);
            if (p == null || p.GetIndexParameters().Length > 0) return null;
            try { return p.GetValue(obj); } catch { return null; }
        }

        /// <summary>Enumerates a collection via IEnumerable, or via Count + an int indexer.</summary>
        private static IEnumerable<object> Enumerate(object collection)
        {
            if (collection is IEnumerable en)
            {
                foreach (object item in en) yield return item;
                yield break;
            }

            PropertyInfo countProp = collection.GetType().GetProperty("Count", typeof(int));
            PropertyInfo indexer = collection.GetType().GetProperty("Item", new[] { typeof(int) });
            if (countProp == null || indexer == null) yield break;

            int count;
            try { count = (int)countProp.GetValue(collection); } catch { yield break; }
            for (int i = 0; i < count; i++)
            {
                object item = null;
                try { item = indexer.GetValue(collection, new object[] { i }); } catch { }
                if (item != null) yield return item;
            }
        }

        private static string ChildName(object tool)
        {
            try
            {
                PropertyInfo prop = tool.GetType().GetProperty("Name", typeof(string));
                if (prop != null && prop.CanRead)
                {
                    string value = prop.GetValue(tool) as string;
                    if (!string.IsNullOrEmpty(value)) return value;
                }
            }
            catch { }
            return tool.GetType().Name;
        }

        /// <summary>Yields each top-level tool together with a human label (job/tool name).</summary>
        private static IEnumerable<KeyValuePair<string, ICogTool>> RootTools(object root)
        {
            if (root is CogJobManager mgr)
            {
                for (int i = 0; i < mgr.JobCount; i++)
                {
                    CogJob job = mgr.Job(i);
                    ICogTool tool = job?.VisionTool;
                    if (tool != null)
                    {
                        string label = string.IsNullOrEmpty(job.Name) ? $"Job{i}" : job.Name;
                        yield return new KeyValuePair<string, ICogTool>(label, tool);
                    }
                }
            }
            else if (root is CogJob singleJob)
            {
                if (singleJob.VisionTool != null)
                {
                    string label = string.IsNullOrEmpty(singleJob.Name) ? "Job" : singleJob.Name;
                    yield return new KeyValuePair<string, ICogTool>(label, singleJob.VisionTool);
                }
            }
            else if (root is ICogTool tool)
            {
                yield return new KeyValuePair<string, ICogTool>(NameOf(tool), tool);
            }
        }

        private static void Walk(ICogRecord record, string prefix, List<CogRecordImage> sink)
        {
            if (record == null) return;

            string key = record.RecordKey ?? "";
            string path = string.IsNullOrEmpty(prefix)
                ? key
                : (string.IsNullOrEmpty(key) ? prefix : prefix + "." + key);

            if (record.Content is ICogImage)
            {
                sink.Add(new CogRecordImage(path, record.Annotation, record));
            }

            ICogRecords subs = record.SubRecords;
            if (subs != null)
            {
                foreach (object child in subs)
                {
                    if (child is ICogRecord childRecord)
                    {
                        Walk(childRecord, path, sink);
                    }
                }
            }
        }

        /// <summary>
        /// Reads a public string "Name" property if the tool exposes one (CogToolBase does);
        /// falls back to the runtime type name. Avoids assuming Name is on the ICogTool interface.
        /// </summary>
        private static string NameOf(ICogTool tool)
        {
            try
            {
                PropertyInfo prop = tool.GetType().GetProperty("Name", typeof(string));
                if (prop != null && prop.CanRead)
                {
                    string value = prop.GetValue(tool) as string;
                    if (!string.IsNullOrEmpty(value)) return value;
                }
            }
            catch
            {
                // ignore and fall through to type name
            }
            return tool.GetType().Name;
        }
    }
}
