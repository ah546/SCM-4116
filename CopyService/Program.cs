
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton<CopyStorage>();

var app = builder.Build();

app.MapGet("/", () => "CopyService is Running!");

app.MapGet("/api/copies", (CopyStorage storage) =>
{
    return Results.Ok(storage.GetAll());
});

app.MapGet("/api/copies/{id}", (string id, CopyStorage storage) =>
{
    var resource = storage.Get(id);

    return resource == null
        ? Results.NotFound()
        : Results.Ok(resource);
});

app.MapPost("/api/copies/{id}/reserve", 
    (string id, int quantity, CopyStorage storage) =>
{
    if (quantity <= 0)
        return Results.BadRequest("Quantity must be greater than zero.");

    var resource = storage.Get(id);

    if (resource == null)
        return Results.NotFound();

    if (resource.Available < quantity)
        return Results.BadRequest("Insufficient capacity.");

    resource.Available -= quantity;

    return Results.Ok(resource);
});

app.MapPost("/api/copies/{id}/release",
    (string id, int quantity, CopyStorage storage) =>
{
    if (quantity <= 0)
        return Results.BadRequest("Invalid quantity.");

    var resource = storage.Get(id);

    if (resource == null)
        return Results.NotFound();

    if (resource.Available + quantity > resource.Capacity)
        return Results.BadRequest("Capacity limit exceeded.");

    resource.Available += quantity;

    return Results.Ok(resource);
});

app.Run();

public class CopyResource
{
    public string Id { get; set; } = "";
    public int Capacity { get; set; }
    public int Available { get; set; }
}

public class CopyStorage
{
    private readonly Dictionary<string, CopyResource> resources = new()
    {
        ["4116-R1"] = new CopyResource
        {
            Id = "4116-R1",
            Capacity = 4136,
            Available = 4136
        },
        ["4116-R2"] = new CopyResource
        {
            Id = "4116-R2",
            Capacity = 4141,
            Available = 4141
        },
        ["4116-R3"] = new CopyResource
        {
            Id = "4116-R3",
            Capacity = 4146,
            Available = 4146
        }
    };

    public CopyResource? Get(string id)
    {
        return resources.GetValueOrDefault(id);
    }

    public List<CopyResource> GetAll()
    {
        return resources.Values.ToList();
    }
}
