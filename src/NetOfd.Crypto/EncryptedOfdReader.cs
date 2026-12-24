using System.IO;
using NetOfd.Reader;

namespace NetOfd.Crypto;

/// <summary>
/// P1-R3：加密 OFD 文档的 Reader 层直读入口。
/// <para>
/// 以前加密文档必须先 <see cref="OfdDecryptor.Decrypt"/> 落地明文副本再 new OFDReader；
/// 本类在内存中完成「解密容器 → 重建 OFD 字节 → 打开 OFDReader」，不产生临时文件。
/// 未加密文档也可直接用本工厂（解密器列表可为空，原样打开）。
/// </para>
/// </summary>
public static class EncryptedOfdReader
{
    /// <summary>用口令解密并打开加密 OFD（用户名匹配第一个 UserInfo）。</summary>
    public static OFDReader Open(string filePath, string password)
        => Open(filePath, new UserPasswordDecryptor(password));

    /// <summary>用指定用户名+口令解密并打开加密 OFD。</summary>
    public static OFDReader Open(string filePath, string username, string password)
        => Open(filePath, new UserPasswordDecryptor(username, password));

    /// <summary>用一个或多个 FEK 解密器解密并打开加密 OFD。</summary>
    public static OFDReader Open(string filePath, params IUserFekDecryptor[] decryptors)
    {
        if (decryptors is null || decryptors.Length == 0)
            return new OFDReader(filePath); // 未加密文档快速路径

        using var decryptor = new OfdDecryptor();
        foreach (var d in decryptors) decryptor.AddUser(d);
        byte[] plain = decryptor.DecryptToBytes(File.ReadAllBytes(filePath));
        return new OFDReader(new MemoryStream(plain, writable: false));
    }

    /// <summary>从 OFD 字节解密并打开（适用于已读入内存/网络的文档）。</summary>
    public static OFDReader Open(byte[] ofdBytes, params IUserFekDecryptor[] decryptors)
    {
        if (ofdBytes is null) throw new System.ArgumentNullException(nameof(ofdBytes));
        if (decryptors is null || decryptors.Length == 0)
            return new OFDReader(new MemoryStream(ofdBytes, writable: false));

        using var decryptor = new OfdDecryptor();
        foreach (var d in decryptors) decryptor.AddUser(d);
        byte[] plain = decryptor.DecryptToBytes(ofdBytes);
        return new OFDReader(new MemoryStream(plain, writable: false));
    }
}
