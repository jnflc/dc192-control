using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace Dc192Control.Core;

/// <summary>
/// "DC192Control.exe --mcp": for AI programs that start their tools as a process. Passes each line on to the
/// running app and starts the app first if necessary. Writes nothing but protocol messages to stdout.
/// </summary>
public static class McpStdio
{
    public static async Task RunAsync(Func<(bool enabled, int port, string token)> settings)
    {
        var utf8 = new UTF8Encoding(false);
        using var input = new StreamReader(Console.OpenStandardInput(), utf8);
        using var output = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true, NewLine = "\n" };
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromMinutes(5) };
        bool started = false;
        while (await input.ReadLineAsync() is { } line)
        {
            if (line.Trim().Length == 0) continue;
            string? reply = null;
            string problem = "";
            for (int attempt = 0; attempt < 40 && reply == null; attempt++)
            {
                var (enabled, port, token) = settings();
                if (!enabled) { problem = "KI-Zugriff ist in DC-192 Control ausgeschaltet. Bitte in der App auf der Seite „KI-Zugriff“ einschalten."; break; }
                try
                {
                    using var rq = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/stdio") { Content = new StringContent(line, utf8, "application/json") };
                    rq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    using var rs = await http.SendAsync(rq);
                    if ((int)rs.StatusCode == 401 && attempt < 6) { await Task.Delay(500); continue; }   // the app has just made a new key
                    if ((int)rs.StatusCode is 401 or 403 or 404) { problem = "DC-192 Control hat die Anfrage abgelehnt. Bitte die App neu starten."; break; }
                    reply = await rs.Content.ReadAsStringAsync();
                }
                catch (HttpRequestException)
                {
                    problem = "DC-192 Control ist nicht erreichbar. Bitte die App starten.";
                    if (!started)
                    {
                        started = true;
                        // Through Explorer, so that the app is not closed together with the AI program (which may end all its child processes).
                        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Environment.ProcessPath}\"") { UseShellExecute = false }); } catch (Exception) { break; }
                    }
                    await Task.Delay(500);
                }
                catch (TaskCanceledException) { problem = "DC-192 Control hat nicht geantwortet."; break; }
            }
            if (reply == null)
            {
                JsonNode? id = null;
                try { id = (JsonNode.Parse(line) as JsonObject)?["id"]?.DeepClone(); } catch (JsonException) { }
                if (id == null) continue;   // a notification gets no answer
                reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = -32000, ["message"] = problem } }.ToJsonString(McpServer.Json);
            }
            if (reply.Length > 0) await output.WriteLineAsync(reply);
        }
    }
}
