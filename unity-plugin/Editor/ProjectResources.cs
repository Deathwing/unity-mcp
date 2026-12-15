#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace UnityMCP
{
    /// <summary>Expose a read-only static string or byte[] method under unity://custom/.</summary>
    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    public sealed class MCPResourceAttribute : Attribute
    {
        public MCPResourceAttribute(string uri) { Uri = uri; }
        public string Uri { get; }
        public string Name { get; set; }
        public string Description { get; set; } = "";
        public string MimeType { get; set; } = "text/plain";
        public bool Enabled { get; set; } = true;
    }

    // Built once per domain on the main thread. No handler executes during listing.
    internal sealed class ProjectResources
    {
        internal const string Prefix = "unity://custom/";
        const int MaxRoutes = 128;
        const int MaxBytes = 256 * 1024;
        static readonly Regex Literal = new Regex(@"\A[A-Za-z0-9_~-][A-Za-z0-9_~.-]{0,63}\z");
        static readonly Regex Variable = new Regex(@"\A\{[A-Za-z_][A-Za-z0-9_]{0,31}\}\z");
        static readonly Regex Mime = new Regex(@"\A[a-zA-Z0-9.+_-]{1,32}/[a-zA-Z0-9.+_-]{1,64}\z");
        static readonly Lazy<ProjectResources> Discovered = new Lazy<ProjectResources>(() =>
            new ProjectResources(TypeCache.GetMethodsWithAttribute<MCPResourceAttribute>()
                .Select(method => (method, method.GetCustomAttribute<MCPResourceAttribute>())), Debug.LogWarning));

        internal static ProjectResources Current => ToolDenylist.IsDisabled("project_resources") ? null : Discovered.Value;

        sealed class Route
        {
            public MCPResourceAttribute Info;
            public string[] Parts;
            public Func<Dictionary<string, string>, object> Handler;
            public string MimeType;
            public bool Conflict;
            public bool Template => Parts.Any(IsVariable);
        }

        readonly List<Route> routes = new List<Route>();

        static bool IsVariable(string part) => part.StartsWith("{", StringComparison.Ordinal);

        static string[] Parse(string uri, bool template)
        {
            if (uri == null || uri.Length > 512 || !uri.StartsWith(Prefix, StringComparison.Ordinal)) return null;
            var parts = uri.Substring(Prefix.Length).Split('/');
            if (parts.Length > 8) return null;
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var part in parts)
            {
                if (Literal.IsMatch(part)) continue;
                if (!template || !Variable.IsMatch(part) || !names.Add(part)) return null;
            }
            return parts;
        }

        static bool Overlap(string[] a, string[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (!IsVariable(a[i]) && !IsVariable(b[i]) && a[i] != b[i]) return false;
            return true;
        }

        internal ProjectResources(IEnumerable<(MethodInfo method, MCPResourceAttribute info)> declarations, Action<string> warn)
        {
            foreach (var (method, info) in declarations)
            {
                if (info == null || !info.Enabled) continue;
                var parts = Parse(info.Uri, true);
                var parameters = method.GetParameters();
                bool binary = method.ReturnType == typeof(byte[]);
                if (parts == null || !method.IsStatic || method.ContainsGenericParameters || (!binary && method.ReturnType != typeof(string))
                    || parameters.Length != 1 || parameters[0].ParameterType != typeof(Dictionary<string, string>)
                    || info.Name?.Length > 128 || info.Description?.Length > 512 || !Mime.IsMatch(info.MimeType ?? ""))
                {
                    warn($"[UnityMCP] Invalid MCPResource route, metadata or signature on {method.DeclaringType}.{method.Name}.");
                    continue;
                }
                if (routes.Count == MaxRoutes)
                {
                    routes.Clear();
                    warn($"[UnityMCP] More than {MaxRoutes} project resources. All project resources disabled.");
                    return;
                }
                routes.Add(new Route
                {
                    Info = info,
                    Parts = parts,
                    MimeType = binary && info.MimeType == "text/plain" ? "application/octet-stream" : info.MimeType,
                    Handler = args => method.Invoke(null, new object[] { args })
                });
            }

            routes.Sort((a, b) => string.CompareOrdinal(a.Info.Uri, b.Info.Uri));
            // Mark every pair before removing anything, including chains of overlaps.
            for (int i = 0; i < routes.Count; i++)
                for (int j = 0; j < i; j++)
                    if (Overlap(routes[i].Parts, routes[j].Parts))
                        routes[i].Conflict = routes[j].Conflict = true;
            foreach (var route in routes.Where(r => r.Conflict))
                warn($"[UnityMCP] Ambiguous resource route disabled: {route.Info.Uri}");
            routes.RemoveAll(r => r.Conflict);
        }

        internal void AppendTo(List<object> resources, List<object> templates)
        {
            foreach (var route in routes)
            {
                var info = route.Info;
                var template = route.Template;
                (template ? templates : resources).Add(new Dictionary<string, object>
                {
                    { template ? "uriTemplate" : "uri", info.Uri },
                    { "name", string.IsNullOrWhiteSpace(info.Name) ? info.Uri.Substring(Prefix.Length) : info.Name },
                    { "description", info.Description ?? "" },
                    { "mimeType", route.MimeType }
                });
            }
        }

        internal bool Contains(string uri)
        {
            var parts = Parse(uri, false);
            return parts != null && routes.Any(r => Overlap(r.Parts, parts));
        }

        internal Dictionary<string, object> Read(string uri)
        {
            var parts = Parse(uri, false);
            var route = parts == null ? null : routes.Find(r => Overlap(r.Parts, parts));
            if (route == null) throw new ArgumentException("Unknown or invalid project resource URI.");

            var args = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < parts.Length; i++)
            {
                var segment = route.Parts[i];
                if (IsVariable(segment)) args.Add(segment.Substring(1, segment.Length - 2), parts[i]);
            }
            object content;
            try { content = route.Handler(args); }
            catch (TargetInvocationException ex)
            {
                throw new InvalidOperationException($"Project resource handler failed ({ex.InnerException?.GetType().Name}).");
            }
            var result = new Dictionary<string, object> { { "uri", uri }, { "mimeType", route.MimeType } };
            if (content is byte[] data && data.Length <= MaxBytes)
                result["blob"] = Convert.ToBase64String(data);
            else if (content is string text && text.Length <= MaxBytes && Encoding.UTF8.GetByteCount(text) <= MaxBytes)
                result["text"] = text;
            else throw new InvalidOperationException($"Return non-null text or binary data of at most {MaxBytes} bytes.");
            return result;
        }
    }
}
#endif
