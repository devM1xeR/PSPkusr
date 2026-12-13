using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using AgarioServer.Core;
using AgarioServer.Network;

[assembly: InternalsVisibleTo("AgarioServer.Tests")]

namespace AgarioServer.Engine;

public sealed class GameWorld
{
    private sealed class AoIBuffers
    {
        public readonly List<Cell> VisibleCells = new(64);
        public readonly List<FoodPellet> VisibleFood = new(256);
        public readonly byte[] PacketBuffer = new byte[1400];
    }

    private readonly ConcurrentDictionary<int, Player> _players = new();
    private readonly ConcurrentQueue<Player> _pendingSpawns = new();
    private readonly ConcurrentQueue<int> _pendingRespawns = new();
    private readonly ConcurrentQueue<int> _pendingDisconnects = new();

    private readonly List<Cell> _cells = new(512);
    private readonly List<FoodPellet> _food = new(ServerConfig.InitialFoodCount + 256);

    private readonly SpatialGrid<Cell> _cellGrid = new(
        ServerConfig.WorldWidth, ServerConfig.WorldHeight, ServerConfig.GridCellSize);
    private readonly SpatialGrid<FoodPellet> _foodGrid = new(
        ServerConfig.WorldWidth, ServerConfig.WorldHeight, ServerConfig.GridCellSize);

    private readonly List<Cell> _queryCellsScratch = new(64);
    private readonly List<FoodPellet> _queryFoodScratch = new(64);
    private readonly List<LeaderboardEntry> _leaderboard = new(ServerConfig.LeaderboardTopCount);
    private readonly List<Player> _activeUdpReceivers = new(128);

    private int _nextPlayerId;
    private int _nextCellId;
    private int _nextFoodId;
    private uint _tick;
    private double _lastTickMs;
    private long _aoiBytesWindow;
    private long _noAoiBytesWindow;

    private TcpServer? _tcpServer;
    private UdpServer? _udpServer;

    internal IReadOnlyList<Cell> Cells => _cells;
    internal IReadOnlyList<FoodPellet> Food => _food;
    internal void ClearFoodForTests() => _food.Clear();

    public GameWorld()
    {
        for (int i = 0; i < ServerConfig.InitialFoodCount; i++)
        {
            _food.Add(CreateNaturalFood());
        }
    }

    public void AttachNetwork(TcpServer tcp, UdpServer udp)
    {
        _tcpServer = tcp;
        _udpServer = udp;
    }

    public Player RegisterPlayer(string name)
    {
        int id = Interlocked.Increment(ref _nextPlayerId);
        uint token = BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4));
        byte color = (byte)Random.Shared.Next(1, 20);
        string safeName = string.IsNullOrWhiteSpace(name) ? $"Cell_{id}" : name[..Math.Min(name.Length, 16)];

        var player = new Player(id, safeName, token, color);
        _players[id] = player;
        _pendingSpawns.Enqueue(player);
        return player;
    }

    public bool TryGetPlayer(int playerId, out Player player) => _players.TryGetValue(playerId, out player!);
    public void EnqueueRespawn(int playerId) => _pendingRespawns.Enqueue(playerId);
    public void EnqueueDisconnect(int playerId) => _pendingDisconnects.Enqueue(playerId);

    public async Task RunLoopAsync(CancellationToken ct)
    {
        var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(1000.0 / ServerConfig.TickRate));
        var sw = new Stopwatch();
        long statsCounter = 0;

        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                sw.Restart();
                StepTick();
                sw.Stop();
                _lastTickMs = sw.Elapsed.TotalMilliseconds;

                if (++statsCounter % (ServerConfig.TickRate * 5) == 0)
                {
                    long aoiBytes = Interlocked.Exchange(ref _aoiBytesWindow, 0);
                    long noAoiBytes = Interlocked.Exchange(ref _noAoiBytesWindow, 0);
                    double aoiKbps = aoiBytes / 5.0 / 1024.0;
                    double noAoiKbps = noAoiBytes / 5.0 / 1024.0;
                    double savedPct = noAoiBytes > 0 ? (1.0 - (double)aoiBytes / noAoiBytes) * 100.0 : 0.0;

                    Console.WriteLine(
                        $"[Tick {_tick}] Игроков: {_players.Count} | Клеток: {_cells.Count} | " +
                        $"Тик: {_lastTickMs:F2} мс | UDP AoI: {aoiKbps:F1} КБ/с (без AoI: {noAoiKbps:F1} КБ/с, экономия: {savedPct:F1}%)");
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    internal void StepTick()
    {
        _tick++;
        float dt = ServerConfig.DeltaTime;

        ProcessPendingEvents();
        UpdatePlayersAndPhysics(dt);
        RebuildSpatialGrids();
        ResolveSamePlayerCells();
        ResolveFoodCollisions();
        ResolveCellAbsorption();
        UpdatePlayerViews();

        // Повторно обновляем сетку клеток перед рассылкой AoI, чтобы исключить уже съеденные клетки
        _cellGrid.Clear();
        foreach (var cell in _cells)
            _cellGrid.Insert(cell, cell.Position, cell.Radius);

        BroadcastAoISnapshotsParallel();

        if (_tick % ServerConfig.LeaderboardBroadcastIntervalTicks == 0)
        {
            BroadcastLeaderboard();
        }
    }

    private void ProcessPendingEvents()
    {
        while (_pendingDisconnects.TryDequeue(out int discId))
        {
            if (_players.TryRemove(discId, out var player))
            {
                foreach (var c in player.Cells)
                    _cells.Remove(c);
                player.Cells.Clear();
            }
        }

        while (_pendingSpawns.TryDequeue(out var player))
        {
            SpawnInitialCell(player);
        }

        while (_pendingRespawns.TryDequeue(out int respId))
        {
            if (_players.TryGetValue(respId, out var player) && !player.IsAlive)
            {
                SpawnInitialCell(player);
            }
        }
    }

    private void SpawnInitialCell(Player player)
    {
        var cell = new Cell
        {
            Id = Interlocked.Increment(ref _nextCellId),
            OwnerId = player.Id,
            ColorIndex = player.ColorIndex,
            Position = new Vector2(
                Random.Shared.NextSingle() * (ServerConfig.WorldWidth - 400f) + 200f,
                Random.Shared.NextSingle() * (ServerConfig.WorldHeight - 400f) + 200f),
            Mass = ServerConfig.StartMass
        };
        player.Cells.Add(cell);
        _cells.Add(cell);
        player.ViewCenter = cell.Position;
    }

    private void UpdatePlayersAndPhysics(float dt)
    {
        float impulseDecayFactor = MathF.Exp(-ServerConfig.ImpulseDecay * dt);

        foreach (var player in _players.Values)
        {
            if (!player.IsAlive) continue;

            var input = player.ConsumeInput();

            // Движение всех клеток игрока к координатам курсора
            foreach (var cell in player.Cells)
            {
                Vector2 toCursor = input.TargetWorldPos - cell.Position;
                float dist = toCursor.Length();
                float speed = ServerConfig.BaseSpeed / MathF.Pow(cell.Mass, ServerConfig.SpeedMassExponent);

                Vector2 moveVel = Vector2.Zero;
                if (dist > 1f)
                {
                    float throttle = Math.Min(1f, dist / Math.Max(20f, cell.Radius));
                    moveVel = (toCursor / dist) * (speed * throttle);
                }

                cell.Position += (moveVel + cell.BoostVelocity) * dt;
                cell.BoostVelocity *= impulseDecayFactor;
                if (cell.BoostVelocity.LengthSquared() < 1f)
                    cell.BoostVelocity = Vector2.Zero;

                if (cell.MergeCooldownTicks > 0)
                    cell.MergeCooldownTicks--;

                // Плавное затухание массы свыше стартовой
                if (cell.Mass > ServerConfig.StartMass)
                    cell.Mass -= cell.Mass * ServerConfig.MassDecayPerSecond * dt;

                // Ограничение границами карты
                float r = cell.Radius;
                cell.Position = new Vector2(
                    Math.Clamp(cell.Position.X, r, ServerConfig.WorldWidth - r),
                    Math.Clamp(cell.Position.Y, r, ServerConfig.WorldHeight - r));
            }

            // Команда Split (разделение)
            if (input.SplitRequested && player.Cells.Count < ServerConfig.MaxCellsPerPlayer)
            {
                int currentCount = player.Cells.Count;
                for (int i = 0; i < currentCount; i++)
                {
                    if (player.Cells.Count >= ServerConfig.MaxCellsPerPlayer) break;

                    var src = player.Cells[i];
                    if (src.Mass < ServerConfig.MinSplitMass) continue;

                    float halfMass = src.Mass * 0.5f;
                    src.Mass = halfMass;
                    src.MergeCooldownTicks = ServerConfig.MergeCooldownTicks;

                    Vector2 dir = input.TargetWorldPos - src.Position;
                    dir = dir.LengthSquared() > 1f ? Vector2.Normalize(dir) : Vector2.UnitX;

                    var splitCell = new Cell
                    {
                        Id = Interlocked.Increment(ref _nextCellId),
                        OwnerId = player.Id,
                        ColorIndex = player.ColorIndex,
                        Position = src.Position + dir * (src.Radius * 0.6f),
                        BoostVelocity = dir * ServerConfig.SplitImpulse,
                        Mass = halfMass,
                        MergeCooldownTicks = ServerConfig.MergeCooldownTicks
                    };

                    player.Cells.Add(splitCell);
                    _cells.Add(splitCell);
                }
            }

            // Команда Eject (сброс массы)
            if (input.EjectRequested)
            {
                foreach (var src in player.Cells)
                {
                    if (src.Mass < ServerConfig.MinEjectMass) continue;

                    src.Mass -= ServerConfig.EjectCost;
                    Vector2 dir = input.TargetWorldPos - src.Position;
                    dir = dir.LengthSquared() > 1f ? Vector2.Normalize(dir) : Vector2.UnitX;

                    var ejected = new FoodPellet
                    {
                        Id = Interlocked.Increment(ref _nextFoodId),
                        OwnerId = player.Id,
                        ColorIndex = player.ColorIndex,
                        Position = src.Position + dir * (src.Radius + 10f),
                        Velocity = dir * ServerConfig.EjectImpulse,
                        Mass = ServerConfig.EjectedFoodMass,
                        PickupDelayTicks = ServerConfig.EjectPickupDelayTicks
                    };
                    _food.Add(ejected);
                }
            }
        }

        // Движение сброшенной массы (еды с импульсом)
        foreach (var pellet in _food)
        {
            if (pellet.PickupDelayTicks > 0)
                pellet.PickupDelayTicks--;

            if (pellet.Velocity.LengthSquared() > 1f)
            {
                pellet.Position += pellet.Velocity * dt;
                pellet.Velocity *= impulseDecayFactor;
                pellet.Position = new Vector2(
                    Math.Clamp(pellet.Position.X, 10f, ServerConfig.WorldWidth - 10f),
                    Math.Clamp(pellet.Position.Y, 10f, ServerConfig.WorldHeight - 10f));
            }
            else
            {
                pellet.Velocity = Vector2.Zero;
            }
        }
    }

    private void RebuildSpatialGrids()
    {
        _cellGrid.Clear();
        foreach (var c in _cells)
            _cellGrid.Insert(c, c.Position, c.Radius);

        _foodGrid.Clear();
        foreach (var f in _food)
            _foodGrid.Insert(f, f.Position, 6f);
    }

    private void ResolveSamePlayerCells()
    {
        foreach (var player in _players.Values)
        {
            var cells = player.Cells;
            if (cells.Count <= 1) continue;

            for (int i = 0; i < cells.Count; i++)
            {
                for (int j = i + 1; j < cells.Count; j++)
                {
                    var a = cells[i];
                    var b = cells[j];
                    Vector2 delta = b.Position - a.Position;
                    float dist = delta.Length();
                    float minDist = a.Radius + b.Radius;

                    if (a.MergeCooldownTicks <= 0 && b.MergeCooldownTicks <= 0)
                    {
                        if (dist < MathF.Max(a.Radius, b.Radius))
                        {
                            if (a.Mass >= b.Mass)
                            {
                                a.Mass += b.Mass;
                                _cells.Remove(b);
                                cells.RemoveAt(j);
                                j--;
                            }
                            else
                            {
                                b.Mass += a.Mass;
                                _cells.Remove(a);
                                cells.RemoveAt(i);
                                i--;
                                break;
                            }
                        }
                    }
                    else if (dist < minDist && dist > 0.001f)
                    {
                        float overlap = (minDist - dist) * 0.25f;
                        Vector2 push = (delta / dist) * overlap;
                        a.Position -= push;
                        b.Position += push;
                    }
                }
            }
        }
    }

    private void ResolveFoodCollisions()
    {
        var eatenFood = new HashSet<FoodPellet>();
        int naturalToRespawn = 0;

        foreach (var cell in _cells)
        {
            float r = cell.Radius;
            _foodGrid.Query(cell.Position, r, r, _queryFoodScratch);

            foreach (var food in _queryFoodScratch)
            {
                if (eatenFood.Contains(food)) continue;
                if (food.PickupDelayTicks > 0 && food.OwnerId == cell.OwnerId) continue;

                if (Vector2.DistanceSquared(cell.Position, food.Position) <= r * r)
                {
                    cell.Mass += food.Mass;
                    eatenFood.Add(food);
                    if (food.OwnerId == 0) naturalToRespawn++;
                }
            }
        }

        if (eatenFood.Count > 0)
        {
            _food.RemoveAll(f => eatenFood.Contains(f));
            for (int i = 0; i < naturalToRespawn; i++)
                _food.Add(CreateNaturalFood());
        }
    }

    private void ResolveCellAbsorption()
    {
        var deadCells = new HashSet<Cell>();

        foreach (var eater in _cells)
        {
            if (deadCells.Contains(eater)) continue;

            float eaterRadius = eater.Radius;
            _cellGrid.Query(eater.Position, eaterRadius, eaterRadius, _queryCellsScratch);

            foreach (var victim in _queryCellsScratch)
            {
                if (victim == eater || victim.OwnerId == eater.OwnerId || deadCells.Contains(victim))
                    continue;

                if (eater.Mass < victim.Mass * ServerConfig.EatMassRatio)
                    continue;

                float dist = Vector2.Distance(eater.Position, victim.Position);
                if (dist < eaterRadius - victim.Radius * 0.4f)
                {
                    eater.Mass += victim.Mass;
                    deadCells.Add(victim);

                    if (_players.TryGetValue(victim.OwnerId, out var victimPlayer))
                    {
                        victimPlayer.Cells.Remove(victim);
                        if (!victimPlayer.IsAlive)
                        {
                            string killerName = _players.TryGetValue(eater.OwnerId, out var killer)
                                ? killer.Name
                                : "Unknown";
                            _tcpServer?.NotifyPlayerDied(victim.OwnerId, eater.OwnerId, killerName);
                        }
                    }
                }
            }
        }

        if (deadCells.Count > 0)
        {
            _cells.RemoveAll(c => deadCells.Contains(c));
        }
    }

    private void UpdatePlayerViews()
    {
        foreach (var player in _players.Values)
        {
            if (!player.IsAlive)
            {
                player.TotalMass = 0f;
                continue;
            }

            Vector2 weightedPos = Vector2.Zero;
            float totalMass = 0f;
            foreach (var c in player.Cells)
            {
                weightedPos += c.Position * c.Mass;
                totalMass += c.Mass;
            }

            player.TotalMass = totalMass;
            player.ViewCenter = weightedPos / totalMass;
            player.ViewRadius = ServerConfig.BaseViewRadius +
                                MathF.Sqrt(totalMass) * ServerConfig.ViewRadiusMassFactor;
        }
    }

    private void BroadcastAoISnapshotsParallel()
    {
        if (_udpServer == null) return;

        _activeUdpReceivers.Clear();
        foreach (var p in _players.Values)
        {
            if (p.UdpEndPoint != null)
                _activeUdpReceivers.Add(p);
        }

        if (_activeUdpReceivers.Count == 0) return;

        Parallel.ForEach(
            _activeUdpReceivers,
            () => new AoIBuffers(),
            (player, _, buffers) =>
            {
                var ep = player.UdpEndPoint;
                if (ep == null) return buffers;

                float viewR = player.ViewRadius;

                // 1. Запрос AoI-клеток + точная фильтрация по границам области видимости
                _cellGrid.Query(player.ViewCenter, viewR, viewR, buffers.VisibleCells);
                buffers.VisibleCells.RemoveAll(c =>
                    MathF.Abs(c.Position.X - player.ViewCenter.X) > viewR + c.Radius ||
                    MathF.Abs(c.Position.Y - player.ViewCenter.Y) > viewR + c.Radius);

                int cellCount = Math.Min(buffers.VisibleCells.Count, ServerConfig.MaxCellsPerUdpPacket);
                int cellBytes = Protocol.WriteCellsSnapshot(
                    buffers.PacketBuffer, _tick, player, buffers.VisibleCells, 0, cellCount);
                _udpServer.SendTo(buffers.PacketBuffer.AsSpan(0, cellBytes), ep);

                // 2. Запрос AoI-корма + точная фильтрация по границам области видимости
                _foodGrid.Query(player.ViewCenter, viewR, viewR, buffers.VisibleFood);
                buffers.VisibleFood.RemoveAll(f =>
                    MathF.Abs(f.Position.X - player.ViewCenter.X) > viewR ||
                    MathF.Abs(f.Position.Y - player.ViewCenter.Y) > viewR);

                int totalFood = buffers.VisibleFood.Count;
                long foodBytesTotal = 0;
                if (totalFood > 0)
                {
                    int maxPerPacket = ServerConfig.MaxFoodPerUdpPacket;
                    byte totalChunks = (byte)Math.Clamp(
                        (totalFood + maxPerPacket - 1) / maxPerPacket, 1, 10);

                    for (byte chunk = 0; chunk < totalChunks; chunk++)
                    {
                        int start = chunk * maxPerPacket;
                        int count = Math.Min(maxPerPacket, totalFood - start);
                        int foodBytes = Protocol.WriteFoodSnapshot(
                            buffers.PacketBuffer, _tick, chunk, totalChunks, buffers.VisibleFood, start, count);
                        _udpServer.SendTo(buffers.PacketBuffer.AsSpan(0, foodBytes), ep);
                        foodBytesTotal += foodBytes;
                    }
                }

                // Подсчёт трафика с AoI и теоретического без AoI
                long aoiBytes = cellBytes + foodBytesTotal;
                long noAoiBytes = (19 + _cells.Count * 21) + (9 + _food.Count * 17);
                Interlocked.Add(ref _aoiBytesWindow, aoiBytes);
                Interlocked.Add(ref _noAoiBytesWindow, noAoiBytes);

                return buffers;
            },
            _ => { });
    }

    private void BroadcastLeaderboard()
    {
        if (_tcpServer == null) return;

        _leaderboard.Clear();
        var sorted = _players.Values
            .Where(p => p.IsAlive)
            .OrderByDescending(p => p.TotalMass)
            .Take(ServerConfig.LeaderboardTopCount);

        foreach (var p in sorted)
        {
            _leaderboard.Add(new LeaderboardEntry(p.Id, p.TotalMass, p.Name));
        }

        _tcpServer.BroadcastLeaderboard(_leaderboard);
    }

    private FoodPellet CreateNaturalFood()
    {
        return new FoodPellet
        {
            Id = Interlocked.Increment(ref _nextFoodId),
            OwnerId = 0,
            ColorIndex = (byte)Random.Shared.Next(1, 20),
            Position = new Vector2(
                Random.Shared.NextSingle() * (ServerConfig.WorldWidth - 40f) + 20f,
                Random.Shared.NextSingle() * (ServerConfig.WorldHeight - 40f) + 20f),
            Mass = ServerConfig.NaturalFoodMass
        };
    }
}