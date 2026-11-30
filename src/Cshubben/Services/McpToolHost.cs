using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Cshubben.Core.Features.Claude;
using Cshubben.Core.Shared;

namespace Cshubben.Services;

/// <summary>
/// A small MCP server on 127.0.0.1 that lives for one Claude run. Claude Code connects to it with a random bearer token, so the
/// lookups run in this app: they use the app's own log and GitHub access and every answer is redacted and cut by
/// the tool set before Claude sees it. Claude never gets the Grafana, Azure or GitHub credentials.
/// </summary>
sealed class McpToolHost : IDisposable
{
    private const int MaxBodyBytes = 256 * 1024;
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly IMcpToolSet _tools;
    private readonly string _serverName;
    private readonly IReadOnlyList<string> _allowed;
    private readonly int _maxTurns;
    private readonly byte[] _expected;
    private readonly string _host;

    private McpToolHost(IMcpToolSet tools, string serverName, IReadOnlyList<string> allowed, int maxTurns, int port, string token)
    {
        _tools = tools;
        _serverName = serverName;
        _allowed = allowed;
        _maxTurns = maxTurns;
        _expected = Encoding.UTF8.GetBytes("Bearer " + token);
        _host = "127.0.0.1:" + port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _listener.Prefixes.Add("http://" + _host + "/mcp/");
        Token = token;
        Port = port;
    }

    public string Token { get; }

    public int Port { get; }

    /// <summary>What to hand to <see cref="ClaudeRequest.Tools"/>.</summary>
    public ClaudeToolAccess Access =>
        new(_serverName, "http://" + _host + "/mcp/", Token, _allowed, _maxTurns);

    /// <summary>How many requests with the right token arrived. Zero after a run means Claude Code never connected to the server.</summary>
    public int Connections => Volatile.Read(ref _connections);

    private int _connections;

    /// <summary>
    /// Starts the server on a free port. Null when it could not listen (then the analysis runs without tools);
    /// <paramref name="failure"/> then says why, in words for the panel.
    /// </summary>
    public static McpToolHost? TryStart(IMcpToolSet tools, string serverName, IReadOnlyList<string> allowed, int maxTurns, out string? failure)
    {
        failure = null;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
            McpToolHost? host = null;
            try
            {
                host = new McpToolHost(tools, serverName, allowed, maxTurns, FreePort(), token);
                host._listener.Start();
            }
            catch (Exception ex) when (ex is HttpListenerException or SocketException or InvalidOperationException)
            {
                host?.Dispose();
                failure = "the app could not listen on 127.0.0.1 (" + ex.Message.TrimEnd('.') + ").";
                continue;
            }

            _ = Task.Run(host.LoopAsync);
            failure = null;
            return host;
        }

        return null;
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        try
        {
            return ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        finally
        {
            probe.Stop();
        }
    }

    private async Task LoopAsync()
    {
        while (!_stop.IsCancellationRequested && _listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            _ = Task.Run(() => HandleAsync(context));
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        var response = context.Response;
        try
        {
            var request = context.Request;

            // Only this app's own Claude process may call: the right token, and the loopback Host (no DNS rebinding from a web page).
            var given = Encoding.UTF8.GetBytes(request.Headers["Authorization"] ?? "");
            if (!string.Equals(request.Headers["Host"], _host, StringComparison.OrdinalIgnoreCase)
                || given.Length != _expected.Length
                || !CryptographicOperations.FixedTimeEquals(given, _expected))
            {
                response.StatusCode = 401;
                return;
            }

            Interlocked.Increment(ref _connections);
            if (request.HttpMethod != "POST")
            {
                response.StatusCode = 405;
                response.AddHeader("Allow", "POST");
                return;
            }

            if (request.ContentLength64 > MaxBodyBytes)
            {
                response.StatusCode = 413;
                return;
            }

            string body;
            using (var reader = new StreamReader(request.InputStream, Encoding.UTF8))
            {
                body = await reader.ReadToEndAsync(_stop.Token).ConfigureAwait(false);
            }

            if (body.Length > MaxBodyBytes)
            {
                response.StatusCode = 413;
                return;
            }

            var answer = await McpProtocol.HandleAsync(body, _tools, _serverName, _stop.Token).ConfigureAwait(false);
            if (answer is null)
            {
                response.StatusCode = 202;
                return;
            }

            var bytes = Encoding.UTF8.GetBytes(answer);
            response.StatusCode = 200;
            response.ContentType = "application/json";
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes, _stop.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            try
            {
                response.StatusCode = 500;
            }
            catch (Exception inner) when (inner is ObjectDisposedException or InvalidOperationException)
            {
                // The response was already sent or closed.
            }
        }
        finally
        {
            try
            {
                response.Close();
            }
            catch (Exception ex) when (ex is ObjectDisposedException or HttpListenerException)
            {
                // The client is gone.
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        try
        {
            _listener.Close();
        }
        catch (ObjectDisposedException)
        {
            // Already closed.
        }

        _stop.Dispose();
    }
}
