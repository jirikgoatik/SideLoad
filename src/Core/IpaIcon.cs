using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SideLoad.Core;

/// <summary>
/// Pulls the app icon out of an .ipa. Xcode stores bundle PNGs in Apple's "CgBI" variant
/// (raw deflate, premultiplied BGRA), which normal decoders reject, so that variant is decoded here.
/// </summary>
public static class IpaIcon
{
    /// <summary>Extracts the largest icon and saves it as a normal PNG. Returns the saved path, or null.</summary>
    public static string? ExtractTo(string ipaPath, string outPng)
    {
        try
        {
            var bmp = Load(ipaPath);
            if (bmp == null) return null;
            Directory.CreateDirectory(Path.GetDirectoryName(outPng)!);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var fs = File.Create(outPng);
            enc.Save(fs);
            return outPng;
        }
        catch { return null; }
    }

    public static BitmapSource? Load(string ipaPath)
    {
        using var zip = ZipFile.OpenRead(ipaPath);
        var infoEntry = zip.Entries.FirstOrDefault(e => Regex.IsMatch(e.FullName, @"^Payload/[^/]+\.app/Info\.plist$", RegexOptions.IgnoreCase));
        if (infoEntry == null) return null;
        var appDir = infoEntry.FullName[..^"Info.plist".Length];

        var names = new List<string>();
        try
        {
            using var s = infoEntry.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            var info = Plist.ParseDict(ms.ToArray());
            foreach (var key in new[] { "CFBundleIcons", "CFBundleIcons~ipad" })
                if (info.Dict(key)?.Dict("CFBundlePrimaryIcon") is { } primary)
                {
                    names.AddRange(primary.Arr("CFBundleIconFiles")?.OfType<string>() ?? Enumerable.Empty<string>());
                    if (primary.Str("CFBundleIconName") is { } n) names.Add(n);
                }
            names.AddRange(info.Arr("CFBundleIconFiles")?.OfType<string>() ?? Enumerable.Empty<string>());
            if (info.Str("CFBundleIconFile") is { } f) names.Add(f);
        }
        catch { }
        if (names.Count == 0) names.Add("AppIcon");

        // every PNG directly in the .app whose name starts with one of the icon names; the biggest file wins
        var candidates = zip.Entries
            .Where(e => e.FullName.StartsWith(appDir, StringComparison.Ordinal) && !e.FullName[appDir.Length..].Contains('/')
                        && e.Name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                        && names.Any(n => e.Name.StartsWith(Path.GetFileNameWithoutExtension(n), StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(e => e.Length)
            .ToList();

        foreach (var entry in candidates)
        {
            using var s = entry.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            var img = Decode(ms.ToArray());
            if (img != null) return img;
        }
        return null;
    }

    public static BitmapSource? Decode(byte[] png)
    {
        if (png.Length < 16) return null;
        if (IsCgbi(png)) return DecodeCgbi(png);
        try
        {
            var dec = BitmapDecoder.Create(new MemoryStream(png), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var f = dec.Frames[0];
            f.Freeze();
            return f;
        }
        catch { return null; }
    }

    private static bool IsCgbi(byte[] b) =>
        b.Length > 16 && b[12] == (byte)'C' && b[13] == (byte)'g' && b[14] == (byte)'B' && b[15] == (byte)'I';

    private static BitmapSource? DecodeCgbi(byte[] b)
    {
        int pos = 8, width = 0, height = 0, colorType = 6, bitDepth = 8;
        using var idat = new MemoryStream();
        while (pos + 8 <= b.Length)
        {
            int len = (b[pos] << 24) | (b[pos + 1] << 16) | (b[pos + 2] << 8) | b[pos + 3];
            var type = System.Text.Encoding.ASCII.GetString(b, pos + 4, 4);
            int data = pos + 8;
            if (len < 0 || data + len > b.Length) break;
            if (type == "IHDR")
            {
                width = (b[data] << 24) | (b[data + 1] << 16) | (b[data + 2] << 8) | b[data + 3];
                height = (b[data + 4] << 24) | (b[data + 5] << 16) | (b[data + 6] << 8) | b[data + 7];
                bitDepth = b[data + 8];
                colorType = b[data + 9];
                if (b[data + 12] != 0) return null; // interlaced CgBI: not supported
            }
            else if (type == "IDAT") idat.Write(b, data, len);
            else if (type == "IEND") break;
            pos = data + len + 4;
        }
        if (width <= 0 || height <= 0 || width > 4096 || height > 4096 || bitDepth != 8 || colorType != 6) return null;

        // raw deflate (no zlib header)
        idat.Position = 0;
        var stride = width * 4;
        var raw = new byte[(stride + 1) * height];
        using (var inflate = new DeflateStream(idat, CompressionMode.Decompress))
        {
            int read = 0, n;
            while (read < raw.Length && (n = inflate.Read(raw, read, raw.Length - read)) > 0) read += n;
            if (read < raw.Length) return null;
        }

        var pixels = new byte[stride * height];
        var prev = new byte[stride];
        var cur = new byte[stride];
        for (int y = 0; y < height; y++)
        {
            int filter = raw[y * (stride + 1)];
            Buffer.BlockCopy(raw, y * (stride + 1) + 1, cur, 0, stride);
            for (int x = 0; x < stride; x++)
            {
                int a = x >= 4 ? cur[x - 4] : 0, up = prev[x], c = x >= 4 ? prev[x - 4] : 0;
                cur[x] = filter switch
                {
                    1 => (byte)(cur[x] + a),
                    2 => (byte)(cur[x] + up),
                    3 => (byte)(cur[x] + ((a + up) >> 1)),
                    4 => (byte)(cur[x] + Paeth(a, up, c)),
                    _ => cur[x],
                };
            }
            Buffer.BlockCopy(cur, 0, pixels, y * stride, stride);
            (prev, cur) = (cur, prev);
        }

        // CgBI pixels are already BGRA premultiplied = WPF's Pbgra32
        var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, pixels, stride);
        bmp.Freeze();
        return bmp;
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    public static BitmapImage? FromFile(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(path);
            bmp.DecodePixelWidth = 208;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }
}
