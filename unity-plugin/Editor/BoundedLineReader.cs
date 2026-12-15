#if UNITY_EDITOR

using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace UnityMCP
{
    internal sealed class BoundedLineReader : IDisposable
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
        private int _maxLineBytes;
        private readonly byte[] _buffer;
        private MemoryStream _lineBuffer;
        private int _bufferOffset;
        private int _bufferCount;

        public BoundedLineReader(Stream stream, Encoding encoding, int maxLineBytes, int bufferSize = 4096)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            if (encoding == null) throw new ArgumentNullException(nameof(encoding));
            if (maxLineBytes < 1) throw new ArgumentOutOfRangeException(nameof(maxLineBytes));
            if (bufferSize < 1) throw new ArgumentOutOfRangeException(nameof(bufferSize));

            _stream = stream;
            _encoding = encoding;
            _maxLineBytes = maxLineBytes;
            _buffer = new byte[bufferSize];
        }

        /// <summary>
        /// The longest line accepted, in bytes. It may change between lines (the handshake is read
        /// with a small limit, raised once the client has authenticated); bytes already read stay
        /// buffered for the next line.
        /// </summary>
        public int MaxLineBytes
        {
            get => _maxLineBytes;
            set
            {
                if (value < 1) throw new ArgumentOutOfRangeException(nameof(value));
                _maxLineBytes = value;
            }
        }

        public async Task<ReadResult> ReadLineAsync(CancellationToken cancellationToken)
        {
            var length = 0;

            while (true)
            {
                if (_bufferOffset == _bufferCount)
                {
                    _bufferCount = await _stream.ReadAsync(_buffer, 0, _buffer.Length, cancellationToken);
                    _bufferOffset = 0;

                    if (_bufferCount == 0)
                    {
                        if (length == 0) return new ReadResult(ReadStatus.EndOfStream, null);
                        return DecodeLine(length, false);
                    }
                }

                var newline = Array.IndexOf(_buffer, (byte)'\n', _bufferOffset, _bufferCount - _bufferOffset);
                var segmentEnd = newline >= 0 ? newline : _bufferCount;
                var segmentLength = segmentEnd - _bufferOffset;

                if (length > _maxLineBytes - segmentLength)
                    return new ReadResult(ReadStatus.TooLong, null);

                if (segmentLength > 0)
                {
                    if (_lineBuffer == null)
                        _lineBuffer = new MemoryStream(Math.Min(_maxLineBytes, Math.Max(_buffer.Length, segmentLength)));
                    var requiredCapacity = length + segmentLength;
                    if (_lineBuffer.Capacity < requiredCapacity)
                        _lineBuffer.Capacity = Math.Min(_maxLineBytes,
                            Math.Max(requiredCapacity, Math.Min(_maxLineBytes, _lineBuffer.Capacity * 2)));
                    _lineBuffer.Write(_buffer, _bufferOffset, segmentLength);
                    length += segmentLength;
                }

                _bufferOffset = newline >= 0 ? newline + 1 : segmentEnd;
                if (newline >= 0)
                    return DecodeLine(length, true);
            }
        }

        private ReadResult DecodeLine(int length, bool endedWithLf)
        {
            if (endedWithLf && length > 0 && _lineBuffer.GetBuffer()[length - 1] == (byte)'\r')
                length--;

            try
            {
                var line = length == 0
                    ? string.Empty
                    : _encoding.GetString(_lineBuffer.GetBuffer(), 0, length);
                return new ReadResult(ReadStatus.Success, line);
            }
            catch (DecoderFallbackException)
            {
                return new ReadResult(ReadStatus.InvalidEncoding, null);
            }
            finally
            {
                _lineBuffer?.SetLength(0);
            }
        }

        public void Dispose()
        {
            _lineBuffer?.Dispose();
        }
    }
}

#endif
