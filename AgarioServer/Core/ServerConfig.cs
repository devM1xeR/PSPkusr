namespace AgarioServer.Core;

public static class ServerConfig
{
    // Сеть и тикрейт
    public const int TcpPort = 7777;
    public const int UdpPort = 7778;
    public const int TickRate = 25; // 25 Гц (в диапазоне 20–30 Гц)
    public const float DeltaTime = 1.0f / TickRate; // 0.04 сек

    // Размеры мира и пространственной сетки
    public const float WorldWidth = 4000f;
    public const float WorldHeight = 4000f;
    public const float GridCellSize = 200f;

    // Корм
    public const int InitialFoodCount = 1800;
    public const float NaturalFoodMass = 1.5f;

    // Параметры бактерий
    public const float StartMass = 25f;
    public const float RadiusScale = 4.2f;
    public const float BaseSpeed = 460f;
    public const float SpeedMassExponent = 0.44f; // скорость ~ 1 / mass^0.44
    public const float MassDecayPerSecond = 0.002f;

    // Деление (Split)
    public const float MinSplitMass = 36f;
    public const int MaxCellsPerPlayer = 16;
    public const float SplitImpulse = 720f;
    public const float ImpulseDecay = 5.5f;
    public const int MergeCooldownTicks = 12 * TickRate; // 12 секунд до слияния

    // Сброс массы (Eject)
    public const float MinEjectMass = 35f;
    public const float EjectCost = 14f;
    public const float EjectedFoodMass = 12f;
    public const float EjectImpulse = 620f;
    public const int EjectPickupDelayTicks = 8;

    // Поглощение соперников
    public const float EatMassRatio = 1.15f; // атакующий должен быть минимум на 15% тяжелее

    // Area of Interest (AoI)
    public const float BaseViewRadius = 120f;
    public const float ViewRadiusMassFactor = 24f;
    public const int MaxCellsPerUdpPacket = 55;
    public const int MaxFoodPerUdpPacket = 55;

    // Таблица лидеров
    public const int LeaderboardBroadcastIntervalTicks = 10; // каждые 400 мс
    public const int LeaderboardTopCount = 10;
}