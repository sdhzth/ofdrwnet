using NetOfd.Core.BasicType;
using NetOfd.Reader;
using NetOfd.Reader.Model;
using NetOfd.Sign;
using Org.BouncyCastle.Asn1;

namespace NetOfd.Converter;

/// <summary>
/// 从签名值（SES v1 / v4，GB/T 38540 电子印章）中<b>宽松</b>提取印章贴图。
/// <para>
/// 只做结构解析、不做杂凑校验与 SM2 验签——渲染用途不能因签名被篡改或结构
/// 版本差异而中断（严格验证请走 <see cref="NetOfd.Sign.SesV4.ParseAndVerify"/>）。
/// </para>
/// </summary>
public static class StampExtractor
{
    /// <summary>
    /// 提取指定页面的全部印章贴图：印章按 <c>StampAnnot.PageRef</c> 匹配页面 ID，
    /// 每个章返回（贴图边界 Boundary, 图片字节, 图片格式声明）。
    /// <para>图片格式可能为位图（PNG/JPG/SVG）或 GB/T 38540 矢量章（"OFD"，zip 迷你包）。</para>
    /// </summary>
    /// <param name="reader">OFD 读取器</param>
    /// <param name="pageId">页面 ID（<c>Page.GetObjID()</c>，与 StampAnnot.PageRef 同一编号空间）</param>
    public static List<(STBox Boundary, byte[] Picture, string PictureType)> ExtractForPage(OFDReader reader, string? pageId)
    {
        var res = new List<(STBox, byte[], string)>();
        if (reader is null || string.IsNullOrEmpty(pageId)) return res;

        List<SignatureDescEntity> descs;
        try { descs = SignatureDescReader.GetDescriptions(reader); }
        catch { return res; }

        foreach (var desc in descs)
        {
            var info = desc.SignedInfo;
            if (info?.StampAnnots is null || info.StampAnnots.Count == 0) continue;
            if (desc.SignedValueLoc is null) continue;

            var mine = info.StampAnnots
                .Where(a => a.PageRef == pageId && a.Boundary is not null)
                .ToList();
            if (mine.Count == 0) continue;

            (byte[] Picture, string PictureType)? seal = TryGetSealPicture(reader, desc.SignedValueLoc);
            if (seal is null) continue;

            foreach (var a in mine)
                res.Add((a.Boundary!, seal.Value.Picture, seal.Value.PictureType));
        }
        return res;
    }

    /// <summary>宽松解析 SignedValue.dat，取出印章图片与格式声明；任何失败返回 null。</summary>
    private static (byte[] Picture, string PictureType)? TryGetSealPicture(OFDReader reader, string signedValueLoc)
    {
        byte[] sv;
        try
        {
            sv = reader.GetResourceLocator()
                .GetRaw(new STLoc(signedValueLoc)) ?? Array.Empty<byte>();
            if (sv.Length == 0) return null;
        }
        catch { return null; }

        try
        {
            // SES_Signature = SEQ { tbs, cert, algOid, signature }
            var seq = Asn1Sequence.GetInstance(Asn1Object.FromByteArray(sv));
            if (seq.Count < 1) return null;

            // TBS_Sign(v1/v4) = SEQ { version, eseal, timeInfo, dataHash, ... }
            var tbs = Asn1Sequence.GetInstance(seq[0]);
            if (tbs.Count < 2) return null;

            var seal = SesSeal.Parse(tbs[1].GetEncoded());
            return seal.PictureData is { Length: > 0 } pic ? (pic, seal.PictureType) : null;
        }
        catch
        {
            // 非标准 SES 结构（如私有封装）——渲染场景静默跳过
            return null;
        }
    }
}
