using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace SchoAI;

internal sealed class DnsServer
{
    private UdpClient? _udpListener;
    private CancellationTokenSource? _cts;
    private Task? _listenTask;
    private readonly object _sync = new();
    private readonly ConfigStore _config;
    private IPAddress? _serverIp;
    private const int DNS_PORT = 53;
    private const int DNS_TIMEOUT = 5000;
    
    // Forward to Google DNS or system DNS
    private readonly IPEndPoint _forwardDns = new(IPAddress.Parse("8.8.8.8"), 53);

    internal bool IsRunning { get; private set; }

    internal DnsServer(ConfigStore config)
    {
        _config = config;
    }

    internal bool Start()
    {
        lock (_sync)
        {
            if (IsRunning)
            {
                return true;
            }

            try
            {
                // Get server's LAN IP
                _serverIp = GetLanIpAddress();
                if (_serverIp == null)
                {
                    throw new InvalidOperationException("Could not determine server IP address. Make sure the server has a network connection.");
                }

                // Create UDP listener on port 53 (requires admin privileges)
                try
                {
                    // Try to bind to all interfaces on port 53
                    var localEndPoint = new IPEndPoint(IPAddress.Any, DNS_PORT);
                    _udpListener = new UdpClient();
                    _udpListener.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    _udpListener.Client.Bind(localEndPoint);
                }
                catch (SocketException ex)
                {
                    // Port 53 requires admin privileges or might be in use
                    if (ex.SocketErrorCode == SocketError.AccessDenied)
                    {
                        throw new UnauthorizedAccessException(
                            "DNS server requires administrator privileges. Please run the application as administrator to enable network-level blocking.",
                            ex);
                    }
                    if (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
                    {
                        throw new InvalidOperationException(
                            $"Port 53 is already in use. Another DNS server may be running. Please stop it first.",
                            ex);
                    }
                    throw new InvalidOperationException($"Failed to bind to port 53: {ex.SocketErrorCode} - {ex.Message}", ex);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException($"Failed to create DNS server: {ex.GetType().Name} - {ex.Message}", ex);
                }

                _cts = new CancellationTokenSource();
                _listenTask = Task.Run(() => ListenAsync(_cts.Token), _cts.Token);
                
                // Give it a moment to start
                System.Threading.Thread.Sleep(100);
                
                // Verify it's actually running
                if (_udpListener == null || _listenTask == null)
                {
                    throw new InvalidOperationException("DNS server failed to initialize properly.");
                }
                
                IsRunning = true;
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                throw; // Re-throw admin requirement
            }
            catch (InvalidOperationException)
            {
                throw; // Re-throw IP/port issues
            }
            catch (SocketException ex)
            {
                throw new InvalidOperationException($"DNS server socket error: {ex.SocketErrorCode} - {ex.Message}", ex);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"DNS server failed to start: {ex.GetType().Name} - {ex.Message}", ex);
            }
        }
    }

    internal void Stop()
    {
        lock (_sync)
        {
            if (!IsRunning)
            {
                return;
            }

            try
            {
                _cts?.Cancel();
                _udpListener?.Close();
                _udpListener?.Dispose();
            }
            catch
            {
                // ignore
            }
            finally
            {
                IsRunning = false;
                _udpListener = null;
                _cts = null;
                _listenTask = null;
            }
        }
    }

    internal void ReloadBlockedSites()
    {
        // Blocked sites are read from config on each request
        // No need to reload anything here
    }

    private async Task ListenAsync(CancellationToken token)
    {
        if (_udpListener == null) return;

        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var result = await _udpListener.ReceiveAsync().ConfigureAwait(false);
                    _ = Task.Run(() => HandleDnsRequestAsync(result.Buffer, result.RemoteEndPoint), token);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    // Listener closed
                    break;
                }
                catch
                {
                    // Continue listening
                }
            }
        }
        catch
        {
            // Shutdown
        }
    }

    private async Task HandleDnsRequestAsync(byte[] request, IPEndPoint client)
    {
        if (_udpListener == null || _serverIp == null) return;

        try
        {
            // Parse DNS request
            if (request.Length < 12) return; // Minimum DNS header size

            // Extract query ID (first 2 bytes)
            var queryId = new byte[2];
            Array.Copy(request, 0, queryId, 0, 2);

            // Extract question section
            var questionStart = 12;
            var domain = ExtractDomain(request, questionStart, out var questionLength);
            
            if (string.IsNullOrEmpty(domain))
            {
                return;
            }

            // Check if domain is blocked
            bool isBlocked = false;
            lock (_sync)
            {
                var blockedSites = _config.State.BlockedSites;
                var domainLower = domain.ToLowerInvariant();
                
                foreach (var blocked in blockedSites)
                {
                    var blockedLower = blocked.ToLowerInvariant().Trim();
                    if (string.IsNullOrWhiteSpace(blockedLower)) continue;

                    // Exact match
                    if (domainLower == blockedLower)
                    {
                        isBlocked = true;
                        break;
                    }

                    // Subdomain match (e.g., blocked "example.com" blocks "www.example.com", "mail.example.com")
                    if (domainLower.EndsWith("." + blockedLower))
                    {
                        isBlocked = true;
                        break;
                    }
                }
            }

            byte[] response;
            
            if (isBlocked)
            {
                // Return blocked response (point to localhost or server IP)
                response = BuildDnsResponse(queryId, request, questionStart, questionLength, _serverIp);
            }
            else
            {
                // Forward to real DNS server
                try
                {
                    using var forwardClient = new UdpClient();
                    forwardClient.Client.ReceiveTimeout = DNS_TIMEOUT;
                    forwardClient.Client.SendTimeout = DNS_TIMEOUT;
                    
                    await forwardClient.SendAsync(request, request.Length, _forwardDns).ConfigureAwait(false);
                    var forwardResult = await forwardClient.ReceiveAsync().ConfigureAwait(false);
                    response = forwardResult.Buffer;
                    
                    // Replace query ID in response with original query ID
                    response[0] = queryId[0];
                    response[1] = queryId[1];
                }
                catch
                {
                    // If forwarding fails, return NXDOMAIN
                    response = BuildDnsResponse(queryId, request, questionStart, questionLength, null);
                }
            }

            // Send response
            await _udpListener.SendAsync(response, response.Length, client).ConfigureAwait(false);
        }
        catch
        {
            // Ignore errors
        }
    }

    private string ExtractDomain(byte[] data, int offset, out int length)
    {
        length = 0;
        var domainParts = new List<string>();
        var pos = offset;

        try
        {
            while (pos < data.Length && data[pos] != 0)
            {
                var labelLength = data[pos];
                if (labelLength == 0) break;
                if (labelLength > 63) break; // Invalid
                if (pos + labelLength >= data.Length) break;

                var label = System.Text.Encoding.UTF8.GetString(data, pos + 1, labelLength);
                domainParts.Add(label);
                pos += labelLength + 1;
            }

            length = pos - offset + 5; // Include null terminator and type/class (4 bytes)
            return string.Join(".", domainParts);
        }
        catch
        {
            return string.Empty;
        }
    }

    private byte[] BuildDnsResponse(byte[] queryId, byte[] request, int questionStart, int questionLength, IPAddress? answerIp)
    {
        // Build a simple DNS response
        var response = new List<byte>();
        
        // Header (12 bytes)
        response.AddRange(queryId); // Query ID
        response.Add(0x81); response.Add(0x80); // Flags: Response, Authoritative, No error
        response.Add(0x00); response.Add(0x01); // Questions: 1
        response.Add(0x00); response.Add(answerIp != null ? (byte)0x01 : (byte)0x00); // Answers: 1 if blocked, 0 if NXDOMAIN
        response.Add(0x00); response.Add(0x00); // Authority: 0
        response.Add(0x00); response.Add(0x00); // Additional: 0
        
        // Question section (from request)
        if (questionStart + questionLength <= request.Length)
        {
            response.AddRange(request.Skip(questionStart).Take(questionLength));
        }
        
        // Answer section (if blocked)
        if (answerIp != null)
        {
            // Name pointer to question (0xC0 0x0C)
            response.Add(0xC0);
            response.Add(0x0C);
            
            // Type: A (0x00 0x01)
            response.Add(0x00);
            response.Add(0x01);
            
            // Class: IN (0x00 0x01)
            response.Add(0x00);
            response.Add(0x01);
            
            // TTL: 300 seconds
            response.Add(0x00);
            response.Add(0x00);
            response.Add(0x01);
            response.Add(0x2C);
            
            // Data length: 4 bytes (IPv4)
            response.Add(0x00);
            response.Add(0x04);
            
            // IP address
            response.AddRange(answerIp.GetAddressBytes());
        }
        
        return response.ToArray();
    }

    private IPAddress? GetLanIpAddress()
    {
        try
        {
            // Try to get local IP by connecting to a remote address
            using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0))
            {
                socket.Connect("8.8.8.8", 65530); // Connect to Google DNS (doesn't actually connect, just binds)
                var endPoint = socket.LocalEndPoint as IPEndPoint;
                if (endPoint != null)
                {
                    return endPoint.Address;
                }
            }
        }
        catch
        {
            // Fallback to hostname method
        }

        try
        {
            var host = Dns.GetHostEntry(Dns.GetHostName());
            foreach (var ip in host.AddressList)
            {
                if (ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip))
                {
                    // Prefer non-link-local addresses
                    if (!ip.ToString().StartsWith("169.254."))
                    {
                        return ip;
                    }
                }
            }
            
            // If no good IP found, return first non-loopback IPv4
            foreach (var ip in host.AddressList)
            {
                if (ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip))
                {
                    return ip;
                }
            }
        }
        catch
        {
            // Fallback
        }
        
        return null;
    }

    internal string GetDnsServerIp()
    {
        return _serverIp?.ToString() ?? "Not available";
    }
}
