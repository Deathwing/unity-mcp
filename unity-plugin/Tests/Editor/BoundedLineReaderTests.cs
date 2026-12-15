#if UNITY_EDITOR

using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

namespace UnityMCP.Tests
{
    public class BoundedLineReaderTests
    {
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

        private static BoundedLineReader CreateReader(byte[] data, int maxLineBytes, int bufferSize = 4096)
        {
            return new BoundedLineReader(new MemoryStream(data), StrictUtf8, maxLineBytes, bufferSize);
        }

        private static BoundedLineReader CreateReader(string data, int maxLineBytes, int bufferSize = 4096)
        {
            return CreateReader(Encoding.UTF8.GetBytes(data), maxLineBytes, bufferSize);
        }

        private static BoundedLineReader.ReadResult ReadLine(BoundedLineReader reader)
        {
            return Task.Run(() => reader.ReadLineAsync(CancellationToken.None)).GetAwaiter().GetResult();
        }

        [Test]
        public void LineSpanningMultipleReads_IsReassembled()
        {
            using (var reader = CreateReader("abcdefghij\n", maxLineBytes: 64, bufferSize: 3))
            {
                var result = ReadLine(reader);
                Assert.AreEqual(BoundedLineReader.ReadStatus.Success, result.Status);
                Assert.AreEqual("abcdefghij", result.Line);

                Assert.AreEqual(BoundedLineReader.ReadStatus.EndOfStream, ReadLine(reader).Status);
            }
        }

        [Test]
        public void MultipleLinesPerChunk_AreReturnedIndividually()
        {
            using (var reader = CreateReader("one\ntwo\nthree\n", maxLineBytes: 64))
            {
                Assert.AreEqual("one", ReadLine(reader).Line);
                Assert.AreEqual("two", ReadLine(reader).Line);
                Assert.AreEqual("three", ReadLine(reader).Line);
                Assert.AreEqual(BoundedLineReader.ReadStatus.EndOfStream, ReadLine(reader).Status);
            }
        }

        [Test]
        public void CrLfLineEnding_StripsCarriageReturn()
        {
            using (var reader = CreateReader("hello\r\nworld\r\n", maxLineBytes: 64))
            {
                Assert.AreEqual("hello", ReadLine(reader).Line);
                Assert.AreEqual("world", ReadLine(reader).Line);
            }
        }

        [Test]
        public void CrAtReadBoundary_IsStillStripped()
        {
            // bufferSize 3 splits "ab\r\ncd\n" into "ab\r" + "\ncd" + "\n":
            // the '\r' arrives in one read, its '\n' in the next.
            using (var reader = CreateReader("ab\r\ncd\n", maxLineBytes: 64, bufferSize: 3))
            {
                var first = ReadLine(reader);
                Assert.AreEqual(BoundedLineReader.ReadStatus.Success, first.Status);
                Assert.AreEqual("ab", first.Line);

                Assert.AreEqual("cd", ReadLine(reader).Line);
            }
        }

        [Test]
        public void LineAtExactLimit_Succeeds()
        {
            using (var reader = CreateReader("abcde\n", maxLineBytes: 5))
            {
                var result = ReadLine(reader);
                Assert.AreEqual(BoundedLineReader.ReadStatus.Success, result.Status);
                Assert.AreEqual("abcde", result.Line);
            }
        }

        [Test]
        public void LineOneByteOverLimit_ReturnsTooLong()
        {
            using (var reader = CreateReader("abcdef\n", maxLineBytes: 5))
            {
                Assert.AreEqual(BoundedLineReader.ReadStatus.TooLong, ReadLine(reader).Status);
            }
        }

        [Test]
        public void RaisingTheLimitBetweenLines_KeepsBufferedBytes()
        {
            // The handshake is read with a small limit, then raised: a long request that
            // arrived in the same read as the hello must survive the change.
            var longLine = new string('x', 100);
            using (var reader = CreateReader("hi\n" + longLine + "\n", maxLineBytes: 5))
            {
                Assert.AreEqual("hi", ReadLine(reader).Line);
                reader.MaxLineBytes = 1000;
                var result = ReadLine(reader);
                Assert.AreEqual(BoundedLineReader.ReadStatus.Success, result.Status);
                Assert.AreEqual(longLine, result.Line);
            }
        }

        [Test]
        public void TheSmallLimit_RefusesALongFirstLine()
        {
            using (var reader = CreateReader(new string('{', 5000) + "\n", maxLineBytes: 4096))
            {
                Assert.AreEqual(BoundedLineReader.ReadStatus.TooLong, ReadLine(reader).Status);
            }
            using (var reader = CreateReader("x\n", maxLineBytes: 4096))
            {
                Assert.Throws<System.ArgumentOutOfRangeException>(() => reader.MaxLineBytes = 0);
            }
        }

        [Test]
        public void EofWithoutNewline_ReturnsPartialLine()
        {
            using (var reader = CreateReader("partial", maxLineBytes: 64))
            {
                var result = ReadLine(reader);
                Assert.AreEqual(BoundedLineReader.ReadStatus.Success, result.Status);
                Assert.AreEqual("partial", result.Line);

                Assert.AreEqual(BoundedLineReader.ReadStatus.EndOfStream, ReadLine(reader).Status);
            }
        }

        [Test]
        public void InvalidUtf8_ReturnsInvalidEncoding()
        {
            // 0xFF is never valid in UTF-8.
            var data = new byte[] { (byte)'a', 0xFF, (byte)'b', (byte)'\n' };
            using (var reader = CreateReader(data, maxLineBytes: 64))
            {
                Assert.AreEqual(BoundedLineReader.ReadStatus.InvalidEncoding, ReadLine(reader).Status);
            }
        }

        [Test]
        public void EmptyLines_ReturnEmptyStrings()
        {
            using (var reader = CreateReader("\n\nx\n", maxLineBytes: 64))
            {
                var first = ReadLine(reader);
                Assert.AreEqual(BoundedLineReader.ReadStatus.Success, first.Status);
                Assert.AreEqual(string.Empty, first.Line);

                Assert.AreEqual(string.Empty, ReadLine(reader).Line);
                Assert.AreEqual("x", ReadLine(reader).Line);
                Assert.AreEqual(BoundedLineReader.ReadStatus.EndOfStream, ReadLine(reader).Status);
            }
        }

        [Test]
        public void EmptyStream_ReturnsEndOfStream()
        {
            using (var reader = CreateReader(string.Empty, maxLineBytes: 64))
            {
                var result = ReadLine(reader);
                Assert.AreEqual(BoundedLineReader.ReadStatus.EndOfStream, result.Status);
                Assert.IsNull(result.Line);
            }
        }
    }
}

#endif
