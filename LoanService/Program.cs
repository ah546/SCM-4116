
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddSingleton<LoanStorage>();

var app = builder.Build();
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}
app.MapGet("/", () => "LoanService is Running!");

app.MapGet("/api/loans", (LoanStorage storage) =>
{
    return Results.Ok(storage.GetAll());
});

app.MapGet("/api/loans/{id}", (string id, LoanStorage storage) =>
{
    var loan = storage.Get(id);

    return loan == null
        ? Results.NotFound("Loan not found")
        : Results.Ok(loan);
});

app.MapPost("/api/loans", (CreateLoan request, LoanStorage storage) =>
{
    if (string.IsNullOrWhiteSpace(request.BorrowerId))
        return Results.BadRequest("Borrower ID is required.");

    if (request.Quantity <= 0)
        return Results.BadRequest("Quantity must be greater than zero.");

    var activeCopies = storage.GetAll()
        .Where(x => x.BorrowerId == request.BorrowerId && x.Active)
        .Sum(x => x.Quantity);

    if (activeCopies + request.Quantity > 3)
        return Results.BadRequest("Maximum 3 active copies per borrower.");

    if (!storage.ValidResource(request.ResourceId))
        return Results.BadRequest("Invalid resource ID.");

    var loan = new Loan
    {
        Id = Guid.NewGuid().ToString(),
        BorrowerId = request.BorrowerId,
        ResourceId = request.ResourceId,
        Quantity = request.Quantity,
        Active = true
    };

    storage.Add(loan);

    return Results.Created($"/api/loans/{loan.Id}", loan);
});

app.MapPut("/api/loans/{id}", 
    (string id, CreateLoan request, LoanStorage storage) =>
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

    var activeCopies = storage.GetAll()
        .Where(x => x.BorrowerId == request.BorrowerId
                    && x.Active && x.Id != id)
        .Sum(x => x.Quantity);

    if (activeCopies + request.Quantity > 3)
        return Results.BadRequest("Maximum 3 active copies per borrower.");

    loan.BorrowerId = request.BorrowerId;
    loan.ResourceId = request.ResourceId;
    loan.Quantity = request.Quantity;

    return Results.Ok(loan);
});

app.MapDelete("/api/loans/{id}", (string id, LoanStorage storage) =>
{
    var loan = storage.Get(id);

    if (loan == null)
        return Results.NotFound("Loan not found.");

    if (!loan.Active)
        return Results.BadRequest("Loan already cancelled.");

    loan.Active = false;

    return Results.Ok("Loan cancelled successfully.");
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
    private readonly List<Loan> loans = new();

    public List<Loan> GetAll() => loans;

    public Loan? Get(string id) =>
        loans.FirstOrDefault(x => x.Id == id);

    public void Add(Loan loan) => loans.Add(loan);

    public bool ValidResource(string id) =>
        id == "4116-R1" ||
        id == "4116-R2" ||
        id == "4116-R3";
}
