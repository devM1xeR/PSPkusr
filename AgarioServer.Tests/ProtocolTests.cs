using AgarioServer.Core;
using AgarioServer.Network;
using System.Buffers.Binary;
using System.Net.Sockets;
using System.Numerics;
using Xunit;

namespace AgarioServer.Tests;

public class ProtocolTests
{
    [Fact]
    public void BuildLoginResponse_SerializesAllFieldsCorrectly()
    {
        byte[] packet = Protocol.BuildLoginResponse(42, 0x12345678u);

        int len = BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(0, 4));
        Assert.Equal(21, len);
        Assert.Equal(PacketType.TcpLoginResponse, packet[4]);
        Assert.Equal(42, BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(5, 4)));
        Assert.Equal(0x12345678u, BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(9, 4)));
        Assert.Equal(ServerConfig.TickRate, BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(21, 4)));
    }

    [Fact]
    public void TryReadUdpInput_ParsesCoordinatesAndFlags()
    {
        byte[] pkt = new byte[22];
        pkt[0] = PacketType.UdpInput;
        BinaryPrimitives.WriteInt32LittleEndian(pkt.AsSpan(1, 4), 7);
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(5, 4), 999u);
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(9, 4), 15u);
        BinaryPrimitives.WriteSingleLittleEndian(pkt.AsSpan(13, 4), 1234.5f);
        BinaryPrimitives.WriteSingleLittleEndian(pkt.AsSpan(17, 4), 678.25f);
        pkt[21] = 0x03; // Split + Eject

        bool ok = Protocol.TryReadUdpInput(pkt, out int pid, out uint token, out uint seq, out float x, out float y, out byte flags);

        Assert.True(ok);
        Assert.Equal(7, pid);
        Assert.Equal(999u, token);
        Assert.Equal(15u, seq);
        Assert.Equal(1234.5f, x);
        Assert.Equal(678.25f, y);
        Assert.Equal(0x03, flags);
    }

    [Fact]
    public void WriteFoodSnapshot_FitsWithinMtu_ForMaxChunkSize()
    {
        var food = new List<FoodPellet>();
        for (int i = 1; i <= ServerConfig.MaxFoodPerUdpPacket; i++)
        {
            food.Add(new FoodPellet { Id = i, Position = new Vector2(i * 10f, i * 10f), Mass = 1.5f, ColorIndex = 3 });
        }

        byte[] buffer = new byte[1400];
        int bytesWritten = Protocol.WriteFoodSnapshot(buffer, 100, 0, 1, food, 0, food.Count);

        Assert.True(bytesWritten <= 1200);
        Assert.Equal(PacketType.UdpFoodSnapshot, buffer[0]);
        Assert.Equal(food.Count, BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(7, 2)));
    }
}