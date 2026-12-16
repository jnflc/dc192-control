using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace Dc192Control.Core;

/// <summary>
/// Model Context Protocol, tools only. Serves the stateless revision 2026-07-28 and the older ones that begin with
/// "initialize" (2025-03-26 … 2025-11-25) on the same endpoint. HTTP on 127.0.0.1 only, with a secret key;
/// answers are always plain JSON, no streams. Programs that speak stdio go through McpStdio.
/// </summary>
public sealed class McpServer : IDisposable
{
    public const int DefaultPort = 19210;
    private const string Version = "1.18.0";
    private const string Modern = "2026-07-28";
    private static readonly string[] Legacy = { "2025-11-25", "2025-06-18", "2025-03-26" };
    private const string MetaVersion = "io.modelcontextprotocol/protocolVersion";
    private const string MetaCaps = "io.modelcontextprotocol/clientCapabilities";
    public static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly Func<string, JsonObject, Task<JsonNode?>> _call;
    private readonly byte[] _token;
    private readonly HttpListener _http = new();

    /// <param name="call">Runs a tool (null = unknown tool).</param>
    public McpServer(Func<string, JsonObject, Task<JsonNode?>> call, string token, int port)
    {
        _call = call;
        _token = Encoding.UTF8.GetBytes(token);
        _http.Prefixes.Add($"http://127.0.0.1:{port}/");
    }

    public static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    public void Start()
    {
        _http.Start();
        _ = LoopAsync();
    }

    public void Dispose() { try { _http.Close(); } catch { } }

    private async Task LoopAsync()
    {
        while (_http.IsListening)
        {
            HttpListenerContext c;
            try { c = await _http.GetContextAsync().ConfigureAwait(false); }
            catch { return; }
            _ = Task.Run(() => ServeAsync(c));
        }
    }

    private bool Authorized(string? header)
        => header != null && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
           && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(header[7..].Trim()), _token);

    private async Task ServeAsync(HttpListenerContext c)
    {
        var rq = c.Request;
        int status;
        JsonNode? body = null;
        try
        {
            var path = rq.Url?.AbsolutePath.TrimEnd('/');
            // Web pages in the user's browser must not reach the server.
            bool badOrigin = rq.Headers["Origin"] is { Length: > 0 } o && !(Uri.TryCreate(o, UriKind.Absolute, out var u) && u.IsLoopback);
            if (badOrigin || !IPAddress.IsLoopback(rq.RemoteEndPoint.Address)) status = 403;
            else if (path != "/mcp" && path != "/stdio") status = 404;
            else if (!Authorized(rq.Headers["Authorization"])) { status = 401; c.Response.AddHeader("WWW-Authenticate", "Bearer"); }
            else if (rq.HttpMethod != "POST") { status = 405; c.Response.AddHeader("Allow", "POST"); }
            else if (rq.ContentLength64 > 4_000_000) status = 413;
            else
            {
                using var r = new StreamReader(rq.InputStream, new UTF8Encoding(false));
                var text = await r.ReadToEndAsync().ConfigureAwait(false);
                (status, body) = await HandleAsync(text, path == "/stdio" ? null : k => rq.Headers[k]).ConfigureAwait(false);
            }
        }
        catch (Exception e) { status = 500; body = Error(null, -32603, e.Message); }
        try
        {
            c.Response.StatusCode = status;
            var bytes = body == null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(body.ToJsonString(Json));
            if (body != null) c.Response.ContentType = "application/json";
            c.Response.ContentLength64 = bytes.Length;
            await c.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
            c.Response.Close();
        }
        catch { }
    }

    private static JsonObject Error(JsonNode? id, int code, string message, JsonNode? data = null)
    {
        var e = new JsonObject { ["code"] = code, ["message"] = message };
        if (data != null) e["data"] = data;
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = e };
    }

    /// <summary>Handles one message (or an old-style batch). <paramref name="header"/> is null for stdio, which has no headers to check.</summary>
    public async Task<(int status, JsonNode? body)> HandleAsync(string text, Func<string, string?>? header)
    {
        JsonNode? n;
        try { n = JsonNode.Parse(text); } catch (JsonException) { return (400, Error(null, -32700, "Parse error")); }
        if (n is JsonObject o) return await OneAsync(o, header).ConfigureAwait(false);
        if (n is not JsonArray { Count: > 0 } batch) return (400, Error(null, -32600, "Invalid request"));
        var outp = new JsonArray();   // only revision 2025-03-26 has batches
        foreach (var item in batch)
            if (item is not JsonObject bo) outp.Add(Error(null, -32600, "Invalid request"));
            else if ((await OneAsync(bo, null).ConfigureAwait(false)).Item2 is { } rb) outp.Add(rb);
        return outp.Count == 0 ? (202, null) : (200, outp);
    }

    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    private static string? DecodeHeader(string? v)
    {
        if (v == null || !v.StartsWith("=?base64?") || !v.EndsWith("?=") || v.Length < 11) return v;
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(v[9..^2])); } catch (FormatException) { return null; }
    }

    private async Task<(int, JsonNode?)> OneAsync(JsonObject m, Func<string, string?>? header)
    {
        var id = m["id"];
        if (Str(m["method"]) is not { } method)
            return m.ContainsKey("result") || m.ContainsKey("error") ? (202, null) : (400, Error(id, -32600, "Invalid request"));
        if (id == null) return (202, null);   // notifications: none of them needs an action here
        var p = m["params"] as JsonObject ?? new JsonObject();
        var meta = p["_meta"] as JsonObject;
        var hv = header?.Invoke("MCP-Protocol-Version");
        var name = Str(p["name"]);
        bool modern = meta?.ContainsKey(MetaVersion) == true || hv == Modern || method == "server/discover";
        if (modern)
        {
            var ver = Str(meta?[MetaVersion]);
            if (ver == null || meta?[MetaCaps] is not JsonObject) return (400, Error(id, -32602, $"_meta needs {MetaVersion} and {MetaCaps}"));
            if (header != null)
            {
                string? wrong = hv != ver ? "MCP-Protocol-Version" : header("Mcp-Method") != method ? "Mcp-Method"
                    : method == "tools/call" && DecodeHeader(header("Mcp-Name")) != name ? "Mcp-Name" : null;
                if (wrong != null) return (400, Error(id, -32020, $"Header mismatch: {wrong} is missing or differs from the body"));
            }
            if (ver != Modern)
                return (400, Error(id, -32022, "Unsupported protocol version", new JsonObject { ["supported"] = new JsonArray(Modern), ["requested"] = ver }));
        }
        else if (hv != null && method != "initialize" && !Legacy.Contains(hv)) return (400, Error(id, -32000, $"Unsupported protocol version {hv}"));

        (int, JsonNode?) Result(JsonObject r, bool cacheable = false)
        {
            if (modern)
            {
                r["resultType"] = "complete";
                if (cacheable) { r["ttlMs"] = 60_000; r["cacheScope"] = "private"; }
                r["_meta"] = new JsonObject { ["io.modelcontextprotocol/serverInfo"] = Info() };
            }
            return (200, new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = r });
        }

        static JsonObject Caps() => new() { ["tools"] = new JsonObject() };
        switch (method)
        {
            case "server/discover":
                return Result(new JsonObject { ["supportedVersions"] = new JsonArray(Modern), ["capabilities"] = Caps(), ["instructions"] = McpTools.Instructions }, true);
            case "initialize" when !modern:
                var want = Str(p["protocolVersion"]);
                return Result(new JsonObject { ["protocolVersion"] = Legacy.Contains(want) ? want : Legacy[0], ["capabilities"] = Caps(), ["serverInfo"] = Info(), ["instructions"] = McpTools.Instructions });
            case "ping" when !modern: return Result(new JsonObject());
            case "tools/list": return Result(new JsonObject { ["tools"] = McpTools.List() }, true);
            case "tools/call":
                if (name == null || p["arguments"] is not (null or JsonObject)) return (400, Error(id, -32602, "name or arguments are invalid"));
                string answer; bool failed = false;
                try
                {
                    var r = await _call(name, p["arguments"] as JsonObject ?? new JsonObject()).ConfigureAwait(false);
                    if (r == null) return (modern ? 400 : 200, Error(id, -32602, $"Unknown tool: {name}"));
                    answer = r.ToJsonString(Json);
                }
                catch (Exception e) { answer = e.Message; failed = true; }
                return Result(new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = answer }), ["isError"] = failed });
            default: return (modern ? 404 : 200, Error(id, -32601, $"Method not found: {method}"));
        }
    }

    private static JsonObject Info() => new() { ["name"] = "dc192-control", ["title"] = "DC-192 Control", ["version"] = Version };
}
