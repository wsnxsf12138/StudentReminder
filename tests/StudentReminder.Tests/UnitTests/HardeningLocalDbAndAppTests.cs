using System.Buffers.Binary;
using System.Security.Cryptography;
using StudentReminder.App;
using StudentReminder.Core;
using StudentReminder.LocalDb.Common;
using StudentReminder.QqLocal;

namespace StudentReminder.Tests.UnitTests;

public sealed class HardeningLocalDbAndAppTests : IDisposable
{
    private readonly string workDir = Path.Combine(Path.GetTempPath(), "hardening-unit-" + Guid.NewGuid().ToString("N"));

    public HardeningLocalDbAndAppTests() => Directory.CreateDirectory(workDir);

    public void Dispose()
    {
        try { Directory.Delete(workDir, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public void SafePathGuard_RejectsTraversalAndAcceptsContainedPaths()
    {
        var baseDir = Path.Combine(workDir, "root");
        Directory.CreateDirectory(baseDir);

        var ok = SafePathGuard.ResolveContainedPath(baseDir, Path.Combine("sub", "file.db"));
        Assert.StartsWith(baseDir, ok, StringComparison.OrdinalIgnoreCase);

        Assert.ThrowsAny<Exception>(() => SafePathGuard.ResolveContainedPath(baseDir, Path.Combine("..", "escape.db")));
        Assert.False(SafePathGuard.IsSafeLocalDirectory(@"\\server\share"));
        Assert.False(SafePathGuard.IsSafeLocalDirectory("//server/share"));
        Assert.True(SafePathGuard.IsSafeLocalDirectory(baseDir));
    }

    [Fact]
    public void ProtectedKeyStore_BindsScopeAndSourceRootViaDpapi()
    {
        var cacheDir = Path.Combine(workDir, "cache");
        var sourceRoot = Path.Combine(workDir, "wechat-root");
        Directory.CreateDirectory(sourceRoot);
        var keys = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["msg0.db"] = new() { ["enc_key"] = new string('a', 64) }
        };

        ProtectedKeyStore.Write(cacheDir, "wxlocal", keys, sourceRoot);

        var read = ProtectedKeyStore.TryRead(cacheDir, "wxlocal", sourceRoot);
        Assert.NotNull(read);
        Assert.Equal(new string('a', 64), read!["msg0.db"]["enc_key"]);

        Assert.Null(ProtectedKeyStore.TryRead(cacheDir, "qqlocal", sourceRoot));
        Assert.ThrowsAny<Exception>(() => ProtectedKeyStore.Write(cacheDir, "wxlocal",
            new Dictionary<string, Dictionary<string, string>> { ["../escape.db"] = new() { ["enc_key"] = new string('b', 64) } },
            sourceRoot));
    }

    [Fact]
    public void SqlCipherDecryptor_AppliesQq1024WalDeltaAndFlagsTruncatedWal()
    {
        var mainPath = Path.Combine(workDir, "qq-main.db");
        var shadowPath = Path.Combine(workDir, "qq-shadow.db");
        var walPath = mainPath + "-wal";
        File.WriteAllBytes(mainPath, new byte[1024 + 4096]);
        File.WriteAllBytes(shadowPath, new byte[4096]);

        var key = new byte[32];
        RandomNumberGenerator.Fill(key);

        // Write valid 32-byte WAL header starting at QQ header offset (1024) + 1 frame of 4096 bytes.
        const uint salt1 = 0x11223344u;
        const uint salt2 = 0x55667788u;
        using (var fs = File.Create(walPath))
        {
            fs.Write(new byte[SqlCipherProfile.Qq.HeaderSz]);
            var hdr = new byte[32];
            BinaryPrimitives.WriteUInt32BigEndian(hdr, SqlCipherProfile.WalMagicLittleEndianChecksums);
            BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(4), 3007000);
            BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(8), (uint)SqlCipherProfile.Qq.PageSz);
            BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(16), salt1);
            BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(20), salt2);
            fs.Write(hdr);

            var frame = new byte[24];
            BinaryPrimitives.WriteUInt32BigEndian(frame, 1);
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(4), 1);
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(8), salt1);
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(12), salt2);
            fs.Write(frame);
            fs.Write(new byte[4096]);
        }

        var applied = QqDbDecryptor.ApplyWalDelta(shadowPath, walPath, key, null, mainPath);
        Assert.Equal(QqWalDeltaStatus.Applied, applied.Status);
        Assert.Equal(1, applied.AppliedFrames);
        Assert.NotNull(applied.State);

        // Deleting/truncating WAL must require a full refresh instead of silently saying NoChange.
        File.Delete(walPath);
        var afterDelete = QqDbDecryptor.ApplyWalDelta(shadowPath, walPath, key, applied.State, mainPath);
        Assert.Equal(QqWalDeltaStatus.NeedsFullRefresh, afterDelete.Status);
    }

    [Fact]
    public void ProtoReader_HandlesMalformedVarintAndDeepNestingWithoutThrowing()
    {
        // Truncated varint / bogus wire types must return empty string safely.
        Assert.Equal("", ProtoReader.ExtractText([0x0A, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF]));

        // Deep nesting (40 levels of length-delimited wrapper around UTF-8 text) exceeds MaxDepth=32 gracefully.
        var payload = "deep"u8.ToArray();
        for (var i = 0; i < 40; i++)
        {
            var wrapped = new byte[payload.Length + 2];
            wrapped[0] = 0x0A;
            wrapped[1] = (byte)payload.Length;
            payload.CopyTo(wrapped, 2);
            payload = wrapped;
        }
        Assert.Equal("", ProtoReader.ExtractText(payload));
    }

    [Fact]
    public async Task DpapiSourceTokenStore_UpgradesLegacyBlobAndSupportsDelete()
    {
        var store = new DpapiSourceTokenStore(workDir);
        var sourceId = SourceKeys.Hash("wechat", "synthetic-acc");

        await store.WriteAsync(sourceId, "sk-synthetic-123456");
        Assert.Equal("sk-synthetic-123456", await store.ReadAsync(sourceId));

        // Simulate legacy v0.6.16 blob encrypted with null entropy.
        var blobPath = Path.Combine(workDir, "secrets", sourceId + ".dpapi");
        var legacyBlob = ProtectedData.Protect("sk-legacy-999999"u8.ToArray(), null, DataProtectionScope.CurrentUser);
        await File.WriteAllBytesAsync(blobPath, legacyBlob);

        Assert.Equal("sk-legacy-999999", await store.ReadAsync(sourceId));
        var upgradedBytes = await File.ReadAllBytesAsync(blobPath);
        // Should now fail null-entropy Unprotect because it was upgraded to sourceId-bound entropy!
        Assert.Throws<CryptographicException>(() =>
            ProtectedData.Unprotect(upgradedBytes, null, DataProtectionScope.CurrentUser));

        await store.DeleteAsync(sourceId);
        Assert.Null(await store.ReadAsync(sourceId));
    }

    [Fact]
    public async Task AiCredentialVault_SupportsAddListAndDelete()
    {
        var store = new DpapiSourceTokenStore(workDir);
        var vault = new AiCredentialVault(store);

        var id1 = await vault.AddAsync("deepseek", "sk-first-0001", CancellationToken.None);
        var id1Dup = await vault.AddAsync("deepseek", "sk-first-0001", CancellationToken.None);
        Assert.Equal(id1, id1Dup);

        var id2 = await vault.AddAsync("deepseek", "sk-second-0002", CancellationToken.None);
        Assert.NotEqual(id1, id2);
        Assert.Equal(2, (await vault.ListAsync("deepseek", CancellationToken.None)).Count);

        await vault.DeleteAsync("deepseek", id1, CancellationToken.None);
        var remaining = await vault.ListAsync("deepseek", CancellationToken.None);
        Assert.Single(remaining);
        Assert.Equal(id2, remaining[0].Id);
        Assert.Null(await vault.ReadAsync("deepseek", id1, CancellationToken.None));

        await vault.DeleteAsync("deepseek", id2, CancellationToken.None);
        Assert.Empty(await vault.ListAsync("deepseek", CancellationToken.None));
    }

    [Fact]
    public void AppLog_SanitizesErrorTypeAndHandlesConcurrentWrites()
    {
        var log = new AppLog(workDir);
        Parallel.For(0, 16, i =>
        {
            log.Write(Operation.Failure, errorType: i % 2 == 0 ? "IOException\r\nFAKE" : "TimeoutException");
        });

        var files = Directory.GetFiles(Path.Combine(workDir, "logs"), "app-*.log");
        var lines = File.ReadAllLines(Assert.Single(files));
        Assert.Equal(16, lines.Length);
        Assert.All(lines, line =>
        {
            Assert.DoesNotContain("FAKE", line);
            Assert.True(line.Contains("error_type=UnknownError") || line.Contains("error_type=TimeoutException"));
        });
    }
}
