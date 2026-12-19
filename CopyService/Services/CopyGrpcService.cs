using Grpc.Core;
using CopyService;

public class CopyGrpcService : CopyGrpc.CopyGrpcBase
{
    private readonly CopyStorage _storage;

    public CopyGrpcService(CopyStorage storage)
    {
        _storage = storage;
    }

    public override Task<CopyReply> GetCopy(
        GetCopyRequest request, ServerCallContext context)
    {
        var resource = _storage.Get(request.Id);

        if (resource == null)
            throw new RpcException(
                new Status(StatusCode.NotFound, "Copy not found"));

        return Task.FromResult(ToReply(resource));
    }

    public override Task<CopyReply> ReserveCopy(
        ReserveCopyRequest request, ServerCallContext context)
    {
        var resource = _storage.Get(request.Id);

        if (resource == null || request.Quantity <= 0 ||
            resource.Available < request.Quantity)
            throw new RpcException(
                new Status(StatusCode.FailedPrecondition, "Cannot reserve"));

        resource.Available -= request.Quantity;

        return Task.FromResult(ToReply(resource));
    }

    public override Task<CopyReply> ReleaseCopy(
        ReleaseCopyRequest request, ServerCallContext context)
    {
        var resource = _storage.Get(request.Id);

        if (resource == null || request.Quantity <= 0 ||
            resource.Available + request.Quantity > resource.Capacity)
            throw new RpcException(
                new Status(StatusCode.FailedPrecondition, "Cannot release"));

        resource.Available += request.Quantity;

        return Task.FromResult(ToReply(resource));
    }

    private static CopyReply ToReply(CopyResource resource)
    {
        return new CopyReply
        {
            Id = resource.Id,
            Capacity = resource.Capacity,
            Available = resource.Available
        };
    }
}