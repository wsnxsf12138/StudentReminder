using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace StudentReminder.LocalDb.Common;

public enum LocalWalDeltaStatus
{
    Applied,
    NoChange,
    NeedsFullRefresh,
}

public sealed record LocalWalState(
    uint Salt1,
    uint Salt2,
    long EndOffset,
    long? MainLength = null,
    long? MainLastWriteTicks = null);

public sealed record LocalWalDeltaResult(LocalWalDeltaStatus Status, int AppliedFrames, LocalWalState? State);

public sealed record LocalDecryptStats(int Ok, int Failed, int Skipped, string Log);

public sealed class LocalDecryptException(string message) : Exception(message);

public static class SqlCipherDecryptor
{
    public static (int Pages, int WalFrames) DecryptFile(
        SqlCipherProfile profile, string src, string dst, byte[] encKey, bool applyWal = true)
    {
        using var input = File.OpenRead(src);
        if (input.Length < profile.HeaderSz + profile.PageSz)
            throw new LocalDecryptException($"文件过小：{src}");

        var page1 = new byte[profile.PageSz];
        input.Position = profile.HeaderSz;
        if (!TryReadExact(input, page1))
            throw new LocalDecryptException($"读取失败：{src}");
        if (!SqlCipherCrypto.VerifyEncKey(profile, encKey, page1))
            throw new LocalDecryptException($"密钥校验失败（HMAC 不匹配）：{src}");

        var macKey = SqlCipherCrypto.DeriveMacKey(profile, encKey, page1.AsSpan(0, profile.SaltSz));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dst))!);
        var bodyLength = input.Length - profile.HeaderSz;
        var total = (int)((bodyLength + profile.PageSz - 1) / profile.PageSz);
        var tempDst = dst + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = File.Create(tempDst))
            using (var aes = Aes.Create())
            {
                aes.Key = encKey;
                input.Position = profile.HeaderSz;
                var page = new byte[profile.PageSz];
                for (var pgno = 1; pgno <= total; pgno++)
                {
                    if (!TryReadExact(input, page)) break;
                    if (!SqlCipherCrypto.VerifyPageHmacIfPresent(profile, macKey, page, pgno))
                        throw new LocalDecryptException($"第 {pgno} 页 HMAC 校验失败：{src}");
                    output.Write(SqlCipherCrypto.DecryptPage(profile, aes, page, pgno));
                }
            }

            var walFrames = 0;
            if (applyWal)
            {
                var wal = src + "-wal";
                if (File.Exists(wal) && new FileInfo(wal).Length > SqlCipherProfile.WalHdrSz)
                    walFrames = MergeWal(profile, tempDst, wal, encKey, macKey);
            }
            File.Move(tempDst, dst, overwrite: true);
            return (total, walFrames);
        }
        finally
        {
            if (File.Exists(tempDst))
            {
                try { File.Delete(tempDst); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    public static int MergeWal(SqlCipherProfile profile, string dbPath, string walPath, byte[] encKey, byte[]? macKey = null)
    {
        using var wal = File.OpenRead(walPath);
        var header = ReadWalHeader(profile, wal, out var salt1, out var salt2, out var walDataStart, out var bigEndianChecksums);
        if (header.Length == 0) return 0;

        var candidateLength = wal.Length - walDataStart;
        if (candidateLength < SqlCipherProfile.WalFrameHdrSz + profile.PageSz) return 0;
        var buffer = new byte[candidateLength];
        wal.Position = walDataStart;
        if (!TryReadExact(wal, buffer)) return 0;

        var verifyChecksums = CheckHeaderChecksum(header, bigEndianChecksums);
        var cksum0 = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(24));
        var cksum1 = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(28));
        var frameSize = SqlCipherProfile.WalFrameHdrSz + profile.PageSz;

        var validFrames = new List<(uint Pgno, int DataOffset)>();
        var lastCommitCount = 0;
        uint committedPages = 0;
        var pos = 0;
        while (pos + frameSize <= buffer.Length)
        {
            var frame = buffer.AsSpan(pos, SqlCipherProfile.WalFrameHdrSz);
            var page = buffer.AsSpan(pos + SqlCipherProfile.WalFrameHdrSz, profile.PageSz);
            var pgno = BinaryPrimitives.ReadUInt32BigEndian(frame);
            var commit = BinaryPrimitives.ReadUInt32BigEndian(frame[4..]);
            var frameSalt1 = BinaryPrimitives.ReadUInt32BigEndian(frame[8..]);
            var frameSalt2 = BinaryPrimitives.ReadUInt32BigEndian(frame[12..]);
            if (pgno == 0 || frameSalt1 != salt1 || frameSalt2 != salt2) break;

            if (verifyChecksums)
            {
                ComputeWalChecksum(frame[..8], bigEndianChecksums, ref cksum0, ref cksum1);
                ComputeWalChecksum(page, bigEndianChecksums, ref cksum0, ref cksum1);
                var expected0 = BinaryPrimitives.ReadUInt32BigEndian(frame[16..]);
                var expected1 = BinaryPrimitives.ReadUInt32BigEndian(frame[20..]);
                if (cksum0 != expected0 || cksum1 != expected1) break;
            }

            validFrames.Add((pgno, pos + SqlCipherProfile.WalFrameHdrSz));
            if (commit != 0)
            {
                lastCommitCount = validFrames.Count;
                committedPages = commit;
            }
            pos += frameSize;
        }
        if (lastCommitCount == 0 || committedPages == 0) return 0;

        var applied = 0;
        using (var database = File.Open(dbPath, FileMode.Open, FileAccess.ReadWrite))
        using (var aes = Aes.Create())
        {
            aes.Key = encKey;
            for (var i = 0; i < lastCommitCount; i++)
            {
                var (pgno, dataOffset) = validFrames[i];
                if (pgno == 0 || pgno > committedPages) continue;
                var pageSpan = buffer.AsSpan(dataOffset, profile.PageSz);
                if (macKey is not null && !SqlCipherCrypto.VerifyPageHmacIfPresent(profile, macKey, pageSpan, (int)pgno))
                    throw new LocalDecryptException($"WAL 第 {pgno} 页 HMAC 校验失败");
                database.Position = (pgno - 1L) * profile.PageSz;
                database.Write(SqlCipherCrypto.DecryptPage(profile, aes, pageSpan, (int)pgno));
                applied++;
            }
            database.SetLength(committedPages * (long)profile.PageSz);
        }
        return applied;
    }

    public static LocalWalDeltaResult ApplyWalDelta(
        SqlCipherProfile profile, string shadowDbPath, string walPath, byte[] encKey,
        LocalWalState? state, string? mainDbPath = null, byte[]? dbSalt = null)
    {
        var (mainLen, mainTicks) = ReadMainStats(mainDbPath);
        if (state?.MainLength is { } prevLen && mainLen is { } curLen &&
            (prevLen != curLen || state.MainLastWriteTicks != mainTicks))
        {
            return new(LocalWalDeltaStatus.NeedsFullRefresh, 0, null);
        }

        if (!File.Exists(walPath))
        {
            return state is not null && state.EndOffset > SqlCipherProfile.WalHdrSz
                ? new(LocalWalDeltaStatus.NeedsFullRefresh, 0, null)
                : new(LocalWalDeltaStatus.NoChange, 0, state);
        }

        using var wal = new FileStream(walPath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        var header = ReadWalHeader(profile, wal, out var salt1, out var salt2, out var walDataStart, out var bigEndianChecksums);
        if (header.Length == 0)
        {
            return state is not null && state.EndOffset > walDataStart
                ? new(LocalWalDeltaStatus.NeedsFullRefresh, 0, null)
                : new(LocalWalDeltaStatus.NoChange, 0, state);
        }

        var start = state?.EndOffset ?? walDataStart;
        if (start < walDataStart) start = walDataStart;
        if (state is not null && (state.Salt1 != salt1 || state.Salt2 != salt2))
            return new(LocalWalDeltaStatus.NeedsFullRefresh, 0, null);
        if (start > wal.Length)
            return new(LocalWalDeltaStatus.NeedsFullRefresh, 0, null);

        var candidateLength = wal.Length - walDataStart;
        var frameSize = SqlCipherProfile.WalFrameHdrSz + profile.PageSz;
        if (candidateLength < frameSize)
            return new(LocalWalDeltaStatus.NoChange, 0, new LocalWalState(salt1, salt2, start, mainLen, mainTicks));

        var allFrames = new byte[candidateLength];
        wal.Position = walDataStart;
        if (!TryReadExact(wal, allFrames))
            return new(LocalWalDeltaStatus.NoChange, 0, state);

        // Verify cumulative WAL checksum from walDataStart when the header has valid checksums,
        // and collect frames strictly from `start` forward.
        var verifyChecksums = CheckHeaderChecksum(header, bigEndianChecksums);
        var cksum0 = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(24));
        var cksum1 = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(28));
        var deltaStartRelative = (int)(start - walDataStart);

        var deltaFrames = new List<(uint Pgno, int DataOffset)>();
        long lastCommittedEnd = start;
        uint committedPages = 0;
        var pos = 0;
        while (pos + frameSize <= allFrames.Length)
        {
            var frame = allFrames.AsSpan(pos, SqlCipherProfile.WalFrameHdrSz);
            var page = allFrames.AsSpan(pos + SqlCipherProfile.WalFrameHdrSz, profile.PageSz);
            var pgno = BinaryPrimitives.ReadUInt32BigEndian(frame);
            var commit = BinaryPrimitives.ReadUInt32BigEndian(frame[4..]);
            var frameSalt1 = BinaryPrimitives.ReadUInt32BigEndian(frame[8..]);
            var frameSalt2 = BinaryPrimitives.ReadUInt32BigEndian(frame[12..]);
            if (pgno == 0 || frameSalt1 != salt1 || frameSalt2 != salt2) break;

            if (verifyChecksums)
            {
                ComputeWalChecksum(frame[..8], bigEndianChecksums, ref cksum0, ref cksum1);
                ComputeWalChecksum(page, bigEndianChecksums, ref cksum0, ref cksum1);
                var expected0 = BinaryPrimitives.ReadUInt32BigEndian(frame[16..]);
                var expected1 = BinaryPrimitives.ReadUInt32BigEndian(frame[20..]);
                if (cksum0 != expected0 || cksum1 != expected1) break;
            }

            if (pos >= deltaStartRelative)
            {
                deltaFrames.Add((pgno, pos + SqlCipherProfile.WalFrameHdrSz));
                if (commit != 0)
                {
                    lastCommittedEnd = walDataStart + pos + frameSize;
                    committedPages = commit;
                }
            }
            pos += frameSize;
        }

        if (committedPages == 0 || lastCommittedEnd <= start)
            return new(LocalWalDeltaStatus.NoChange, 0, new LocalWalState(salt1, salt2, start, mainLen, mainTicks));

        var commitLimitCount = (int)((lastCommittedEnd - start) / frameSize);
        if (commitLimitCount <= 0 || commitLimitCount > deltaFrames.Count)
            return new(LocalWalDeltaStatus.NoChange, 0, new LocalWalState(salt1, salt2, start, mainLen, mainTicks));

        byte[]? macKey = dbSalt is not null && dbSalt.Length >= profile.SaltSz
            ? SqlCipherCrypto.DeriveMacKey(profile, encKey, dbSalt.AsSpan(0, profile.SaltSz))
            : null;

        var applied = 0;
        using (var database = new FileStream(shadowDbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        using (var aes = Aes.Create())
        {
            aes.Key = encKey;
            for (var i = 0; i < commitLimitCount; i++)
            {
                var (pgno, dataOffset) = deltaFrames[i];
                if (pgno == 0 || pgno > committedPages) continue;
                var pageSpan = allFrames.AsSpan(dataOffset, profile.PageSz);
                if (macKey is not null && !SqlCipherCrypto.VerifyPageHmacIfPresent(profile, macKey, pageSpan, (int)pgno))
                    throw new LocalDecryptException($"WAL 增量第 {pgno} 页 HMAC 校验失败，触发重刷");
                database.Position = (pgno - 1L) * profile.PageSz;
                database.Write(SqlCipherCrypto.DecryptPage(profile, aes, pageSpan, (int)pgno));
                applied++;
            }
            var committedSize = committedPages * (long)profile.PageSz;
            if (committedSize > database.Length) database.SetLength(committedSize);
        }
        return new(LocalWalDeltaStatus.Applied, applied, new LocalWalState(salt1, salt2, lastCommittedEnd, mainLen, mainTicks));
    }

    private static (long? Length, long? LastWriteTicks) ReadMainStats(string? mainDbPath)
    {
        if (string.IsNullOrEmpty(mainDbPath) || !File.Exists(mainDbPath)) return (null, null);
        var info = new FileInfo(mainDbPath);
        return (info.Length, info.LastWriteTimeUtc.Ticks);
    }

    private static byte[] ReadWalHeader(SqlCipherProfile profile, Stream wal,
        out uint salt1, out uint salt2, out long walDataStart, out bool bigEndianChecksums)
    {
        var header = new byte[SqlCipherProfile.WalHdrSz];
        wal.Position = 0;
        if (!TryReadExact(wal, header))
        {
            salt1 = salt2 = 0; walDataStart = 0; bigEndianChecksums = false;
            return [];
        }
        var magic = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (magic is not (SqlCipherProfile.WalMagicLittleEndianChecksums or SqlCipherProfile.WalMagicBigEndianChecksums))
        {
            if (!profile.WalAllowsOptionalHeaderPrefix || wal.Length < profile.HeaderSz + SqlCipherProfile.WalHdrSz)
            {
                salt1 = salt2 = 0; walDataStart = 0; bigEndianChecksums = false;
                return [];
            }
            wal.Position = profile.HeaderSz;
            if (!TryReadExact(wal, header))
            {
                salt1 = salt2 = 0; walDataStart = 0; bigEndianChecksums = false;
                return [];
            }
            magic = BinaryPrimitives.ReadUInt32BigEndian(header);
            if (magic is not (SqlCipherProfile.WalMagicLittleEndianChecksums or SqlCipherProfile.WalMagicBigEndianChecksums))
            {
                salt1 = salt2 = 0; walDataStart = 0; bigEndianChecksums = false;
                return [];
            }
        }

        var pageSize = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8));
        if (pageSize != 0 && pageSize != profile.PageSz)
            throw new LocalDecryptException("WAL 页大小不受支持");

        bigEndianChecksums = magic == SqlCipherProfile.WalMagicBigEndianChecksums;
        salt1 = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(16));
        salt2 = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(20));
        walDataStart = wal.Position;
        return header;
    }

    private static bool CheckHeaderChecksum(ReadOnlySpan<byte> header, bool bigEndian)
    {
        var h0 = BinaryPrimitives.ReadUInt32BigEndian(header[24..]);
        var h1 = BinaryPrimitives.ReadUInt32BigEndian(header[28..]);
        if (h0 == 0 && h1 == 0) return false;
        uint s0 = 0, s1 = 0;
        ComputeWalChecksum(header[..24], bigEndian, ref s0, ref s1);
        return s0 == h0 && s1 == h1;
    }

    private static void ComputeWalChecksum(ReadOnlySpan<byte> data, bool bigEndian, ref uint s0, ref uint s1)
    {
        for (var i = 0; i + 8 <= data.Length; i += 8)
        {
            var x0 = bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(data[i..]) : BinaryPrimitives.ReadUInt32LittleEndian(data[i..]);
            var x1 = bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(data[(i + 4)..]) : BinaryPrimitives.ReadUInt32LittleEndian(data[(i + 4)..]);
            s0 += x0 + s1;
            s1 += x1 + s0;
        }
    }

    private static bool TryReadExact(Stream stream, Span<byte> destination)
    {
        var total = 0;
        while (total < destination.Length)
        {
            var read = stream.Read(destination[total..]);
            if (read == 0) return false;
            total += read;
        }
        return true;
    }

    public static string Snapshot(string src, string tempDir)
    {
        var dst = Path.Combine(tempDir, Path.GetFileName(src));
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            var stale = dst + suffix;
            if (File.Exists(stale)) File.Delete(stale);
        }
        File.Copy(src, dst, overwrite: true);
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            var side = src + suffix;
            if (File.Exists(side)) File.Copy(side, dst + suffix, overwrite: true);
        }
        return dst;
    }

    public static bool QuickCheck(string dbPath)
    {
        try
        {
            using var connection = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
            connection.Open();
            try
            {
                using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA quick_check(1)";
                return command.ExecuteScalar() is "ok";
            }
            catch (SqliteException)
            {
                if (!dbPath.EndsWith("_fts.db", StringComparison.OrdinalIgnoreCase)) return false;
                try
                {
                    using var command = connection.CreateCommand();
                    command.CommandText = "select count(*) from sqlite_master";
                    command.ExecuteScalar();
                    return true;
                }
                catch (SqliteException) { return false; }
            }
        }
        catch (SqliteException) { return false; }
        catch (IOException) { return false; }
    }

    public static LocalDecryptStats DecryptAll(
        SqlCipherProfile profile,
        Dictionary<string, Dictionary<string, string>> keys,
        string sourceRoot,
        string outDir,
        string tempPrefix,
        TextWriter? progress = null,
        string? snapshotRoot = null)
    {
        var log = new List<string>();
        var ok = 0;
        var failed = new List<string>();
        var skipped = 0;
        SafePathGuard.CreateProtectedDirectory(outDir);
        var tempRoot = snapshotRoot ?? Path.GetTempPath();
        var tempDir = Path.Combine(tempRoot, tempPrefix + Guid.NewGuid().ToString("N"));
        SafePathGuard.CreateProtectedDirectory(tempDir);
        try
        {
            foreach (var (rel, info) in keys.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            {
                var src = SafePathGuard.ResolveContainedPath(sourceRoot, rel);
                var dst = SafePathGuard.ResolveContainedPath(outDir, rel);
                if (!File.Exists(src)) { skipped++; continue; }
                var encKey = Convert.FromHexString(info["enc_key"]);
                string? lastError = null;
                for (var attempt = 1; attempt <= 3; attempt++)
                {
                    try
                    {
                        SafePathGuard.CreateProtectedDirectory(Path.GetDirectoryName(dst)!);
                        var snap = Snapshot(src, tempDir);
                        DecryptFile(profile, snap, dst, encKey);
                        if (QuickCheck(dst))
                        {
                            ok++;
                            log.Add($"[ok] {rel}");
                            lastError = null;
                            break;
                        }
                        lastError = "quick_check 未通过";
                    }
                    catch (LocalDecryptException error)
                    {
                        lastError = error.Message;
                        break;
                    }
                    catch (IOException error)
                    {
                        lastError = $"IO 错误：{error.Message}";
                    }
                    if (attempt < 3) Thread.Sleep(300);
                }
                if (lastError is not null)
                {
                    failed.Add(rel);
                    log.Add($"[fail] {rel}: {lastError}");
                    progress?.WriteLine($"[fail] {rel}: {lastError}");
                }
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return new(ok, failed.Count, skipped, string.Join(Environment.NewLine, log));
    }
}
