using Grpc.Core;

public class CopyResource
{
    public string Id { get; set; } = "";
    public int Capacity { get; set; }
    public int Available { get; set; }
}

public class Reservation
{
    public string TransactionId { get; set; } = "";
    public string ResourceId { get; set; } = "";
    public int Quantity { get; set; }
    public bool Released { get; set; }
}

public class CopyStorage
{
    private readonly object _lock = new();
    private Dictionary<string, CopyResource> _resources = CreateInitialData();
    private readonly Dictionary<string, Reservation> _reservations = new();

    private static Dictionary<string, CopyResource> CreateInitialData() => new()
    {
        ["4116-R1"] = new CopyResource { Id = "4116-R1", Capacity = 4136, Available = 4136 },
        ["4116-R2"] = new CopyResource { Id = "4116-R2", Capacity = 4141, Available = 4141 },
        ["4116-R3"] = new CopyResource { Id = "4116-R3", Capacity = 4146, Available = 4146 }
    };

    private static RpcException Fail(StatusCode code, string message) =>
        new(new Status(code, message));

    private static CopyResource Clone(CopyResource r) =>
        new() { Id = r.Id, Capacity = r.Capacity, Available = r.Available };

    public CopyResource? Get(string id)
    {
        lock (_lock)
        {
            return _resources.TryGetValue(id, out var r) ? Clone(r) : null;
        }
    }

    public List<CopyResource> GetAll()
    {
        lock (_lock)
        {
            return _resources.Values.Select(Clone).ToList();
        }
    }

    public CopyResource Reserve(string id, int quantity, string transactionId)
    {
        lock (_lock)
        {
            if (string.IsNullOrWhiteSpace(transactionId))
                throw Fail(StatusCode.InvalidArgument, "transaction_id is required");
            if (quantity <= 0)
                throw Fail(StatusCode.InvalidArgument, "quantity must be greater than zero");
            if (!_resources.TryGetValue(id, out var resource))
                throw Fail(StatusCode.NotFound, "Resource not found");
            if (_reservations.ContainsKey(transactionId))
                throw Fail(StatusCode.AlreadyExists, "Transaction already has a reservation");
            if (resource.Available < quantity)
                throw Fail(StatusCode.FailedPrecondition, "Insufficient capacity");

            resource.Available -= quantity;
            _reservations[transactionId] = new Reservation
            {
                TransactionId = transactionId,
                ResourceId = id,
                Quantity = quantity
            };
            return Clone(resource);
        }
    }

    public CopyResource Adjust(string id, int newQuantity, string transactionId)
    {
        lock (_lock)
        {
            if (string.IsNullOrWhiteSpace(transactionId))
                throw Fail(StatusCode.InvalidArgument, "transaction_id is required");
            if (newQuantity <= 0)
                throw Fail(StatusCode.InvalidArgument, "new_quantity must be greater than zero");
            if (!_reservations.TryGetValue(transactionId, out var reservation))
                throw Fail(StatusCode.NotFound, "Reservation not found");
            if (reservation.Released)
                throw Fail(StatusCode.FailedPrecondition, "Reservation already released");
            if (reservation.ResourceId != id || !_resources.TryGetValue(id, out var resource))
                throw Fail(StatusCode.InvalidArgument, "Resource does not match the reservation");

            var delta = newQuantity - reservation.Quantity;
            if (delta > resource.Available)
                throw Fail(StatusCode.FailedPrecondition, "Insufficient capacity");

            resource.Available -= delta;
            reservation.Quantity = newQuantity;
            return Clone(resource);
        }
    }

    public CopyResource Release(string id, string transactionId)
    {
        lock (_lock)
        {
            if (string.IsNullOrWhiteSpace(transactionId))
                throw Fail(StatusCode.InvalidArgument, "transaction_id is required");
            if (!_reservations.TryGetValue(transactionId, out var reservation))
                throw Fail(StatusCode.NotFound, "Reservation not found");
            if (reservation.Released)
                throw Fail(StatusCode.FailedPrecondition, "Reservation already released");
            if (reservation.ResourceId != id || !_resources.TryGetValue(id, out var resource))
                throw Fail(StatusCode.InvalidArgument, "Resource does not match the reservation");

            resource.Available += reservation.Quantity;
            reservation.Released = true;
            return Clone(resource);
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _resources = CreateInitialData();
            _reservations.Clear();
        }
    }
}