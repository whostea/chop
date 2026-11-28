using System.Buffers.Binary;
using System.Text;

namespace Chop;

/// <summary>Duration and format read from file headers only. Rate/Channels are 0 when the header does not say.</summary>
readonly record struct Meta(double Seconds, int Rate, int Channels);

/// <summary>
/// Reads the duration of an audio file from its container headers without decoding anything,
/// so a dropped file gets its real length on the canvas in well under a millisecond.
/// Supports WAV, AIFF, FLAC, MP3 (Xing/VBRI/CBR), Ogg Vorbis/Opus and MP4/M4A.
/// </summary>
static class Probe
{
    public static Meta? Read(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.RandomAccess);
            var head = new byte[Math.Min(fs.Length, 1 << 16)];
            fs.ReadExactly(head);
            if (head.Length < 12) return null;
            string m4 = Tag(head, 0);
            if (m4 == "RIFF" && Tag(head, 8) == "WAVE") return Wav(fs);
            if (m4 == "FORM" && Tag(head, 8).StartsWith("AIF")) return Aiff(fs);
            if (m4 == "OggS") return Ogg(fs, head);
            if (Tag(head, 4) == "ftyp") return Mp4(fs);
            int skip = m4.StartsWith("ID3") ? 10 + Syncsafe(head, 6) : 0;
            if (skip > 0 && skip + 4 <= fs.Length)
            {
                fs.Position = skip;
                head = new byte[Math.Min(fs.Length - skip, 1 << 16)];
                fs.ReadExactly(head);
            }
            if (Tag(head, 0) == "fLaC") return Flac(head);
            return Mp3(fs, head, skip);
        }
        catch { return null; }
    }

    static string Tag(byte[] b, int o) => o + 4 <= b.Length ? Encoding.Latin1.GetString(b, o, 4) : "";
    static int Syncsafe(byte[] b, int o) => (b[o] & 0x7F) << 21 | (b[o + 1] & 0x7F) << 14 | (b[o + 2] & 0x7F) << 7 | (b[o + 3] & 0x7F);
    static uint BE32(byte[] b, int o) => BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(o));
    static uint LE32(byte[] b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o));

    static Meta? Wav(FileStream fs)
    {
        var h = new byte[8]; var fmt = new byte[40];
        int ch = 0, rate = 0, align = 0;
        fs.Position = 12;
        while (fs.Position + 8 <= fs.Length)
        {
            fs.ReadExactly(h);
            string id = Tag(h, 0); long size = LE32(h, 4);
            if (id == "fmt ")
            {
                int n = (int)Math.Min(size, fmt.Length);
                fs.ReadExactly(fmt, 0, n);
                ch = BitConverter.ToUInt16(fmt, 2); rate = (int)LE32(fmt, 4); align = BitConverter.ToUInt16(fmt, 12);
                fs.Position += size - n + (size & 1);
            }
            else if (id == "data")
            {
                if (align == 0 || rate == 0) return null;
                long bytes = size == 0 || size == 0xFFFFFFFF || fs.Position + size > fs.Length ? fs.Length - fs.Position : size;
                return new Meta(bytes / align / (double)rate, rate, ch);
            }
            else fs.Position += size + (size & 1);
        }
        return null;
    }

    static Meta? Aiff(FileStream fs)
    {
        var h = new byte[8]; var c = new byte[18];
        fs.Position = 12;
        while (fs.Position + 8 <= fs.Length)
        {
            fs.ReadExactly(h);
            long size = BE32(h, 4);
            if (Tag(h, 0) == "COMM")
            {
                fs.ReadExactly(c);
                int ch = c[0] << 8 | c[1]; uint frames = BE32(c, 2);
                // 80-bit extended sample rate
                int exp = ((c[8] & 0x7F) << 8 | c[9]) - 16383;
                ulong mant = BinaryPrimitives.ReadUInt64BigEndian(c.AsSpan(10));
                double rate = mant * Math.Pow(2, exp - 63);
                return rate > 0 ? new Meta(frames / rate, (int)rate, ch) : null;
            }
            fs.Position += size + (size & 1);
        }
        return null;
    }

    static Meta? Flac(byte[] b)
    {
        // "fLaC", 4-byte block header, then STREAMINFO: rate 20 bits, channels 3, bits 5, total samples 36.
        if (b.Length < 26 || (b[4] & 0x7F) != 0) return null;
        int o = 8 + 10;
        int rate = b[o] << 12 | b[o + 1] << 4 | b[o + 2] >> 4;
        int ch = (b[o + 2] >> 1 & 7) + 1;
        long total = (long)(b[o + 3] & 0x0F) << 32 | BE32(b, o + 4);
        return rate > 0 && total > 0 ? new Meta(total / (double)rate, rate, ch) : null;
    }

    static readonly int[] Br1 = { 0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320 };
    static readonly int[] Br2 = { 0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160 };
    static readonly int[] Sr = { 44100, 48000, 32000 };

    static Meta? Mp3(FileStream fs, byte[] b, int audioStart)
    {
        for (int i = 0; i + 4 < b.Length; i++)
        {
            if (b[i] != 0xFF || (b[i + 1] & 0xE0) != 0xE0) continue;
            int ver = b[i + 1] >> 3 & 3, layer = b[i + 1] >> 1 & 3, bri = b[i + 2] >> 4, sri = b[i + 2] >> 2 & 3, mode = b[i + 3] >> 6;
            if (ver == 1 || layer != 1 || bri == 0 || bri == 15 || sri == 3) continue; // layer III only
            bool v1 = ver == 3;
            int rate = Sr[sri] >> (v1 ? 0 : ver == 2 ? 1 : 2);
            int spf = v1 ? 1152 : 576, ch = mode == 3 ? 1 : 2;
            int kbps = v1 ? Br1[bri] : Br2[bri];
            int side = v1 ? (ch == 1 ? 17 : 32) : (ch == 1 ? 9 : 17);
            int x = i + 4 + side;
            if (x + 12 <= b.Length && (Tag(b, x) == "Xing" || Tag(b, x) == "Info") && (BE32(b, x + 4) & 1) != 0)
                return new Meta(BE32(b, x + 8) * (double)spf / rate, rate, ch);
            if (i + 36 + 18 <= b.Length && Tag(b, i + 36) == "VBRI")
                return new Meta(BE32(b, i + 36 + 14) * (double)spf / rate, rate, ch);
            // Constant bitrate: size / bitrate.
            long bytes = fs.Length - audioStart - i;
            if (fs.Length > 128) { var t = new byte[3]; fs.Position = fs.Length - 128; fs.ReadExactly(t); if (t[0] == 'T' && t[1] == 'A' && t[2] == 'G') bytes -= 128; }
            return new Meta(bytes * 8.0 / (kbps * 1000), rate, ch);
        }
        return null;
    }

    static Meta? Ogg(FileStream fs, byte[] b)
    {
        int segs = b[26], p = 27 + segs;
        int rate, ch; long preskip = 0;
        if (p + 16 <= b.Length && b[p] == 1 && Encoding.Latin1.GetString(b, p + 1, 6) == "vorbis") { ch = b[p + 11]; rate = (int)LE32(b, p + 12); }
        else if (p + 12 <= b.Length && Encoding.Latin1.GetString(b, p, 8) == "OpusHead") { ch = b[p + 9]; preskip = BitConverter.ToUInt16(b, p + 10); rate = 48000; }
        else return null;
        // The last page's granule position is the total sample count.
        int n = (int)Math.Min(fs.Length, 1 << 16);
        var tail = new byte[n];
        fs.Position = fs.Length - n; fs.ReadExactly(tail);
        for (int i = n - 14; i >= 0; i--)
            if (tail[i] == 'O' && tail[i + 1] == 'g' && tail[i + 2] == 'g' && tail[i + 3] == 'S')
            {
                long gran = BitConverter.ToInt64(tail, i + 6);
                return gran > 0 && rate > 0 ? new Meta((gran - preskip) / (double)rate, rate, ch) : null;
            }
        return null;
    }

    static Meta? Mp4(FileStream fs)
    {
        // Walk top-level boxes to moov, then find mvhd inside it (moov may sit at the end of the file).
        var h = new byte[16];
        long pos = 0, end = fs.Length; bool inMoov = false;
        while (pos + 8 <= end)
        {
            fs.Position = pos; fs.ReadExactly(h, 0, 8);
            long size = BE32(h, 0); string type = Tag(h, 4); int hdr = 8;
            if (size == 1) { fs.ReadExactly(h, 8, 8); size = (long)BinaryPrimitives.ReadUInt64BigEndian(h.AsSpan(8)); hdr = 16; }
            else if (size == 0) size = end - pos;
            if (size < hdr) return null;
            if (!inMoov && type == "moov") { inMoov = true; end = pos + size; pos += hdr; continue; }
            if (inMoov && type == "mvhd")
            {
                var d = new byte[32]; fs.ReadExactly(d);
                bool v1 = d[0] == 1;
                double scale = BE32(d, v1 ? 20 : 12);
                double dur = v1 ? BinaryPrimitives.ReadUInt64BigEndian(d.AsSpan(24)) : BE32(d, 16);
                return scale > 0 && dur > 0 ? new Meta(dur / scale, 0, 0) : null;
            }
            pos += size;
        }
        return null;
    }
}
