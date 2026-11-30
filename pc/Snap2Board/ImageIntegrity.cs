namespace Snap2Board;

/// <summary>
/// 只做「文件是不是被截断」的结构检查：截断的 JPEG 常常还能解出上半张，
/// 哈希也可能和手机索引自洽，只能靠结束标记判断。
/// </summary>
internal static class ImageIntegrity
{
    private const int HeadProbe = 32;
    private const int TailProbe = 32;

    private static readonly byte[] PngEnd =
    {
        0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82
    };

    public static bool LooksComplete(byte[] data, string mime, string name)
    {
        if (data.Length < 2) return false;
        var head = data.AsSpan(0, Math.Min(HeadProbe, data.Length));
        var tail = data.AsSpan(Math.Max(0, data.Length - TailProbe));
        return Check(data.Length, head, tail, mime, name);
    }

    public static bool LooksComplete(string path, string mime, string name)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var length = stream.Length;
            if (length < 2) return false;
            var headLength = (int)Math.Min(HeadProbe, length);
            var head = new byte[headLength];
            stream.ReadExactly(head);
            var tailLength = (int)Math.Min(TailProbe, length);
            var tail = new byte[tailLength];
            stream.Seek(-tailLength, SeekOrigin.End);
            stream.ReadExactly(tail);
            return Check(length, head, tail, mime, name);
        }
        catch
        {
            return false;
        }
    }

    private static bool Check(long length, ReadOnlySpan<byte> head, ReadOnlySpan<byte> tail, string mime, string name)
    {
        return KindOf(mime, name) switch
        {
            Kind.Jpeg => IsJpeg(tail),
            Kind.Png => IsPng(head, tail),
            Kind.Gif => IsGif(head, tail),
            Kind.Webp => IsWebp(length, head),
            _ => true
        };
    }

    private static bool IsJpeg(ReadOnlySpan<byte> tail)
    {
        // 熵编码数据里 0xFF 一定被转义，所以以 FFD9 结尾就说明 EOI 真的写完了；
        // 魅族相机会在照片尾部附加一张完整 PNG，这种也要接受
        return (tail.Length >= 2 && tail[^2] == 0xFF && tail[^1] == 0xD9) ||
               tail.EndsWith(PngEnd);
    }

    private static bool IsPng(ReadOnlySpan<byte> head, ReadOnlySpan<byte> tail)
    {
        ReadOnlySpan<byte> signature = stackalloc byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        return head.Length >= 8 && head[..8].SequenceEqual(signature) && tail.EndsWith(PngEnd);
    }

    private static bool IsGif(ReadOnlySpan<byte> head, ReadOnlySpan<byte> tail) =>
        head.Length >= 6 &&
        (head[..6].SequenceEqual("GIF87a"u8) || head[..6].SequenceEqual("GIF89a"u8)) &&
        tail.Length >= 1 && tail[^1] == 0x3B;

    private static bool IsWebp(long length, ReadOnlySpan<byte> head)
    {
        if (head.Length < 12 ||
            !head[..4].SequenceEqual("RIFF"u8) ||
            !head[8..12].SequenceEqual("WEBP"u8))
        {
            return false;
        }
        var declared = (long)BitConverter.ToUInt32(head[4..8]) + 8;
        // RIFF 声明的长度不能超过实际字节数，否则就是被截断
        return length >= declared;
    }

    private enum Kind { Other, Jpeg, Png, Gif, Webp }

    private static Kind KindOf(string mime, string name)
    {
        var kind = mime.ToLowerInvariant() switch
        {
            "image/jpeg" or "image/jpg" or "image/pjpeg" => Kind.Jpeg,
            "image/png" => Kind.Png,
            "image/gif" => Kind.Gif,
            "image/webp" => Kind.Webp,
            _ => Kind.Other
        };
        if (kind != Kind.Other) return kind;
        return Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => Kind.Jpeg,
            ".png" => Kind.Png,
            ".gif" => Kind.Gif,
            ".webp" => Kind.Webp,
            _ => Kind.Other
        };
    }
}
