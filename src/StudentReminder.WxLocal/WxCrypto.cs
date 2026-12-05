using StudentReminder.LocalDb.Common;

namespace StudentReminder.WxLocal;

/// <summary>SQLCipher-4 primitives shared by the key extractor and the decryptor.</summary>
public static class WxCrypto
{
    public static byte[] DeriveEncKey(ReadOnlySpan<byte> passphrase, ReadOnlySpan<byte> salt) =>
        SqlCipherCrypto.DeriveEncKey(SqlCipherProfile.WeChat, passphrase, salt);

    public static byte[] HmacForPage1(ReadOnlySpan<byte> encKey, ReadOnlySpan<byte> page1) =>
        SqlCipherCrypto.HmacForPage1(SqlCipherProfile.WeChat, encKey, page1);

    public static bool VerifyEncKey(ReadOnlySpan<byte> encKey, ReadOnlySpan<byte> page1) =>
        SqlCipherCrypto.VerifyEncKey(SqlCipherProfile.WeChat, encKey, page1);

    public static byte[] DecryptPage(ReadOnlySpan<byte> encKey, ReadOnlySpan<byte> page, int pgno) =>
        SqlCipherCrypto.DecryptPage(SqlCipherProfile.WeChat, encKey, page, pgno);

    public static bool LooksLikeKey(ReadOnlySpan<byte> key) =>
        SqlCipherCrypto.LooksLikeKey(SqlCipherProfile.WeChat, key);
}
