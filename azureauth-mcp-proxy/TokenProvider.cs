using System.Diagnostics;
using System.Text.Json;

namespace AzureAuthMcpProxy;

public class TokenProvider
{
    private readonly string _azureAuthPath;
    private readonly string _clientId;
    private readonly string _resource;
    private readonly string _tenant;

    private string? _cachedToken;
    private long _expirationUnix;

    public TokenProvider(string azureAuthPath, string clientId, string resource, string tenant)
    {
        _azureAuthPath = azureAuthPath;
        _clientId = clientId;
        _resource = resource;
        _tenant = tenant;
    }

    public async Task<string> GetTokenAsync()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // Return cached token if still valid (with 5 min buffer)
        if (_cachedToken != null && now < _expirationUnix - 300)
        {
            return _cachedToken;
        }

        Console.Error.WriteLine("[auth] Acquiring token...");

        var psi = new ProcessStartInfo
        {
            FileName = _azureAuthPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        psi.ArgumentList.Add("aad");
        psi.ArgumentList.Add("--client");
        psi.ArgumentList.Add(_clientId);
        psi.ArgumentList.Add("--resource");
        psi.ArgumentList.Add(_resource);
        psi.ArgumentList.Add("--tenant");
        psi.ArgumentList.Add(_tenant);
        psi.ArgumentList.Add("--output");
        psi.ArgumentList.Add("json");

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start azureauth process");

        var stdout = await process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"azureauth exited with code {process.ExitCode}: {stderr}");
        }

        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;

        var token = root.GetProperty("token").GetString()
            ?? throw new InvalidOperationException("azureauth returned null token");

        var expirationStr = root.GetProperty("expiration_date").GetString()
            ?? throw new InvalidOperationException("azureauth returned null expiration");

        _expirationUnix = long.Parse(expirationStr);
        _cachedToken = token;

        Console.Error.WriteLine($"[auth] Token acquired, expires at {DateTimeOffset.FromUnixTimeSeconds(_expirationUnix):u}");
        return _cachedToken;
    }

    public void ClearCache()
    {
        _cachedToken = null;
        _expirationUnix = 0;
    }
}
