using System.Globalization;
using System.Text;

namespace NetOfd.PdfWriter;

/// <summary>
/// 极简 PDF 对象模型（PDF 1.7）。仅实现本项目 OFD→PDF 所需的对象种类：
/// 布尔/数值/名称/字符串/数组/字典/流/间接引用。
/// <para>零第三方依赖——对象序列化与 xref 由 <see cref="PdfDocument"/> 负责。</para>
/// </summary>
public abstract class PdfObject
{
    /// <summary>对象号（0 表示尚未分配到文档，直接以内联方式写出）。</summary>
    internal int ObjectNumber { get; set; }

    /// <summary>生成号（新对象恒为 0）。</summary>
    internal int GenerationNumber { get; set; }

    /// <summary>写入 PDF 语法。</summary>
    internal abstract void WriteTo(StringBuilder sb);
}

public sealed class PdfNull : PdfObject
{
    public static readonly PdfNull Instance = new();
    private PdfNull() { }
    internal override void WriteTo(StringBuilder sb) => sb.Append("null");
}

public sealed class PdfBoolean : PdfObject
{
    public bool Value { get; }
    public PdfBoolean(bool value) => Value = value;
    internal override void WriteTo(StringBuilder sb) => sb.Append(Value ? "true" : "false");
}

public sealed class PdfNumber : PdfObject
{
    public double Value { get; }
    public bool IsInteger { get; }
    public PdfNumber(double value)
    {
        Value = value;
        IsInteger = Math.Abs(value - Math.Round(value)) < 1e-9;
    }
    internal override void WriteTo(StringBuilder sb)
    {
        if (IsInteger) sb.Append((long)Math.Round(Value));
        else sb.Append(Value.ToString("0.######", CultureInfo.InvariantCulture));
    }
}

/// <summary>PDF Name 对象：以 / 开头，非字母数字字符以 #xx 转义。</summary>
public sealed class PdfName : PdfObject
{
    public string Value { get; }
    public PdfName(string value) => Value = value;
    internal override void WriteTo(StringBuilder sb)
    {
        sb.Append('/');
        foreach (char c in Value)
        {
            if (c > 0x20 && c < 0x7F && c is not ('/' or '#' or '<' or '>' or '(' or ')' or '{' or '}' or '[' or ']' or '%'))
                sb.Append(c);
            else
            {
                byte[] bytes = Encoding.UTF8.GetBytes(c.ToString());
                foreach (byte b in bytes) sb.Append('#').Append(b.ToString("X2"));
            }
        }
    }
}

/// <summary>PDF Literal String：以 ( ) 包裹，转义 ( ) \ 与不可打印字节。</summary>
public sealed class PdfString : PdfObject
{
    private readonly byte[] _bytes;
    public PdfString(byte[] bytes) => _bytes = bytes ?? Array.Empty<byte>();
    public PdfString(string text) : this(Encoding.UTF8.GetBytes(text)) { }
    /// <summary>以 2 字节 CID 序列构造（Identity-H 文本显示串）。</summary>
    public static PdfString FromCids(IEnumerable<int> cids)
    {
        var ms = new MemoryStream();
        foreach (int cid in cids)
        {
            ms.WriteByte((byte)((cid >> 8) & 0xFF));
            ms.WriteByte((byte)(cid & 0xFF));
        }
        return new PdfString(ms.ToArray());
    }

    /// <summary>
    /// 以 PDF 规范的 UTF-16BE（BOM FE FF）文本串构造。
    /// <para>Info 字典标题/作者、书签标题、附件 Unicode 名等含中文的字段必须用此形式，
    /// 直接用 <see cref="PdfString(string)"/> 会把中文按 UTF-8 字节写出，PDF 阅读器解码成乱码。</para>
    /// </summary>
    public static PdfString FromText(string text)
    {
        text ??= string.Empty;
        var bytes = new byte[2 + text.Length * 2];
        bytes[0] = 0xFE; bytes[1] = 0xFF;
        for (int i = 0; i < text.Length; i++)
        {
            ushort c = text[i];
            bytes[2 + i * 2] = (byte)(c >> 8);
            bytes[2 + i * 2 + 1] = (byte)c;
        }
        return new PdfString(bytes);
    }
    internal override void WriteTo(StringBuilder sb)
    {
        sb.Append('(');
        foreach (byte b in _bytes)
        {
            switch (b)
            {
                case (byte)'(': sb.Append("\\("); break;
                case (byte)')': sb.Append("\\)"); break;
                case (byte)'\\': sb.Append("\\\\"); break;
                case (byte)'\r': sb.Append("\\r"); break;
                case (byte)'\n': sb.Append("\\n"); break;
                case (byte)'\t': sb.Append("\\t"); break;
                default:
                    if (b < 0x20 || b >= 0x7F) sb.Append('\\').Append(Convert.ToString(b, 8).PadLeft(3, '0'));
                    else sb.Append((char)b);
                    break;
            }
        }
        sb.Append(')');
    }
}

/// <summary>PDF Hex String：以 &lt; &gt; 包裹，常用于二进制流校验和等。</summary>
public sealed class PdfHexString : PdfObject
{
    private readonly byte[] _bytes;
    public PdfHexString(byte[] bytes) => _bytes = bytes ?? Array.Empty<byte>();
    internal override void WriteTo(StringBuilder sb)
    {
        sb.Append('<');
        foreach (byte b in _bytes) sb.Append(b.ToString("X2"));
        sb.Append('>');
    }
}

public sealed class PdfArray : PdfObject
{
    private readonly List<PdfObject> _items = new();
    public PdfArray(params PdfObject[] items) => _items.AddRange(items);
    public int Count => _items.Count;
    public PdfArray Add(PdfObject item) { _items.Add(item); return this; }
    public PdfArray Add(int value) => Add(new PdfNumber(value));
    public PdfArray Add(double value) => Add(new PdfNumber(value));
    public PdfArray Add(string name) => Add(new PdfName(name));
    internal override void WriteTo(StringBuilder sb)
    {
        sb.Append('[');
        for (int i = 0; i < _items.Count; i++)
        {
            if (i > 0) sb.Append(' ');
            _items[i].WriteTo(sb);
        }
        sb.Append(']');
    }
}

/// <summary>
/// PDF Dictionary。键有序（用 List 保序，便于生成稳定的 PDF 字节）。
/// </summary>
public sealed class PdfDictionary : PdfObject
{
    private readonly List<KeyValuePair<string, PdfObject>> _entries = new();

    public PdfDictionary Set(string key, PdfObject? value)
    {
        if (value is null) return this;
        for (int i = 0; i < _entries.Count; i++)
        {
            if (_entries[i].Key == key) { _entries[i] = new(key, value); return this; }
        }
        _entries.Add(new(key, value));
        return this;
    }

    public PdfDictionary Set(string key, string name) => Set(key, new PdfName(name));
    public PdfDictionary Set(string key, int value) => Set(key, new PdfNumber(value));
    public PdfDictionary Set(string key, double value) => Set(key, new PdfNumber(value));
    public PdfDictionary Set(string key, bool value) => Set(key, new PdfBoolean(value));
    public PdfDictionary Set(string key, string[] names) => Set(key, new PdfArray(names.Select(n => (PdfObject)new PdfName(n)).ToArray()));
    public PdfDictionary Set(string key, double[] numbers) => Set(key, new PdfArray(numbers.Select(n => (PdfObject)new PdfNumber(n)).ToArray()));

    public bool TryGet(string key, out PdfObject? value)
    {
        foreach (var entry in _entries)
        {
            if (entry.Key == key) { value = entry.Value; return true; }
        }
        value = null;
        return false;
    }

    internal override void WriteTo(StringBuilder sb)
    {
        sb.Append("<<");
        foreach (var entry in _entries)
        {
            sb.Append(' ');
            new PdfName(entry.Key).WriteTo(sb);
            sb.Append(' ');
            entry.Value.WriteTo(sb);
        }
        sb.Append(" >>");
    }
}

/// <summary>PDF Stream：字典 + 二进制数据，写出时按 /Filter 决定压缩。</summary>
public sealed class PdfStream : PdfObject
{
    public PdfDictionary Dictionary { get; }
    private readonly byte[] _raw;

    public PdfStream(byte[] data, PdfDictionary? dictionary = null)
    {
        _raw = data ?? Array.Empty<byte>();
        Dictionary = dictionary ?? new PdfDictionary();
    }

    /// <summary>启用 FlateDecode（写文档时由 PdfDocumentWriter 统一压缩）。</summary>
    public PdfStream UseFlate()
    {
        Dictionary.Set("Filter", "FlateDecode");
        return this;
    }

    internal byte[] GetRawData() => _raw;

    internal override void WriteTo(StringBuilder sb) => Dictionary.WriteTo(sb);
}
