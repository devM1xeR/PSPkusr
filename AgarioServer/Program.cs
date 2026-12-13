using AgarioServer.Core;
using AgarioServer.Engine;
using AgarioServer.Network;
using AgarioServer.Tests;

Console.WriteLine("=== Запуск авторитетного сервера Agar.io ===");

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

var world = new GameWorld();
var tcpServer = new TcpServer(ServerConfig.TcpPort, world);
using var udpServer = new UdpServer(ServerConfig.UdpPort, world);

world.AttachNetwork(tcpServer, udpServer);

tcpServer.Start(cts.Token);
udpServer.Start(cts.Token);

Console.WriteLine($"TCP (вход, лидерборд): порт {ServerConfig.TcpPort}");
Console.WriteLine($"UDP (ввод, AoI-снапшоты): порт {ServerConfig.UdpPort}");
Console.WriteLine($"Тикрейт: {ServerConfig.TickRate} Гц | Мир: {ServerConfig.WorldWidth}x{ServerConfig.WorldHeight}");
Console.WriteLine("Нажмите [B] — 8 ботов, [M] — ещё +25 ботов (нагрузка), Ctrl+C — выход.");

var worldTask = world.RunLoopAsync(cts.Token);

_ = Task.Run(() =>
{
    bool firstBatchStarted = false;
    while (!cts.IsCancellationRequested)
    {
        if (Console.KeyAvailable)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.B && !firstBatchStarted)
            {
                firstBatchStarted = true;
                var botNames = BotClient.GenerateUniqueNames(8);
                Console.WriteLine($"[Test] Запуск 8 ботов: {string.Join(", ", botNames)}");

                for (int i = 0; i < botNames.Count; i++)
                {
                    _ = BotClient.RunBotAsync(botNames[i], "127.0.0.1", cts.Token, logLeaderboard: i == 0);
                }
            }
            else if (key.Key == ConsoleKey.M)
            {
                var extraNames = BotClient.GenerateUniqueNames(25);
                Console.WriteLine("[LoadTest] Подключение +25 нагрузочных ботов...");

                for (int i = 0; i < extraNames.Count; i++)
                {
                    _ = BotClient.RunBotAsync(extraNames[i], "127.0.0.1", cts.Token);
                }
            }
        }
        Thread.Sleep(100);
    }
}, cts.Token);

await worldTask;
tcpServer.Stop();
Console.WriteLine("Сервер остановлен.");