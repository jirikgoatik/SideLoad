using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace SideLoad.Core;

/// <summary>
/// Minimal property list support. Values map to:
/// dict → Dictionary&lt;string, object&gt;, array → List&lt;object&gt;, string, long, double, bool, byte[], DateTime.
/// </summary>
public static class Plist
{
    // ---------- XML writing ----------

    public static string ToXml(object value)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        sb.Append("<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n");
        sb.Append("<plist version=\"1.0\">\n");
        WriteValue(sb, value, 0);
        sb.Append("</plist>\n");
        return sb.ToString();
    }

    public static byte[] ToXmlBytes(object value) => Encoding.UTF8.GetBytes(ToXml(value));

    private static void WriteValue(StringBuilder sb, object? value, int indent)
    {
        string pad = new('\t', indent);
        switch (value)
        {
            case null:
                sb.Append(pad).Append("<string></string>\n");
                break;
            case string s:
                sb.Append(pad).Append("<string>").Append(Escape(s)).Append("</string>\n");
                break;
            case bool b:
                sb.Append(pad).Append(b ? "<true/>" : "<false/>").Append('\n');
                break;
            case int or long or uint or ulong or short:
                sb.Append(pad).Append("<integer>").Append(Convert.ToString(value, CultureInfo.InvariantCulture)).Append("</integer>\n");
                break;
            case double or float:
                sb.Append(pad).Append("<real>").Append(Convert.ToString(value, CultureInfo.InvariantCulture)).Append("</real>\n");
                break;
            case byte[] data:
                sb.Append(pad).Append("<data>").Append(Convert.ToBase64String(data)).Append("</data>\n");
                break;
            case DateTime dt:
                sb.Append(pad).Append("<date>").Append(dt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)).Append("</date>\n");
                break;
            case IDictionary<string, object> dict:
                sb.Append(pad).Append("<dict>\n");
                foreach (var kv in dict)
                {
                    sb.Append(pad).Append('\t').Append("<key>").Append(Escape(kv.Key)).Append("</key>\n");
                    WriteValue(sb, kv.Value, indent + 1);
                }
                sb.Append(pad).Append("</dict>\n");
                break;
            case System.Collections.IEnumerable list:
                sb.Append(pad).Append("<array>\n");
                foreach (var item in list) WriteValue(sb, item, indent + 1);
                sb.Append(pad).Append("</array>\n");
                break;
            default:
                throw new NotSupportedException($"Plist: unsupported type {value.GetType()}");
        }
    }

    private static string Escape(string s) =>
        s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    // ---------- reading ----------

    /// <summary>Parses an XML or binary plist. Also accepts a bare XML fragment such as "&lt;dict&gt;…&lt;/dict&gt;".</summary>
    public static object Parse(byte[] bytes)
    {
        if (bytes.Length >= 8 && Encoding.ASCII.GetString(bytes, 0, 6) == "bplist")
            return BinaryPlistReader.Read(bytes);
        return ParseXml(Encoding.UTF8.GetString(bytes));
    }

    public static Dictionary<string, object> ParseDict(byte[] bytes) =>
        Parse(bytes) as Dictionary<string, object> ?? throw new FormatException("Plist: root is not a dict");

    public static object ParseXml(string xml)
    {
        xml = xml.TrimStart('﻿', ' ', '\r', '\n', '\t', '\0');
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
        XElement root;
        using (var reader = XmlReader.Create(new StringReader(xml), settings))
            root = XElement.Load(reader);
        if (root.Name.LocalName == "plist")
            root = root.Elements().FirstOrDefault() ?? throw new FormatException("Plist: empty");
        return ReadElement(root);
    }

    private static object ReadElement(XElement e)
    {
        switch (e.Name.LocalName)
        {
            case "dict":
                var dict = new Dictionary<string, object>();
                string? key = null;
                foreach (var child in e.Elements())
                {
                    if (child.Name.LocalName == "key") key = child.Value;
                    else if (key != null) { dict[key] = ReadElement(child); key = null; }
                }
                return dict;
            case "array":
                return e.Elements().Select(ReadElement).ToList();
            case "string": return e.Value;
            case "integer": return long.Parse(e.Value.Trim(), CultureInfo.InvariantCulture);
            case "real": return double.Parse(e.Value.Trim(), CultureInfo.InvariantCulture);
            case "true": return true;
            case "false": return false;
            case "data":
                return Convert.FromBase64String(new string(e.Value.Where(c => !char.IsWhiteSpace(c)).ToArray()));
            case "date":
                return DateTime.Parse(e.Value.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
            default:
                return e.Value;
        }
    }

    // ---------- typed helpers ----------

    public static string? Str(this Dictionary<string, object> d, string key) =>
        d.TryGetValue(key, out var v) ? v as string ?? Convert.ToString(v, CultureInfo.InvariantCulture) : null;

    public static long? Int(this Dictionary<string, object> d, string key) =>
        d.TryGetValue(key, out var v) && v is long or int ? Convert.ToInt64(v) :
        d.TryGetValue(key, out var s) && s is string str && long.TryParse(str, out var n) ? n : null;

    public static byte[]? Data(this Dictionary<string, object> d, string key) =>
        d.TryGetValue(key, out var v) ? v as byte[] ?? (v is string s ? TryB64(s) : null) : null;

    public static Dictionary<string, object>? Dict(this Dictionary<string, object> d, string key) =>
        d.TryGetValue(key, out var v) ? v as Dictionary<string, object> : null;

    public static List<object>? Arr(this Dictionary<string, object> d, string key) =>
        d.TryGetValue(key, out var v) ? v as List<object> : null;

    public static DateTime? Date(this Dictionary<string, object> d, string key) =>
        d.TryGetValue(key, out var v) && v is DateTime dt ? dt : null;

    private static byte[]? TryB64(string s)
    {
        try { return Convert.FromBase64String(s); } catch { return null; }
    }
}

internal static class BinaryPlistReader
{
    public static object Read(byte[] b)
    {
        int t = b.Length - 32;
        int offsetSize = b[t + 6];
        int refSize = b[t + 7];
        long numObjects = (long)BE(b, t + 8, 8);
        long topObject = (long)BE(b, t + 16, 8);
        long tableOffset = (long)BE(b, t + 24, 8);
        var offsets = new long[numObjects];
        for (long i = 0; i < numObjects; i++)
            offsets[i] = (long)BE(b, (int)(tableOffset + i * offsetSize), offsetSize);
        var ctx = new Ctx(b, offsets, refSize);
        return ctx.Obj(topObject, 0);
    }

    private static ulong BE(byte[] b, int pos, int len)
    {
        ulong v = 0;
        for (int i = 0; i < len; i++) v = (v << 8) | b[pos + i];
        return v;
    }

    private sealed class Ctx(byte[] b, long[] offsets, int refSize)
    {
        public object Obj(long index, int depth)
        {
            if (depth > 64) throw new FormatException("bplist: nesting too deep");
            int p = (int)offsets[index];
            byte marker = b[p];
            int hi = marker >> 4, lo = marker & 0xF;
            switch (hi)
            {
                case 0x0:
                    return lo switch { 0x8 => false, 0x9 => true, _ => "" };
                case 0x1:
                {
                    int n = 1 << lo;
                    ulong v = BE(b, p + 1, n);
                    return n == 8 ? (long)v : (long)v;
                }
                case 0x2:
                    return lo == 2
                        ? BitConverter.ToSingle(BitConverter.IsLittleEndian ? b.Skip(p + 1).Take(4).Reverse().ToArray() : b[(p + 1)..(p + 5)])
                        : BitConverter.ToDouble(BitConverter.IsLittleEndian ? b.Skip(p + 1).Take(8).Reverse().ToArray() : b[(p + 1)..(p + 9)]);
                case 0x3:
                {
                    var bytes = b.Skip(p + 1).Take(8).ToArray();
                    if (BitConverter.IsLittleEndian) Array.Reverse(bytes);
                    double secs = BitConverter.ToDouble(bytes);
                    return new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(secs);
                }
                case 0x4:
                {
                    var (len, start) = Len(p, lo);
                    return b[start..(start + len)];
                }
                case 0x5:
                {
                    var (len, start) = Len(p, lo);
                    return Encoding.ASCII.GetString(b, start, len);
                }
                case 0x6:
                {
                    var (len, start) = Len(p, lo);
                    return Encoding.BigEndianUnicode.GetString(b, start, len * 2);
                }
                case 0x8:
                    return (long)BE(b, p + 1, lo + 1);
                case 0xA:
                {
                    var (len, start) = Len(p, lo);
                    var list = new List<object>(len);
                    for (int i = 0; i < len; i++)
                        list.Add(Obj((long)BE(b, start + i * refSize, refSize), depth + 1));
                    return list;
                }
                case 0xD:
                {
                    var (len, start) = Len(p, lo);
                    var dict = new Dictionary<string, object>(len);
                    for (int i = 0; i < len; i++)
                    {
                        var k = Obj((long)BE(b, start + i * refSize, refSize), depth + 1);
                        var v = Obj((long)BE(b, start + (len + i) * refSize, refSize), depth + 1);
                        dict[Convert.ToString(k, CultureInfo.InvariantCulture) ?? ""] = v;
                    }
                    return dict;
                }
                default:
                    return "";
            }
        }

        private (int len, int start) Len(int p, int lo)
        {
            if (lo != 0xF) return (lo, p + 1);
            int intMarker = b[p + 1];
            int n = 1 << (intMarker & 0xF);
            int len = (int)BE(b, p + 2, n);
            return (len, p + 2 + n);
        }
    }
}
