namespace StudentReminder.WxLocal;

/// <summary>Outcome of an incremental WAL tail read.</summary>
public enum WxWalDeltaStatus
{
    Applied,
    NoChange,
    NeedsFullRefresh,
}

/// <summary>Incremental read position within a single database's encrypted WAL file.</summary>
public sealed record WxWalState(
    uint Salt1,
    uint Salt2,
    long EndOffset,
    long? MainLength = null,
    long? MainLastWriteTicks = null);

/// <summary>Result of <see cref="WxDbDecryptor.ApplyWalDelta"/>.</summary>
public sealed record WxWalDeltaResult(WxWalDeltaStatus Status, int AppliedFrames, WxWalState? State);
