using System.Security.Cryptography;

namespace StudentReminder.LocalDb.Common;

public sealed record SqlCipherProfile(
    int HeaderSz,
    int PageSz,
    int KeySz,
    int SaltSz,
    int IvSz,
    int HmacSz,
    int ReserveSz,
    int KdfIter,
    int MacKdfIter,
    HashAlgorithmName HmacAlgorithm,
    bool WalAllowsOptionalHeaderPrefix)
{
    public const uint WalMagicLittleEndianChecksums = 0x377f0682;
    public const uint WalMagicBigEndianChecksums = 0x377f0683;
    public const int WalHdrSz = 32;
    public const int WalFrameHdrSz = 24;
    public static readonly byte[] SqliteHeader = "SQLite format 3\u0000"u8.ToArray();

    public static SqlCipherProfile WeChat { get; } = new(
        HeaderSz: 0, PageSz: 4096, KeySz: 32, SaltSz: 16, IvSz: 16,
        HmacSz: 64, ReserveSz: 80, KdfIter: 256000, MacKdfIter: 2,
        HmacAlgorithm: HashAlgorithmName.SHA512, WalAllowsOptionalHeaderPrefix: false);

    public static SqlCipherProfile Qq { get; } = new(
        HeaderSz: 1024, PageSz: 4096, KeySz: 32, SaltSz: 16, IvSz: 16,
        HmacSz: 20, ReserveSz: 48, KdfIter: 4000, MacKdfIter: 2,
        HmacAlgorithm: HashAlgorithmName.SHA1, WalAllowsOptionalHeaderPrefix: true);
}
