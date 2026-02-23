using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace AzureAuthMcpProxy;

public class AzureAuthBootstrapper
{
    private const string Version = "0.9.2";
    private const string Repo = "AzureAD/microsoft-authentication-cli";

    /// <summary>
    /// Finds or downloads azureauth, returning the full path to the executable.
    /// Search order: PATH → local ./azureauth/ subdir next to this binary.
    /// If not found, downloads from GitHub releases into the local subdir.
    /// </summary>
    public async Task<string> EnsureAvailableAsync()
    {
        // 1. Check PATH
        var inPath = FindInPath();
        if (inPath != null)
        {
            Console.Error.WriteLine($"[bootstrap] Found azureauth in PATH: {inPath}");
            return inPath;
        }

        // 2. Check local subdir next to this binary
        var localDir = GetLocalInstallDir();
        var localExe = GetExePath(localDir);
        if (File.Exists(localExe))
        {
            Console.Error.WriteLine($"[bootstrap] Found local azureauth: {localExe}");
            return localExe;
        }

        // 3. Download and extract
        Console.Error.WriteLine($"[bootstrap] azureauth not found, downloading v{Version}...");
        await DownloadAndExtractAsync(localDir);

        if (!File.Exists(localExe))
        {
            throw new FileNotFoundException($"azureauth not found after extraction at {localExe}");
        }

        // On macOS/Linux, make executable
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var chmod = Process.Start("chmod", $"+x \"{localExe}\"");
            if (chmod != null) await chmod.WaitForExitAsync();
        }

        Console.Error.WriteLine($"[bootstrap] Installed azureauth to: {localExe}");
        return localExe;
    }

    private static string? FindInPath()
    {
        var exeName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "azureauth.exe" : "azureauth";
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        var separator = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? ';' : ':';

        foreach (var dir in pathVar.Split(separator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, exeName);
            if (File.Exists(candidate)) return candidate;
        }

        return null;
    }

    private static string GetLocalInstallDir()
    {
        // Place azureauth next to the proxy binary
        var baseDir = AppContext.BaseDirectory;
        return Path.Combine(baseDir, "azureauth");
    }

    private static string GetExePath(string installDir)
    {
        var exeName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "azureauth.exe" : "azureauth";
        return Path.Combine(installDir, exeName);
    }

    private static async Task DownloadAndExtractAsync(string targetDir)
    {
        var (url, isZip) = GetDownloadUrl();

        Console.Error.WriteLine($"[bootstrap] Downloading from {url}");

        using var httpClient = new HttpClient();
        httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("azureauth-mcp-proxy/1.0");

        using var response = await httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();

        Directory.CreateDirectory(targetDir);

        if (isZip)
        {
            await ExtractZipAsync(response, targetDir);
        }
        else
        {
            await ExtractTarGzAsync(response, targetDir);
        }
    }

    private static (string url, bool isZip) GetDownloadUrl()
    {
        string platformSuffix;
        bool isZip;

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            platformSuffix = "win-x64";
            isZip = true;
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            platformSuffix = RuntimeInformation.OSArchitecture == Architecture.Arm64
                ? "osx-arm64"
                : "osx-x64";
            isZip = false;
        }
        else
        {
            throw new PlatformNotSupportedException(
                $"Unsupported platform: {RuntimeInformation.OSDescription}");
        }

        var fileName = $"azureauth-{Version}-{platformSuffix}.{(isZip ? "zip" : "tar.gz")}";
        var url = $"https://github.com/{Repo}/releases/download/{Version}/{fileName}";
        return (url, isZip);
    }

    private static async Task ExtractZipAsync(HttpResponseMessage response, string targetDir)
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            await using (var fs = File.Create(tempFile))
            {
                await response.Content.CopyToAsync(fs);
            }

            ZipFile.ExtractToDirectory(tempFile, targetDir, overwriteFiles: true);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    private static async Task ExtractTarGzAsync(HttpResponseMessage response, string targetDir)
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            await using (var fs = File.Create(tempFile))
            {
                await response.Content.CopyToAsync(fs);
            }

            // Use tar command (available on macOS and modern Windows)
            var psi = new ProcessStartInfo
            {
                FileName = "tar",
                ArgumentList = { "xzf", tempFile, "-C", targetDir },
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using var process = Process.Start(psi)
                ?? throw new InvalidOperationException("Failed to start tar");

            var stderr = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException($"tar extraction failed: {stderr}");
            }
        }
        finally
        {
            File.Delete(tempFile);
        }
    }
}
