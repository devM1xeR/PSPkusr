using System.Buffers.Binary;
using System.Net.Sockets;
using System.Numerics;
using System.Text;
using AgarioServer.Core;
using AgarioServer.Network;

namespace AgarioServer.Tests;

/// <summary>
/// Сетевой бот с полноценным ИИ:
/// избегает крупных врагов, охотится за мелкими, прицельно делится и плавно собирает корм.
/// </summary>
public static class BotClient
{
    private static readonly string[] Adjectives =
    [
        "Злой", "Хитрый", "Жирный", "Дикий", "Сонный",
        "Борзый", "Шустрый", "Весёлый", "Мощный", "Вредный",
        "Наглый", "Толстый", "Лютый", "Быстрый", "Умный",
        "Сытый", "Грозный", "Милый", "Чёткий", "Дерзкий"
    ];

    private static readonly string[] Nouns =
    [
        "Карась", "Пельмень", "Банан", "Батон", "Пирожок",
        "Кактус", "Хомяк", "Бобёр", "Кот", "Пончик",
        "Сырник", "Арбуз", "Огурец", "Блин", "Тапок",
        "Енот", "Краб", "Гусь", "Чебурек", "Суслик",
        "Бублик", "Тюлень", "Шмель", "Вареник"
    ];

    public static List<string> GenerateUniqueNames(int count)
    {
        var result = new HashSet<string>();
        while (result.Count < count)
        {
            string adj = Adjectives[Random.Shared.Next(Adjectives.Length)];
            string noun = Nouns[Random.Shared.Next(Nouns.Length)];
            result.Add($"{adj} {noun}");
        }
        return [.. result];
    }

    private struct VisibleCell
    {
        public int OwnerId;
        public Vector2 Position;
        public float Mass;
        public float Radius => MathF.Sqrt(Mass / MathF.PI) * ServerConfig.RadiusScale;
    }

    private struct VisibleFood
    {
        public int Id;
        public Vector2 Position;
    }

    public static async Task RunBotAsync(
        string name,
        string host,
        CancellationToken ct,
        bool logLeaderboard = false)
    {
        using var tcp = new TcpClient { NoDelay = true };
        await tcp.ConnectAsync(host, ServerConfig.TcpPort, ct);
        using var stream = tcp.GetStream();

        // 1. LoginRequest (TCP)
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        int payloadLen = 1 + 2 + nameBytes.Length;
        byte[] loginReq = new byte[4 + payloadLen];
        BinaryPrimitives.WriteInt32LittleEndian(loginReq.AsSpan(0, 4), payloadLen);
        loginReq[4] = PacketType.TcpLoginRequest;
        BinaryPrimitives.WriteUInt16LittleEndian(loginReq.AsSpan(5, 2), (ushort)nameBytes.Length);
        nameBytes.CopyTo(loginReq.AsSpan(7));
        await stream.WriteAsync(loginReq, ct);

        // 2. LoginResponse (TCP)
        byte[] lenBuf = new byte[4];
        await stream.ReadExactlyAsync(lenBuf, ct);
        int respLen = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
        byte[] resp = new byte[respLen];
        await stream.ReadExactlyAsync(resp, ct);

        int playerId = BinaryPrimitives.ReadInt32LittleEndian(resp.AsSpan(1, 4));
        uint udpToken = BinaryPrimitives.ReadUInt32LittleEndian(resp.AsSpan(5, 4));

        // 3. Чтение TCP событий (смерть / лидерборд)
        _ = Task.Run(async () =>
        {
            byte[] lb = new byte[4];
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await stream.ReadExactlyAsync(lb, ct);
                    int l = BinaryPrimitives.ReadInt32LittleEndian(lb);
                    byte[] p = new byte[l];
                    await stream.ReadExactlyAsync(p, ct);

                    if (p[0] == PacketType.TcpPlayerDied)
                    {
                        await Task.Delay(800, ct);
                        byte[] r = [1, 0, 0, 0, PacketType.TcpRespawnRequest];
                        await stream.WriteAsync(r, ct);
                    }
                    else if (p[0] == PacketType.TcpLeaderboardUpdate && logLeaderboard)
                    {
                        byte count = p[1];
                        if (count > 0)
                        {
                            float topMass = BinaryPrimitives.ReadSingleLittleEndian(p.AsSpan(6, 4));
                            ushort nLen = BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(10, 2));
                            string topName = Encoding.UTF8.GetString(p, 12, nLen);
                            Console.WriteLine($"[Leaderboard] Лидер: {topName} ({topMass:F1} массы)");
                        }
                    }
                }
            }
            catch { }
        }, ct);

        // 4. UDP сокет и состояние восприятия мира
        using var udp = new UdpClient();
        udp.Connect(host, ServerConfig.UdpPort);

        object stateLock = new();
        var visibleCells = new List<VisibleCell>(32);
        var renderFood = new List<VisibleFood>(128);
        var assemblingFood = new List<VisibleFood>(128);
        Vector2 viewCenter = new(2000f, 2000f);
        uint lastCellTick = 0;
        uint assemblingFoodTick = 0;
        byte receivedChunks = 0;
        uint lastFoodTick = 0;

        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var res = await udp.ReceiveAsync(ct);
                    byte[] d = res.Buffer;
                    if (d.Length < 5) continue;

                    if (d[0] == PacketType.UdpCellsSnapshot && d.Length >= 19)
                    {
                        uint tick = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(1, 4));
                        float vx = BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan(5, 4));
                        float vy = BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan(9, 4));
                        ushort count = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(17, 2));

                        lock (stateLock)
                        {
                            if (tick >= lastCellTick)
                            {
                                lastCellTick = tick;
                                viewCenter = new Vector2(vx, vy);
                                visibleCells.Clear();

                                int offset = 19;
                                for (int i = 0; i < count && offset + 21 <= d.Length; i++)
                                {
                                    visibleCells.Add(new VisibleCell
                                    {
                                        OwnerId = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(offset + 4, 4)),
                                        Position = new Vector2(
                                            BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan(offset + 8, 4)),
                                            BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan(offset + 12, 4))),
                                        Mass = BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan(offset + 16, 4))
                                    });
                                    offset += 21;
                                }

                                if (tick - lastFoodTick > 15)
                                    renderFood.Clear();
                            }
                        }
                    }
                    else if (d[0] == PacketType.UdpFoodSnapshot && d.Length >= 9)
                    {
                        uint tick = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(1, 4));
                        byte totalChunks = d[6];
                        ushort count = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(7, 2));

                        lock (stateLock)
                        {
                            if (tick < assemblingFoodTick) continue;

                            if (tick > assemblingFoodTick)
                            {
                                if (assemblingFood.Count > 0)
                                {
                                    renderFood.Clear();
                                    renderFood.AddRange(assemblingFood);
                                }
                                assemblingFoodTick = tick;
                                receivedChunks = 0;
                                assemblingFood.Clear();
                            }

                            int offset = 9;
                            for (int i = 0; i < count && offset + 17 <= d.Length; i++)
                            {
                                assemblingFood.Add(new VisibleFood
                                {
                                    Id = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(offset, 4)),
                                    Position = new Vector2(
                                        BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan(offset + 4, 4)),
                                        BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan(offset + 8, 4)))
                                });
                                offset += 17;
                            }

                            receivedChunks++;
                            lastFoodTick = tick;
                            if (receivedChunks >= totalChunks)
                            {
                                renderFood.Clear();
                                renderFood.AddRange(assemblingFood);
                                assemblingFood.Clear();
                            }
                        }
                    }
                }
                catch { break; }
            }
        }, ct);

        // 5. Цикл принятия решений ИИ (20 Гц)
        uint seq = 0;
        byte[] inputPacket = new byte[22];
        Vector2 smoothDir = Vector2.UnitX;
        Vector2 wanderTarget = new(
            Random.Shared.Next(400, (int)ServerConfig.WorldWidth - 400),
            Random.Shared.Next(400, (int)ServerConfig.WorldHeight - 400));
        int lockedFoodId = 0;
        int splitCooldownTicks = 0;

        while (!ct.IsCancellationRequested)
        {
            seq++;
            if (splitCooldownTicks > 0) splitCooldownTicks--;

            Vector2 myPos;
            float myMinMass = float.MaxValue;
            float myMaxMass = 0f;
            float myRadius = 12f;
            int myCellsCount = 0;

            Vector2 fleeVector = Vector2.Zero;
            bool hasThreat = false;
            Vector2? preyPos = null;
            float bestPreyDist = float.MaxValue;
            float preyMass = 0f;

            Vector2? foodTarget = null;

            lock (stateLock)
            {
                myPos = viewCenter;
                foreach (var c in visibleCells)
                {
                    if (c.OwnerId == playerId)
                    {
                        myCellsCount++;
                        if (c.Mass < myMinMass) myMinMass = c.Mass;
                        if (c.Mass > myMaxMass)
                        {
                            myMaxMass = c.Mass;
                            myRadius = c.Radius;
                        }
                    }
                }

                if (myCellsCount > 0)
                {
                    foreach (var c in visibleCells)
                    {
                        if (c.OwnerId == playerId) continue;

                        Vector2 diff = c.Position - myPos;
                        float dist = diff.Length();

                        if (c.Mass >= myMinMass * 1.12f)
                        {
                            float dangerDist = c.Radius + myRadius + 180f;
                            if (dist < dangerDist && dist > 0.1f)
                            {
                                hasThreat = true;
                                float weight = (dangerDist - dist) / dangerDist;
                                fleeVector -= (diff / dist) * weight;
                            }
                        }
                        else if (myMaxMass >= c.Mass * 1.25f && dist < 340f)
                        {
                            if (dist < bestPreyDist)
                            {
                                bestPreyDist = dist;
                                preyPos = c.Position;
                                preyMass = c.Mass;
                            }
                        }
                    }

                    if (!hasThreat && preyPos == null && renderFood.Count > 0)
                    {
                        float lockedDist = float.MaxValue;
                        Vector2? lockedPos = null;
                        float nearestDist = float.MaxValue;
                        int nearestId = 0;
                        Vector2 nearestPos = Vector2.Zero;

                        foreach (var f in renderFood)
                        {
                            float dSq = Vector2.DistanceSquared(myPos, f.Position);
                            if (f.Id == lockedFoodId)
                            {
                                lockedDist = MathF.Sqrt(dSq);
                                lockedPos = f.Position;
                            }
                            if (dSq < nearestDist)
                            {
                                nearestDist = dSq;
                                nearestId = f.Id;
                                nearestPos = f.Position;
                            }
                        }

                        nearestDist = MathF.Sqrt(nearestDist);
                        if (lockedPos != null && nearestDist >= lockedDist * 0.65f)
                        {
                            foodTarget = lockedPos;
                        }
                        else
                        {
                            lockedFoodId = nearestId;
                            foodTarget = nearestPos;
                        }
                    }
                }
            }

            Vector2 desiredDir = smoothDir;
            byte flags = 0;

            if (hasThreat && fleeVector.LengthSquared() > 0.001f)
            {
                if (myPos.X < 250f) fleeVector.X += 0.8f;
                if (myPos.X > ServerConfig.WorldWidth - 250f) fleeVector.X -= 0.8f;
                if (myPos.Y < 250f) fleeVector.Y += 0.8f;
                if (myPos.Y > ServerConfig.WorldHeight - 250f) fleeVector.Y -= 0.8f;

                desiredDir = Vector2.Normalize(fleeVector);
            }
            else if (preyPos != null)
            {
                Vector2 toPrey = preyPos.Value - myPos;
                if (toPrey.LengthSquared() > 1f)
                    desiredDir = Vector2.Normalize(toPrey);

                if (splitCooldownTicks == 0 &&
                    myCellsCount <= 2 &&
                    myMaxMass >= preyMass * 2.5f &&
                    myMaxMass >= 44f &&
                    bestPreyDist < 185f &&
                    bestPreyDist > myRadius)
                {
                    flags |= 0x01;
                    splitCooldownTicks = 60;
                }
            }
            else if (foodTarget != null)
            {
                Vector2 toFood = foodTarget.Value - myPos;
                if (toFood.LengthSquared() > 1f)
                    desiredDir = Vector2.Normalize(toFood);
            }
            else
            {
                if (Vector2.Distance(myPos, wanderTarget) < 120f)
                {
                    wanderTarget = new Vector2(
                        Random.Shared.Next(350, (int)ServerConfig.WorldWidth - 350),
                        Random.Shared.Next(350, (int)ServerConfig.WorldHeight - 350));
                }
                Vector2 toWander = wanderTarget - myPos;
                if (toWander.LengthSquared() > 1f)
                    desiredDir = Vector2.Normalize(toWander);
            }

            smoothDir = Vector2.Lerp(smoothDir, desiredDir, 0.25f);
            if (smoothDir.LengthSquared() > 0.001f)
                smoothDir = Vector2.Normalize(smoothDir);

            Vector2 aimTarget = myPos + smoothDir * 220f;

            inputPacket[0] = PacketType.UdpInput;
            BinaryPrimitives.WriteInt32LittleEndian(inputPacket.AsSpan(1, 4), playerId);
            BinaryPrimitives.WriteUInt32LittleEndian(inputPacket.AsSpan(5, 4), udpToken);
            BinaryPrimitives.WriteUInt32LittleEndian(inputPacket.AsSpan(9, 4), seq);
            BinaryPrimitives.WriteSingleLittleEndian(inputPacket.AsSpan(13, 4), aimTarget.X);
            BinaryPrimitives.WriteSingleLittleEndian(inputPacket.AsSpan(17, 4), aimTarget.Y);
            inputPacket[21] = flags;

            await udp.SendAsync(inputPacket, ct);
            await Task.Delay(50, ct); // 20 Гц ввода
        }
    }
}