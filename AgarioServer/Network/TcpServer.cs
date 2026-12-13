using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AgarioServer.Core;
using AgarioServer.Engine;

namespace AgarioServer.Network;

public sealed class TcpServer
{
    private sealed class ClientSession : IDisposable
    {
        public int PlayerId;
        public readonly TcpClient Client;
        public readonly NetworkStream Stream;
        public readonly SemaphoreSlim WriteLock = new(1, 1);

        public ClientSession(TcpClient client)
        {
            Client = client;
            Client.NoDelay = true;
            Stream = client.GetStream();
        }

        public async Task SendAsync(byte[] packet, CancellationToken ct)
        {
            await WriteLock.WaitAsync(ct);
            try
            {
                await Stream.WriteAsync(packet, ct);
            }
            finally
            {
                WriteLock.Release();
            }
        }

        public void Dispose()
        {
            WriteLock.Dispose();
            Stream.Dispose();
            Client.Dispose();
        }
    }

    private readonly TcpListener _listener;
    private readonly GameWorld _world;
    private readonly ConcurrentDictionary<int, ClientSession> _sessions = new();

    public TcpServer(int port, GameWorld world)
    {
        _listener = new TcpListener(IPAddress.Any, port);
        _world = world;
    }

    public void Start(CancellationToken ct)
    {
        _listener.Start();
        _ = AcceptLoopAsync(ct);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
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
                Console.WriteLine($"[TCP Accept Error] {ex.Message}");
            }
        }
    }

    private async Task HandleClientAsync(TcpClient tcpClient, CancellationToken ct)
    {
        using var session = new ClientSession(tcpClient);
        byte[] lenBuf = new byte[4];

        try
        {
            while (!ct.IsCancellationRequested)
            {
                await session.Stream.ReadExactlyAsync(lenBuf, ct);
                int length = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
                if (length <= 0 || length > 4096) break;

                byte[] payload = new byte[length];
                await session.Stream.ReadExactlyAsync(payload, ct);

                byte type = payload[0];
                if (type == PacketType.TcpLoginRequest && session.PlayerId == 0)
                {
                    string name = "Player";
                    if (payload.Length >= 3)
                    {
                        ushort nameLen = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(1, 2));
                        if (nameLen > 0 && 3 + nameLen <= payload.Length)
                            name = Encoding.UTF8.GetString(payload, 3, nameLen);
                    }

                    var player = _world.RegisterPlayer(name);
                    session.PlayerId = player.Id;
                    _sessions[player.Id] = session;

                    byte[] resp = Protocol.BuildLoginResponse(player.Id, player.UdpToken);
                    await session.SendAsync(resp, ct);
                }
                else if (type == PacketType.TcpRespawnRequest && session.PlayerId != 0)
                {
                    _world.EnqueueRespawn(session.PlayerId);
                }
            }
        }
        catch (EndOfStreamException) { }
        catch (IOException) { }
        catch (OperationCanceledException) { }
        finally
        {
            if (session.PlayerId != 0)
            {
                _sessions.TryRemove(session.PlayerId, out _);
                _world.EnqueueDisconnect(session.PlayerId);
            }
        }
    }

    public void BroadcastLeaderboard(IReadOnlyList<LeaderboardEntry> entries)
    {
        if (_sessions.IsEmpty) return;

        byte[] packet = Protocol.BuildLeaderboardUpdate(entries);
        foreach (var session in _sessions.Values)
        {
            _ = SendSafeAsync(session, packet);
        }
    }

    public void NotifyPlayerDied(int victimId, int killerId, string killerName)
    {
        if (_sessions.TryGetValue(victimId, out var session))
        {
            byte[] packet = Protocol.BuildPlayerDied(killerId, killerName);
            _ = SendSafeAsync(session, packet);
        }
    }

    private static async Task SendSafeAsync(ClientSession session, byte[] packet)
    {
        try
        {
            await session.SendAsync(packet, CancellationToken.None);
        }
        catch
        {
            // Отключение обработается в HandleClientAsync
        }
    }

    public void Stop() => _listener.Stop();
}