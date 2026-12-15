// UnityPackageArchive — reads and filters .unitypackage files without
// importing them. A .unitypackage is a gzip'd tar of one folder per asset GUID
// (<guid>/pathname, <guid>/asset, <guid>/asset.meta, <guid>/preview.png); Asset
// Store downloads additionally carry their product metadata as JSON in the gzip
// header's extra field (subfield "A$"), which is what lets a cached package be
// matched to its productId offline. Unity 6.3+ signed packages add a
// non-GUID attestation entry at the start of the tarball.
//
// Pure: System.IO + System.IO.Compression only (no Unity API), so it can run
// on a worker thread and be unit-tested on synthetic archives.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;

namespace UnityMCP
{
    /// <summary>Product metadata Unity embeds in an Asset Store package's gzip header.</summary>
    internal sealed class UnityPackageHeaderInfo
    {
        public long ProductId;
        public string Title;
        public string Version;
        public long VersionId;
        public long UploadId;
        public string PublisherName;
        public long PublisherId;
        public string Category;
        public string UnityVersion;
        public string PublishedDate;

        public Dictionary<string, object> ToDict()
        {
            var d = new Dictionary<string, object>();
            if (ProductId > 0) d["productId"] = ProductId;
            if (!string.IsNullOrEmpty(Title)) d["title"] = Title;
            if (!string.IsNullOrEmpty(Version)) d["version"] = Version;
            if (VersionId > 0) d["versionId"] = VersionId;
            if (UploadId > 0) d["uploadId"] = UploadId;
            if (!string.IsNullOrEmpty(PublisherName)) d["publisher"] = PublisherName;
            if (!string.IsNullOrEmpty(Category)) d["category"] = Category;
            if (!string.IsNullOrEmpty(UnityVersion)) d["unityVersion"] = UnityVersion;
            if (!string.IsNullOrEmpty(PublishedDate)) d["publishedDate"] = PublishedDate;
            return d;
        }
    }

    /// <summary>One asset (GUID folder) of a package.</summary>
    internal sealed class UnityPackageEntry
    {
        public string Guid;
        /// <summary>Project-relative destination path recorded in the package ("Assets/…").</summary>
        public string Path;
        /// <summary>Byte size of the asset payload; 0 for folders.</summary>
        public long Size;
        public bool HasAsset;
        public bool HasMeta;
        public bool HasPreview;
        /// <summary>A GUID folder without an asset payload is a folder entry.</summary>
        public bool IsFolder => !HasAsset;
    }

    internal sealed class UnityPackageListing
    {
        public UnityPackageHeaderInfo Header;
        public readonly List<UnityPackageEntry> Entries = new List<UnityPackageEntry>();
        /// <summary>Tar entries outside the GUID-folder layout (attestation, package-manager manifest, …).</summary>
        public readonly List<string> ExtraEntries = new List<string>();
        /// <summary>GUID folders that had no pathname (skipped by Unity's importer too).</summary>
        public int OrphanGuidFolders;
        public long UncompressedBytes;
        /// <summary>False when the archive ends without the tar end marker (an interrupted download or copy).</summary>
        public bool Complete = true;

        public bool HasAttestation
        {
            get
            {
                foreach (var e in ExtraEntries)
                    if (e.IndexOf("attest", StringComparison.OrdinalIgnoreCase) >= 0 || e.EndsWith(".sig", StringComparison.OrdinalIgnoreCase)) return true;
                return false;
            }
        }

        public bool HasPackageManagerManifest
        {
            get
            {
                foreach (var e in ExtraEntries)
                    if (e.StartsWith("packagemanagermanifest", StringComparison.OrdinalIgnoreCase)) return true;
                return false;
            }
        }
    }

    internal sealed class UnityPackageFormatException : Exception
    {
        public UnityPackageFormatException(string message) : base(message) { }
    }

    internal static class UnityPackageArchive
    {
        private const int Block = 512;
        /// <summary>Upper bound for the small text members we keep in memory (pathname, pax headers).</summary>
        private const int MaxSmallMember = 64 * 1024;

        // ─── gzip header metadata ─────────────────────────────────────

        /// <summary>
        /// Reads the Asset Store JSON from the gzip header's extra field ("A$").
        /// Returns null when the file is not gzip or carries no such metadata
        /// (packages exported locally have none). Throws only on I/O errors.
        /// </summary>
        public static UnityPackageHeaderInfo ReadHeaderInfo(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096))
                return ReadHeaderInfo(fs);
        }

        public static UnityPackageHeaderInfo ReadHeaderInfo(Stream s)
        {
            var json = ReadHeaderJson(s, out _);
            return json == null ? null : ParseHeaderJson(json);
        }

        /// <summary>The raw gzip extra field (for copying into a filtered package) and the "A$" JSON inside it.</summary>
        internal static string ReadHeaderJson(Stream s, out byte[] extraField)
        {
            extraField = null;
            var head = ReadExactly(s, 10);
            if (head == null || head[0] != 0x1f || head[1] != 0x8b) return null;
            const byte FEXTRA = 4;
            if ((head[3] & FEXTRA) == 0) return null;
            var xlenBytes = ReadExactly(s, 2);
            if (xlenBytes == null) return null;
            var xlen = xlenBytes[0] | (xlenBytes[1] << 8);
            var extra = ReadExactly(s, xlen);
            if (extra == null) return null;
            extraField = extra;
            var i = 0;
            while (i + 4 <= extra.Length)
            {
                var len = extra[i + 2] | (extra[i + 3] << 8);
                if (i + 4 + len > extra.Length) break;
                if (extra[i] == (byte)'A' && extra[i + 1] == (byte)'$')
                    return Encoding.UTF8.GetString(extra, i + 4, len);
                i += 4 + len;
            }
            return null;
        }

        /// <summary>Pure: Asset Store header JSON → info (null when it is not an object).</summary>
        internal static UnityPackageHeaderInfo ParseHeaderJson(string json)
        {
            if (!(MiniJSON.Deserialize(json) is Dictionary<string, object> d)) return null;
            var info = new UnityPackageHeaderInfo
            {
                Title = Str(d, "title"),
                Version = Str(d, "version"),
                VersionId = Long(d, "version_id"),
                UploadId = Long(d, "upload_id"),
                UnityVersion = Str(d, "unity_version"),
                PublishedDate = Str(d, "pubdate"),
            };
            info.ProductId = Long(d, "id");
            if (info.ProductId <= 0 && d.TryGetValue("link", out var link) && link is Dictionary<string, object> ld)
                info.ProductId = Long(ld, "id");
            if (d.TryGetValue("publisher", out var pub) && pub is Dictionary<string, object> pd)
            {
                info.PublisherName = Str(pd, "label");
                info.PublisherId = Long(pd, "id");
            }
            if (d.TryGetValue("category", out var cat) && cat is Dictionary<string, object> cd)
                info.Category = Str(cd, "label");
            return info;
        }

        private static string Str(Dictionary<string, object> d, string key) =>
            d.TryGetValue(key, out var v) && v != null ? v.ToString() : null;

        private static long Long(Dictionary<string, object> d, string key)
        {
            if (!d.TryGetValue(key, out var v) || v == null) return 0;
            switch (v)
            {
                case long l: return l;
                case double db: return (long)db;
                case int i: return i;
            }
            return long.TryParse(v.ToString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
        }

        // ─── tar listing ──────────────────────────────────────────────

        /// <summary>Lists a .unitypackage on disk (decompresses the whole stream; no files are extracted).</summary>
        public static UnityPackageListing Read(string path, CancellationToken ct = default, Action<long, long> progress = null)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16))
            {
                var header = ReadHeaderInfo(fs);
                fs.Position = 0;
                var total = fs.Length;
                var listing = Read(fs, ct, progress == null ? (Action<long>)null : _ => progress(fs.Position, total));
                listing.Header = header;
                return listing;
            }
        }

        /// <summary>Lists a gzip'd tar stream (the stream is consumed).</summary>
        public static UnityPackageListing Read(Stream gzipStream, CancellationToken ct = default, Action<long> progress = null)
        {
            var listing = new UnityPackageListing();
            var byGuid = new Dictionary<string, UnityPackageEntry>(StringComparer.OrdinalIgnoreCase);
            var order = new List<string>();
            using (var gz = new GZipStream(gzipStream, CompressionMode.Decompress, leaveOpen: true))
            {
                var reader = new TarReader(gz);
                var lastReport = 0L;
                while (reader.Next(out var member))
                {
                    ct.ThrowIfCancellationRequested();
                    if (progress != null && reader.Position - lastReport > (16 << 20)) { lastReport = reader.Position; progress(reader.Position); }
                    if (!member.IsFile) { reader.Skip(member); continue; }
                    if (!SplitGuidMember(member.Name, out var guid, out var leaf))
                    {
                        listing.ExtraEntries.Add(member.Name);
                        reader.Skip(member);
                        continue;
                    }
                    if (!byGuid.TryGetValue(guid, out var entry))
                    {
                        entry = new UnityPackageEntry { Guid = guid.ToLowerInvariant() };
                        byGuid[guid] = entry;
                        order.Add(guid);
                    }
                    switch (leaf)
                    {
                        case "pathname":
                            entry.Path = ParsePathname(reader.ReadSmall(member, MaxSmallMember));
                            break;
                        case "asset":
                            entry.HasAsset = true;
                            entry.Size = member.Size;
                            reader.Skip(member);
                            break;
                        case "asset.meta":
                            entry.HasMeta = true;
                            reader.Skip(member);
                            break;
                        case "preview.png":
                            entry.HasPreview = true;
                            reader.Skip(member);
                            break;
                        default:
                            reader.Skip(member);
                            break;
                    }
                }
                listing.UncompressedBytes = reader.Position;
                if (reader.Position == 0) throw new UnityPackageFormatException("empty archive or not a gzip'd tar");
                // tar writers always close the archive with zero blocks; a missing marker means the file was cut short.
                listing.Complete = reader.SawEndMarker;
            }
            foreach (var guid in order)
            {
                var e = byGuid[guid];
                if (string.IsNullOrEmpty(e.Path)) { listing.OrphanGuidFolders++; continue; }
                listing.Entries.Add(e);
            }
            return listing;
        }

        /// <summary>"0123…/asset" → guid + leaf. Tolerates a leading "./". False for non-GUID members.</summary>
        internal static bool SplitGuidMember(string name, out string guid, out string leaf)
        {
            guid = null;
            leaf = null;
            if (string.IsNullOrEmpty(name)) return false;
            var n = name.Replace('\\', '/');
            while (n.StartsWith("./", StringComparison.Ordinal)) n = n.Substring(2);
            var slash = n.IndexOf('/');
            if (slash != 32 || slash == n.Length - 1) return false;
            var g = n.Substring(0, 32);
            if (!IsHexGuid(g)) return false;
            var rest = n.Substring(33);
            if (rest.IndexOf('/') >= 0) return false;
            guid = g;
            leaf = rest;
            return true;
        }

        internal static bool IsHexGuid(string s)
        {
            if (s == null || s.Length != 32) return false;
            foreach (var c in s)
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))) return false;
            return true;
        }

        /// <summary>The pathname member holds the destination path on its first line (later lines are flags such as "00").</summary>
        internal static string ParsePathname(byte[] content)
        {
            if (content == null) return null;
            var text = Encoding.UTF8.GetString(content);
            var nl = text.IndexOfAny(new[] { '\n', '\r' });
            if (nl >= 0) text = text.Substring(0, nl);
            text = text.Trim().Replace('\\', '/');
            return text.Length == 0 ? null : text;
        }

        // ─── filtered copy ────────────────────────────────────────────

        /// <summary>
        /// Writes a new .unitypackage holding only the GUID folders in <paramref name="keepGuids"/>.
        /// The source's gzip extra field (Asset Store product metadata) is carried over so the
        /// import is still attributed to the product; non-GUID members (a signature attestation
        /// that would no longer match, the package-manager manifest) are dropped.
        /// Returns the number of GUID folders written.
        /// </summary>
        public static int WriteFiltered(string sourcePath, string destinationPath, ICollection<string> keepGuids, CancellationToken ct = default)
        {
            var keep = new HashSet<string>(keepGuids, StringComparer.OrdinalIgnoreCase);
            byte[] extra;
            using (var hs = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096))
                ReadHeaderJson(hs, out extra);

            var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destinationPath)));
            using (var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16))
            using (var gzIn = new GZipStream(src, CompressionMode.Decompress))
            using (var dst = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            using (var gzOut = new GzipWriter(dst, extra))
            {
                var reader = new TarReader(gzIn);
                while (reader.Next(out var member))
                {
                    ct.ThrowIfCancellationRequested();
                    string guid = null;
                    var keepIt = member.IsFile
                        ? SplitGuidMember(member.Name, out guid, out _) && keep.Contains(guid)
                        : member.IsDirectory && IsKeptDirectory(member.Name, keep);
                    if (!keepIt) { reader.Skip(member); continue; }
                    if (guid != null) written.Add(guid);
                    reader.CopyMember(member, gzOut);
                }
                var zero = new byte[Block * 2];
                gzOut.Write(zero, 0, zero.Length);
            }
            return written.Count;
        }

        private static bool IsKeptDirectory(string name, HashSet<string> keep)
        {
            var n = name.Replace('\\', '/').TrimEnd('/');
            while (n.StartsWith("./", StringComparison.Ordinal)) n = n.Substring(2);
            return IsHexGuid(n) && keep.Contains(n);
        }

        /// <summary>Selection for a partial import: entries matching any prefix plus their ancestor folder entries (so folder GUIDs match the package).</summary>
        internal static HashSet<string> SelectGuids(IList<UnityPackageEntry> entries, IList<string> onlyPaths, out List<string> unmatchedPrefixes)
        {
            unmatchedPrefixes = new List<string>();
            var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (onlyPaths == null || onlyPaths.Count == 0)
            {
                foreach (var e in entries) selected.Add(e.Guid);
                return selected;
            }
            var folderByPath = new Dictionary<string, UnityPackageEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in entries)
                if (e.IsFolder) folderByPath[e.Path.TrimEnd('/')] = e;
            foreach (var raw in onlyPaths)
            {
                var prefix = (raw ?? "").Replace('\\', '/').Trim().TrimEnd('/');
                if (prefix.Length == 0) continue;
                var matched = false;
                foreach (var e in entries)
                {
                    if (!PathMatchesPrefix(e.Path, prefix)) continue;
                    matched = true;
                    selected.Add(e.Guid);
                }
                if (!matched) unmatchedPrefixes.Add(raw);
            }
            // Ancestor folders of every selected entry.
            foreach (var e in entries)
            {
                if (!selected.Contains(e.Guid)) continue;
                var p = e.Path.TrimEnd('/');
                for (var slash = p.LastIndexOf('/'); slash > 0; slash = p.LastIndexOf('/', slash - 1))
                    if (folderByPath.TryGetValue(p.Substring(0, slash), out var folder)) selected.Add(folder.Guid);
            }
            return selected;
        }

        /// <summary>Exact path or a folder prefix ("Assets/Pack" covers "Assets/Pack/x.png" but not "Assets/Pack2/x.png"); case-insensitive like Unity's asset paths.</summary>
        internal static bool PathMatchesPrefix(string path, string prefix)
        {
            if (path == null || string.IsNullOrEmpty(prefix)) return false;
            var p = path.TrimEnd('/');
            if (string.Equals(p, prefix, StringComparison.OrdinalIgnoreCase)) return true;
            return p.Length > prefix.Length && p[prefix.Length] == '/' && p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        // ─── minimal tar reader (ustar + GNU long names + pax path) ───

        internal sealed class TarMember
        {
            public string Name;
            public long Size;
            public char Type;
            /// <summary>Raw header blocks (including preceding long-name/pax blocks) for verbatim copying.</summary>
            public byte[] HeaderBytes;
            public bool IsFile => Type == '0' || Type == '\0' || Type == '7';
            public bool IsDirectory => Type == '5';
        }

        internal sealed class TarReader
        {
            private readonly Stream _s;
            private readonly byte[] _block = new byte[Block];
            private readonly byte[] _buffer = new byte[1 << 16];
            public long Position { get; private set; }
            public bool SawEndMarker { get; private set; }

            public TarReader(Stream s) { _s = s; }

            public bool Next(out TarMember member)
            {
                member = null;
                string longName = null;
                var prefixBlocks = new MemoryStream();
                while (true)
                {
                    if (!ReadBlock()) return false;
                    if (IsZeroBlock(_block)) { SawEndMarker = true; return false; }
                    var type = (char)_block[156];
                    var size = ParseSize(_block, 124);
                    var name = ParseName(_block);
                    if (type == 'L' || type == 'x')
                    {
                        prefixBlocks.Write(_block, 0, Block);
                        var data = ReadPayload(size, prefixBlocks);
                        if (type == 'L')
                            longName = Encoding.UTF8.GetString(data).TrimEnd('\0');
                        else
                        {
                            var pax = ParsePaxPath(data);
                            if (pax != null) longName = pax;
                        }
                        continue;
                    }
                    if (type == 'g')
                    {
                        // Global pax header: applies to nothing we read; drop it.
                        ReadPayload(size, null);
                        continue;
                    }
                    prefixBlocks.Write(_block, 0, Block);
                    member = new TarMember { Name = longName ?? name, Size = size, Type = type, HeaderBytes = prefixBlocks.ToArray() };
                    return true;
                }
            }

            public void Skip(TarMember m) => Drain(Padded(m.Size), null);

            public byte[] ReadSmall(TarMember m, int max)
            {
                if (m.Size > max) { Skip(m); return null; }
                var data = new byte[m.Size];
                ReadFully(data, (int)m.Size);
                Drain(Padded(m.Size) - m.Size, null);
                return data;
            }

            public void CopyMember(TarMember m, Stream output)
            {
                output.Write(m.HeaderBytes, 0, m.HeaderBytes.Length);
                Drain(Padded(m.Size), output);
            }

            private byte[] ReadPayload(long size, MemoryStream raw)
            {
                if (size < 0 || size > MaxSmallMember) throw new UnityPackageFormatException("tar extension header too large (" + size + " bytes)");
                var data = new byte[size];
                ReadFully(data, (int)size);
                raw?.Write(data, 0, data.Length);
                var pad = Padded(size) - size;
                if (raw != null) { var zeros = new byte[pad]; raw.Write(zeros, 0, zeros.Length); }
                Drain(pad, null);
                return data;
            }

            private void ReadFully(byte[] buf, int count)
            {
                var off = 0;
                while (off < count)
                {
                    var n = _s.Read(buf, off, count - off);
                    if (n <= 0) throw new UnityPackageFormatException("unexpected end of archive");
                    off += n;
                    Position += n;
                }
            }

            private void Drain(long count, Stream output)
            {
                while (count > 0)
                {
                    var n = _s.Read(_buffer, 0, (int)Math.Min(_buffer.Length, count));
                    if (n <= 0) throw new UnityPackageFormatException("unexpected end of archive");
                    output?.Write(_buffer, 0, n);
                    count -= n;
                    Position += n;
                }
            }

            private bool ReadBlock()
            {
                var off = 0;
                while (off < Block)
                {
                    var n = _s.Read(_block, off, Block - off);
                    if (n <= 0)
                    {
                        if (off == 0) return false;
                        throw new UnityPackageFormatException("truncated tar header");
                    }
                    off += n;
                }
                Position += Block;
                return true;
            }
        }

        private static long Padded(long size) => (size + Block - 1) / Block * Block;

        private static bool IsZeroBlock(byte[] b)
        {
            for (var i = 0; i < Block; i++) if (b[i] != 0) return false;
            return true;
        }

        private static string ParseName(byte[] h)
        {
            var name = CString(h, 0, 100);
            // ustar prefix field
            if (h[257] == 'u' && h[258] == 's' && h[259] == 't' && h[260] == 'a' && h[261] == 'r')
            {
                var prefix = CString(h, 345, 155);
                if (prefix.Length > 0) name = prefix + "/" + name;
            }
            return name;
        }

        private static string CString(byte[] b, int offset, int length)
        {
            var end = offset;
            while (end < offset + length && b[end] != 0) end++;
            return Encoding.UTF8.GetString(b, offset, end - offset);
        }

        /// <summary>Octal ASCII, or GNU base-256 when the high bit of the first byte is set.</summary>
        internal static long ParseSize(byte[] h, int offset)
        {
            if ((h[offset] & 0x80) != 0)
            {
                long v = h[offset] & 0x7f;
                for (var i = 1; i < 12; i++) v = (v << 8) | h[offset + i];
                return v;
            }
            long result = 0;
            var digits = false;
            for (var i = 0; i < 12; i++)
            {
                var c = h[offset + i];
                if (c == ' ' && !digits) continue;
                if (c == 0 || c == ' ') break;
                if (c < '0' || c > '7') throw new UnityPackageFormatException("invalid tar size field");
                result = result * 8 + (c - '0');
                digits = true;
            }
            return result;
        }

        private static string ParsePaxPath(byte[] data)
        {
            // Records: "<len> key=value\n"
            var text = Encoding.UTF8.GetString(data);
            var i = 0;
            while (i < text.Length)
            {
                var sp = text.IndexOf(' ', i);
                if (sp < 0) break;
                if (!int.TryParse(text.Substring(i, sp - i), out var len) || len <= 0 || i + len > text.Length) break;
                var record = text.Substring(sp + 1, len - (sp - i) - 2);
                if (record.StartsWith("path=", StringComparison.Ordinal)) return record.Substring(5);
                i += len;
            }
            return null;
        }

        private static byte[] ReadExactly(Stream s, int count)
        {
            var buf = new byte[count];
            var off = 0;
            while (off < count)
            {
                var n = s.Read(buf, off, count - off);
                if (n <= 0) return null;
                off += n;
            }
            return buf;
        }

        // ─── gzip writer that keeps a custom extra field ──────────────

        /// <summary>
        /// gzip member = header (with FEXTRA when given) + raw deflate + CRC32 + ISIZE.
        /// GZipStream cannot write an extra field, which is where the Asset Store
        /// product metadata lives.
        /// </summary>
        internal sealed class GzipWriter : Stream
        {
            private readonly Stream _inner;
            private readonly DeflateStream _deflate;
            private uint _crc = 0xffffffffu;
            private long _length;
            private bool _closed;

            public GzipWriter(Stream inner, byte[] extraField)
            {
                _inner = inner;
                var hasExtra = extraField != null && extraField.Length > 0 && extraField.Length <= 0xffff;
                var header = new byte[] { 0x1f, 0x8b, 8, (byte)(hasExtra ? 4 : 0), 0, 0, 0, 0, 0, 255 };
                _inner.Write(header, 0, header.Length);
                if (hasExtra)
                {
                    _inner.WriteByte((byte)(extraField.Length & 0xff));
                    _inner.WriteByte((byte)(extraField.Length >> 8));
                    _inner.Write(extraField, 0, extraField.Length);
                }
                _deflate = new DeflateStream(_inner, CompressionLevel.Fastest, leaveOpen: true);
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                _crc = Crc32.Update(_crc, buffer, offset, count);
                _length += count;
                _deflate.Write(buffer, offset, count);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing && !_closed)
                {
                    _closed = true;
                    _deflate.Dispose();
                    var crc = _crc ^ 0xffffffffu;
                    var size = (uint)(_length & 0xffffffff);
                    var trailer = new[]
                    {
                        (byte)crc, (byte)(crc >> 8), (byte)(crc >> 16), (byte)(crc >> 24),
                        (byte)size, (byte)(size >> 8), (byte)(size >> 16), (byte)(size >> 24)
                    };
                    _inner.Write(trailer, 0, trailer.Length);
                    _inner.Flush();
                }
                base.Dispose(disposing);
            }

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => _length;
            public override long Position { get => _length; set => throw new NotSupportedException(); }
            public override void Flush() => _deflate.Flush();
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }

        internal static class Crc32
        {
            private static readonly uint[] Table = Build();

            private static uint[] Build()
            {
                var t = new uint[256];
                for (uint i = 0; i < 256; i++)
                {
                    var c = i;
                    for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xedb88320u ^ (c >> 1) : c >> 1;
                    t[i] = c;
                }
                return t;
            }

            public static uint Update(uint crc, byte[] buffer, int offset, int count)
            {
                for (var i = offset; i < offset + count; i++) crc = Table[(crc ^ buffer[i]) & 0xff] ^ (crc >> 8);
                return crc;
            }
        }
    }
}

#endif
