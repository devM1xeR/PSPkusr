using System.Buffers.Binary;
using System.Text;
using AgarioServer.Core;

namespace AgarioServer.Network;

public static class PacketType
{
    // TCP: Клиент -> Сервер
    public const byte TcpLoginRequest = 0x01;
    public const byte TcpRespawnRequest = 0x02;

    // TCP: Сервер -> Клиент
    public const byte TcpLoginResponse = 0x81;
    public const byte TcpLeaderboardUpdate = 0x82;
    public const byte TcpPlayerDied = 0x83;

    // UDP: Клиент -> Сервер
    public const byte UdpInput = 0x10;

    // UDP: Сервер -> Клиент
    public const byte UdpCellsSnapshot = 0x90;
    public const byte UdpFoodSnapshot = 0x91;
}

public readonly record struct LeaderboardEntry(int PlayerId, float Mass, string Name);

public static class Protocol
{
    // -------------------- TCP --------------------

    public static byte[] BuildLoginResponse(int playerId, uint udpToken)
    {
        // [len(4)][type(1)][playerId(4)][token(4)][worldW(4)][worldH(4)][tickRate(4)]
        byte[] buf = new byte[4 + 21];
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), 21);
        var p = buf.AsSpan(4);
        p[0] = PacketType.TcpLoginResponse;
        BinaryPrimitives.WriteInt32LittleEndian(p.Slice(1, 4), playerId);
        BinaryPrimitives.WriteUInt32LittleEndian(p.Slice(5, 4), udpToken);
        BinaryPrimitives.WriteSingleLittleEndian(p.Slice(9, 4), ServerConfig.WorldWidth);
        BinaryPrimitives.WriteSingleLittleEndian(p.Slice(13, 4), ServerConfig.WorldHeight);
        BinaryPrimitives.WriteInt32LittleEndian(p.Slice(17, 4), ServerConfig.TickRate);
        return buf;
    }

    public static byte[] BuildLeaderboardUpdate(IReadOnlyList<LeaderboardEntry> entries)
    {
        int payloadSize = 2; // type(1) + count(1)
        foreach (var e in entries)
        {
            payloadSize += 4 + 4 + 2 + Encoding.UTF8.GetByteCount(e.Name);
        }

        byte[] buf = new byte[4 + payloadSize];
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), payloadSize);

        var p = buf.AsSpan(4);
        p[0] = PacketType.TcpLeaderboardUpdate;
        p[1] = (byte)entries.Count;

        int offset = 2;
        foreach (var e in entries)
        {
            BinaryPrimitives.WriteInt32LittleEndian(p.Slice(offset, 4), e.PlayerId);
            offset += 4;
            BinaryPrimitives.WriteSingleLittleEndian(p.Slice(offset, 4), e.Mass);
            offset += 4;
            int nameLen = Encoding.UTF8.GetBytes(e.Name, p.Slice(offset + 2));
            BinaryPrimitives.WriteUInt16LittleEndian(p.Slice(offset, 2), (ushort)nameLen);
            offset += 2 + nameLen;
        }

        return buf;
    }

    public static byte[] BuildPlayerDied(int killerId, string killerName)
    {
        int nameBytes = Encoding.UTF8.GetByteCount(killerName);
        int payloadSize = 1 + 4 + 2 + nameBytes;
        byte[] buf = new byte[4 + payloadSize];
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), payloadSize);

        var p = buf.AsSpan(4);
        p[0] = PacketType.TcpPlayerDied;
        BinaryPrimitives.WriteInt32LittleEndian(p.Slice(1, 4), killerId);
        BinaryPrimitives.WriteUInt16LittleEndian(p.Slice(5, 2), (ushort)nameBytes);
        Encoding.UTF8.GetBytes(killerName, p.Slice(7));
        return buf;
    }

    // -------------------- UDP --------------------

    public static bool TryReadUdpInput(
        ReadOnlySpan<byte> data,
        out int playerId,
        out uint udpToken,
        out uint sequence,
        out float targetX,
        out float targetY,
        out byte flags)
    {
        playerId = 0;
        udpToken = 0;
        sequence = 0;
        targetX = 0;
        targetY = 0;
        flags = 0;

        if (data.Length < 22 || data[0] != PacketType.UdpInput)
            return false;

        playerId = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(1, 4));
        udpToken = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(5, 4));
        sequence = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(9, 4));
        targetX = BinaryPrimitives.ReadSingleLittleEndian(data.Slice(13, 4));
        targetY = BinaryPrimitives.ReadSingleLittleEndian(data.Slice(17, 4));
        flags = data[21];
        return true;
    }

    public static int WriteCellsSnapshot(
        Span<byte> dst,
        uint tick,
        Player viewer,
        List<Cell> visibleCells,
        int startIndex,
        int count)
    {
        // Header: type(1) + tick(4) + viewX(4) + viewY(4) + viewR(4) + count(2) = 19 bytes
        dst[0] = PacketType.UdpCellsSnapshot;
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(1, 4), tick);
        BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(5, 4), viewer.ViewCenter.X);
        BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(9, 4), viewer.ViewCenter.Y);
        BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(13, 4), viewer.ViewRadius);
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(17, 2), (ushort)count);

        int offset = 19;
        for (int i = 0; i < count; i++)
        {
            var c = visibleCells[startIndex + i];
            BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(offset, 4), c.Id);
            BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(offset + 4, 4), c.OwnerId);
            BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(offset + 8, 4), c.Position.X);
            BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(offset + 12, 4), c.Position.Y);
            BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(offset + 16, 4), c.Mass);
            dst[offset + 20] = c.ColorIndex;
            offset += 21;
        }

        return offset;
    }

    public static int WriteFoodSnapshot(
        Span<byte> dst,
        uint tick,
        byte chunkIndex,
        byte totalChunks,
        List<FoodPellet> visibleFood,
        int startIndex,
        int count)
    {
        // Header: type(1) + tick(4) + chunkIdx(1) + totalChunks(1) + count(2) = 9 bytes
        dst[0] = PacketType.UdpFoodSnapshot;
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(1, 4), tick);
        dst[5] = chunkIndex;
        dst[6] = totalChunks;
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(7, 2), (ushort)count);

        int offset = 9;
        for (int i = 0; i < count; i++)
        {
            var f = visibleFood[startIndex + i];
            BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(offset, 4), f.Id);
            BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(offset + 4, 4), f.Position.X);
            BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(offset + 8, 4), f.Position.Y);
            BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(offset + 12, 4), f.Mass);
            dst[offset + 16] = f.ColorIndex;
            offset += 17;
        }

        return offset;
    }
}