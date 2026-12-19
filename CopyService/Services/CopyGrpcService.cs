using Grpc.Core;
using CopyService;

public class CopyGrpcService : CopyGrpc.CopyGrpcBase
{
    private readonly CopyStorage _storage;

    public CopyGrpcService(CopyStorage storage)
    {
        _storage = storage;
    }

    public override Task<CopyReply> GetCopy(GetCopyRequest request, ServerCallContext context)
    {
        var resource = _storage.Get(request.Id)
            ?? throw new RpcException(new Status(StatusCode.NotFound, "Resource not found"));
        return Task.FromResult(ToReply(resource));
    }

    public override Task<CopyReply> ReserveCopy(ReserveCopyRequest request, ServerCallContext context)
    {
        var resource = _storage.Reserve(request.Id, request.Quantity, request.TransactionId);
        return Task.FromResult(ToReply(resource));
    }

    public override Task<CopyReply> AdjustCopy(AdjustCopyRequest request, ServerCallContext context)
    {
        var resource = _storage.Adjust(request.Id, request.NewQuantity, request.TransactionId);
        return Task.FromResult(ToReply(resource));
    }

    public override Task<CopyReply> ReleaseCopy(ReleaseCopyRequest request, ServerCallContext context)
    {
        var resource = _storage.Release(request.Id, request.TransactionId);
        return Task.FromResult(ToReply(resource));
    }

    public override Task<ResetReply> ResetData(ResetRequest request, ServerCallContext context)
    {
        _storage.Reset();
        return Task.FromResult(new ResetReply { Done = true });
    }

    private static CopyReply ToReply(CopyResource resource) => new()
    {
        Id = resource.Id,
        Capacity = resource.Capacity,
        Available = resource.Available
    };
}