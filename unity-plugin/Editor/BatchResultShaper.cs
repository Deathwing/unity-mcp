// BatchResultShaper — pure shaping of the REPORTED copy of each op's result
// inside a `batch`: optional `resultFields` projection, a per-op size cap
// (16 KiB) and an aggregate cap (256 KiB) measured in serialized UTF-8 bytes.
// References always resolve against the FULL result; only the echoed copy is
// projected/truncated here.

#if UNITY_EDITOR

using System.Collections.Generic;
using System.Text;

namespace UnityMCP
{
    internal sealed class ShapedResult
    {
        /// <summary>What goes into the batch response for this op.</summary>
        public object Reported;
        public bool Truncated;
        /// <summary>Serialized size of <see cref="Reported"/> (what was added to the aggregate).</summary>
        public int Bytes;
    }

    internal static class BatchResultShaper
    {
        public const int PerOpLimitBytes = 16 * 1024;
        public const int AggregateLimitBytes = 256 * 1024;
        public const int PreviewChars = 512;

        public static string Serialize(object value) => MiniJSON.Serialize(value);

        public static int MeasureBytes(string json) => json == null ? 0 : Encoding.UTF8.GetByteCount(json);

        public static int MeasureBytes(object value) => MeasureBytes(Serialize(value));

        /// <summary>{resultTruncated:true, preview:&lt;first 512 chars&gt;, bytes, reason}</summary>
        public static Dictionary<string, object> TruncationMarker(string json, int bytes, string reason)
        {
            json = json ?? "";
            return new Dictionary<string, object>
            {
                { "resultTruncated", true },
                { "preview", json.Length > PreviewChars ? json.Substring(0, PreviewChars) : json },
                { "bytes", bytes },
                { "reason", reason }
            };
        }

        /// <summary>
        /// Keeps only the listed result paths, keyed by the path string as
        /// given. A malformed or missing path never fails the op — it is
        /// listed under `invalidResultFields` in the projection.
        /// </summary>
        public static Dictionary<string, object> Project(object fullResult, IList<object> fieldPaths)
        {
            var projection = new Dictionary<string, object>();
            var invalid = new List<object>();
            if (fieldPaths != null)
            {
                foreach (var raw in fieldPaths)
                {
                    var path = raw as string;
                    if (string.IsNullOrEmpty(path))
                    {
                        invalid.Add(raw == null ? "" : raw.ToString());
                        continue;
                    }
                    if (fullResult == null ||
                        !BatchReferenceResolver.TryParsePath(path, out var segments, out _) ||
                        !BatchReferenceResolver.TrySelect(fullResult, segments, out var value))
                    {
                        invalid.Add(path);
                        continue;
                    }
                    projection[path] = BatchReferenceResolver.CloneJson(value);
                }
            }
            if (invalid.Count > 0) projection["invalidResultFields"] = invalid;
            return projection;
        }

        /// <summary>
        /// Projects (when <paramref name="fieldPaths"/> is given), then applies
        /// the per-op cap and the aggregate cap. <paramref name="aggregateBytes"/>
        /// is the running total of reported bytes across the batch and is
        /// advanced by the size of what this call reports.
        /// </summary>
        public static ShapedResult Shape(object fullResult, IList<object> fieldPaths, ref long aggregateBytes,
            int perOpLimit = PerOpLimitBytes, int aggregateLimit = AggregateLimitBytes)
        {
            object reported = fieldPaths != null ? Project(fullResult, fieldPaths) : fullResult;
            var json = Serialize(reported);
            var bytes = MeasureBytes(json);
            var truncated = false;

            if (bytes > perOpLimit)
            {
                reported = TruncationMarker(json, bytes, "per_op_limit");
                truncated = true;
                var markerJson = Serialize(reported);
                bytes = MeasureBytes(markerJson);
            }

            if (aggregateBytes + bytes > aggregateLimit)
            {
                if (!truncated)
                {
                    reported = TruncationMarker(json, bytes, "aggregate_limit");
                    truncated = true;
                }
                else if (reported is Dictionary<string, object> marker)
                {
                    marker["reason"] = "aggregate_limit";
                }
                bytes = MeasureBytes(reported);
            }

            aggregateBytes += bytes;
            return new ShapedResult { Reported = reported, Truncated = truncated, Bytes = bytes };
        }
    }
}

#endif
