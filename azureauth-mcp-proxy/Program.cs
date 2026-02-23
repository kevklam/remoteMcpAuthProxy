using System.Text.Json;
using AzureAuthMcpProxy;

// Parse CLI arguments
string? remoteUrl = null;
string? tenant = null;
string? clientId = null;
for (int i = 0; i < args.Length - 1; i++)
{
    if (args[i] == "--url") remoteUrl = args[i + 1];
    if (args[i] == "--tenant") tenant = args[i + 1];
    if (args[i] == "--client") clientId = args[i + 1];
}

if (string.IsNullOrEmpty(remoteUrl) || string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(tenant))
{
    Console.Error.WriteLine("Usage: azureauth-mcp-proxy --url <remote-mcp-url> --client <client-id> --tenant <tenant-id>");
    return 1;
}

// Derive azureauth resource from URL domain (scheme + host)
var uri = new Uri(remoteUrl);
var resource = $"{uri.Scheme}://{uri.Host}";

Console.Error.WriteLine($"[proxy] Remote: {remoteUrl}");
Console.Error.WriteLine($"[proxy] Resource: {resource}");

// Bootstrap azureauth
var bootstrapper = new AzureAuthBootstrapper();
string azureAuthPath;
try
{
    azureAuthPath = await bootstrapper.EnsureAvailableAsync();
    Console.Error.WriteLine($"[proxy] azureauth: {azureAuthPath}");
}
catch (Exception ex)
{
    Console.Error.WriteLine($"[proxy] Failed to bootstrap azureauth: {ex.Message}");
    return 1;
}

var tokenProvider = new TokenProvider(azureAuthPath, clientId, resource, tenant);
using var httpClient = new HttpClient();

// Pre-warm token so first request isn't slow
try
{
    await tokenProvider.GetTokenAsync();
}
catch (Exception ex)
{
    Console.Error.WriteLine($"[proxy] Warning: token pre-warm failed: {ex.Message}");
}

Console.Error.WriteLine("[proxy] Ready, reading from stdin...");

// Main proxy loop: read JSON-RPC lines from stdin, POST to remote, write response to stdout
while (true)
{
    var line = Console.ReadLine();
    if (line == null) break; // stdin closed
    if (string.IsNullOrWhiteSpace(line)) continue;

    try
    {
        var token = await tokenProvider.GetTokenAsync();

        using var request = new HttpRequestMessage(HttpMethod.Post, remoteUrl);
        request.Content = new StringContent(line, System.Text.Encoding.UTF8, "application/json");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");

        var response = await httpClient.SendAsync(request);

        // On 401, refresh token and retry once
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            Console.Error.WriteLine("[proxy] Got 401, refreshing token...");
            tokenProvider.ClearCache();
            token = await tokenProvider.GetTokenAsync();

            using var retryRequest = new HttpRequestMessage(HttpMethod.Post, remoteUrl);
            retryRequest.Content = new StringContent(line, System.Text.Encoding.UTF8, "application/json");
            retryRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            retryRequest.Headers.Accept.ParseAdd("application/json");
            retryRequest.Headers.Accept.ParseAdd("text/event-stream");
            response = await httpClient.SendAsync(retryRequest);
        }

        var responseBody = await response.Content.ReadAsStringAsync();

        if (!response.IsSuccessStatusCode)
        {
            Console.Error.WriteLine($"[proxy] HTTP {(int)response.StatusCode}: {responseBody}");
        }

        // Strip SSE framing if present (server may respond with "data: {...}\n\n")
        foreach (var sseLine in responseBody.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = sseLine.TrimStart();
            if (trimmed.StartsWith("data: "))
            {
                Console.WriteLine(trimmed[6..]);
            }
            else if (trimmed.StartsWith("{"))
            {
                Console.WriteLine(trimmed);
            }
            // Skip empty SSE lines, "event:" lines, etc.
        }
        Console.Out.Flush();
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[proxy] Error: {ex.Message}");

        // Return a JSON-RPC error response so the client doesn't hang
        try
        {
            using var doc = JsonDocument.Parse(line);
            var id = doc.RootElement.TryGetProperty("id", out var idProp) ? idProp.GetRawText() : "null";
            Console.WriteLine($"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"error\":{{\"code\":-32603,\"message\":\"{EscapeJson(ex.Message)}\"}}}}");
            Console.Out.Flush();
        }
        catch
        {
            Console.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":null,\"error\":{\"code\":-32603,\"message\":\"Internal proxy error\"}}");
            Console.Out.Flush();
        }
    }
}

return 0;

static string EscapeJson(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r");
