using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Tqc.Lsp.Protocol.JsonRpc;

/// <summary>JSON-RPC 2.0 over a <see cref="MessageTransport"/>: methods are registered by name, and messages are handled in the order they arrive.</summary>
public sealed class JsonRpcConnection
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    private readonly MessageTransport _transport;
    private readonly Dictionary<string, Func<JsonElement?, Task<object?>>> _requests = [];
    private readonly Dictionary<string, Func<JsonElement?, Task>> _notifications = [];

    private bool _stopped;

    public JsonRpcConnection(MessageTransport transport) => _transport = transport;

    public void OnRequest<TParams, TResult>(string method, Func<TParams, Task<TResult>> handler) =>
        _requests[method] = async parameters => await handler(Read<TParams>(parameters));

    public void OnNotification<TParams>(string method, Func<TParams, Task> handler) =>
        _notifications[method] = parameters => handler(Read<TParams>(parameters));

    public void OnNotification(string method, Func<Task> handler) =>
        _notifications[method] = _ => handler();

    public Task NotifyAsync<TParams>(string method, TParams parameters) =>
        SendAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
            ["params"] = JsonSerializer.SerializeToNode(parameters, JsonOptions),
        });

    /// <summary>Makes <see cref="ListenAsync"/> return after the message being handled.</summary>
    public void Stop() => _stopped = true;

    /// <summary>Handles the messages until the input ends or <see cref="Stop"/> is called.</summary>
    public async Task ListenAsync(CancellationToken cancellation = default)
    {
        while (!_stopped)
        {
            var body = await _transport.ReadAsync(cancellation);
            if (body == null) return;

            JsonElement message;
            try { message = JsonDocument.Parse(body).RootElement; }
            catch (JsonException)
            {
                await SendErrorAsync(null, ErrorCodes.ParseError, "Invalid JSON");
                continue;
            }

            await HandleAsync(message);
        }
    }

    private async Task HandleAsync(JsonElement message)
    {
        if (!message.TryGetProperty("method", out var methodElement) || methodElement.GetString() is not { } method)
            return; // a response to a request of ours: the server makes none

        message.TryGetProperty("params", out var parameters);
        var hasParameters = parameters.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);
        JsonElement? parametersOrNull = hasParameters ? parameters : null;

        if (!message.TryGetProperty("id", out var id))
        {
            if (!_notifications.TryGetValue(method, out var notification)) return; // `$/…` can be ignored
            try { await notification(parametersOrNull); }
            catch (Exception exception) { Console.Error.WriteLine($"Error in notification '{method}': {exception}"); }
            return;
        }

        var idNode = JsonNode.Parse(id.GetRawText());
        if (!_requests.TryGetValue(method, out var request))
        {
            await SendErrorAsync(idNode, ErrorCodes.MethodNotFound, $"Method '{method}' not found");
            return;
        }

        // A request can take a while (the tokens wait for the analysis of the text just sent), and the notifications after
        // it must not wait for it: they are what the request is waiting for.
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await request(parametersOrNull);
                await SendAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = idNode,
                    ["result"] = JsonSerializer.SerializeToNode(result, JsonOptions),
                });
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"Error in request '{method}': {exception}");
                await SendErrorAsync(idNode, ErrorCodes.InternalError, exception.Message);
            }
        });
    }

    private static T Read<T>(JsonElement? parameters) =>
        parameters is { } element
            ? element.Deserialize<T>(JsonOptions)!
            : default!;

    private Task SendErrorAsync(JsonNode? id, int code, string message) =>
        SendAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
        });

    private Task SendAsync(JsonObject message) =>
        _transport.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions));
}

public static class ErrorCodes
{
    public const int ParseError = -32700;
    public const int MethodNotFound = -32601;
    public const int InternalError = -32603;
    public const int ServerNotInitialized = -32002;
}
