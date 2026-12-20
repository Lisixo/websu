param(
    [int]$Port = 5081,
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",
    [string]$BindHost = "0.0.0.0",
    [switch]$Dev,
    [switch]$Publish,
    [switch]$Build,
    [switch]$NoBuild,
    [string]$Root = ""
)

$ErrorActionPreference = "Stop"
$repoRoot = $PSScriptRoot

if ($Publish -and $Build) {
    throw "Cannot specify both -Publish and -Build."
}

$buildScript = Join-Path $repoRoot "build.ps1"
$frontendDir = Join-Path $repoRoot "frontend"
$frontendEntry = Join-Path $repoRoot "build\frontend\index.html"
$buildRoot = Join-Path $repoRoot "build\bin\OsuWasm.Host\$($Configuration.ToLowerInvariant())\wwwroot"
$publishRoot = Join-Path $repoRoot "build\output\wwwroot"
$buildDotnet = Join-Path $buildRoot "_framework\dotnet.js"
$publishDotnet = Join-Path $publishRoot "_framework\dotnet.js"

function Get-JsPackageManager {
    if (Get-Command bun -ErrorAction SilentlyContinue) {
        return "bun"
    }
    if (Get-Command npm -ErrorAction SilentlyContinue) {
        return "npm"
    }
    return $null
}

$serverSource = @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

public sealed class OsuWasmStaticServerV2
{
    private static readonly Dictionary<string, string> MimeTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        { ".html", "text/html; charset=utf-8" },
        { ".js", "application/javascript; charset=utf-8" },
        { ".mjs", "application/javascript; charset=utf-8" },
        { ".css", "text/css; charset=utf-8" },
        { ".json", "application/json; charset=utf-8" },
        { ".map", "application/json; charset=utf-8" },
        { ".wasm", "application/wasm" },
        { ".webcil", "application/octet-stream" },
        { ".dat", "application/octet-stream" },
        { ".blat", "application/octet-stream" },
        { ".svg", "image/svg+xml" },
        { ".png", "image/png" },
        { ".ico", "image/x-icon" }
    };

    private readonly TcpListener _listener;
    private readonly string[] _roots;
    private volatile bool _running;
    private Thread _acceptThread;

    public bool IsRunning { get { return _running; } }
    public int Port { get; private set; }
    public bool IsWildcard { get; private set; }

    public OsuWasmStaticServerV2(string bindHost, int port, string[] roots)
    {
        if (roots == null || roots.Length == 0)
        {
            throw new ArgumentException("At least one root directory is required.", "roots");
        }

        _roots = new string[roots.Length];
        for (int i = 0; i < roots.Length; i++)
        {
            string full = Path.GetFullPath(roots[i]);
            _roots[i] = full.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        }

        IPAddress ip = ResolveBindAddress(bindHost);
        IsWildcard = string.Equals(bindHost, "0.0.0.0", StringComparison.Ordinal) ||
                     string.Equals(bindHost, "::", StringComparison.Ordinal) ||
                     string.Equals(bindHost, "*", StringComparison.Ordinal) ||
                     string.Equals(bindHost, "+", StringComparison.Ordinal);

        _listener = new TcpListener(ip, port);
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            try { _listener.Server.DualMode = true; } catch { }
        }
    }

    private static IPAddress ResolveBindAddress(string bindHost)
    {
        if (string.IsNullOrEmpty(bindHost) ||
            string.Equals(bindHost, "0.0.0.0", StringComparison.Ordinal) ||
            string.Equals(bindHost, "*", StringComparison.Ordinal) ||
            string.Equals(bindHost, "+", StringComparison.Ordinal))
        {
            return IPAddress.Any;
        }
        if (string.Equals(bindHost, "::", StringComparison.Ordinal))
        {
            return IPAddress.IPv6Any;
        }
        if (string.Equals(bindHost, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return IPAddress.Loopback;
        }

        IPAddress parsed;
        if (IPAddress.TryParse(bindHost, out parsed))
        {
            return parsed;
        }

        IPAddress[] addresses = Dns.GetHostAddresses(bindHost);
        if (addresses.Length > 0)
        {
            return addresses[0];
        }

        throw new ArgumentException("Unable to resolve bind host: " + bindHost, "bindHost");
    }

    public void Start()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _running = true;

        _acceptThread = new Thread(AcceptLoop);
        _acceptThread.IsBackground = true;
        _acceptThread.Name = "OsuWasmStaticServer.Accept";
        _acceptThread.Start();
    }

    public void Stop()
    {
        _running = false;
        try { _listener.Stop(); } catch { }
    }

    private void AcceptLoop()
    {
        while (_running)
        {
            try
            {
                TcpClient client = _listener.AcceptTcpClient();
                ThreadPool.QueueUserWorkItem(HandleClientWorkItem, client);
            }
            catch (SocketException)
            {
                if (!_running) break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                if (!_running) break;
            }
        }
    }

    private void HandleClientWorkItem(object state)
    {
        HandleClient((TcpClient)state);
    }

    private void HandleClient(TcpClient client)
    {
        try
        {
            client.ReceiveTimeout = 10000;
            client.SendTimeout = 30000;
            client.NoDelay = true;

            using (NetworkStream stream = client.GetStream())
            {
                string requestText = ReadRequestHeaders(stream);
                if (requestText == null)
                {
                    return;
                }

                string[] lines = requestText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
                if (lines.Length == 0 || string.IsNullOrEmpty(lines[0]))
                {
                    SendStatus(stream, 400, "Bad Request", null);
                    return;
                }

                string[] parts = lines[0].Split(' ');
                if (parts.Length < 3)
                {
                    SendStatus(stream, 400, "Bad Request", null);
                    return;
                }

                string method = parts[0].ToUpperInvariant();
                string rawTarget = parts[1];

                string acceptEncoding = string.Empty;
                for (int i = 1; i < lines.Length; i++)
                {
                    string line = lines[i];
                    if (string.IsNullOrEmpty(line)) break;
                    int colon = line.IndexOf(':');
                    if (colon <= 0) continue;
                    string name = line.Substring(0, colon).Trim();
                    if (string.Equals(name, "Accept-Encoding", StringComparison.OrdinalIgnoreCase))
                    {
                        acceptEncoding = line.Substring(colon + 1).Trim();
                    }
                }

                if (!string.Equals(method, "GET", StringComparison.Ordinal) &&
                    !string.Equals(method, "HEAD", StringComparison.Ordinal))
                {
                    SendStatus(stream, 405, "Method Not Allowed", "Allow: GET, HEAD\r\n");
                    return;
                }

                int qIdx = rawTarget.IndexOf('?');
                string rawPath = qIdx >= 0 ? rawTarget.Substring(0, qIdx) : rawTarget;

                string decodedPath;
                try
                {
                    decodedPath = Uri.UnescapeDataString(rawPath);
                }
                catch
                {
                    SendStatus(stream, 400, "Bad Request", null);
                    return;
                }

                string relPath = decodedPath.TrimStart('/', '\\');
                if (string.IsNullOrEmpty(relPath))
                {
                    relPath = "index.html";
                }

                string relNorm = relPath.Replace('\\', '/');
                string relFs = relPath.Replace('/', Path.DirectorySeparatorChar);
                string fullPath = ResolveAssetPath(relFs);
                if (fullPath == null)
                {
                    SendStatus(stream, 404, "Not Found", null);
                    return;
                }

                string ext = Path.GetExtension(fullPath).ToLowerInvariant();
                string contentType;
                if (!MimeTypes.TryGetValue(ext, out contentType))
                {
                    contentType = "application/octet-stream";
                }

                bool isImmutable = relNorm.StartsWith("_framework/", StringComparison.OrdinalIgnoreCase) &&
                                   (string.Equals(ext, ".wasm", StringComparison.Ordinal) ||
                                    string.Equals(ext, ".dat", StringComparison.Ordinal) ||
                                    string.Equals(ext, ".webcil", StringComparison.Ordinal));
                string cacheControl = isImmutable ? "public, max-age=31536000, immutable" : "no-store";

                string servePath = fullPath;
                string contentEncodingHeader = string.Empty;
                string brPath = fullPath + ".br";
                string gzPath = fullPath + ".gz";

                if (isImmutable)
                {
                    DateTime sourceWriteTime = File.GetLastWriteTimeUtc(fullPath);
                    if (acceptEncoding.IndexOf("br", StringComparison.OrdinalIgnoreCase) >= 0 &&
                        File.Exists(brPath) &&
                        File.GetLastWriteTimeUtc(brPath) >= sourceWriteTime)
                    {
                        servePath = brPath;
                        contentEncodingHeader = "Content-Encoding: br\r\nVary: Accept-Encoding\r\n";
                    }
                    else if (acceptEncoding.IndexOf("gzip", StringComparison.OrdinalIgnoreCase) >= 0 &&
                             File.Exists(gzPath) &&
                             File.GetLastWriteTimeUtc(gzPath) >= sourceWriteTime)
                    {
                        servePath = gzPath;
                        contentEncodingHeader = "Content-Encoding: gzip\r\nVary: Accept-Encoding\r\n";
                    }
                }

                long contentLength = new FileInfo(servePath).Length;
                StringBuilder sb = new StringBuilder();
                sb.Append("HTTP/1.1 200 OK\r\n");
                sb.Append("Cross-Origin-Opener-Policy: same-origin\r\n");
                sb.Append("Cross-Origin-Embedder-Policy: require-corp\r\n");
                sb.Append("Cross-Origin-Resource-Policy: same-origin\r\n");
                sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
                sb.Append("Cache-Control: ").Append(cacheControl).Append("\r\n");
                if (!string.IsNullOrEmpty(contentEncodingHeader))
                {
                    sb.Append(contentEncodingHeader);
                }
                sb.Append("Content-Length: ").Append(contentLength).Append("\r\n");
                sb.Append("Connection: close\r\n\r\n");

                byte[] headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
                stream.Write(headerBytes, 0, headerBytes.Length);

                if (string.Equals(method, "GET", StringComparison.Ordinal))
                {
                    using (FileStream fs = File.OpenRead(servePath))
                    {
                        fs.CopyTo(stream);
                    }
                }

                stream.Flush();
            }
        }
        catch
        {
        }
        finally
        {
            try { client.Close(); } catch { }
        }
    }

    private string ResolveAssetPath(string relFs)
    {
        if (string.IsNullOrEmpty(relFs) || Path.IsPathRooted(relFs))
        {
            return null;
        }

        for (int i = 0; i < _roots.Length; i++)
        {
            try
            {
                string baseWithSep = _roots[i];
                string candidate = Path.GetFullPath(Path.Combine(baseWithSep, relFs));
                if (candidate.StartsWith(baseWithSep, StringComparison.OrdinalIgnoreCase) && File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
            }
        }

        return null;
    }

    private static string ReadRequestHeaders(NetworkStream stream)
    {
        const int maxHeaderBytes = 65536;
        byte[] buffer = new byte[4096];
        using (MemoryStream ms = new MemoryStream())
        {
            while (ms.Length < maxHeaderBytes)
            {
                int read = stream.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                {
                    return null;
                }
                ms.Write(buffer, 0, read);

                byte[] data = ms.GetBuffer();
                int len = (int)ms.Length;
                int endIdx = FindHeaderEnd(data, len);
                if (endIdx >= 0)
                {
                    return Encoding.ASCII.GetString(data, 0, endIdx);
                }
            }
        }
        return null;
    }

    private static int FindHeaderEnd(byte[] data, int len)
    {
        for (int i = 0; i <= len - 4; i++)
        {
            if (data[i] == 13 && data[i + 1] == 10 && data[i + 2] == 13 && data[i + 3] == 10)
            {
                return i;
            }
        }
        for (int i = 0; i <= len - 2; i++)
        {
            if (data[i] == 10 && data[i + 1] == 10)
            {
                return i;
            }
        }
        return -1;
    }

    private static void SendStatus(NetworkStream stream, int code, string reason, string extraHeaders)
    {
        StringBuilder sb = new StringBuilder();
        sb.Append("HTTP/1.1 ").Append(code).Append(' ').Append(reason).Append("\r\n");
        sb.Append("Cross-Origin-Opener-Policy: same-origin\r\n");
        sb.Append("Cross-Origin-Embedder-Policy: require-corp\r\n");
        sb.Append("Cross-Origin-Resource-Policy: same-origin\r\n");
        if (!string.IsNullOrEmpty(extraHeaders))
        {
            sb.Append(extraHeaders);
        }
        sb.Append("Content-Length: 0\r\n");
        sb.Append("Connection: close\r\n\r\n");

        byte[] bytes = Encoding.ASCII.GetBytes(sb.ToString());
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush();
    }
}
'@

Push-Location $repoRoot
try {
    if ($Dev) {
        $pkgMgr = Get-JsPackageManager
        if (-not $pkgMgr) {
            throw "Vite dev mode requires 'bun' or 'npm' in PATH."
        }

        Push-Location $frontendDir
        try {
            if (-not (Test-Path (Join-Path $frontendDir "node_modules") -PathType Container)) {
                Write-Host "Installing frontend dependencies using $pkgMgr..."
                & $pkgMgr install
                if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
            }
        }
        finally {
            Pop-Location
        }

        # Default to the non-AOT build output (build/bin/.../wwwroot). Pass -Publish to serve the AOT publish output.
        $devMode = if ($Publish) { "publish" } else { "build" }
        $devFrameworkRoot = $null
        if (-not [string]::IsNullOrWhiteSpace($Root)) {
            $fullRoot = [IO.Path]::GetFullPath($Root)
            $nestedFramework = Join-Path $fullRoot "_framework"
            $devFrameworkRoot = if (Test-Path $nestedFramework -PathType Container) { $nestedFramework } else { $fullRoot }
            $devModeLabel = "custom"
        } elseif ($Publish) {
            $devModeLabel = "publish (AOT)"
        } else {
            $devModeLabel = "build (non-AOT)"
        }

        if ([string]::IsNullOrWhiteSpace($Root) -and -not $NoBuild) {
            $missingDevBackend = if ($Publish) {
                -not (Test-Path $publishDotnet -PathType Leaf)
            } else {
                -not (Test-Path $buildDotnet -PathType Leaf)
            }

            if ($missingDevBackend) {
                Write-Host "Missing .NET WASM output; running build.ps1..."
                if ($Publish) {
                    & $buildScript -Configuration $Configuration -Publish
                } else {
                    & $buildScript -Configuration $Configuration
                }
                if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
            }
        }

        $prevConfig = $env:OSU_WASM_CONFIG
        $prevMode = $env:OSU_WASM_MODE
        $prevFrameworkRoot = $env:OSU_WASM_FRAMEWORK_ROOT

        $env:OSU_WASM_CONFIG = $Configuration
        $env:OSU_WASM_MODE = $devMode
        if ($null -ne $devFrameworkRoot) {
            $env:OSU_WASM_FRAMEWORK_ROOT = $devFrameworkRoot
        } else {
            Remove-Item Env:OSU_WASM_FRAMEWORK_ROOT -ErrorAction SilentlyContinue
        }

        Push-Location $frontendDir
        try {
            Write-Host "Starting Vite dev server [$devModeLabel] ($Configuration) on http://${BindHost}:${Port}/ ..."
            & $pkgMgr run dev -- --host $BindHost --port $Port
            exit $LASTEXITCODE
        }
        finally {
            Pop-Location
            if ($null -ne $prevConfig) { $env:OSU_WASM_CONFIG = $prevConfig } else { Remove-Item Env:OSU_WASM_CONFIG -ErrorAction SilentlyContinue }
            if ($null -ne $prevMode) { $env:OSU_WASM_MODE = $prevMode } else { Remove-Item Env:OSU_WASM_MODE -ErrorAction SilentlyContinue }
            if ($null -ne $prevFrameworkRoot) { $env:OSU_WASM_FRAMEWORK_ROOT = $prevFrameworkRoot } else { Remove-Item Env:OSU_WASM_FRAMEWORK_ROOT -ErrorAction SilentlyContinue }
        }
    }

    if (-not $NoBuild) {
        $missingFrontend = -not (Test-Path $frontendEntry -PathType Leaf)
        $missingBackend = if (-not [string]::IsNullOrWhiteSpace($Root)) {
            $false
        } elseif ($Publish) {
            -not (Test-Path $publishDotnet -PathType Leaf)
        } else {
            -not (Test-Path $buildDotnet -PathType Leaf)
        }

        if ($missingFrontend -or $missingBackend) {
            $buildArgs = @{
                Configuration = $Configuration
            }
            if ($Publish) {
                $buildArgs["Publish"] = $true
            }
            if (-not $missingFrontend) {
                $buildArgs["SkipFrontend"] = $true
            } elseif (-not $missingBackend) {
                $buildArgs["SkipBackend"] = $true
            }

            Write-Host "Missing build output; running build.ps1..."
            & $buildScript @buildArgs
            if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        }
    }

    $staticRoot = Join-Path $repoRoot "build\frontend"
    if (-not [string]::IsNullOrWhiteSpace($Root)) {
        $frameworkRoot = [IO.Path]::GetFullPath($Root)
        $modeLabel = "custom"
    } elseif ($Publish) {
        $frameworkRoot = $publishRoot
        $modeLabel = "publish (AOT)"
    } else {
        # Non-AOT build output (build/bin/.../wwwroot) is the default.
        $frameworkRoot = $buildRoot
        $modeLabel = "build (non-AOT)"
    }

    if (-not ("OsuWasmStaticServerV2" -as [type])) {
        Add-Type -TypeDefinition $serverSource
    }

    $server = [OsuWasmStaticServerV2]::new($BindHost, $Port, [string[]]@($staticRoot, $frameworkRoot))
    $server.Start()

    Write-Host "Serving OsuWasm.Host [$modeLabel] ($staticRoot + $frameworkRoot)"
    if ($server.IsWildcard) {
        Write-Host "  Local:   http://localhost:$($server.Port)/"
        foreach ($ni in [System.Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces()) {
            if ($ni.OperationalStatus -ne [System.Net.NetworkInformation.OperationalStatus]::Up) {
                continue
            }
            if ($ni.NetworkInterfaceType -eq [System.Net.NetworkInformation.NetworkInterfaceType]::Loopback) {
                continue
            }
            foreach ($addr in $ni.GetIPProperties().UnicastAddresses) {
                if ($addr.Address.AddressFamily -eq [System.Net.Sockets.AddressFamily]::InterNetwork -and -not [System.Net.IPAddress]::IsLoopback($addr.Address)) {
                    Write-Host "  Network: http://$($addr.Address.ToString()):$($server.Port)/"
                }
            }
        }
    } else {
        Write-Host "  Local:   http://${BindHost}:$($server.Port)/"
    }
    Write-Host "  Ctrl+C to stop"

    try {
        while ($server.IsRunning) {
            Start-Sleep -Milliseconds 200
        }
    }
    finally {
        $server.Stop()
    }
}
finally {
    Pop-Location
}
