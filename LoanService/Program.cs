using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using CopyService;
using Grpc.Core;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.IdentityModel.Tokens;

const string JwtIssuer = "scm-4116-auth";
const string JwtAudience = "scm-4116-loan-api";

var builder = WebApplication.CreateBuilder(args);

var jwtSecret = builder.Configuration["JWT_SECRET"];
if (string.IsNullOrWhiteSpace(jwtSecret) || jwtSecret.Length < 32)
    throw new InvalidOperationException(
        "Set the JWT_SECRET environment variable (at least 32 characters).");

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSecret)),
            ValidAlgorithms = new[] { SecurityAlgorithms.HmacSha256 },
            ValidateIssuer = true,
            ValidIssuer = JwtIssuer,
            ValidateAudience = true,
            ValidAudience = JwtAudience,
            ValidateLifetime = true,
            RequireExpirationTime = true,
            ClockSkew = TimeSpan.FromSeconds(30),
            RoleClaimType = "role",
            NameClaimType = "sub"
        };
    });

builder.Services.AddAuthorization(options =>
{
    options.FallbackPolicy = new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build();
});

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddSingleton<LoanStorage>();
builder.Services.AddSingleton<NotificationHub>();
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

app.UseAuthentication();
app.UseAuthorization();
app.UseWebSockets();

app.MapGet("/", () => "LoanService is Running!").AllowAnonymous();

// ---------- WebSocket ----------
app.Map("/ws", async (HttpContext context, NotificationHub hub, LoanStorage storage) =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = 400;
        await context.Response.WriteAsync("WebSocket connection required.");
        return;
    }

    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    var conn = new WsConnection(socket);
    var connId = hub.Add(conn);
    var buffer = new byte[4096];

    try
    {
        while (socket.State == WebSocketState.Open)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), context.RequestAborted);
                if (result.MessageType == WebSocketMessageType.Close) break;
                ms.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            if (result.MessageType == WebSocketMessageType.Close) break;
            await WsProtocol.HandleAsync(conn, ms.ToArray(), storage);
        }
    }
    catch (OperationCanceledException) { }
    catch (WebSocketException) { }
    finally
    {
        hub.Remove(connId);
        if (socket.State == WebSocketState.Open || socket.State == WebSocketState.CloseReceived)
        {
            try
            {
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "closing", CancellationToken.None);
            }
            catch { }
        }
    }
});

// ---------- REST ----------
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
    async (CreateLoan request, LoanStorage storage, CopyGrpc.CopyGrpcClient copy, NotificationHub hub) =>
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

        CopyReply reply;
        try
        {
            reply = await copy.ReserveCopyAsync(new ReserveCopyRequest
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
        await hub.PublishAsync("loan.created", loan.Id, loan.ResourceId, reply.Available);
        return Results.Created($"/api/loans/{loan.Id}", loan);
    }
    finally
    {
        storage.Gate.Release();
    }
});

app.MapPut("/api/loans/{id}",
    [Authorize(Roles = "admin")] async (string id, CreateLoan request, LoanStorage storage, CopyGrpc.CopyGrpcClient copy, NotificationHub hub) =>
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

        int remaining;
        try
        {
            if (request.Quantity != loan.Quantity)
            {
                var adjusted = await copy.AdjustCopyAsync(new AdjustCopyRequest
                {
                    Id = loan.ResourceId,
                    NewQuantity = request.Quantity,
                    TransactionId = loan.Id
                }, deadline: DateTime.UtcNow.AddSeconds(5));
                remaining = adjusted.Available;
            }
            else
            {
                var current = await copy.GetCopyAsync(new GetCopyRequest { Id = loan.ResourceId },
                    deadline: DateTime.UtcNow.AddSeconds(5));
                remaining = current.Available;
            }
        }
        catch (RpcException ex)
        {
            return RpcHelper.ToResult(ex);
        }

        loan.BorrowerId = request.BorrowerId;
        loan.Quantity = request.Quantity;
        await hub.PublishAsync("loan.updated", loan.Id, loan.ResourceId, remaining);
        return Results.Ok(loan);
    }
    finally
    {
        storage.Gate.Release();
    }
});

app.MapDelete("/api/loans/{id}",
    [Authorize(Roles = "admin")] async (string id, LoanStorage storage, CopyGrpc.CopyGrpcClient copy, NotificationHub hub) =>
{
    await storage.Gate.WaitAsync();
    try
    {
        var loan = storage.Get(id);
        if (loan == null)
            return Results.NotFound("Loan not found.");
        if (!loan.Active)
            return Results.BadRequest("Loan already cancelled.");

        CopyReply reply;
        try
        {
            reply = await copy.ReleaseCopyAsync(new ReleaseCopyRequest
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
        await hub.PublishAsync("loan.cancelled", loan.Id, loan.ResourceId, reply.Available);
        return Results.Ok("Loan cancelled successfully.");
    }
    finally
    {
        storage.Gate.Release();
    }
});

app.MapPost("/api/reset",
    [Authorize(Roles = "admin")] async (LoanStorage storage, CopyGrpc.CopyGrpcClient copy) =>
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

app.MapSoapEndpoints();
app.Run();

// ---------- Models ----------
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

// ---------- WebSocket support ----------
public class WsConnection
{
    public WebSocket Socket { get; }
    public SemaphoreSlim SendLock { get; } = new(1, 1);
    public ConcurrentDictionary<string, byte> Resources { get; } = new();

    public WsConnection(WebSocket socket) => Socket = socket;

    public async Task SendAsync(object message)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message);
        await SendLock.WaitAsync();
        try
        {
            if (Socket.State == WebSocketState.Open)
                await Socket.SendAsync(new ArraySegment<byte>(bytes),
                    WebSocketMessageType.Text, true, CancellationToken.None);
        }
        finally
        {
            SendLock.Release();
        }
    }
}

public class NotificationHub
{
    private readonly ConcurrentDictionary<Guid, WsConnection> _connections = new();

    public Guid Add(WsConnection conn)
    {
        var id = Guid.NewGuid();
        _connections[id] = conn;
        return id;
    }

    public void Remove(Guid id) => _connections.TryRemove(id, out _);

    public async Task PublishAsync(string eventType, string transactionId, string resourceId, int remainingCapacity)
    {
        var message = new { type = "event", eventType, transactionId, resourceId, remainingCapacity };
        foreach (var conn in _connections.Values.Where(c => c.Resources.ContainsKey(resourceId)))
        {
            try { await conn.SendAsync(message); } catch { }
        }
    }
}

public static class WsProtocol
{
    public static async Task HandleAsync(WsConnection conn, byte[] data, LoanStorage storage)
    {
        try
        {
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                await conn.SendAsync(new { type = "error", message = "JSON object expected." });
                return;
            }

            var action = root.TryGetProperty("action", out var a) ? a.GetString() : null;
            var resourceId = root.TryGetProperty("resourceId", out var r) ? r.GetString() : null;

            if (action != "subscribe" && action != "unsubscribe")
            {
                await conn.SendAsync(new { type = "error", message = "Unknown action. Use subscribe or unsubscribe." });
                return;
            }

            if (string.IsNullOrWhiteSpace(resourceId) || !storage.ValidResource(resourceId))
            {
                await conn.SendAsync(new { type = "error", message = "Invalid resource ID." });
                return;
            }

            if (action == "subscribe")
            {
                conn.Resources[resourceId] = 0;
                await conn.SendAsync(new { type = "subscribed", resourceId });
            }
            else
            {
                conn.Resources.TryRemove(resourceId, out _);
                await conn.SendAsync(new { type = "unsubscribed", resourceId });
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            await conn.SendAsync(new { type = "error", message = "Invalid JSON message." });
        }
    }
}