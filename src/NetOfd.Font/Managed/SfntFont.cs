using System.Buffers.Binary;
using System.Text;

namespace NetOfd.Font.Managed;

/// <summary>
/// 纯托管 OpenType/TrueType 字体解析（零第三方依赖、零平台 API）。
/// 支持 TTF (glyf) 与 TTC 容器；CFF/OTF 字形轮廓暂由上层回退。
/// </summary>
public sealed class SfntFont
{
    private readonly byte[] _data;
    private readonly Dictionary<string, (uint Offset, uint Length)> _tables;

    /// <summary>字体文件原始字节（只读语义，调用方不得修改）。</summary>
    public byte[] Data => _data;
    /// <summary>unitsPerEm（head 表）。</summary>
    public ushort UnitsPerEm { get; }
    /// <summary>字形总数（maxp 表）。</summary>
    public ushort NumGlyphs { get; }
    /// <summary>是否为 TrueType glyf 轮廓（false 表示 CFF）。</summary>
    public bool IsTrueType => _tables.ContainsKey("glyf") && _tables.ContainsKey("loca");

    private SfntFont(byte[] data, Dictionary<string, (uint, uint)> tables)
    {
        _data = data; _tables = tables;
        UnitsPerEm = ReadU16("head", 18);
        NumGlyphs = ReadU16("maxp", 4);
    }
    /// <summary>weightClass（OS/2）；缺失时 400。</summary>
    public ushort WeightClass => Has("OS/2") ? ReadU16("OS/2", 4) : (ushort)400;
    /// <summary>italicAngle（post，16.16 定点）。</summary>
    public double ItalicAngle => Has("post") ? ReadFixed("post", 4) : 0;

    /// <summary>解析字体字节；支持 sfnt 单字体与 ttcf 集合。</summary>
    /// <param name="data">字体文件字节（TTF/OTF/WOFF/WOFF2/TTC）。</param>
    /// <param name="faceIndex">TTC 集合中的字体索引（0 起）；非 TTC 时仅接受 0。
    /// 对齐 Java TrueTypeCollection.getFontAtIndex。</param>
    public static SfntFont Parse(byte[] data, int faceIndex = 0)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length < 12) throw new InvalidDataException("字体数据太短");
        // WOFF/WOFF2 先解包为 sfnt（纯 BCL 解码，无第三方依赖）
        if (WoffDecoder.IsWoff(data)) data = WoffDecoder.Decode(data);
        uint tag = U32(data, 0);
        uint offset;
        if (tag == 0x74746366u) // 'ttcf'
        {
            if (data.Length < 16) throw new InvalidDataException("TTC 头不完整");
            uint numFonts = U32(data, 8);
            if (faceIndex < 0 || faceIndex >= numFonts)
                throw new ArgumentOutOfRangeException(nameof(faceIndex),
                    $"TTC 字体索引 {faceIndex} 越界（共 {numFonts} 个字体）");
            offset = U32(data, 12 + faceIndex * 4);
        }
        else
        {
            if (faceIndex != 0) throw new ArgumentOutOfRangeException(nameof(faceIndex), "非 TTC 字体仅支持索引 0");
            offset = 0;
        }
        if (offset + 12 > data.Length) throw new InvalidDataException("字体目录越界");
        uint scaler = U32(data, (int)offset);
        if (scaler != 0x00010000u && scaler != 0x74727565u && scaler != 0x4F54544Fu)
            throw new InvalidDataException($"未知 sfnt 版本 0x{scaler:X8}");
        ushort count = U16(data, (int)offset + 4);
        var tables = new Dictionary<string, (uint, uint)>(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            int p = (int)offset + 12 + i * 16;
            if (p + 16 > data.Length) throw new InvalidDataException("表目录越界");
            string name = Ascii(data, p, 4);
            uint o = U32(data, p + 8), len = U32(data, p + 12);
            if (o + len > data.Length) throw new InvalidDataException($"表 {name} 数据越界");
            tables[name] = (o, len);
        }
        if (!tables.ContainsKey("head") || !tables.ContainsKey("maxp"))
            throw new InvalidDataException("缺少 head/maxp 表");
        return new SfntFont(data, tables);
    }

    /// <summary>字体集合中的 face 数（非 TTC 返回 1）。对齐 Java TrueTypeCollection.getFontAtIndex 前置查询。</summary>
    public static int GetFaceCount(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length < 12) return 1;
        return U32(data, 0) == 0x74746366u && data.Length >= 12
            ? checked((int)U32(data, 8))
            : 1;
    }

    public bool Has(string name) => _tables.ContainsKey(name);
    private ushort ReadU16(string table, int rel)
    {
        var (o, _) = _tables[table];
        return U16(_data, (int)o + rel);
    }
    private double ReadFixed(string table, int rel)
    {
        var (o, _) = _tables[table];
        return U32(_data, (int)o + rel) / 65536.0;
    }
    internal (byte[] Data, int Offset, int Length) Table(string name)
    {
        if (!_tables.TryGetValue(name, out var t)) throw new InvalidDataException($"缺少 {name} 表");
        return (_data, (int)t.Offset, (int)t.Length);
    }
    internal static ushort U16(byte[] d, int p)
        => (ushort)((d[p] << 8) | d[p + 1]);
    internal static uint U32(byte[] d, int p)
        => ((uint)d[p] << 24) | ((uint)d[p + 1] << 16) | ((uint)d[p + 2] << 8) | d[p + 3];
    internal static short I16(byte[] d, int p) => unchecked((short)U16(d, p));
    internal static string Ascii(byte[] d, int p, int len)
        => Encoding.ASCII.GetString(d, p, len);
}
