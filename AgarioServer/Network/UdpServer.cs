using System.Net;
using System.Net.Sockets;
using AgarioServer.Core;
using AgarioServer.Engine;

namespace AgarioServer.Network;

public sealed class UdpServer : IDisposable
{
    private readonly Socket _socket;
    private readonly GameWorld _world;
    private Thread? _receiveThread;

    public UdpServer(int port, GameWorld world)
    {
        _world = world;
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
        {
            ReceiveBufferSize = 1024 * 1024,
            SendBufferSize = 1024 * 1024
        };

        // Подавляем ICMP Port Unreachable (10054) на Windows при закрытии клиента
        if (OperatingSystem.IsWindows())
        {
            const int SioUdpConnReset = -1744830452;
            _socket.IOControl(SioUdpConnReset, new byte[] { 0 }, null);
        }

        _socket.Bind(new IPEndPoint(IPAddress.Any, port));
    }

    public void Start(CancellationToken ct)
    {
        _receiveThread = new Thread(() => ReceiveLoop(ct))
        {
            IsBackground = true,
            Name = "UDP-Receiver"
        };
        _receiveThread.Start();
    }

    private void ReceiveLoop(CancellationToken ct)
    {
        byte[] buffer = new byte[2048];
        EndPoint remoteEp = new IPEndPoint(IPAddress.Any, 0);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                int received = _socket.ReceiveFrom(buffer, SocketFlags.None, ref remoteEp);
                if (received <= 0) continue;

                if (Protocol.TryReadUdpInput(
                        buffer.AsSpan(0, received),
                        out int playerId,
                        out uint token,
                        out _,
                        out float targetX,
                        out float targetY,
                        out byte flags))
                {
                    if (_world.TryGetPlayer(playerId, out var player) && player.UdpToken == token)
                    {
                        var sender = (IPEndPoint)remoteEp;
                        if (player.UdpEndPoint == null || !player.UdpEndPoint.Equals(sender))
                        {
                            // Создаём копию, т.к. remoteEp переиспользуется или меняется
                            player.UdpEndPoint = new IPEndPoint(sender.Address, sender.Port);
                        }

                        bool split = (flags & 0x01) != 0;
                        bool eject = (flags & 0x02) != 0;
                        player.UpdateInput(targetX, targetY, split, eject);
                    }
                }
            }
            catch (SocketException ex) when (
                ex.SocketErrorCode == SocketError.ConnectionReset ||
                ex.SocketErrorCode == SocketError.Interrupted)
            {
                if (ct.IsCancellationRequested) break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[UDP Receive Error] {ex.Message}");
            }
        }
    }

    public void SendTo(ReadOnlySpan<byte> data, IPEndPoint endPoint)
    {
        try
        {
            _socket.SendTo(data, SocketFlags.None, endPoint);
        }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
    }

    public void Dispose() => _socket.Dispose();
}