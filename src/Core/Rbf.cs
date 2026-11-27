using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml;

namespace ViceViewerVI.Core;

// RBF0: RAGE binary-format data with names in the file (the same scheme as RDR 2's RBF). A stream of
// {u8 name index, u8 type}; a name index equal to the count read so far adds a name (u16 length + chars).
// Types: 0x00 element (u16, u16, u16 attribute count; the first N values are attributes), 0x10 u32, 0x20 true,
// 0x30 false, 0x40 float, 0x50 float3, 0x60 string (u16 length). FF FF closes an element; FD FF = text (u32 length, NUL-terminated).
// Newer files put FB FF + u16 version after the magic; in version 1 numbers are 8 bytes (u64, double), float3 stays 3 x 4.
public sealed class RbfNode
{
    public string Name = "";
    public string? Value;                  // leaf value, as text
    public string? Kind;                   // u32, bool, float, vec3, string, bytes
    public List<(string name, string value)> Attributes = new();
    public List<RbfNode> Children = new();
    public string? Text;                   // FD FF text content
}

public static class Rbf
{
    public static RbfNode Parse(byte[] b)
    {
        if (b.Length < 4 || Encoding.ASCII.GetString(b, 0, 4) != "RBF0") throw new InvalidDataException("not RBF0");
        int p = 4;
        bool wide = false;   // version 1 (FB FF 01 00 after the magic): integers and floats are 8 bytes
        if (b.Length >= 8 && b[4] == 0xFB && b[5] == 0xFF) { p = 8; wide = b[6] >= 1; }
        var names = new List<string>();
        var stack = new Stack<(RbfNode node, int pendingAttrs)>();
        RbfNode? root = null;
        byte U8() { if (p >= b.Length) throw new InvalidDataException($"RBF0 ends early at {p}"); return b[p++]; }
        ushort U16() { if (p + 2 > b.Length) throw new InvalidDataException($"RBF0 ends early at {p}"); var v = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(p)); p += 2; return v; }
        uint U32() { if (p + 4 > b.Length) throw new InvalidDataException($"RBF0 ends early at {p}"); var v = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(p)); p += 4; return v; }
        ulong U64() { if (p + 8 > b.Length) throw new InvalidDataException($"RBF0 ends early at {p}"); var v = BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(p)); p += 8; return v; }
        double F() => wide ? BitConverter.Int64BitsToDouble((long)U64()) : BitConverter.Int32BitsToSingle((int)U32());
        string Str(int n) { if (p + n > b.Length) throw new InvalidDataException($"RBF0 string past the end at {p}"); var s = Encoding.UTF8.GetString(b, p, n); p += n; return s; }
        string V() => BitConverter.Int32BitsToSingle((int)U32()).ToString("R", CultureInfo.InvariantCulture);
        string Fl(double f) => wide ? f.ToString("R", CultureInfo.InvariantCulture) : ((float)f).ToString("R", CultureInfo.InvariantCulture);

        while (true)
        {
            int idx = U8();
            if (idx == 0xFF)
            {
                if (U8() != 0xFF) throw new InvalidDataException($"RBF0: bad close at {p - 1}");
                if (stack.Count == 0) throw new InvalidDataException("RBF0: close without element");
                var closed = stack.Pop().node;
                if (stack.Count == 0) { root = closed; break; }
                continue;
            }
            if (idx == 0xFD)
            {
                if (U8() != 0xFF) throw new InvalidDataException($"RBF0: bad text marker at {p - 1}");
                uint len = U32();
                if (stack.Count == 0 || p + len > b.Length) throw new InvalidDataException($"RBF0: bad text block at {p}");
                var t = b.AsSpan(p, (int)len);
                if (t.Length > 0 && t[^1] == 0) t = t[..^1];
                bool printable = true;
                foreach (var c in t) if (c < 0x20 && c is not 9 and not 10 and not 13) { printable = false; break; }
                stack.Peek().node.Text = printable ? Encoding.UTF8.GetString(t) : "hex:" + Convert.ToHexString(t);
                p += (int)len;
                continue;
            }
            int type = U8();
            if (idx == names.Count) names.Add(Str(U16()));
            else if (idx > names.Count) throw new InvalidDataException($"RBF0: name index {idx} of {names.Count} at {p - 2}");
            string name = names[idx];
            if (type == 0)
            {
                U16(); U16(); int attrs = U16();
                var n = new RbfNode { Name = name };
                if (stack.Count > 0) stack.Peek().node.Children.Add(n);
                stack.Push((n, attrs));
                continue;
            }
            string kind, val;
            switch (type)
            {
                case 0x10: kind = wide ? "u64" : "u32"; val = (wide ? U64() : U32()).ToString(CultureInfo.InvariantCulture); break;
                case 0x20: kind = "bool"; val = "true"; break;
                case 0x30: kind = "bool"; val = "false"; break;
                case 0x40: kind = "float"; val = Fl(F()); break;
                case 0x50: kind = "vec3"; val = $"{V()}, {V()}, {V()}"; break;   // 4-byte floats in version 1 too
                case 0x60: kind = "string"; val = Str(U16()); break;
                default: throw new InvalidDataException($"RBF0: unknown value type 0x{type:x2} at {p - 1}");
            }
            if (stack.Count == 0) throw new InvalidDataException("RBF0: value outside an element");
            var (parent, pending) = stack.Pop();
            if (pending > 0) { parent.Attributes.Add((name, val)); stack.Push((parent, pending - 1)); }
            else { parent.Children.Add(new RbfNode { Name = name, Value = val, Kind = kind }); stack.Push((parent, 0)); }
        }
        if (p != b.Length) throw new InvalidDataException($"RBF0: {b.Length - p} bytes after the root element");
        return root;
    }

    public static string ToXml(RbfNode root)
    {
        var sb = new StringBuilder();
        using (var w = XmlWriter.Create(sb, new XmlWriterSettings { Indent = true, OmitXmlDeclaration = false }))
        {
            void Write(RbfNode n)
            {
                w.WriteStartElement(XmlConvert.EncodeLocalName(n.Name));
                foreach (var (an, av) in n.Attributes) w.WriteAttributeString(XmlConvert.EncodeLocalName(an), av);
                if (n.Value != null)
                {
                    if (n.Kind == "string") w.WriteString(n.Value);
                    else if (n.Kind == "vec3")
                    {
                        var v = n.Value.Split(", ");
                        w.WriteAttributeString("x", v[0]); w.WriteAttributeString("y", v[1]); w.WriteAttributeString("z", v[2]);
                    }
                    else w.WriteAttributeString("value", n.Value);
                }
                foreach (var c in n.Children) Write(c);
                if (n.Text != null) w.WriteString(n.Text);
                w.WriteEndElement();
            }
            Write(root);
        }
        return sb.ToString().Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"");   // written as UTF-8
    }

    public static string ToJson(RbfNode root)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            void Write(RbfNode n)
            {
                w.WriteStartObject();
                w.WriteString("name", n.Name);
                if (n.Attributes.Count > 0)
                {
                    w.WriteStartObject("attributes");
                    foreach (var (an, av) in n.Attributes) w.WriteString(an, av);
                    w.WriteEndObject();
                }
                if (n.Value != null) { w.WriteString("type", n.Kind); w.WriteString("value", n.Value); }
                if (n.Text != null) w.WriteString("text", n.Text);
                if (n.Children.Count > 0)
                {
                    w.WriteStartArray("children");
                    foreach (var c in n.Children) Write(c);
                    w.WriteEndArray();
                }
                w.WriteEndObject();
            }
            Write(root);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
