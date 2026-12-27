using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AndroidSyncControl.Services.Proxy
{
    /// <summary>
    /// Local Gateway Proxy Server for Android Sync Control.
    /// Bridges an upstream authenticated HTTP proxy to a local unauthenticated TCP port (e.g. 127.0.0.1:9001).
    /// Devices can connect directly via ADB reverse or host IP without credential issues on Android OS level.
    /// </summary>
    public class LocalProxyGateway : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private bool _isDisposed = false;

        public int LocalPort { get; }
        public ProxyItem UpstreamProxy { get; private set; }
        public bool IsRunning { get; private set; }

        public event Action<string>? OnLog;

        public LocalProxyGateway(int localPort, ProxyItem upstreamProxy)
        {
            LocalPort = localPort;
            UpstreamProxy = upstreamProxy;
            _listener = new TcpListener(IPAddress.Any, localPort);
        }

        public void Start()
        {
            if (IsRunning) return;
            try
            {
                _listener.Start();
                IsRunning = true;
                _ = AcceptClientsAsync(_cts.Token);
                Log($"Gateway listening on port {LocalPort} -> Upstream {UpstreamProxy.Host}:{UpstreamProxy.Port}");
            }
            catch (Exception ex)
            {
                Log($"Failed to start Gateway on port {LocalPort}: {ex.Message}");
                throw;
            }
        }

        public void UpdateUpstream(ProxyItem newUpstream)
        {
            UpstreamProxy = newUpstream;
            Log($"Gateway {LocalPort} updated upstream to {newUpstream.Host}:{newUpstream.Port}");
        }

        private async Task AcceptClientsAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && IsRunning)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync(ct);
                    _ = HandleClientAsync(client, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (IsRunning)
                        Log($"Accept error on port {LocalPort}: {ex.Message}");
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            {
                TcpClient? upstream = null;
                try
                {
                    client.NoDelay = true;
                    upstream = new TcpClient();
                    upstream.NoDelay = true;

                    // Connect to upstream proxy with timeout
                    using var connectCts = new CancellationTokenSource(5000);
                    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, connectCts.Token);
                    await upstream.ConnectAsync(UpstreamProxy.Host, UpstreamProxy.Port, linkedCts.Token);

                    using var clientStream = client.GetStream();
                    using var upstreamStream = upstream.GetStream();

                    // If upstream requires Basic Auth, inject Proxy-Authorization header on CONNECT or HTTP requests
                    string? authHeader = null;
                    if (!string.IsNullOrEmpty(UpstreamProxy.Username))
                    {
                        string creds = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{UpstreamProxy.Username}:{UpstreamProxy.Password ?? ""}"));
                        authHeader = $"Proxy-Authorization: Basic {creds}\r\n";
                    }

                    // Bi-directional tunnel with header injection on initial request
                    await TunnelStreamsAsync(clientStream, upstreamStream, authHeader, ct);
                }
                catch (Exception)
                {
                    // Connection closed / reset / error
                }
                finally
                {
                    upstream?.Dispose();
                }
            }
        }

        private async Task TunnelStreamsAsync(NetworkStream clientStream, NetworkStream upstreamStream, string? authHeader, CancellationToken ct)
        {
            byte[] initialBuffer = new byte[8192];
            int read = await clientStream.ReadAsync(initialBuffer, 0, initialBuffer.Length, ct);
            if (read <= 0) return;

            if (!string.IsNullOrEmpty(authHeader))
            {
                string req = Encoding.ASCII.GetString(initialBuffer, 0, read);
                // Inject Proxy-Authorization header before the header terminator \r\n\r\n
                int headerEnd = req.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (headerEnd > 0)
                {
                    string firstPart = req.Substring(0, headerEnd + 2); // includes \r\n
                    string lastPart = req.Substring(headerEnd + 2);
                    string modified = firstPart + authHeader + lastPart;
                    byte[] modBytes = Encoding.ASCII.GetBytes(modified);
                    await upstreamStream.WriteAsync(modBytes, 0, modBytes.Length, ct);
                }
                else
                {
                    await upstreamStream.WriteAsync(initialBuffer, 0, read, ct);
                }
            }
            else
            {
                await upstreamStream.WriteAsync(initialBuffer, 0, read, ct);
            }

            // Stream pumping in both directions
            var t1 = PumpStreamAsync(clientStream, upstreamStream, ct);
            var t2 = PumpStreamAsync(upstreamStream, clientStream, ct);
            await Task.WhenAny(t1, t2);
        }

        private static async Task PumpStreamAsync(Stream source, Stream destination, CancellationToken ct)
        {
            byte[] buffer = new byte[8192];
            int bytesRead;
            while ((bytesRead = await source.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
            {
                await destination.WriteAsync(buffer, 0, bytesRead, ct);
            }
        }

        private void Log(string message) => OnLog?.Invoke($"[Gateway-{LocalPort}] {message}");

        public void Stop()
        {
            if (!IsRunning) return;
            IsRunning = false;
            try { _cts.Cancel(); } catch { }
            try { _listener.Stop(); } catch { }
            Log($"Gateway on port {LocalPort} stopped.");
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;
            Stop();
            _cts.Dispose();
        }
    }

    /// <summary>
    /// Gateway manager coordinating local ports (base port 9000+) assigned per device.
    /// </summary>
    public class ProxyGatewayService : IDisposable
    {
        private readonly ConcurrentDictionary<string, LocalProxyGateway> _gatewaysBySerial = new();
        private int _basePort = 9000;
        private bool _isDisposed = false;

        public event Action<string>? OnLog;

        public int BasePort
        {
            get => _basePort;
            set => _basePort = value;
        }

        public int RunningGatewayCount => _gatewaysBySerial.Count;

        public LocalProxyGateway? GetGatewayForDevice(string serial)
        {
            _gatewaysBySerial.TryGetValue(serial, out var gw);
            return gw;
        }

        public LocalProxyGateway StartOrUpdateGateway(string serial, ProxyItem upstreamProxy)
        {
            if (_gatewaysBySerial.TryGetValue(serial, out var existing))
            {
                existing.UpdateUpstream(upstreamProxy);
                upstreamProxy.LocalGatewayPort = existing.LocalPort;
                return existing;
            }

            int port = FindAvailablePort(_basePort);
            var gw = new LocalProxyGateway(port, upstreamProxy);
            gw.OnLog += msg => OnLog?.Invoke(msg);
            gw.Start();

            _gatewaysBySerial[serial] = gw;
            upstreamProxy.LocalGatewayPort = port;
            return gw;
        }

        public void StopGateway(string serial)
        {
            if (_gatewaysBySerial.TryRemove(serial, out var gw))
            {
                gw.Dispose();
                OnLog?.Invoke($"Gateway for device {serial} stopped.");
            }
        }

        public void RestartAllGateways()
        {
            foreach (var kvp in _gatewaysBySerial)
            {
                try
                {
                    kvp.Value.Stop();
                    kvp.Value.Start();
                }
                catch { }
            }
        }

        private int FindAvailablePort(int startingPort)
        {
            int port = startingPort;
            while (port < 65000)
            {
                bool portInUse = false;
                foreach (var gw in _gatewaysBySerial.Values)
                {
                    if (gw.LocalPort == port) { portInUse = true; break; }
                }

                if (!portInUse)
                {
                    try
                    {
                        var tcp = new TcpListener(IPAddress.Loopback, port);
                        tcp.Start();
                        tcp.Stop();
                        return port;
                    }
                    catch
                    {
                        // Port already occupied on system
                    }
                }
                port++;
            }
            return startingPort;
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;
            foreach (var gw in _gatewaysBySerial.Values)
            {
                gw.Dispose();
            }
            _gatewaysBySerial.Clear();
        }
    }
}
