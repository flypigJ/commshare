namespace CleanShare.LiveProbe;

public enum IncomingOfferKind
{
    Text = 1,
    Files = 2,
}

public sealed record TransferProgress(
    string SessionId,
    bool IsReceive,
    long BytesTransferred,
    long TotalBytes,
    double BytesPerSecond,
    int Percent,
    string CurrentItemName);

public sealed record IncomingApprovalRequest(
    string SessionId,
    string SenderName,
    IncomingOfferKind Kind,
    IReadOnlyList<OfferedFile> Files,
    long TotalBytes,
    string? TextPreview);

public sealed record CompletedBatchResult(
    string SessionId,
    bool IsReceive,
    IncomingOfferKind Kind,
    string SenderOrPeerName,
    string OutputDirectory,
    IReadOnlyList<ReceivedFileRecord> Files,
    string? TextContent);

public sealed class ReceiverCallbacks
{
    public Action<string, string>? OnStateChanged { get; init; }
    public Func<IncomingApprovalRequest, CancellationToken, Task<bool>>? OnIncomingApprovalAsync { get; init; }
    public Action<TransferProgress>? OnProgress { get; init; }
    public Action<CompletedBatchResult>? OnCompleted { get; init; }
    public Action<string, string>? OnFailed { get; init; }
}
