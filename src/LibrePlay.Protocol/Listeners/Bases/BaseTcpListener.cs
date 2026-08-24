using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AirPlay.Models;
using AirPlay.Models.Enums;

namespace AirPlay.Listeners
{
    public class BaseTcpListener : BaseListener
    {
        private readonly ushort _port;
        private readonly TcpListener _listener;
        private readonly ConcurrentDictionary<string, Task> _connections;
        private readonly bool _rawData = false;
        private readonly CancellationTokenSource _cancellationTokenSource;

        public BaseTcpListener(ushort port, bool rawData = false)
        {
            _port = port;
            _rawData = rawData;
            _listener = new TcpListener(IPAddress.Any, _port);
            _connections = new ConcurrentDictionary<string, Task>();

            _cancellationTokenSource = new CancellationTokenSource();
        }

        public override Task StartAsync(CancellationToken cancellationToken)
        {
            var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cancellationTokenSource.Token);

            Task.Run(() => AcceptClientsAsync(source.Token), source.Token);
            return Task.CompletedTask;
        }

        public override Task StopAsync()
        {
            _cancellationTokenSource.Cancel();
            // Release the port. The original code only cancelled a token, leaving the TcpListener
            // bound — so the next session could not rebind the same port (SocketException 10048).
            try { _listener.Stop(); } catch { }
            return Task.CompletedTask;
        }

        /// <summary>True while at least one client connection handler is running.</summary>
        public bool HasActiveClients => !_connections.IsEmpty;

        /// <summary>Fired when a client connects, with its remote endpoint. Additive hook
        /// for associating an out-of-band service (iOS remote control's WDA) with the same
        /// phone; the default is a no-op and it must never affect the connection.</summary>
        protected virtual void OnClientConnected(IPEndPoint remote) { }

        public virtual Task OnDataReceivedAsync(Request request, Response response, CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public virtual Task OnRawReceivedAsync(TcpClient client, NetworkStream stream, CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        private async Task AcceptClientsAsync(CancellationToken cancellationToken)
        {
            // Allow rebinding a port still in TIME_WAIT from a just-closed session, and make a
            // bind failure a logged, graceful no-op instead of an unobserved exception that looks
            // like a crash.
            try
            {
                _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            }
            catch { }

            try
            {
                _listener.Start();
            }
            catch (Exception ex)
            {
                ProtocolDiag.Log($"Listener on port {_port} could not start: {ex.Message}");
                return;
            }

            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                    var task = HandleClientAsync(client, cancellationToken);

                    var remoteEndpoint = client.Client.RemoteEndPoint.ToString();
                    if (!_connections.TryAdd(remoteEndpoint, task))
                    {
                        client.Close();
                    }
                }
            }
            catch (OperationCanceledException) { /* stopped */ }
            catch (ObjectDisposedException) { /* listener stopped */ }
            catch (SocketException ex) { ProtocolDiag.Log($"Listener on port {_port} accept loop ended: {ex.Message}"); }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
        {
            string remoteEndpoint = null;
            try
            {
                remoteEndpoint = client.Client.RemoteEndPoint.ToString();
                var stream = client.GetStream();
                ProtocolDiag.Log($"[port {_port}] client connected: {remoteEndpoint}");
                if (client.Client.RemoteEndPoint is IPEndPoint ep)
                {
                    try { OnClientConnected(ep); } catch { /* additive hook must never break a session */ }
                }

                if (_rawData)
                {
                    await OnRawReceivedAsync(client, stream, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await ReadFormattedAsync(client, stream, cancellationToken).ConfigureAwait(false);
                }

                if (client.Connected)
                {
                    client.Close();
                }

                ProtocolDiag.Log($"[port {_port}] client disconnected: {remoteEndpoint}");
            }
            catch (System.Exception ex)
            {
                ProtocolDiag.Log($"[port {_port}] client handler error: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                // Always drop the tracking entry — an error path that skipped this left
                // HasActiveClients stuck true after the client was long gone.
                if (remoteEndpoint != null) _connections.Remove(remoteEndpoint, out _);
            }
        }

        private async Task ReadFormattedAsync(TcpClient client, NetworkStream stream, CancellationToken cancellationToken)
        {
            // Loop per message batch. This was recursion (await ReadFormattedAsync at the end),
            // which retained one async frame + its buffers per batch for the life of a long-lived
            // RTSP connection — an unbounded leak. An outer loop reuses a single frame.
            while (client.Connected && stream.CanRead && !cancellationToken.IsCancellationRequested)
            {
                int retBytes = 0;
                string raw = string.Empty;

                do
                {
                    try
                    {
                        var buffer = new byte[1024];
                        var readCount = stream.Read(buffer, 0, buffer.Length);
                        retBytes += readCount;
                        raw += string.Join(string.Empty, buffer.Take(readCount).Select(b => b.ToString("X2")));

                        // Wait for other possible data
                        await Task.Delay(10);
                    }
                    catch (System.IO.IOException) { }
                } while (client.Connected && stream.DataAvailable);

                // Now we have all data inside raw var
                // Make sure the socket is still connected (if it closed we don't really care about the message because we can not reply)
                if (client.Connected)
                {
                    // That listener can accept only this methods: GET | POST | SETUP | GET_PARAMETER | RECORD | SET_PARAMETER | ANNOUNCE | FLUSH | TEARDOWN | OPTIONS | PAUSE
                    // Because of the persistent connection we might receive more than one request at a time
                    // I'm using a regex to find all request by 'magic numbers' (ex. GET, POST, SETUP, ecc)

                    var pattern =
                        $"^{RequestConst.GET}[.]*|" +
                        $"^{RequestConst.POST}[.]*|" +
                        $"^{RequestConst.SETUP}[.]*|" +
                        $"^{RequestConst.GET_PARAMETER}[.]*|" +
                        $"^{RequestConst.RECORD}[.]*|" +
                        $"^{RequestConst.SET_PARAMETER}[.]*|" +
                        $"^{RequestConst.ANNOUNCE}[.]*|" +
                        $"^{RequestConst.FLUSH}[.]*|" +
                        $"^{RequestConst.OPTIONS}[.]*|" +
                        $"^{RequestConst.PAUSE}[.]*|" +
                        $"^{RequestConst.TEARDOWN}[.]*";

                    var r = new Regex(pattern, RegexOptions.Multiline);
                    var m = r.Matches(raw);

                    // Split requests and create models
                    var requests = new List<Request>();
                    for (int i = 0; i < m.Count; i++)
                    {
                        if (i + 1 < m.Count)
                        {
                            var hexReq = raw.Substring(m[i].Index, m[i + 1].Index - m[i].Index);
                            var req = new Request(hexReq);
                            requests.Add(req);
                        }
                        else
                        {
                            var hexReq = raw.Substring(m[i].Index);
                            var req = new Request(hexReq);
                            requests.Add(req);
                        }
                    }

                    foreach (var request in requests)
                    {
                        var response = request.GetBaseResponse();

                        await OnDataReceivedAsync(request, response, cancellationToken).ConfigureAwait(false);
                        await SendResponseAsync(stream, response);
                    }
                }

                // Nothing read → peer closed or idle; exit. Otherwise loop for the next message.
                if (retBytes == 0)
                {
                    break;
                }
            }
        }

        private async Task SendResponseAsync(NetworkStream stream, Response response)
        {
            var format = $"{response.GetProtocol()} {(int)response.StatusCode} {response.StatusCode.ToString().ToUpperInvariant()}\r\n";

            foreach (var header in response.Headers)
            {
                format += $"{header.Name}: {string.Join(",", header.Values)}\r\n";
            }

            // Ready for body
            format += "\r\n";

            var formatBuffer = Encoding.ASCII.GetBytes(format);

            byte[] payload;
            var bodyBuffer = await response.ReadAsync();
            if (bodyBuffer?.Any() == true)
            {
                payload = formatBuffer.Concat(bodyBuffer).ToArray();
            }
            else
            {
                payload = formatBuffer;
            }

            try
            {
                stream.Write(payload, 0, payload.Length);
                stream.Flush();
            }
            catch (System.IO.IOException e)
            {
                // 
            }
        }
    }
}
