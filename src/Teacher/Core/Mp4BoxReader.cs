using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace ClassroomCast.Teacher.Core;

/// <summary>
/// 从流中按 MP4 box 边界读取数据，区分初始化段（ftyp+moov）与媒体分片（moof+mdat）。
/// </summary>
public static class Mp4BoxReader
{
    /// <summary>
    /// 循环读取 box 直到流结束。每个完整 box 回调一次（含 box 头的完整字节）。
    /// </summary>
    public static async Task ReadBoxesAsync(Stream stream, Func<string, byte[], Task> onBox, CancellationToken ct)
    {
        var header = new byte[8];
        while (!ct.IsCancellationRequested)
        {
            if (!await ReadExactAsync(stream, header, 8, ct)) return;

            uint size32 = BinaryPrimitives.ReadUInt32BigEndian(header);
            string type = Encoding.ASCII.GetString(header, 4, 4);
            long boxSize = size32;
            int headerLen = 8;

            byte[]? extended = null;
            if (size32 == 1) // 64 位扩展长度
            {
                extended = new byte[8];
                if (!await ReadExactAsync(stream, extended, 8, ct)) return;
                boxSize = (long)BinaryPrimitives.ReadUInt64BigEndian(extended);
                headerLen = 16;
            }
            else if (size32 == 0) // 延伸到流末尾
            {
                using var ms = new MemoryStream();
                ms.Write(header);
                var buf = new byte[64 * 1024];
                int n;
                while ((n = await stream.ReadAsync(buf, ct)) > 0)
                    ms.Write(buf, 0, n);
                await onBox(type, ms.ToArray());
                return;
            }

            long payload = boxSize - headerLen;
            if (payload < 0 || payload > 512L * 1024 * 1024) return; // 非法 box，终止

            using var boxMs = new MemoryStream((int)boxSize);
            boxMs.Write(header);
            if (extended != null) boxMs.Write(extended);

            var remaining = payload;
            var chunk = new byte[Math.Min(remaining, 256 * 1024)];
            while (remaining > 0)
            {
                int want = (int)Math.Min(remaining, chunk.Length);
                if (!await ReadExactAsync(stream, chunk, want, ct)) return;
                boxMs.Write(chunk, 0, want);
                remaining -= want;
            }
            await onBox(type, boxMs.ToArray());
        }
    }

    private static async Task<bool> ReadExactAsync(Stream s, byte[] buf, int count, CancellationToken ct)
    {
        int got = 0;
        while (got < count)
        {
            int n = await s.ReadAsync(buf.AsMemory(got, count - got), ct);
            if (n <= 0) return false;
            got += n;
        }
        return true;
    }
}
