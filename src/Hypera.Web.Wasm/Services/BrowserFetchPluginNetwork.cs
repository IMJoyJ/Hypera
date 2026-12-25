using System.Net;
using System.Net.WebSockets;
using System.Text;
using Hypera.Plugins;

namespace Hypera.Web.Wasm.Services;

/// <summary>
/// Browser WebAssembly <see cref="IPluginNetwork"/> implementation bridging <see cref="PluginExchange"/>
/// onto browser <c>fetch()</c> (via .NET WASM <see cref="HttpClient"/>) and browser <c>WebSocket</c>
/// (via <see cref="ClientWebSocket"/>).
/// <para>
/// Follows the browser safety rules from <c>Hypera.Core/README.md</c>: streams response bodies with
/// <see cref="HttpCompletionOption.ResponseHeadersRead"/>, refuses redirected responses (since browser
/// <c>fetch</c> hides redirect destinations from JavaScript), and respects <see cref="PluginExchange"/>
/// secret redaction and size caps.
/// </para>
/// </summary>
public sealed class BrowserFetchPluginNetwork(Func<string, string, string?> secretOf) : IPluginNetwork, IDisposable
{
    private readonly HttpClient _http = new();
    private bool _disposed;

    public bool HasSecret(string pluginId, string key) =>
        !string.IsNullOrEmpty(secretOf(pluginId, key));

    public async Task SendAsync(PluginExchange exchange, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(exchange);

        string? Secret(string key) =>
            secretOf(exchange.PluginId, key) is { Length: > 0 } value ? value : null;

        try
        {
            if (exchange.IsSocket)
            {
                await RunSocketAsync(exchange, Secret, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await RunHttpAsync(exchange, Secret, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (PluginCallException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException)
        {
            throw exchange.Failure(PluginNetworkProblem.Unreachable);
        }
        catch (WebSocketException)
        {
            throw exchange.Failure(PluginNetworkProblem.Unreachable);
        }
        catch (Exception)
        {
            throw exchange.Failure(PluginNetworkProblem.Broken);
        }
    }

    private async Task RunHttpAsync(
        PluginExchange exchange,
        Func<string, string?> secretOfKey,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(new HttpMethod(exchange.Method), exchange.Address);
        // Browser WASM fetch option: disable automatic redirects so secrets can never cross origins silently.
        request.Options.Set(new HttpRequestOptionsKey<IDictionary<string, object>>("WebAssemblyFetchOptions"), new Dictionary<string, object>
        {
            ["redirect"] = "error",
            ["credentials"] = "omit",
        });
        request.Options.Set(new HttpRequestOptionsKey<bool>("WebAssemblyEnableStreamingResponse"), true);

        if (exchange.Body is { } body)
        {
            request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
            request.Content.Headers.TryAddWithoutValidation("Content-Type", exchange.ContentType);
        }

        foreach ((string name, string value) in exchange.GetHeaders(secretOfKey))
        {
            if (!request.Headers.TryAddWithoutValidation(name, value))
            {
                (request.Content ??= new ByteArrayContent([])).Headers.TryAddWithoutValidation(name, value);
            }
        }

        using HttpResponseMessage response = await _http.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);

        int status = (int)response.StatusCode;
        var pairs = new List<KeyValuePair<string, string>>();
        foreach (KeyValuePair<string, IEnumerable<string>> h in response.Headers)
        {
            foreach (string v in h.Value)
            {
                pairs.Add(new KeyValuePair<string, string>(h.Key, v));
            }
        }

        foreach (KeyValuePair<string, IEnumerable<string>> h in response.Content.Headers)
        {
            foreach (string v in h.Value)
            {
                pairs.Add(new KeyValuePair<string, string>(h.Key, v));
            }
        }

        exchange.Started(status, pairs);

        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var buffer = new byte[8 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            exchange.Receive(buffer.AsSpan(0, read));
        }
    }

    private static async Task RunSocketAsync(
        PluginExchange exchange,
        Func<string, string?> secretOfKey,
        CancellationToken cancellationToken)
    {
        // Note: Browser WebSocket API does not allow custom HTTP handshake headers; invoke GetHeaders so secret filter is populated.
        _ = exchange.GetHeaders(secretOfKey);
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(exchange.Address, cancellationToken).ConfigureAwait(false);
        exchange.Started((int)HttpStatusCode.SwitchingProtocols, []);

        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task sending = SendLoopAsync(socket, exchange, waiting.Token, cancellationToken);
        bool serverClosed = false;
        try
        {
            var buffer = new byte[8 * 1024];
            while (true)
            {
                ValueWebSocketReceiveResult piece = await socket.ReceiveAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (piece.MessageType == WebSocketMessageType.Close)
                {
                    serverClosed = true;
                    break;
                }

                exchange.ReceiveMessage(buffer.AsSpan(0, piece.Count), piece.MessageType == WebSocketMessageType.Text, piece.EndOfMessage);
            }
        }
        finally
        {
            waiting.Cancel();
            if (!serverClosed)
            {
                socket.Abort();
            }

            await sending.ConfigureAwait(false);
        }

        try
        {
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, cancellationToken).ConfigureAwait(false);
        }
        catch (WebSocketException)
        {
        }
    }

    private static async Task SendLoopAsync(
        ClientWebSocket socket,
        PluginExchange exchange,
        CancellationToken waiting,
        CancellationToken cancellationToken)
    {
        try
        {
            await foreach (PluginSocketMessage msg in exchange.GetMessagesToSend(waiting).ConfigureAwait(false))
            {
                WebSocketMessageType type = msg.IsText ? WebSocketMessageType.Text : WebSocketMessageType.Binary;
                await socket.SendAsync(msg.Data, type, endOfMessage: true, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (waiting.IsCancellationRequested)
        {
        }
        catch
        {
            socket.Abort();
        }
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _http.Dispose();
        }
    }
}
