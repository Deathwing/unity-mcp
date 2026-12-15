#if UNITY_EDITOR
using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace UnityMCP.Runtime
{
    /// <summary>Opt-in assignment probe for unity_trace_writes in the Editor.</summary>
    public static class TraceWrite
    {
        internal delegate void Record(string evidence, object owner, string member, object before, object after,
            string caller, string file, int line);
        internal sealed class Observer
        {
            public readonly Func<object, string, bool> Matches;
            public readonly Record Write;
            public Observer(Func<object, string, bool> matches, Record write) { Matches = matches; Write = write; }
        }
        internal sealed class Unavailable
        {
            public readonly string Reason;
            public Unavailable(Exception error) { Reason = error.GetType().FullName; }
        }
        internal static Observer Sink;

        /// <summary>Assign the field exactly once and report the assignment to an active trace.
        /// Supply the containing instance or, for a static field, the declaring Type.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static T Set<T>(object owner, string member, ref T field, T value,
            [CallerMemberName] string caller = "", [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
        {
            var sink = Volatile.Read(ref Sink);
            if (sink == null || !sink.Matches(owner, member))
            {
                field = value;
                return value;
            }
            T before = field;
            field = value;
            // Observation must never turn a completed game assignment into an exception.
            try { sink.Write("managedAssignment", owner, member, before, value, caller, file, line); }
            catch (Exception) { }
            return value;
        }

        /// <summary>Call a setter once. For a matching trace, use the supplied side-effect-free
        /// getter before and after the setter to capture its effective value, including clamping.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static T SetProperty<T>(object owner, string member, Func<T> read, Action<T> write, T value,
            [CallerMemberName] string caller = "", [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
        {
            var sink = Volatile.Read(ref Sink);
            if (sink == null || !sink.Matches(owner, member))
            {
                write(value);
                return value;
            }
            object before = Read(read);
            write(value);
            object after = Read(read);
            try { sink.Write("managedSetterCall", owner, member, before, after, caller, file, line); }
            catch (Exception) { }
            return value;
        }

        private static object Read<T>(Func<T> read)
        {
            try { return read(); }
            catch (Exception error) { return new Unavailable(error); }
        }
    }
}
#endif
