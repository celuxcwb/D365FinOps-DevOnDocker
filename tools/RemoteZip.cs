// Reads a ZIP (or .nupkg) served over HTTPS with Range support, without downloading the whole file.
// Lists the central directory and extracts selected entries, coalescing nearby entries into larger
// ranges. Every extracted file is checked against the CRC32 in the central directory.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace D365Fo
{
    public sealed class RemoteZipEntry
    {
        public string Name;
        public long CompressedSize;
        public long Size;
        public int Method;
        public uint Crc32;
        public long LocalHeaderOffset;
    }

    public sealed class RemoteZipResult
    {
        public int Files;
        public long Bytes;
        public long DownloadedBytes;
        public int Requests;
        public double Seconds;
    }

    public static class RemoteZip
    {
        static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        static long _downloaded;
        static int _requests;

        static byte[] GetRange(string url, long from, long to)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.Range = new RangeHeaderValue(from, to);
                    using (var resp = Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult())
                    {
                        if ((int)resp.StatusCode != 206) throw new IOException("Range request returned HTTP " + (int)resp.StatusCode);
                        var ms = new MemoryStream((int)(to - from + 1));
                        using (var body = resp.Content.ReadAsStreamAsync().GetAwaiter().GetResult()) body.CopyTo(ms);
                        var data = ms.ToArray();
                        Interlocked.Add(ref _downloaded, data.Length);
                        Interlocked.Increment(ref _requests);
                        return data;
                    }
                }
                catch (Exception) { if (attempt >= 4) throw; Thread.Sleep(1000 * attempt); }
            }
        }

        public static long GetLength(string url)
        {
            var req = new HttpRequestMessage(HttpMethod.Head, url);
            using (var resp = Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult())
            {
                resp.EnsureSuccessStatusCode();
                if (!resp.Content.Headers.ContentLength.HasValue) throw new IOException("No Content-Length.");
                return resp.Content.Headers.ContentLength.Value;
            }
        }

        public static List<RemoteZipEntry> List(string url)
        {
            long length = GetLength(url);
            int tailLen = (int)Math.Min(length, 65557 + 20 + 56);
            var tail = GetRange(url, length - tailLen, length - 1);
            int eocd = -1;
            for (int i = tail.Length - 22; i >= 0; i--)
                if (BitConverter.ToUInt32(tail, i) == 0x06054b50) { eocd = i; break; }
            if (eocd < 0) throw new InvalidDataException("End of central directory not found.");
            long cdSize = BitConverter.ToUInt32(tail, eocd + 12);
            long cdOffset = BitConverter.ToUInt32(tail, eocd + 16);
            long count = BitConverter.ToUInt16(tail, eocd + 10);
            if (cdOffset == 0xFFFFFFFF || cdSize == 0xFFFFFFFF || count == 0xFFFF)
            {
                int loc = eocd - 20;
                if (loc < 0 || BitConverter.ToUInt32(tail, loc) != 0x07064b50) throw new InvalidDataException("ZIP64 locator not found.");
                long z64 = (long)BitConverter.ToUInt64(tail, loc + 8);
                var rec = GetRange(url, z64, z64 + 55);
                if (BitConverter.ToUInt32(rec, 0) != 0x06064b50) throw new InvalidDataException("ZIP64 EOCD not found.");
                count = (long)BitConverter.ToUInt64(rec, 32);
                cdSize = (long)BitConverter.ToUInt64(rec, 40);
                cdOffset = (long)BitConverter.ToUInt64(rec, 48);
            }
            var cd = GetRange(url, cdOffset, cdOffset + cdSize - 1);
            var list = new List<RemoteZipEntry>((int)count);
            var cp437 = Encoding.GetEncoding(437);
            int p = 0;
            while (p + 46 <= cd.Length && BitConverter.ToUInt32(cd, p) == 0x02014b50)
            {
                int flags = BitConverter.ToUInt16(cd, p + 8);
                var e = new RemoteZipEntry
                {
                    Method = BitConverter.ToUInt16(cd, p + 10),
                    Crc32 = BitConverter.ToUInt32(cd, p + 16),
                    CompressedSize = BitConverter.ToUInt32(cd, p + 20),
                    Size = BitConverter.ToUInt32(cd, p + 24),
                };
                int nlen = BitConverter.ToUInt16(cd, p + 28), elen = BitConverter.ToUInt16(cd, p + 30), clen = BitConverter.ToUInt16(cd, p + 32);
                e.LocalHeaderOffset = BitConverter.ToUInt32(cd, p + 42);
                e.Name = ((flags & 0x800) != 0 ? Encoding.UTF8 : cp437).GetString(cd, p + 46, nlen).Replace('\\', '/');
                int x = p + 46 + nlen, xend = x + elen;
                while (x + 4 <= xend)
                {
                    int id = BitConverter.ToUInt16(cd, x), sz = BitConverter.ToUInt16(cd, x + 2), q = x + 4;
                    if (id == 0x0001)
                    {
                        if (e.Size == 0xFFFFFFFF) { e.Size = (long)BitConverter.ToUInt64(cd, q); q += 8; }
                        if (e.CompressedSize == 0xFFFFFFFF) { e.CompressedSize = (long)BitConverter.ToUInt64(cd, q); q += 8; }
                        if (e.LocalHeaderOffset == 0xFFFFFFFF) { e.LocalHeaderOffset = (long)BitConverter.ToUInt64(cd, q); }
                    }
                    x += 4 + sz;
                }
                list.Add(e);
                p += 46 + nlen + elen + clen;
            }
            return list;
        }

        public static RemoteZipResult Extract(string url, IEnumerable<RemoteZipEntry> entries, string destination, string stripPrefix, int parallelism)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            _downloaded = 0; _requests = 0;
            var files = entries.Where(e => !e.Name.EndsWith("/")).OrderBy(e => e.LocalHeaderOffset).ToList();
            // Coalesce: neighbours closer than 1 MB share one request, up to 64 MB per request.
            var groups = new List<List<RemoteZipEntry>>();
            List<RemoteZipEntry> cur = null; long curStart = 0, curEnd = 0;
            foreach (var e in files)
            {
                long end = e.LocalHeaderOffset + 30 + 1024 + e.CompressedSize; // name+extra upper bound
                if (cur != null && e.LocalHeaderOffset - curEnd < (1 << 20) && end - curStart < (64L << 20)) { cur.Add(e); curEnd = Math.Max(curEnd, end); }
                else { cur = new List<RemoteZipEntry> { e }; groups.Add(cur); curStart = e.LocalHeaderOffset; curEnd = end; }
            }
            long length = GetLength(url);
            long bytes = 0;
            Parallel.ForEach(groups, new ParallelOptions { MaxDegreeOfParallelism = parallelism }, g =>
            {
                long start = g[0].LocalHeaderOffset;
                long stop = Math.Min(length - 1, g.Max(e => e.LocalHeaderOffset + 30 + 1024 + e.CompressedSize));
                var buf = GetRange(url, start, stop);
                foreach (var e in g)
                {
                    int o = (int)(e.LocalHeaderOffset - start);
                    if (BitConverter.ToUInt32(buf, o) != 0x04034b50) throw new InvalidDataException("Bad local header: " + e.Name);
                    int nlen = BitConverter.ToUInt16(buf, o + 26), elen = BitConverter.ToUInt16(buf, o + 28);
                    int dataStart = o + 30 + nlen + elen;
                    string rel = e.Name;
                    if (!string.IsNullOrEmpty(stripPrefix))
                    {
                        if (!rel.StartsWith(stripPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                        rel = rel.Substring(stripPrefix.Length);
                    }
                    rel = Uri.UnescapeDataString(rel); // nupkg entries are URL-encoded
                    if (rel.Contains("..")) throw new InvalidDataException("Unsafe path: " + e.Name);
                    string target = Path.Combine(destination, rel.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    using (var src = new MemoryStream(buf, dataStart, (int)e.CompressedSize, false))
                    using (var data = OpenData(src, e))
                    using (var dst = new FileStream(@"\\?\" + target, FileMode.CreateNew, FileAccess.Write))
                    {
                        var crc = new Crc32();
                        var b = new byte[81920]; int n; long total = 0;
                        while ((n = data.Read(b, 0, b.Length)) > 0) { crc.Update(b, n); dst.Write(b, 0, n); total += n; }
                        if (total != e.Size || crc.Value != e.Crc32) throw new InvalidDataException("CRC/size mismatch: " + e.Name);
                        Interlocked.Add(ref bytes, total);
                    }
                }
            });
            return new RemoteZipResult { Files = files.Count, Bytes = bytes, DownloadedBytes = _downloaded, Requests = _requests, Seconds = Math.Round(sw.Elapsed.TotalSeconds, 1) };
        }

        static Stream OpenData(Stream src, RemoteZipEntry e)
        {
            if (e.Method == 8) return new DeflateStream(src, CompressionMode.Decompress);
            if (e.Method == 0) return src;
            throw new NotSupportedException("Method " + e.Method);
        }

        sealed class Crc32
        {
            static readonly uint[] T = Enumerable.Range(0, 256).Select(i => { uint c = (uint)i; for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1; return c; }).ToArray();
            uint _c = 0xFFFFFFFF;
            public void Update(byte[] b, int n) { for (int i = 0; i < n; i++) _c = T[(_c ^ b[i]) & 0xFF] ^ (_c >> 8); }
            public uint Value { get { return _c ^ 0xFFFFFFFF; } }
        }
    }
}
