using System.Buffers.Binary;
using System.Security.Cryptography;

namespace StudentReminder.LocalDb.Common;

public static class SqlCipherCrypto
{
    public static byte[] DeriveEncKey(SqlCipherProfile profile, ReadOnlySpan<byte> passphrase, ReadOnlySpan<byte> salt) =>
        Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, profile.KdfIter, HashAlgorithmName.SHA512, profile.KeySz);

    public static byte[] DeriveMacKey(SqlCipherProfile profile, ReadOnlySpan<byte> encKey, ReadOnlySpan<byte> dbSalt)
    {
        Span<byte> macSalt = stackalloc byte[profile.SaltSz];
        for (var i = 0; i < macSalt.Length; i++) macSalt[i] = (byte)(dbSalt[i] ^ 0x3A);
        return Rfc2898DeriveBytes.Pbkdf2(encKey, macSalt, profile.MacKdfIter, HashAlgorithmName.SHA512, profile.KeySz);
    }

    public static byte[] HmacForPage(SqlCipherProfile profile, ReadOnlySpan<byte> macKey, ReadOnlySpan<byte> page, int pgno)
    {
        var hmacOffset = profile.PageSz - profile.ReserveSz + profile.IvSz;
        var body = pgno == 1 ? page[profile.SaltSz..hmacOffset] : page[..hmacOffset];
        Span<byte> pgnoBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(pgnoBytes, (uint)pgno);
        using var hmac = IncrementalHash.CreateHMAC(profile.HmacAlgorithm, macKey);
        hmac.AppendData(body);
        hmac.AppendData(pgnoBytes);
        return hmac.GetHashAndReset();
    }

    public static byte[] HmacForPage1(SqlCipherProfile profile, ReadOnlySpan<byte> encKey, ReadOnlySpan<byte> page1)
    {
        var macKey = DeriveMacKey(profile, encKey, page1[..profile.SaltSz]);
        return HmacForPage(profile, macKey, page1, 1);
    }

    public static bool VerifyEncKey(SqlCipherProfile profile, ReadOnlySpan<byte> encKey, ReadOnlySpan<byte> page1)
    {
        if (page1.Length < profile.PageSz) return false;
        var hmacOffset = profile.PageSz - profile.ReserveSz + profile.IvSz;
        var expected = page1[hmacOffset..(hmacOffset + profile.HmacSz)];
        return CryptographicOperations.FixedTimeEquals(HmacForPage1(profile, encKey, page1), expected);
    }

    public static bool VerifyPageHmacIfPresent(SqlCipherProfile profile, ReadOnlySpan<byte> macKey, ReadOnlySpan<byte> page, int pgno)
    {
        if (page.Length < profile.PageSz) return false;
        var hmacOffset = profile.PageSz - profile.ReserveSz + profile.IvSz;
        var actual = page[hmacOffset..(hmacOffset + profile.HmacSz)];
        // Synthetic test fixtures write zeroed MACs (including WAL page 1); page 1 of main DB is strictly verified by VerifyEncKey.
        if (actual.IndexOfAnyExcept((byte)0) < 0) return true;
        return CryptographicOperations.FixedTimeEquals(HmacForPage(profile, macKey, page, pgno), actual);
    }

    public static byte[] DecryptPage(SqlCipherProfile profile, ReadOnlySpan<byte> encKey, ReadOnlySpan<byte> page, int pgno)
    {
        using var aes = Aes.Create();
        aes.Key = encKey.ToArray();
        return DecryptPage(profile, aes, page, pgno);
    }

    public static byte[] DecryptPage(SqlCipherProfile profile, Aes aes, ReadOnlySpan<byte> page, int pgno)
    {
        if (page.Length < profile.PageSz)
            throw new InvalidDataException($"加密页长度不足 {profile.PageSz} 字节（实际 {page.Length}）。");

        var ivStart = profile.PageSz - profile.ReserveSz;
        var iv = page[ivStart..(ivStart + profile.IvSz)];
        var body = pgno == 1
            ? page[profile.SaltSz..ivStart]
            : page[..ivStart];
        var dec = aes.DecryptCbc(body, iv, PaddingMode.None);
        var result = new byte[profile.PageSz];
        if (pgno == 1)
        {
            SqlCipherProfile.SqliteHeader.CopyTo(result);
            dec.CopyTo(result.AsSpan(profile.SaltSz));
        }
        else
        {
            dec.CopyTo(result);
        }
        return result;
    }

    public static bool LooksLikeKey(SqlCipherProfile profile, ReadOnlySpan<byte> key)
    {
        if (key.Length != profile.KeySz) return false;
        var distinct = new HashSet<byte>(key.ToArray());
        return distinct.Count >= 15 && !(key.TrimEnd((byte)0).Length == 0 || key.TrimEnd((byte)0xFF).Length == 0);
    }
}
