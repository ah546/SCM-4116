using Microsoft.AspNetCore.Server.Kestrel.Core;

var builder = WebApplication.CreateBuilder(args);

builder.WebHost.ConfigureKestrel(options =>
{
    options.ListenAnyIP(5139, o => o.Protocols = HttpProtocols.Http1); // للفحص من المتصفح
    options.ListenAnyIP(5140, o => o.Protocols = HttpProtocols.Http2); // gRPC
});

builder.Services.AddGrpc();
builder.Services.AddSingleton<CopyStorage>();

var app = builder.Build();

app.MapGrpcService<CopyGrpcService>();

app.MapGet("/", () => "CopyService is Running!");
app.MapGet("/api/copies", (CopyStorage storage) => Results.Ok(storage.GetAll()));
app.MapGet("/api/copies/{id}", (string id, CopyStorage storage) =>
{
    var resource = storage.Get(id);
    return resource == null ? Results.NotFound() : Results.Ok(resource);
});
app.MapPost("/api/reset", (CopyStorage storage) =>
{
    storage.Reset();
    return Results.Ok("Data reset");
});

app.Run();