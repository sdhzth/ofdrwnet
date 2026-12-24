using System;
using System.Collections.Generic;
using System.IO;
using NetOfd.Core.Crypto;

namespace NetOfd.Crypto;

/// <summary>
/// OFD 解密器（GM/T 0099-2020 §7.3，OFDEncryptor 的逆操作）。
/// <para>流程：读取 Encryptions.xml → 对每个加密信息：加载 decryptseed.dat 匹配解密器恢复 FEK →
/// SM4-CBC 解密 entriesmap.dat → 逐一解密文件写回明文并删除密文 →
/// 清理 decryptseed/entriesmap/Encryptions.xml → 重新打包为明文 OFD。</para>
/// 对应 Java: org.ofdrw.crypto.OFDDecryptor
/// </summary>
public class OfdDecryptor : IDisposable
{
    private readonly string? _src;
    private readonly string? _dest;
    private readonly List<IUserFekDecryptor> _decryptors = new();
    private bool _closed;

    public OfdDecryptor(string src, string dest)
    {
        _src = src ?? throw new ArgumentNullException(nameof(src));
        _dest = dest ?? throw new ArgumentNullException(nameof(dest));
    }

    /// <summary>P1-R3：仅内存解密用构造（<see cref="DecryptToBytes(byte[])"/> 可用；Decrypt() 不可用）。</summary>
    public OfdDecryptor()
    {
        _src = null;
        _dest = null;
    }

    /// <summary>添加解密用户（口令或证书解密器）。</summary>
    public OfdDecryptor AddUser(IUserFekDecryptor decryptor)
    {
        if (decryptor is not null) _decryptors.Add(decryptor);
        return this;
    }

    public void Decrypt()
    {
        if (_src is null || _dest is null) throw new InvalidOperationException("当前实例为内存解密模式，请使用 DecryptToBytes(byte[])。");
        ZipIO.WriteZip(DecryptMap(ZipIO.ReadZip(_src)), _dest);
    }

    /// <summary>
    /// P1-R3：解密到内存 OFD 字节（不落地临时文件），可直接传给
    /// <c>new OFDReader(new MemoryStream(bytes))</c> 实现加密文档 Reader 层直读。
    /// <para>未加密文档原样返回（重新打包，字节可能与源文件不同但语义一致）。</para>
    /// </summary>
    public byte[] DecryptToBytes()
    {
        if (_src is null) throw new InvalidOperationException("当前实例为内存解密模式，请使用 DecryptToBytes(byte[])。");
        return ZipIO.WriteBytes(DecryptMap(ZipIO.ReadZip(_src)));
    }

    /// <summary>从已读入的 OFD 字节解密（供流/内存场景）。</summary>
    public byte[] DecryptToBytes(byte[] ofdBytes)
    {
        if (ofdBytes is null) throw new ArgumentNullException(nameof(ofdBytes));
        return ZipIO.WriteBytes(DecryptMap(ZipIO.ReadBytes(ofdBytes)));
    }

    /// <summary>对容器条目映射执行解密（Decrypt 与 DecryptToBytes 共用的核心流程）。</summary>
    private Dictionary<string, byte[]> DecryptMap(Dictionary<string, byte[]> map)
    {
        if (!map.TryGetValue("/Encryptions.xml", out var encBytes))
            return map; // 文件未加密

        var encryptions = new Encryptions(ZipIO.ToXElement(encBytes));
        foreach (var info in encryptions.GetEncryptInfos())
        {
            var result = RecoverFek(info, map);
            var entries = DecryptEntriesMap(info, map, result);
            foreach (var entry in entries.GetEncryptEntries())
            {
                var cipherKey = entry.GetEPath()!;
                var plainKey = entry.GetPathA()!;
                if (!map.TryGetValue(cipherKey, out var cb)) continue;
                map[plainKey] = Sm4Cbc.Decrypt(cb, result.Fek, result.Iv);
                map.Remove(cipherKey);
            }
            map.Remove(info.GetDecryptSeedLoc()!);
            map.Remove(info.GetEntriesMapLoc()!);
        }
        map.Remove("/Encryptions.xml");
        return map;
    }

    /// <summary>恢复文件加密密钥(FEK)和初始化向量(IV)。</summary>
    private DecryptResult RecoverFek(CT_EncryptInfo info, Dictionary<string, byte[]> map)
    {
        var seedLoc = info.GetDecryptSeedLoc()
            ?? throw new CryptoException("加密信息缺少 DecryptSeedLoc");
        if (!map.TryGetValue(seedLoc, out var sb))
            throw new CryptoException("密钥描述文件不存在: " + seedLoc);

        var seed = new DecyptSeed(ZipIO.ToXElement(sb));
        var caseId = seed.GetEncryptCaseId();
        var userInfos = seed.GetUserInfos();
        if (userInfos.Count == 0)
            throw new CryptoException("密钥描述文件中没有用户信息(UserInfo)");

        foreach (var d in _decryptors)
        {
            if (caseId is not null && caseId != d.EncryptCaseId()) continue;
            foreach (var ui in userInfos)
            {
                if (d.GetUsername() is not null && d.GetUsername() != ui.GetUserName()) continue;
                try { return d.Decrypt(ui); }
                catch (Exception) { /* 尝试下一个 UserInfo */ }
            }
        }

        throw new CryptoException($"没有匹配的解密器。文件加密方案: {caseId}");
    }

    /// <summary>解密明密文映射表（先尝试 SM4 解密，失败则按明文解析）。</summary>
    private EncryptEntries DecryptEntriesMap(CT_EncryptInfo info, Dictionary<string, byte[]> map, DecryptResult result)
    {
        var loc = info.GetEntriesMapLoc()
            ?? throw new CryptoException("加密信息缺少 EntriesMapLoc");
        if (!map.TryGetValue(loc, out var eb))
            throw new CryptoException("明密文映射表文件不存在: " + loc);

        byte[] plain;
        try { plain = Sm4Cbc.Decrypt(eb, result.Fek, result.Iv); }
        catch (Exception ex)
        {
            // P1-G：解密失败不得把密文当明文继续解析（那会让加密形同虚设）。
            // 仅当条目本身确实是明文 XML（历史兼容）时才回退，并校验其可解析。
            if (!LooksLikeXml(eb))
                throw new CryptoException("明密文映射表 SM4 解密失败，且内容不是明文 XML：" + ex.Message, ex);
            try
            {
                var probe = ZipIO.ToXElement(eb);
                if (probe.Name.LocalName != "EncryptEntries" && probe.Name.LocalName != "EntriesMap")
                    throw new CryptoException("明密文映射表 SM4 解密失败，回退明文解析内容不符合预期结构");
            }
            catch (CryptoException) { throw; }
            catch (Exception parseEx)
            {
                throw new CryptoException("明密文映射表 SM4 解密失败，且明文回退解析也失败：" + parseEx.Message, parseEx);
            }
            plain = eb;
        }
        return new EncryptEntries(ZipIO.ToXElement(plain));
    }

    private static bool LooksLikeXml(byte[] bytes)
    {
        int i = 0;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) i = 3;
        while (i < bytes.Length && (bytes[i] == (byte)' ' || bytes[i] == (byte)'\r' || bytes[i] == (byte)'\n' || bytes[i] == (byte)'\t')) i++;
        return i < bytes.Length && bytes[i] == (byte)'<';
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
    }
}
