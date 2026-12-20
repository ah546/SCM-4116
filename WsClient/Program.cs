using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

var token = args.Length > 0 ? args[0] : Environment.GetEnvironmentVariable("WS_TOKEN");
var url = args.Length > 1 ? args[1] : "ws://localhost:5117/ws";

if (string.IsNullOrWhiteSpace(token))
{
    Console.WriteLine("Usage: dotnet run -- <jwt-token> [ws-url]   (or set WS_TOKEN)");
    return;
}

using var ws = new ClientWebSocket();
ws.Options.SetRequestHeader("Authorization", $"Bearer {token}");

try
{
    await ws.ConnectAsync(new Uri(url), CancellationToken.None);
}
catch (Exception ex)
{
    Console.WriteLine($"Connection failed: {ex.Message}");
    return;
}

Console.WriteLine("Connected. Commands: subscribe <resourceId> | unsubscribe <resourceId> | quit");

var cts = new CancellationTokenSource();
var receiver = Task.Run(async () =>
{
    var buffer = new byte[4096];
    try
    {
        while (ws.State == WebSocketState.Open)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), cts.Token);
                if (result.MessageType == WebSocketMessageType.Close) return;
                ms.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            Console.WriteLine($"<< {Encoding.UTF8.GetString(ms.ToArray())}");
        }
    }
    catch (OperationCanceledException) { }
    catch (WebSocketException) { }
});

while (ws.State == WebSocketState.Open)
{
    var line = Console.ReadLine();
    if (line == null || line.Trim().Equals("quit", StringComparison.OrdinalIgnoreCase)) break;
    var trimmed = line.Trim();
    if (trimmed.Length == 0) continue;

    string json;
    if (trimmed.StartsWith("{"))
    {
        json = trimmed;
    }
    else
    {
        var parts = trimmed.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        json = JsonSerializer.Serialize(new
        {
            action = parts[0],
            resourceId = parts.Length > 1 ? parts[1] : ""
        });
    }

    Console.WriteLine($">> {json}");
    await ws.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(json)),
        WebSocketMessageType.Text, true, CancellationToken.None);
}

cts.Cancel();
if (ws.State == WebSocketState.Open)
    await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
await receiver;