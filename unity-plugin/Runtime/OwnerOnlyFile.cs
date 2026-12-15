// OwnerOnlyFile — writes the development player's discovery file, which holds
// its session token, so that other accounts on macOS and Linux cannot read it
// (in a shared /tmp, or a home folder others may list), and reads discovery
// files without letting another account's entry block or flood the player.
//
// The content goes into a new file next to the target, named with a random
// GUID and created with mode 0600 by creat() before anything is written to it.
// One rename() then replaces the target, so readers never see half-written
// JSON. Permissions are checked when a file is opened, so a chmod after
// writing would leave a window in which another account could open the file
// and read the token later. Nobody can plant a file or link under the GUID
// name beforehand. (open() would allow O_EXCL, but it is variadic, and a
// P/Invoke call passes its mode wrongly on Apple Silicon.) In a shared sticky
// /tmp, a file another account planted under the target name makes the rename
// fail instead of receiving the token. The Editor's port file is written the
// same way (Editor/PortFileWriter.cs).
//
// Reading is the other half. The player reads the discovery files in the temp
// folder (its stale-claim sweep, the heartbeat, the cleanup at quit), and in a
// shared /tmp any account can create an entry under a discovery file's name.
// A FIFO there would block a plain open until a writer appears, which can be
// never, and the sweep runs on the main thread at startup. ReadAtMost opens
// with O_NONBLOCK | O_NOFOLLOW and reads a bounded number of bytes, so a FIFO
// answers at once, a link is refused, and a huge file is not read.
//
// Players may be IL2CPP builds, so libc is bound as "libc" first, then as
// "libc.so.6" on Linux or libSystem on macOS. When neither resolves, Write
// answers Unavailable without writing anything, and the caller writes the
// file as before; ReadAtMost then reads through a FileStream, still bounded
// (but a FIFO can block that open). Windows and the other platforms are not
// handled here: the player writes to the user's own temp folder there, and
// ReadAtMost reads through a FileStream. The libc code is compiled only for
// those platforms, so other player targets (WebGL, consoles, mobile) never link
// against these imports.

#if UNITY_EDITOR_OSX || UNITY_EDITOR_LINUX || (!UNITY_EDITOR && (UNITY_STANDALONE_OSX || UNITY_STANDALONE_LINUX))
#define UNITY_MCP_POSIX_FILES
#endif

using System;
using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace UnityMCP.Runtime
{
    internal static class OwnerOnlyFile
    {
        internal enum Result
        {
            /// <summary>The file was written with mode 0600.</summary>
            Written,
            /// <summary>Not macOS or Linux: nothing written, the caller writes the file.</summary>
            NotApplicable,
            /// <summary>libc could not be bound: nothing written, the caller writes the file (see <see cref="UnavailableReason"/>).</summary>
            Unavailable
        }

        /// <summary>True on macOS and Linux (Editor or standalone player), where the file is created owner-only.</summary>
        internal static readonly bool Applies =
#if UNITY_MCP_POSIX_FILES
            true;
#else
            false;
#endif

        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
        private static string s_unavailableReason = null; // set only where libc is bound

        /// <summary>Why owner-only creation is unavailable (the last binding error), or null.</summary>
        internal static string UnavailableReason => Volatile.Read(ref s_unavailableReason);

#if UNITY_MCP_POSIX_FILES
        private static readonly bool IsMac =
#if UNITY_EDITOR_OSX || (!UNITY_EDITOR && UNITY_STANDALONE_OSX)
            true;
#else
            false;
#endif

        private const int OwnerReadWrite = 0x180; // 0600
        private const int Interrupted = 4; // EINTR, the same on Linux and macOS

        // open() flags for ReadAtMost (O_RDONLY is 0). O_NONBLOCK is 0x4 on macOS and 0x800 on Linux.
        // O_NOFOLLOW is 0x100 on macOS, 0x8000 on Linux ARM and 0x20000 on Linux x86. Each Linux value
        // is O_LARGEFILE on the other CPU family, so a wrong guess loses only the link check.
        private static readonly int ReadFlags = IsMac ? 0x0004 | 0x0100 : 0x0800 | (IsArm() ? 0x8000 : 0x20000);

        private const int NotTried = 0, PlainName = 1, PlatformName = 2, Unbound = -1;
        // Which libc name resolved: NotTried, PlainName ("libc"), PlatformName (libc.so.6 / libSystem) or Unbound.
        private static int s_binding;
#endif

        /// <summary>
        /// Writes <paramref name="content"/> to <paramref name="path"/> through a new mode-0600 file and
        /// one rename. Throws IOException when a call fails (the folder is not writable, the target
        /// belongs to another account); answers NotApplicable or Unavailable without writing anything.
        /// </summary>
        internal static Result Write(string path, string content)
        {
#if UNITY_MCP_POSIX_FILES
            var bytes = Utf8.GetBytes(content);
            return WithLibc(binding => { WriteWith(binding, path, bytes); return true; }, out _) ? Result.Written : Result.Unavailable;
#else
            return Result.NotApplicable;
#endif
        }

        /// <summary>
        /// The text of <paramref name="path"/> (UTF-8), or null when it is missing, unreadable or longer
        /// than <paramref name="maxBytes"/>. Never blocks on macOS and Linux: a FIFO answers at once
        /// (empty or null) and a link is refused. Elsewhere, or when libc cannot be bound, it reads
        /// through a FileStream, still bounded.
        /// </summary>
        internal static string ReadAtMost(string path, int maxBytes)
        {
#if UNITY_MCP_POSIX_FILES
            if (WithLibc(binding => ReadWith(binding, path, maxBytes), out var text)) return text;
#endif
            return ReadManaged(path, maxBytes);
        }

#if UNITY_MCP_POSIX_FILES
        /// <summary>
        /// Runs <paramref name="call"/> with the first libc name that resolves and remembers it. False when
        /// none does (nothing more is tried in this process; see <see cref="UnavailableReason"/>). Other
        /// exceptions from <paramref name="call"/> propagate.
        /// </summary>
        private static bool WithLibc<T>(Func<int, T> call, out T result)
        {
            result = default;
            var known = Volatile.Read(ref s_binding);
            if (known == Unbound) return false;
            var first = known == NotTried ? PlainName : known;
            var last = known == NotTried ? PlatformName : known;
            for (var binding = first; binding <= last; binding++)
            {
                try
                {
                    result = call(binding);
                    Volatile.Write(ref s_binding, binding);
                    return true;
                }
                catch (DllNotFoundException ex) { Volatile.Write(ref s_unavailableReason, $"{ex.GetType().Name}: {ex.Message}"); }
                catch (EntryPointNotFoundException ex) { Volatile.Write(ref s_unavailableReason, $"{ex.GetType().Name}: {ex.Message}"); }
            }
            Volatile.Write(ref s_binding, Unbound);
            return false;
        }

        private static bool IsArm()
        {
            try
            {
                var cpu = RuntimeInformation.ProcessArchitecture;
                return cpu == Architecture.Arm || cpu == Architecture.Arm64;
            }
            catch { return false; }
        }

        private static string ReadWith(int binding, string path, int maxBytes)
        {
            // Two arguments only: without O_CREAT, open() reads no mode, so its variadic tail is never used.
            var fd = Open(binding, path, ReadFlags);
            if (fd < 0) return null; // missing, unreadable, or a link (O_NOFOLLOW)
            var buffer = ArrayPool<byte>.Shared.Rent(maxBytes + 1);
            var pinned = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                var total = 0;
                while (total <= maxBytes)
                {
                    var address = IntPtr.Add(pinned.AddrOfPinnedObject(), total);
                    var count = ReadChunk(binding, fd, address, new IntPtr(maxBytes + 1 - total)).ToInt64();
                    if (count < 0)
                    {
                        if (Marshal.GetLastWin32Error() == Interrupted) continue;
                        return null; // EAGAIN (a FIFO with a writer but no data), EISDIR, …
                    }
                    if (count == 0) break;
                    total += (int)count;
                }
                return total > maxBytes ? null : Decode(buffer, total);
            }
            finally
            {
                pinned.Free();
                ArrayPool<byte>.Shared.Return(buffer);
                Close(binding, fd);
            }
        }

#endif

        private static string ReadManaged(string path, int maxBytes)
        {
            byte[] buffer = null;
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    buffer = ArrayPool<byte>.Shared.Rent(maxBytes + 1);
                    var total = 0;
                    int count;
                    while (total <= maxBytes && (count = stream.Read(buffer, total, maxBytes + 1 - total)) > 0) total += count;
                    return total > maxBytes ? null : Decode(buffer, total);
                }
            }
            catch { return null; } // missing, locked, not a file, …
            finally
            {
                if (buffer != null) ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        /// <summary>UTF-8 without a byte order mark, as File.ReadAllText reads it.</summary>
        private static string Decode(byte[] bytes, int count)
        {
            var start = count >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
            return Utf8.GetString(bytes, start, count - start);
        }

#if UNITY_MCP_POSIX_FILES
        private static void WriteWith(int binding, string path, byte[] bytes)
        {
            var temp = Path.Combine(Path.GetDirectoryName(path) ?? ".", $"{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
            var fd = -1;
            try
            {
                fd = Creat(binding, temp, OwnerReadWrite);
                if (fd < 0) throw Failure("creat", temp);
                WriteAll(binding, fd, bytes, temp);
                var open = fd;
                fd = -1;
                Close(binding, open);
                if (Rename(binding, temp, path) != 0) throw Failure("rename", path);
            }
            finally
            {
                if (fd >= 0)
                {
                    try { Close(binding, fd); } catch { }
                }
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
        }

        private static void WriteAll(int binding, int fd, byte[] bytes, string path)
        {
            var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                var offset = 0;
                while (offset < bytes.Length)
                {
                    var address = IntPtr.Add(pinned.AddrOfPinnedObject(), offset);
                    var written = WriteChunk(binding, fd, address, new IntPtr(bytes.Length - offset)).ToInt64();
                    if (written < 0)
                    {
                        if (Marshal.GetLastWin32Error() == Interrupted) continue;
                        throw Failure("write", path);
                    }
                    offset += (int)written;
                }
            }
            finally { pinned.Free(); }
        }

        private static IOException Failure(string call, string path) =>
            new IOException($"{call} failed for {path} (errno {Marshal.GetLastWin32Error()}).");

        private static int Creat(int binding, string path, int mode) =>
            binding == PlainName ? Libc.creat(path, mode) : IsMac ? LibSystem.creat(path, mode) : LibcSo6.creat(path, mode);

        private static IntPtr WriteChunk(int binding, int fd, IntPtr buffer, IntPtr count) =>
            binding == PlainName ? Libc.write(fd, buffer, count) : IsMac ? LibSystem.write(fd, buffer, count) : LibcSo6.write(fd, buffer, count);

        private static int Close(int binding, int fd) =>
            binding == PlainName ? Libc.close(fd) : IsMac ? LibSystem.close(fd) : LibcSo6.close(fd);

        private static int Rename(int binding, string from, string to) =>
            binding == PlainName ? Libc.rename(from, to) : IsMac ? LibSystem.rename(from, to) : LibcSo6.rename(from, to);

        private static int Open(int binding, string path, int flags) =>
            binding == PlainName ? Libc.open(path, flags) : IsMac ? LibSystem.open(path, flags) : LibcSo6.open(path, flags);

        private static IntPtr ReadChunk(int binding, int fd, IntPtr buffer, IntPtr count) =>
            binding == PlainName ? Libc.read(fd, buffer, count) : IsMac ? LibSystem.read(fd, buffer, count) : LibcSo6.read(fd, buffer, count);

        // Each library is loaded on the first call into it: a name that does not resolve
        // throws DllNotFoundException there, and the next name is tried.
        private static class Libc
        {
            private const string Name = "libc";
            [DllImport(Name, SetLastError = true)] internal static extern int creat(string path, int mode);
            [DllImport(Name, SetLastError = true)] internal static extern int open(string path, int flags);
            [DllImport(Name, SetLastError = true)] internal static extern IntPtr read(int fd, IntPtr buffer, IntPtr count);
            [DllImport(Name, SetLastError = true)] internal static extern IntPtr write(int fd, IntPtr buffer, IntPtr count);
            [DllImport(Name, SetLastError = true)] internal static extern int close(int fd);
            [DllImport(Name, SetLastError = true)] internal static extern int rename(string from, string to);
        }

        private static class LibcSo6
        {
            private const string Name = "libc.so.6";
            [DllImport(Name, SetLastError = true)] internal static extern int creat(string path, int mode);
            [DllImport(Name, SetLastError = true)] internal static extern int open(string path, int flags);
            [DllImport(Name, SetLastError = true)] internal static extern IntPtr read(int fd, IntPtr buffer, IntPtr count);
            [DllImport(Name, SetLastError = true)] internal static extern IntPtr write(int fd, IntPtr buffer, IntPtr count);
            [DllImport(Name, SetLastError = true)] internal static extern int close(int fd);
            [DllImport(Name, SetLastError = true)] internal static extern int rename(string from, string to);
        }

        private static class LibSystem
        {
            private const string Name = "/usr/lib/libSystem.B.dylib";
            [DllImport(Name, SetLastError = true)] internal static extern int creat(string path, int mode);
            [DllImport(Name, SetLastError = true)] internal static extern int open(string path, int flags);
            [DllImport(Name, SetLastError = true)] internal static extern IntPtr read(int fd, IntPtr buffer, IntPtr count);
            [DllImport(Name, SetLastError = true)] internal static extern IntPtr write(int fd, IntPtr buffer, IntPtr count);
            [DllImport(Name, SetLastError = true)] internal static extern int close(int fd);
            [DllImport(Name, SetLastError = true)] internal static extern int rename(string from, string to);
        }
#endif
    }
}
