// PlayerLineReader — reads the player bridge's NDJSON lines with a byte limit
// per line, so a client that never sends a newline cannot make the player
// buffer without end. The limit may change between lines (a short one before
// the handshake, a larger one after it); bytes already read past a line's
// newline stay buffered for the next line. Lines end at '\n'; a '\r' before it
// counts toward the limit and is dropped. The line is decoded once it is
// complete, so a byte costs no allocation of its own. .NET Standard 2.1 APIs
// only (Mono and IL2CPP players). The Editor bridge has its own reader
// (Editor/BoundedLineReader.cs), which this assembly cannot use.

using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace UnityMCP.Runtime
{
    internal sealed class PlayerLineReader
    {
        internal enum ReadStatus
        {
            Success,
            EndOfStream,
            TooLong,
            InvalidEncoding
        }

        internal readonly struct ReadResult
        {
            public ReadResult(ReadStatus status, string line)
            {
                Status = status;
                Line = line;
            }

            public ReadStatus Status { get; }
            public string Line { get; }
        }

        private readonly Stream _stream;
        private readonly Encoding _encoding;
        private readonly byte[] _buffer;
        private byte[] _line = Array.Empty<byte>();
        private int _bufferOffset;
        private int _bufferCount;
        private int _maxLineBytes;

        /// <param name="encoding">Decodes complete lines; a strict encoding (throwOnInvalidBytes) reports InvalidEncoding.</param>
        public PlayerLineReader(Stream stream, Encoding encoding, int maxLineBytes, int bufferSize = 4096)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            if (encoding == null) throw new ArgumentNullException(nameof(encoding));
            if (bufferSize < 1) throw new ArgumentOutOfRangeException(nameof(bufferSize));
            _stream = stream;
            _encoding = encoding;
            MaxLineBytes = maxLineBytes;
            _buffer = new byte[bufferSize];
        }

        /// <summary>The longest line, in bytes without its line ending, that the next read accepts.</summary>
        public int MaxLineBytes
        {
            get => _maxLineBytes;
            set
            {
                if (value < 1) throw new ArgumentOutOfRangeException(nameof(value));
                _maxLineBytes = value;
            }
        }

        /// <summary>
        /// The next line. EndOfStream when the stream ends with no bytes pending (a last line
        /// without a newline is returned as a line). TooLong and InvalidEncoding leave the
        /// reader in no state to continue: the caller closes the connection.
        /// </summary>
        public async Task<ReadResult> ReadLineAsync(CancellationToken cancellationToken)
        {
            var length = 0;
            while (true)
            {
                if (_bufferOffset == _bufferCount)
                {
                    _bufferCount = await _stream.ReadAsync(_buffer, 0, _buffer.Length, cancellationToken).ConfigureAwait(false);
                    _bufferOffset = 0;
                    if (_bufferCount <= 0)
                    {
                        _bufferCount = 0;
                        return length == 0 ? new ReadResult(ReadStatus.EndOfStream, null) : Decode(length, false);
                    }
                }

                var newline = Array.IndexOf(_buffer, (byte)'\n', _bufferOffset, _bufferCount - _bufferOffset);
                var segmentEnd = newline >= 0 ? newline : _bufferCount;
                var segmentLength = segmentEnd - _bufferOffset;
                if (length > _maxLineBytes - segmentLength)
                    return new ReadResult(ReadStatus.TooLong, null);

                if (segmentLength > 0)
                {
                    Append(length, segmentLength);
                    length += segmentLength;
                }
                _bufferOffset = newline >= 0 ? newline + 1 : segmentEnd;
                if (newline >= 0) return Decode(length, true);
            }
        }

        /// <summary>Copies the current segment into the line buffer, which doubles as needed, up to the limit.</summary>
        private void Append(int length, int segmentLength)
        {
            var required = length + segmentLength;
            if (_line.Length < required)
            {
                var capacity = Math.Max(256, _line.Length * 2);
                capacity = Math.Max(required, Math.Min(capacity, _maxLineBytes));
                var grown = new byte[capacity];
                Buffer.BlockCopy(_line, 0, grown, 0, length);
                _line = grown;
            }
            Buffer.BlockCopy(_buffer, _bufferOffset, _line, length, segmentLength);
        }

        private ReadResult Decode(int length, bool endedWithNewline)
        {
            if (endedWithNewline && length > 0 && _line[length - 1] == (byte)'\r') length--;
            try
            {
                return new ReadResult(ReadStatus.Success, length == 0 ? string.Empty : _encoding.GetString(_line, 0, length));
            }
            catch (DecoderFallbackException)
            {
                return new ReadResult(ReadStatus.InvalidEncoding, null);
            }
        }
    }
}
