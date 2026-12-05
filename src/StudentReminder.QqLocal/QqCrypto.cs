using StudentReminder.LocalDb.Common;

namespace StudentReminder.QqLocal;

/// <summary>SQLCipher-4 primitives for QQ NT (HMAC-SHA1 page MAC, 48-byte reserve).</summary>
public static class QqCrypto
{
    public static byte[] DeriveEncKey(ReadOnlySpan<byte> passphrase, ReadOnlySpan<byte> salt) =>
        SqlCipherCrypto.DeriveEncKey(SqlCipherProfile.Qq, passphrase, salt);

    public static byte[] HmacForPage1(ReadOnlySpan<byte> encKey, ReadOnlySpan<byte> page1) =>
        SqlCipherCrypto.HmacForPage1(SqlCipherProfile.Qq, encKey, page1);

    public static bool VerifyEncKey(ReadOnlySpan<byte> encKey, ReadOnlySpan<byte> page1) =>
        SqlCipherCrypto.VerifyEncKey(SqlCipherProfile.Qq, encKey, page1);

    public static byte[] DecryptPage(ReadOnlySpan<byte> encKey, ReadOnlySpan<byte> page, int pgno) =>
        SqlCipherCrypto.DecryptPage(SqlCipherProfile.Qq, encKey, page, pgno);

    public static bool LooksLikeKey(ReadOnlySpan<byte> key) =>
        SqlCipherCrypto.LooksLikeKey(SqlCipherProfile.Qq, key);
}
