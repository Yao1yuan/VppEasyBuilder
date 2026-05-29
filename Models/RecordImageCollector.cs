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

        /// <summary>The raw, un-annotated image pixels.</summary>
        public ICogImage Image => Record?.Content as ICogImage;

        public CogRecordImage(string path, string annotation, ICogRecord record)
        {
            Path = path ?? "";
            Annotation = annotation ?? "";
            Record = record;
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

            return sink;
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
