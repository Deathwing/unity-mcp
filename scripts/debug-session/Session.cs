using System;
using System.Collections.Generic;
using Stopwatch = System.Diagnostics.Stopwatch;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Web.Script.Serialization;
using Mono.Debugger.Soft;

// Runs outside Unity so resume and detach work while the managed Editor is suspended.
internal static class Session
{
    public sealed class Condition
    {
        public string local { get; set; }
        public string op { get; set; }
        public object value { get; set; }
    }

    public sealed class Point
    {
        public string file { get; set; }
        public int line { get; set; }
        public string[] locals { get; set; }
        public Condition condition { get; set; }
        public bool pause { get; set; }
    }

    public sealed class Config
    {
        public int port { get; set; }
        public string project { get; set; }
        public int durationMs { get; set; }
        public int pauseMs { get; set; }
        public int stackDepth { get; set; }
        public Point[] breakpoints { get; set; }
        public string exceptionType { get; set; }
        public bool includeCaught { get; set; }
    }

    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly Dictionary<int, Point> Points = new Dictionary<int, Point>();
    private static volatile bool stopping;
    private static volatile bool resumeRequested;
    private static VirtualMachine vm;
    private static Config config;
    private static int hits;
    private static int examined;
    private static bool disconnected;

    private static void Emit(object row)
    {
        Console.WriteLine(Json.Serialize(row));
        Console.Out.Flush();
    }

    private static void ReadCommands()
    {
        try
        {
            string line;
            while ((line = Console.ReadLine()) != null)
            {
                if (line == "resume") resumeRequested = true;
                if (line == "stop") break;
            }
        }
        finally { stopping = true; }
    }

    private static bool SameFile(string source, string file)
    {
        if (String.IsNullOrEmpty(source)) return false;
        var path = Path.IsPathRooted(source) ? source : Path.Combine(config.project, source);
        return String.Equals(Path.GetFullPath(path), file, StringComparison.OrdinalIgnoreCase);
    }

    private static void Bind(Point point)
    {
        var file = Path.GetFullPath(Path.Combine(config.project, point.file));
        var types = vm.GetTypesForSourceFile(Path.GetFileName(file), true);
        if (types.Count == 0) types = vm.GetTypesForSourceFile(file, true);
        int bound = 0;
        foreach (var type in types)
        {
            foreach (var method in type.GetMethods())
            {
                var location = method.Locations.FirstOrDefault(loc => loc.LineNumber == point.line && SameFile(loc.SourceFile, file));
                if (location == null) continue;
                var request = vm.CreateBreakpointRequest(location);
                request.Enable();
                Points.Add(request.GetId(), point);
                bound++;
            }
        }
        if (bound == 0)
            throw new InvalidOperationException("No loaded sequence point matches " + point.file + " line " + point.line +
                ". Load the script, enable Debug code optimization, and select an executable source line.");
    }

    // Read debugger mirrors only. Target code, property getters and ToString are never invoked.
    private static object ReadLocal(StackFrame frame, string name, out bool scalar)
    {
        scalar = false;
        try
        {
            Value value;
            var local = frame.GetVisibleVariableByName(name);
            if (local != null) value = frame.GetValue(local);
            else
            {
                var argument = frame.Method.GetParameters().FirstOrDefault(p => p.Name == name);
                if (argument == null) return new { unavailable = "out of scope or optimized away" };
                value = frame.GetValue(argument);
            }
            if (value is StringMirror)
            {
                var str = (StringMirror)value;
                if (str.Length > 512) return new { type = "System.String", length = str.Length, truncated = true };
                scalar = true;
                return str.Value;
            }
            if (value == null || value is PrimitiveValue)
            {
                scalar = true;
                return value == null ? null : ((PrimitiveValue)value).Value;
            }
            var obj = value as ObjectMirror;
            var structure = value as StructMirror;
            return new { type = obj != null ? obj.Type.FullName : structure != null ? structure.Type.FullName : value.GetType().Name };
        }
        catch (Exception ex) { return new { unavailable = ex.Message }; }
    }

    private static bool IsNumeric(object value)
    {
        return value != null && Type.GetTypeCode(value.GetType()) >= TypeCode.SByte &&
            Type.GetTypeCode(value.GetType()) <= TypeCode.Decimal;
    }

    private static bool Matches(Condition condition, object value)
    {
        if (IsNumeric(value) && IsNumeric(condition.value))
        {
            // Decimal preserves 64-bit integer equality. Use IEEE comparisons for floating point.
            int order;
            if (value is float || value is double || condition.value is float || condition.value is double)
                order = Convert.ToDouble(value).CompareTo(Convert.ToDouble(condition.value));
            else order = Convert.ToDecimal(value).CompareTo(Convert.ToDecimal(condition.value));
            switch (condition.op)
            {
                case "eq": return order == 0;
                case "ne": return order != 0;
                case "gt": return order > 0;
                case "ge": return order >= 0;
                case "lt": return order < 0;
                case "le": return order <= 0;
            }
        }
        bool equal = Equals(value, condition.value);
        return condition.op == "eq" ? equal : condition.op == "ne" && !equal;
    }

    private static bool Capture(Event ev)
    {
        Point point = null;
        var exception = ev as ExceptionEvent;
        if (exception == null && (!(ev is BreakpointEvent) || ev.Request == null || !Points.TryGetValue(ev.Request.GetId(), out point)))
            return false;
        if (++examined > 2048) throw new InvalidOperationException("Reached the limit of 2048 inspected debugger events.");
        var frames = ev.Thread.GetFrames();
        if (frames.Length == 0) throw new InvalidOperationException("The suspended thread has no managed frames.");
        var selected = new Dictionary<string, object>();
        if (point != null)
        {
            if (point.condition != null)
            {
                bool scalar;
                var value = ReadLocal(frames[0], point.condition.local, out scalar);
                if (!scalar) throw new InvalidOperationException("Condition local '" + point.condition.local + "' is unavailable or has no supported scalar value.");
                if (!Matches(point.condition, value)) return false;
            }
            foreach (var name in point.locals)
            {
                bool scalar;
                selected[name] = ReadLocal(frames[0], name, out scalar);
            }
        }
        Emit(new {
            kind = "hit", index = ++hits, elapsedMs = Clock.ElapsedMilliseconds,
            reason = exception == null ? "breakpoint" : "exception",
            exceptionType = exception == null ? null : exception.Exception.Type.FullName,
            file = point == null ? null : point.file, line = point == null ? (int?)null : point.line,
            thread = ev.Thread.Name, locals = selected,
            stack = frames.Take(config.stackDepth).Select(f => new { method = f.Method.FullName, file = f.FileName, line = f.LineNumber }).ToArray()
        });
        return point != null && point.pause;
    }

    private static void Run()
    {
        vm = VirtualMachineManager.Connect(new IPEndPoint(IPAddress.Loopback, config.port));
        foreach (var point in config.breakpoints) Bind(point);
        if (config.exceptionType != null)
        {
            var matches = vm.GetTypes(config.exceptionType, false);
            if (matches.Count != 1) throw new InvalidOperationException("Expected one loaded exception type named " + config.exceptionType + ".");
            var request = vm.CreateExceptionRequest(matches[0], config.includeCaught, true);
            request.Enable();
        }
        Emit(new { kind = "ready", boundLocations = Points.Count });
        while (!stopping && Clock.ElapsedMilliseconds < config.durationMs && hits < 100)
        {
            var set = vm.GetNextEventSet(100);
            if (set == null) continue;
            bool pause = false;
            try
            {
                foreach (var ev in set.Events)
                {
                    if (ev is VMDeathEvent || ev is VMDisconnectEvent) { disconnected = true; return; }
                    pause |= Capture(ev);
                }
                if (pause && set.SuspendPolicy != SuspendPolicy.None)
                {
                    resumeRequested = false;
                    Emit(new { kind = "paused", hit = hits });
                    var end = Math.Min(Clock.ElapsedMilliseconds + config.pauseMs, config.durationMs);
                    while (!stopping && !resumeRequested && Clock.ElapsedMilliseconds < end) Thread.Sleep(20);
                }
            }
            finally
            {
                if (!disconnected && set.SuspendPolicy != SuspendPolicy.None)
                {
                    vm.Resume();
                    if (pause) Emit(new { kind = "resumed", automatic = !resumeRequested });
                }
            }
        }
    }

    public static int Main()
    {
        Console.InputEncoding = new System.Text.UTF8Encoding(false);
        Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        try
        {
            config = Json.Deserialize<Config>(Console.ReadLine());
            new Thread(ReadCommands) { IsBackground = true }.Start();
            using (var watchdog = new Timer(_ => Environment.Exit(3), null, config.durationMs + 5000, Timeout.Infinite))
            {
                try { Run(); }
                catch (VMDisconnectedException) { disconnected = true; }
                finally
                {
                    if (vm != null && !disconnected)
                    {
                        try { vm.Detach(); }
                        catch (VMDisconnectedException) { disconnected = true; }
                    }
                }
            }
            var reason = disconnected ? "disconnected" : stopping ? "stop" : hits >= 100 ? "hitLimit" : "duration";
            Emit(new { kind = "stopped", hits, inspected = examined, reason });
            return 0;
        }
        catch (Exception ex)
        {
            Emit(new { kind = "error", message = ex.Message });
            return 1;
        }
    }
}
