// ExceptionReport — structured, locale-independent facts about a failure for
// run_command, development-player commands and invoke_member.
//
// The headline is the innermost ACTIONABLE exception: reflection
// (TargetInvocationException) and single-inner AggregateException wrappers are
// stripped, a user wrapper ("build failed", inner) is kept. Runtime and OS
// messages arrive in the OS language and IO messages often carry no path, so
// every entry also has the HResult, its Win32 error code and a stable ioError
// name for common IO failures, plus FileName / ParamName / Exception.Data when
// the exception has them.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;

namespace UnityMCP
{
    internal static class ExceptionReport
    {
        public const int MaxChain = 8;
        private const int MaxDataEntries = 20;
        private const int MaxDataChars = 200;

        /// <summary>Strips TargetInvocationException and single-inner AggregateException wrappers.</summary>
        public static Exception Actionable(Exception ex)
        {
            for (var i = 0; ex != null && i < 64; i++)
            {
                if (ex is TargetInvocationException tie && tie.InnerException != null) { ex = tie.InnerException; continue; }
                if (ex is AggregateException agg && agg.InnerExceptions.Count == 1) { ex = agg.InnerExceptions[0]; continue; }
                break;
            }
            return ex;
        }

        /// <summary>"InvalidOperationException: message".</summary>
        public static string Headline(Exception ex) => ex == null ? "Unknown error" : ex.GetType().Name + ": " + MessageOf(ex);

        /// <summary>
        /// The message, or a note when a custom Message getter throws: a report is
        /// built inside error handlers, where a second throw would lose the reply.
        /// </summary>
        public static string MessageOf(Exception ex)
        {
            try { return ex.Message ?? ""; }
            catch (Exception inner) { return "(message unavailable: its getter threw " + inner.GetType().Name + ")"; }
        }

        public static string StackOf(Exception ex)
        {
            try { return ex.StackTrace; }
            catch { return null; }
        }

        /// <summary>
        /// Adds exceptionType, hResult/hResultHex, win32Error/ioError, fileName,
        /// paramName and data of the actionable exception under
        /// <paramref name="root"/>, and exceptionChain (outer → inner, each with
        /// its own trimmed stack) when more than one exception is involved. The
        /// headline's own stack is left to the caller's stackTrace field.
        /// </summary>
        public static Exception AddTo(Dictionary<string, object> response, Exception root, Func<string, string> mapStack = null, int chainStackLines = 12)
        {
            var actionable = Actionable(root) ?? root;
            if (actionable == null) return null;
            response["exceptionType"] = actionable.GetType().FullName;
            foreach (var kv in Facts(actionable)) response[kv.Key] = kv.Value;
            var chain = Chain(root, actionable, mapStack, chainStackLines);
            if (chain.Count > 1) response["exceptionChain"] = chain;
            return actionable;
        }

        /// <summary>Outer → inner entries {type, message, hResult, …, stackTrace} (the headline entry carries headline:true instead of a stack).</summary>
        public static List<object> Chain(Exception root, Exception headline, Func<string, string> mapStack = null, int stackLines = 12)
        {
            var chain = new List<object>();
            var seen = new HashSet<Exception>();
            for (var ex = root; ex != null; ex = ex.InnerException)
            {
                if (!seen.Add(ex)) break;
                if (chain.Count >= MaxChain)
                {
                    chain.Add(new Dictionary<string, object> { { "$truncated", "max chain" }, { "next", ex.GetType().FullName } });
                    break;
                }
                var entry = Entry(ex, ReferenceEquals(ex, headline) ? 0 : stackLines, mapStack);
                if (ReferenceEquals(ex, headline)) entry["headline"] = true;
                chain.Add(entry);
                if (ex is AggregateException agg && agg.InnerExceptions.Count > 1)
                {
                    var inners = new List<object>();
                    foreach (var inner in agg.InnerExceptions)
                    {
                        if (inners.Count >= MaxChain) { inners.Add(new Dictionary<string, object> { { "$truncated", "max elements" }, { "omitted", (long)(agg.InnerExceptions.Count - MaxChain) } }); break; }
                        inners.Add(Entry(Actionable(inner) ?? inner, stackLines, mapStack));
                    }
                    entry["innerExceptions"] = inners;
                    break;
                }
            }
            return chain;
        }

        /// <summary>One exception: {type, message, hResult, hResultHex, win32Error?, ioError?, fileName?, paramName?, data?, stackTrace?}.</summary>
        public static Dictionary<string, object> Entry(Exception ex, int stackLines = 12, Func<string, string> mapStack = null)
        {
            var d = new Dictionary<string, object>
            {
                { "type", ex.GetType().FullName },
                { "message", MessageOf(ex) }
            };
            foreach (var kv in Facts(ex)) d[kv.Key] = kv.Value;
            if (stackLines > 0)
            {
                var stack = TrimStack(StackOf(ex), stackLines);
                if (stack != null) d["stackTrace"] = mapStack != null ? mapStack(stack) : stack;
            }
            return d;
        }

        /// <summary>The locale-independent facts of one exception (no type / message / stack).</summary>
        public static Dictionary<string, object> Facts(Exception ex)
        {
            var d = new Dictionary<string, object>();
            var hr = ex.HResult;
            d["hResult"] = (long)hr;
            d["hResultHex"] = "0x" + hr.ToString("X8", CultureInfo.InvariantCulture);
            var win32 = Win32Error(hr);
            if (win32.HasValue)
            {
                d["win32Error"] = (long)win32.Value;
                var io = IoErrorName(win32.Value);
                if (io != null) d["ioError"] = io;
            }
            var file = FileNameOf(ex);
            if (!string.IsNullOrEmpty(file)) d["fileName"] = file;
            if (ex is ArgumentException ae && !string.IsNullOrEmpty(ae.ParamName)) d["paramName"] = ae.ParamName;
            var data = DataOf(ex);
            if (data != null) d["data"] = data;
            return d;
        }

        /// <summary>The Win32 error code of a FACILITY_WIN32 HResult (0x8007xxxx), else null.</summary>
        public static int? Win32Error(int hResult) => ((hResult >> 16) & 0x1FFF) == 7 ? hResult & 0xFFFF : (int?)null;

        /// <summary>A stable name for common Win32 IO error codes, else null.</summary>
        public static string IoErrorName(int win32Error)
        {
            switch (win32Error)
            {
                case 2: case 3: return "not_found";
                case 5: return "access_denied";
                case 32: return "sharing_violation";
                case 33: return "lock_violation";
                case 39: case 112: return "disk_full";
                case 80: case 183: return "already_exists";
                case 145: return "dir_not_empty";
                case 206: return "path_too_long";
                case 1175: return "replace_remove_failed";
                case 1176: case 1177: return "replace_move_failed";
                case 1224: return "user_mapped_file";
                default: return null;
            }
        }

        private static string FileNameOf(Exception ex)
        {
            switch (ex)
            {
                case FileNotFoundException fnf: return fnf.FileName;
                case FileLoadException fl: return fl.FileName;
                case BadImageFormatException bif: return bif.FileName;
                default: return null;
            }
        }

        private static Dictionary<string, object> DataOf(Exception ex)
        {
            try
            {
                if (ex.Data == null || ex.Data.Count == 0) return null;
                var d = new Dictionary<string, object>();
                foreach (DictionaryEntry e in ex.Data)
                {
                    if (d.Count >= MaxDataEntries) { d["…"] = (ex.Data.Count - MaxDataEntries).ToString(CultureInfo.InvariantCulture) + " more"; break; }
                    var key = Cap(Convert.ToString(e.Key, CultureInfo.InvariantCulture) ?? "null");
                    d[key] = Cap(Convert.ToString(e.Value, CultureInfo.InvariantCulture));
                }
                return d;
            }
            catch
            {
                return null;
            }
        }

        private static string Cap(string s) => s == null ? null : s.Length <= MaxDataChars ? s : s.Substring(0, MaxDataChars) + "…";

        /// <summary>The first <paramref name="lines"/> lines of a stack trace (null when empty).</summary>
        public static string TrimStack(string stack, int lines)
        {
            if (string.IsNullOrEmpty(stack)) return null;
            var parts = stack.Replace("\r\n", "\n").Split('\n');
            var keep = Math.Min(lines, parts.Length);
            var text = string.Join("\n", parts, 0, keep).TrimEnd();
            if (parts.Length > keep) text += "\n   … " + (parts.Length - keep).ToString(CultureInfo.InvariantCulture) + " more frames";
            return text.Length == 0 ? null : text;
        }
    }
}
