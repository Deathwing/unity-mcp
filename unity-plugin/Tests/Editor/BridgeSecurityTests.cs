// BridgeSecurityTests — what a local process can send before it authenticates,
// and who can read the development player's discovery file:
//   - MiniJSON refuses nesting deeper than MiniJSON.MaxDepth with an ordinary
//     exception (a stack overflow would end the Editor or the player);
//   - the Editor's hello is refused when it is too long or nested too deep;
//   - the player bounds every line before parsing it (4096 bytes until the
//     hello, 4 MiB after) and closes the connection on an over-long or
//     malformed first line;
//   - on macOS and Linux the player's discovery file is created with mode 0600,
//     and where that is unavailable it is written as before with one warning;
//   - the player reads discovery files only up to 64 KB, and on macOS and Linux
//     a FIFO or link under a discovery file's name neither blocks nor is followed.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using UnityEngine;

using UnityMCP;
using UnityMCP.Runtime;

namespace UnityMCP.Tests
{
    public class BridgeSecurityTests
    {
        // ─── MiniJSON nesting ──────────────────────────────────────────

        private static string NestedArrays(int depth) => new string('[', depth) + new string(']', depth);

        private static string NestedObjects(int depth)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < depth; i++) sb.Append("{\"a\":");
            sb.Append('0');
            sb.Append('}', depth);
            return sb.ToString();
        }

        [Test]
        public void MiniJson_AcceptsMaxDepth_RefusesOneLevelMore()
        {
            Assert.IsInstanceOf<List<object>>(MiniJSON.Deserialize(NestedArrays(MiniJSON.MaxDepth)));
            Assert.IsInstanceOf<Dictionary<string, object>>(MiniJSON.Deserialize(NestedObjects(MiniJSON.MaxDepth)));
            Assert.Throws<FormatException>(() => MiniJSON.Deserialize(NestedArrays(MiniJSON.MaxDepth + 1)));
            Assert.Throws<FormatException>(() => MiniJSON.Deserialize(NestedObjects(MiniJSON.MaxDepth + 1)));
        }

        [Test]
        public void MiniJson_DeepInputThrowsInsteadOfOverflowingTheStack()
        {
            // About 20 KB of brackets overflowed the stack before the limit: the process died, no catch ran.
            Assert.Throws<FormatException>(() => MiniJSON.Deserialize(new string('[', 200_000)));
            Assert.Throws<FormatException>(() => MiniJSON.Deserialize(string.Concat(Enumerable.Repeat("{\"k\":[", 100_000))));
        }

        [Test]
        public void MiniJson_DepthIsCountedPerBranch_NotPerContainer()
        {
            // Many siblings at a shallow depth are fine; only the nesting counts.
            var siblings = "[" + string.Join(",", Enumerable.Repeat(NestedArrays(MiniJSON.MaxDepth - 1), 50)) + "]";
            Assert.AreEqual(50, ((List<object>)MiniJSON.Deserialize(siblings)).Count);
            var frame = (Dictionary<string, object>)MiniJSON.Deserialize(
                "{\"id\":\"1\",\"type\":\"tool_call\",\"tool\":\"t\",\"params\":{\"ops\":[{\"params\":{\"element\":{\"children\":[{\"children\":[]}]}}}]}}");
            Assert.AreEqual("tool_call", frame["type"]);
        }

        // ─── Editor hello ──────────────────────────────────────────────

        [Test]
        public void EditorHandshake_RefusesDeepOrOversizedHellosWithoutThrowing()
        {
            Assert.IsFalse(MCPServer.TryAuthenticate(new string('[', 3000), out _, out _), "nested too deep");
            Assert.IsFalse(MCPServer.TryAuthenticate(new string('[', 200_000), out _, out _), "longer than a hello");
            Assert.IsFalse(MCPServer.TryAuthenticate("{\"type\":\"hello\",\"token\":\"" + new string('x', 5000) + "\"}", out _, out _), "longer than a hello");
            Assert.IsFalse(MCPServer.TryAuthenticate("{\"type\":\"hello\",\"token\":", out _, out _), "malformed");
        }

        [Test]
        public void EditorRequest_AParseErrorAnswersTheIdTheLineEndsWith()
        {
            // The bridge writes {type, tool, params, id}: a request too deep to parse still names its call.
            var deep = "{\"type\":\"tool_call\",\"tool\":\"t\",\"params\":" + NestedArrays(MiniJSON.MaxDepth + 5) + ",\"id\":\"1x-2y-3\"}";
            Assert.Throws<FormatException>(() => MiniJSON.Deserialize(deep));
            Assert.AreEqual("1x-2y-3", MCPServer.TrailingRequestId(deep));
            Assert.AreEqual("abc", MCPServer.TrailingRequestId("{\"params\":{\"id\":\"inner\"},\"id\" : \"abc\" } "));
            Assert.IsNull(MCPServer.TrailingRequestId("{\"id\":\"has space\"}"), "not a valid request id");
            Assert.IsNull(MCPServer.TrailingRequestId("[[[["));
            Assert.IsNull(MCPServer.TrailingRequestId(""));
        }

        // ─── Player line reader ────────────────────────────────────────

        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

        private static PlayerLineReader Reader(byte[] data, int maxLineBytes, int bufferSize = 4096) =>
            new PlayerLineReader(new MemoryStream(data), StrictUtf8, maxLineBytes, bufferSize);

        private static PlayerLineReader Reader(string data, int maxLineBytes, int bufferSize = 4096) =>
            Reader(Encoding.UTF8.GetBytes(data), maxLineBytes, bufferSize);

        private static PlayerLineReader.ReadResult ReadLine(PlayerLineReader reader) =>
            Task.Run(() => reader.ReadLineAsync(CancellationToken.None)).GetAwaiter().GetResult();

        [Test]
        public void PlayerLineReader_SplitsLines_DropsCarriageReturns_ReturnsAnUnterminatedLastLine()
        {
            var reader = Reader("one\r\ntwo\n\nthree", 64, bufferSize: 3);
            Assert.AreEqual("one", ReadLine(reader).Line);
            Assert.AreEqual("two", ReadLine(reader).Line);
            Assert.AreEqual("", ReadLine(reader).Line);
            var last = ReadLine(reader);
            Assert.AreEqual(PlayerLineReader.ReadStatus.Success, last.Status);
            Assert.AreEqual("three", last.Line);
            Assert.AreEqual(PlayerLineReader.ReadStatus.EndOfStream, ReadLine(reader).Status);
        }

        [Test]
        public void PlayerLineReader_RefusesALineOverTheLimit_WithOrWithoutANewline()
        {
            var reader = Reader("abcd\nabcde\n", 4);
            Assert.AreEqual("abcd", ReadLine(reader).Line, "exactly the limit is accepted");
            Assert.AreEqual(PlayerLineReader.ReadStatus.TooLong, ReadLine(reader).Status);

            Assert.AreEqual(PlayerLineReader.ReadStatus.TooLong, ReadLine(Reader(new string('x', 64), 8, bufferSize: 4)).Status, "no newline ever comes");
        }

        [Test]
        public void PlayerLineReader_ARaisedLimitApplies_ToBytesAlreadyBuffered()
        {
            var longLine = new string('y', 100);
            var reader = Reader("hi\n" + longLine + "\n", 8);
            Assert.AreEqual("hi", ReadLine(reader).Line);
            reader.MaxLineBytes = 1024;
            Assert.AreEqual(longLine, ReadLine(reader).Line, "the second line was read with the first, and is not lost");
        }

        [Test]
        public void PlayerLineReader_DecodesCharactersSplitAcrossReads_AndReportsInvalidUtf8()
        {
            var reader = Reader("Sternklänge\n", 64, bufferSize: 1);
            Assert.AreEqual("Sternklänge", ReadLine(reader).Line);
            Assert.AreEqual(PlayerLineReader.ReadStatus.InvalidEncoding, ReadLine(Reader(new byte[] { 0xC3, 0x28, (byte)'\n' }, 64)).Status);
        }

        // ─── Player handshake ──────────────────────────────────────────

        private const string Token = "bridge-security-token";
        private const string Welcome = "{\"type\":\"welcome\",\"product\":\"SpaceGame\"}";

        /// <summary>Connects a client to PlayerBridge.HandleClientAsync, runs <paramref name="talk"/>, then waits for the handler to end.</summary>
        // The 2022.3 test runner rejects Task-returning tests. These loopback
        // exchanges never dispatch Unity work, so we can wait for the handler
        // to close on its I/O thread with a bounded timeout.
        private static void WithPlayerConnection(Action<NetworkStream> talk)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                using var client = new TcpClient();
                client.Connect((IPEndPoint)listener.LocalEndpoint);
                var handler = PlayerBridge.HandleClientAsync(listener.AcceptTcpClient(), Token, PlayerBridge.EncodeLine(Welcome), timeout.Token);
                try
                {
                    var stream = client.GetStream();
                    stream.ReadTimeout = 5000;
                    talk(stream);
                }
                finally
                {
                    client.Close();
                    Assert.IsTrue(handler.Wait(TimeSpan.FromSeconds(5)), "the connection handler ended");
                }
            }
            finally { listener.Stop(); }
        }

        private static void Send(NetworkStream stream, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            stream.Write(bytes, 0, bytes.Length);
        }

        /// <summary>The next line from the bridge, or null when it closed the connection first.</summary>
        private static string ReceiveLine(NetworkStream stream)
        {
            var bytes = new List<byte>();
            var one = new byte[1];
            while (true)
            {
                int count;
                try { count = stream.Read(one, 0, 1); }
                catch (IOException ex) when (!(ex.InnerException is SocketException s && s.SocketErrorCode == SocketError.TimedOut))
                {
                    return null; // reset: the bridge closed with bytes it did not read
                }
                if (count == 0) return bytes.Count == 0 ? null : Encoding.UTF8.GetString(bytes.ToArray());
                if (one[0] == (byte)'\n') return Encoding.UTF8.GetString(bytes.ToArray());
                bytes.Add(one[0]);
            }
        }

        [Test]
        public void PlayerHandshake_AnOverlongFirstLineClosesTheConnection()
        {
            WithPlayerConnection(stream =>
            {
                Send(stream, new string('a', PlayerBridge.MaxHelloLineBytes * 2));
                Assert.IsNull(ReceiveLine(stream), "closed without a welcome");
            });
        }

        [Test]
        public void PlayerHandshake_AConnectionWithoutAHelloIsClosedAfterTheDeadline()
        {
            var previous = PlayerBridge.HelloTimeout;
            PlayerBridge.HelloTimeout = TimeSpan.FromMilliseconds(300);
            try
            {
                WithPlayerConnection(stream =>
                {
                    Send(stream, "\n\n"); // empty lines do not count as a hello
                    var watch = Stopwatch.StartNew();
                    Assert.IsNull(ReceiveLine(stream), "closed without a welcome");
                    Assert.Less(watch.Elapsed.TotalSeconds, 4, "closed by the hello deadline, not by the read timeout");
                });
            }
            finally { PlayerBridge.HelloTimeout = previous; }
        }

        [Test]
        public void PlayerHandshake_ADeeplyNestedOrMalformedFirstLineClosesTheConnection()
        {
            foreach (var hello in new[] { new string('[', 3000), "{\"type\":\"hello\",\"token\":", "[\"hello\"]" })
            {
                WithPlayerConnection(stream =>
                {
                    Send(stream, hello + "\n");
                    Assert.IsNull(ReceiveLine(stream), $"closed without a welcome: {hello.Substring(0, Math.Min(20, hello.Length))}");
                });
            }
        }

        [Test]
        public void PlayerHandshake_AfterTheHello_LinesUpToTheRequestLimitAreRead()
        {
            WithPlayerConnection(stream =>
            {
                Send(stream, "{\"type\":\"hello\",\"token\":\"" + Token + "\"}\n");
                Assert.AreEqual(Welcome, ReceiveLine(stream));
                var padding = new string('p', PlayerBridge.MaxHelloLineBytes * 4);
                Send(stream, "{\"type\":\"ping\",\"id\":\"long\",\"pad\":\"" + padding + "\"}\n");
                var pong = (Dictionary<string, object>)MiniJSON.Deserialize(ReceiveLine(stream));
                Assert.AreEqual("pong", pong["type"]);
                Assert.AreEqual("long", pong["id"]);
            });
        }

        [Test]
        public void PlayerRequest_ALineThatDoesNotParse_IsAnsweredWithItsIdAndInvalidRequest()
        {
            WithPlayerConnection(stream =>
            {
                Send(stream, "{\"type\":\"hello\",\"token\":\"" + Token + "\"}\n");
                Assert.AreEqual(Welcome, ReceiveLine(stream));
                // Laid out as the server writes a call; the line nests one level deeper than MiniJSON allows.
                Send(stream, "{\"type\":\"tool_call\",\"id\":\"1\",\"tool\":\"t\",\"params\":{\"id\":\"inner\",\"a\":" + NestedArrays(MiniJSON.MaxDepth - 1) + "},\"timeoutMs\":2000}\n");
                var reply = (Dictionary<string, object>)MiniJSON.Deserialize(ReceiveLine(stream));
                Assert.AreEqual("1", reply["id"]);
                Assert.AreEqual("INVALID_REQUEST", reply["code"]);
                StringAssert.StartsWith("Request is not valid JSON", (string)reply["error"]);

                Send(stream, "{\"type\":\"tool_call\",\"id\":\n");
                reply = (Dictionary<string, object>)MiniJSON.Deserialize(ReceiveLine(stream));
                Assert.IsNull(reply["id"], "no id to answer");
                Assert.AreEqual("INVALID_REQUEST", reply["code"]);

                Send(stream, "{\"type\":\"ping\",\"id\":\"after\"}\n");
                var pong = (Dictionary<string, object>)MiniJSON.Deserialize(ReceiveLine(stream));
                Assert.AreEqual("after", pong["id"], "the connection stays usable");
            });
        }

        [Test]
        public void PlayerRequest_TheIdOfALineThatDoesNotParse_IsReadBeforeParamsOnly()
        {
            Assert.AreEqual("1", PlayerBridge.RequestIdOfUnparsedLine("{\"type\":\"tool_call\",\"id\":\"1\",\"params\":{\"id\":\"inner\",\"a\":[[["));
            Assert.IsNull(PlayerBridge.RequestIdOfUnparsedLine("{\"type\":\"tool_call\",\"tool\":\"t\",\"params\":{\"id\":\"inner\",\"a\":[[["),
                "an id inside params is not the request's");
            Assert.IsNull(PlayerBridge.RequestIdOfUnparsedLine(new string(' ', 600) + "{\"id\":\"late\""), "only the first 512 characters are read");
            Assert.IsNull(PlayerBridge.RequestIdOfUnparsedLine("{\"id\":\"has space\""));
        }

        // ─── Player discovery file ─────────────────────────────────────

        private static string NewTempDir()
        {
            var dir = Path.Combine(Path.GetTempPath(), "unity-mcp-discovery-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static string PosixMode(string path)
        {
            var mac = Application.platform == RuntimePlatform.OSXEditor;
            var info = new ProcessStartInfo("stat", mac ? $"-f %Lp \"{path}\"" : $"-c %a \"{path}\"")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            using var process = Process.Start(info);
            var output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            return output;
        }

        [Test]
        public void DiscoveryFile_IsCreatedOwnerOnly_OnMacAndLinux()
        {
            if (!OwnerOnlyFile.Applies) Assert.Ignore("macOS and Linux only: Windows keeps the per-user temp folder's permissions.");
            var dir = NewTempDir();
            try
            {
                var path = Path.Combine(dir, "unity-mcp-player.0badf00d.100.port");
                File.WriteAllText(path, "{\"token\":\"left-by-an-older-player\"}"); // default permissions
                var json = "{\"port\":52730,\"token\":\"secret\"}";

                Assert.AreEqual(OwnerOnlyFile.Result.Written, OwnerOnlyFile.Write(path, json), OwnerOnlyFile.UnavailableReason);
                Assert.AreEqual(json, File.ReadAllText(path));
                Assert.AreEqual("600", PosixMode(path), "the replaced file is owner-only too");

                var fresh = Path.Combine(dir, "unity-mcp-player.0badf00d.port");
                PlayerBridge.WriteAtomically(fresh, json);
                Assert.AreEqual("600", PosixMode(fresh));
                CollectionAssert.AreEquivalent(new[] { Path.GetFileName(path), Path.GetFileName(fresh) },
                    Directory.GetFiles(dir).Select(f => Path.GetFileName(f)), "no temporary file is left behind");
            }
            finally { Directory.Delete(dir, true); }
        }

        [Test]
        public void DiscoveryFile_IsWrittenAsBefore_WhereOwnerOnlyDoesNotApply()
        {
            if (OwnerOnlyFile.Applies) Assert.Ignore("Windows and other platforms only.");
            var dir = NewTempDir();
            try
            {
                var path = Path.Combine(dir, "unity-mcp-player.0badf00d.100.port");
                Assert.AreEqual(OwnerOnlyFile.Result.NotApplicable, OwnerOnlyFile.Write(path, "{}"));
                Assert.IsFalse(File.Exists(path), "NotApplicable writes nothing");
                PlayerBridge.WriteAtomically(path, "{\"port\":1}");
                Assert.AreEqual("{\"port\":1}", File.ReadAllText(path));
            }
            finally { Directory.Delete(dir, true); }
        }

        [Test]
        public void DiscoveryFile_ReadsAreBounded_AndAFileTooLongIsLeftAlone()
        {
            var dir = NewTempDir();
            try
            {
                var path = Path.Combine(dir, "unity-mcp-player.0badf00d.100.port");
                Assert.IsNull(PlayerBridge.ReadDiscoveryFile(path), "missing");
                var record = "{\"port\":52730,\"token\":\"Sternklänge\"}";
                File.WriteAllText(path, record, new UTF8Encoding(true));
                Assert.AreEqual(record, PlayerBridge.ReadDiscoveryFile(path), "a byte order mark is dropped, as File.ReadAllText drops it");
                File.WriteAllText(path, new string(' ', PlayerBridge.MaxDiscoveryFileBytes));
                Assert.AreEqual(PlayerBridge.MaxDiscoveryFileBytes, PlayerBridge.ReadDiscoveryFile(path)?.Length, "exactly the limit is read");
                File.WriteAllText(path, new string(' ', PlayerBridge.MaxDiscoveryFileBytes + 1));
                Assert.IsNull(PlayerBridge.ReadDiscoveryFile(path), "one byte more is not");
                Assert.IsNull(PlayerBridge.ReadDiscoveryFile(dir), "a directory");

                // A record padded past the limit is never read, so the sweep leaves it.
                File.WriteAllText(path, "{\"port\":52730,\"token\":\"dead\",\"pad\":\"" + new string('p', PlayerBridge.MaxDiscoveryFileBytes) + "\"}");
                CollectionAssert.IsEmpty(PlayerBridge.RemoveStalePortClaims(dir, 52730, "mine"));
                Assert.IsTrue(File.Exists(path));
            }
            finally { Directory.Delete(dir, true); }
        }

        private static int RunTool(string file, string arguments)
        {
            var info = new ProcessStartInfo(file, arguments) { UseShellExecute = false, CreateNoWindow = true };
            using var process = Process.Start(info);
            if (process.WaitForExit(10000)) return process.ExitCode;
            try { process.Kill(); } catch { }
            return -1;
        }

        [Test]
        public void DiscoveryFile_AFifoOrLinkUnderItsName_IsNotRead_AndBlocksNothing()
        {
            if (!OwnerOnlyFile.Applies) Assert.Ignore("macOS and Linux only: a Windows temp folder holds no FIFOs, and its links need privileges.");
            var dir = NewTempDir();
            try
            {
                // What another account can create in a shared /tmp. A plain open of the FIFO would wait for a
                // writer that never comes, and the sweep runs on the main thread when the player starts.
                var fifo = Path.Combine(dir, "unity-mcp-player.0badf00d.200.port");
                var target = Path.Combine(dir, "elsewhere.json");
                var link = Path.Combine(dir, "unity-mcp-player.0badf00d.300.port");
                File.WriteAllText(target, "{\"port\":52730,\"token\":\"linked\"}");
                Assert.AreEqual(0, RunTool("mkfifo", $"\"{fifo}\""), "mkfifo");
                Assert.AreEqual(0, RunTool("ln", $"-s \"{target}\" \"{link}\""), "ln -s");

                var reads = Task.Run(() => new object[]
                {
                    PlayerBridge.ReadDiscoveryFile(fifo),
                    PlayerBridge.ReadDiscoveryFile(link),
                    PlayerBridge.RemoveStalePortClaims(dir, 52730, "mine"),
                    PlayerBridge.Heartbeat(fifo, "mine", "{}", DateTime.UtcNow)
                });
                if (!reads.Wait(TimeSpan.FromSeconds(10)))
                {
                    RunTool("sh", $"-c \"exec 3>'{fifo}'\""); // a writer releases the blocked open
                    Assert.Fail("a discovery read blocked on the FIFO");
                }
                var results = reads.Result;
                Assert.IsTrue(string.IsNullOrEmpty((string)results[0]), "a FIFO reads as nothing");
                Assert.IsNull(results[1], "a link is not followed");
                CollectionAssert.IsEmpty((List<string>)results[2], "the link's target claims the port, but the link is not followed");
                Assert.AreEqual("foreign", results[3], "the heartbeat leaves the FIFO alone");
                Assert.IsTrue(File.Exists(link) && File.Exists(fifo));
            }
            finally { Directory.Delete(dir, true); }
        }

        [Test]
        public void DiscoveryFile_WhenOwnerOnlyIsUnavailable_IsStillWritten_WithOneWarning()
        {
            var dir = NewTempDir();
            var warnings = new List<string>();
            Application.LogCallback onLog = (message, stack, type) =>
            {
                if (type == LogType.Warning && message.Contains("owner-only")) warnings.Add(message);
            };
            Application.logMessageReceived += onLog;
            PlayerBridge.ResetOwnerOnlyWarning();
            try
            {
                var path = Path.Combine(dir, "unity-mcp-player.0badf00d.100.port");
                OwnerOnlyFile.Result Unavailable(string p, string c) => OwnerOnlyFile.Result.Unavailable;
                PlayerBridge.WriteAtomically(path, "{\"port\":1}", Unavailable);
                PlayerBridge.WriteAtomically(path, "{\"port\":2}", Unavailable);
                Assert.AreEqual("{\"port\":2}", File.ReadAllText(path), "discovery keeps working");
                Assert.AreEqual(1, warnings.Count, string.Join("\n", warnings));
            }
            finally
            {
                Application.logMessageReceived -= onLog;
                PlayerBridge.ResetOwnerOnlyWarning();
                Directory.Delete(dir, true);
            }
        }
    }
}

#endif
