using CopyService;
using Grpc.Core;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddSingleton<LoanStorage>();
builder.Services.AddGrpcClient<CopyGrpc.CopyGrpcClient>(o =>
{
    o.Address = new Uri(builder.Configuration["CopyService:Address"] ?? "http://localhost:5140");
});

var app = builder.Build();
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.MapGet("/", () => "LoanService is Running!");

app.MapGet("/api/loans", (LoanStorage storage) => Results.Ok(storage.GetAll()));

app.MapGet("/api/loans/{id}", (string id, LoanStorage storage) =>
{
    var loan = storage.Get(id);
    return loan == null ? Results.NotFound("Loan not found") : Results.Ok(loan);
});

app.MapGet("/api/resources/{id}/availability",
    async (string id, CopyGrpc.CopyGrpcClient copy) =>
{
    try
    {
        var reply = await copy.GetCopyAsync(new GetCopyRequest { Id = id },
            deadline: DateTime.UtcNow.AddSeconds(5));
        return Results.Ok(new { reply.Id, reply.Capacity, reply.Available });
    }
    catch (RpcException ex)
    {
        return RpcHelper.ToResult(ex);
    }
});

app.MapPost("/api/loans",
    async (CreateLoan request, LoanStorage storage, CopyGrpc.CopyGrpcClient copy) =>
{
    if (string.IsNullOrWhiteSpace(request.BorrowerId))
        return Results.BadRequest("Borrower ID is required.");
    if (request.Quantity <= 0)
        return Results.BadRequest("Quantity must be greater than zero.");
    if (!storage.ValidResource(request.ResourceId))
        return Results.BadRequest("Invalid resource ID.");

    await storage.Gate.WaitAsync();
    try
    {
        var active = storage.ActiveCopies(request.BorrowerId);
        if (active + request.Quantity > LoanStorage.MaxCopiesPerBorrower)
            return Results.BadRequest("Maximum 3 active copies per borrower.");

        var loan = new Loan
        {
            Id = Guid.NewGuid().ToString(),
            BorrowerId = request.BorrowerId,
            ResourceId = request.ResourceId,
            Quantity = request.Quantity,
            Active = true
        };

        try
        {
            await copy.ReserveCopyAsync(new ReserveCopyRequest
            {
                Id = loan.ResourceId,
                Quantity = loan.Quantity,
                TransactionId = loan.Id
            }, deadline: DateTime.UtcNow.AddSeconds(5));
        }
        catch (RpcException ex)
        {
            return RpcHelper.ToResult(ex);
        }

        storage.Add(loan);
        return Results.Created($"/api/loans/{loan.Id}", loan);
    }
    finally
    {
        storage.Gate.Release();
    }
});

app.MapPut("/api/loans/{id}",
    async (string id, CreateLoan request, LoanStorage storage, CopyGrpc.CopyGrpcClient copy) =>
{
    await storage.Gate.WaitAsync();
    try
    {
        var loan = storage.Get(id);
        if (loan == null)
            return Results.NotFound("Loan not found.");
        if (!loan.Active)
            return Results.BadRequest("Loan is not active.");

        if (string.IsNullOrWhiteSpace(request.BorrowerId) ||
            request.Quantity <= 0 ||
            !storage.ValidResource(request.ResourceId))
            return Results.BadRequest("Invalid loan data.");

        if (request.ResourceId != loan.ResourceId)
            return Results.BadRequest("Resource cannot be changed. Cancel the loan and create a new one.");

        var others = storage.ActiveCopies(request.BorrowerId, excludeLoanId: id);
        if (others + request.Quantity > LoanStorage.MaxCopiesPerBorrower)
            return Results.BadRequest("Maximum 3 active copies per borrower.");

        if (request.Quantity != loan.Quantity)
        {
            try
            {
                await copy.AdjustCopyAsync(new AdjustCopyRequest
                {
                    Id = loan.ResourceId,
                    NewQuantity = request.Quantity,
                    TransactionId = loan.Id
                }, deadline: DateTime.UtcNow.AddSeconds(5));
            }
            catch (RpcException ex)
            {
                return RpcHelper.ToResult(ex);
            }
        }

        loan.BorrowerId = request.BorrowerId;
        loan.Quantity = request.Quantity;
        return Results.Ok(loan);
    }
    finally
    {
        storage.Gate.Release();
    }
});

app.MapDelete("/api/loans/{id}",
    async (string id, LoanStorage storage, CopyGrpc.CopyGrpcClient copy) =>
{
    await storage.Gate.WaitAsync();
    try
    {
        var loan = storage.Get(id);
        if (loan == null)
            return Results.NotFound("Loan not found.");
        if (!loan.Active)
            return Results.BadRequest("Loan already cancelled.");

        try
        {
            await copy.ReleaseCopyAsync(new ReleaseCopyRequest
            {
                Id = loan.ResourceId,
                TransactionId = loan.Id
            }, deadline: DateTime.UtcNow.AddSeconds(5));
        }
        catch (RpcException ex)
        {
            return RpcHelper.ToResult(ex);
        }

        loan.Active = false;
        return Results.Ok("Loan cancelled successfully.");
    }
    finally
    {
        storage.Gate.Release();
    }
});

app.MapPost("/api/reset", async (LoanStorage storage, CopyGrpc.CopyGrpcClient copy) =>
{
    await storage.Gate.WaitAsync();
    try
    {
        try
        {
            await copy.ResetDataAsync(new ResetRequest(), deadline: DateTime.UtcNow.AddSeconds(5));
        }
        catch (RpcException ex)
        {
            return RpcHelper.ToResult(ex);
        }

        storage.Clear();
        return Results.Ok("Data reset to initial state.");
    }
    finally
    {
        storage.Gate.Release();
    }
});

app.Run();

public class Loan
{
    public string Id { get; set; } = "";
    public string BorrowerId { get; set; } = "";
    public string ResourceId { get; set; } = "";
    public int Quantity { get; set; }
    public bool Active { get; set; }
}

public class CreateLoan
{
    public string BorrowerId { get; set; } = "";
    public string ResourceId { get; set; } = "";
    public int Quantity { get; set; }
}

public class LoanStorage
{
    public const int MaxCopiesPerBorrower = 3;

    public readonly SemaphoreSlim Gate = new(1, 1);
    private readonly List<Loan> loans = new();

    public List<Loan> GetAll() => loans.ToList();

    public Loan? Get(string id) => loans.FirstOrDefault(x => x.Id == id);

    public void Add(Loan loan) => loans.Add(loan);

    public void Clear() => loans.Clear();

    public int ActiveCopies(string borrowerId, string? excludeLoanId = null) =>
        loans.Where(x => x.BorrowerId == borrowerId && x.Active && x.Id != excludeLoanId)
             .Sum(x => x.Quantity);

    public bool ValidResource(string id) =>
        id == "4116-R1" || id == "4116-R2" || id == "4116-R3";
}

public static class RpcHelper
{
    public static IResult ToResult(RpcException ex) => ex.StatusCode switch
    {
        StatusCode.InvalidArgument => Results.BadRequest(ex.Status.Detail),
        StatusCode.NotFound => Results.NotFound(ex.Status.Detail),
        StatusCode.FailedPrecondition or StatusCode.AlreadyExists => Results.Conflict(ex.Status.Detail),
        _ => Results.Problem("Copy service unavailable.", statusCode: 503)
    };
}