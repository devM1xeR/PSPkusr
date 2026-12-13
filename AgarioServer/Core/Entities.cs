using System.Net;
using System.Numerics;

namespace AgarioServer.Core;

public struct PlayerInput
{
    public Vector2 TargetWorldPos;
    public bool SplitRequested;
    public bool EjectRequested;
}

public sealed class Cell
{
    public int Id;
    public int OwnerId;
    public byte ColorIndex;
    public Vector2 Position;
    public Vector2 BoostVelocity;
    public float Mass;
    public int MergeCooldownTicks;

    public float Radius => MathF.Sqrt(Mass / MathF.PI) * ServerConfig.RadiusScale;
}

public sealed class FoodPellet
{
    public int Id;
    public int OwnerId; // 0 для природного корма, >0 для сброшенной игроком массы
    public byte ColorIndex;
    public Vector2 Position;
    public Vector2 Velocity;
    public float Mass;
    public int PickupDelayTicks;
}

public sealed class Player
{
    private readonly object _inputLock = new();
    private Vector2 _targetWorldPos;
    private bool _pendingSplit;
    private bool _pendingEject;

    public int Id { get; }
    public string Name { get; }
    public uint UdpToken { get; }
    public byte ColorIndex { get; }

    public volatile IPEndPoint? UdpEndPoint;

    // Используется только в потоке симуляции
    public List<Cell> Cells { get; } = new(16);
    public bool IsAlive => Cells.Count > 0;
    public Vector2 ViewCenter { get; set; }
    public float ViewRadius { get; set; } = ServerConfig.BaseViewRadius;
    public float TotalMass { get; set; }

    public Player(int id, string name, uint udpToken, byte colorIndex)
    {
        Id = id;
        Name = name;
        UdpToken = udpToken;
        ColorIndex = colorIndex;
        _targetWorldPos = new Vector2(ServerConfig.WorldWidth / 2f, ServerConfig.WorldHeight / 2f);
    }

    public void UpdateInput(float targetX, float targetY, bool split, bool eject)
    {
        lock (_inputLock)
        {
            _targetWorldPos = new Vector2(
                Math.Clamp(targetX, 0f, ServerConfig.WorldWidth),
                Math.Clamp(targetY, 0f, ServerConfig.WorldHeight));

            // Защёлкиваем команды, чтобы следующий пакет движения не затёр нажатие
            if (split) _pendingSplit = true;
            if (eject) _pendingEject = true;
        }
    }

    public PlayerInput ConsumeInput()
    {
        lock (_inputLock)
        {
            var input = new PlayerInput
            {
                TargetWorldPos = _targetWorldPos,
                SplitRequested = _pendingSplit,
                EjectRequested = _pendingEject
            };
            _pendingSplit = false;
            _pendingEject = false;
            return input;
        }
    }
}