using System.Numerics;
using AgarioServer.Core;
using AgarioServer.Engine;
using Xunit;

namespace AgarioServer.Tests;

public class GameWorldPhysicsTests
{
    [Fact]
    public void MovementSpeed_IsInverselyProportionalToMass()
    {
        var world = new GameWorld();
        world.ClearFoodForTests();

        var light = world.RegisterPlayer("Light");
        var heavy = world.RegisterPlayer("Heavy");
        world.StepTick(); // Спавн игроков

        light.Cells[0].Position = new Vector2(500f, 1000f);
        light.Cells[0].Mass = 25f;
        light.UpdateInput(2000f, 1000f, false, false);

        heavy.Cells[0].Position = new Vector2(500f, 2000f);
        heavy.Cells[0].Mass = 400f;
        heavy.UpdateInput(2000f, 2000f, false, false);

        world.StepTick();

        float lightDelta = light.Cells[0].Position.X - 500f;
        float heavyDelta = heavy.Cells[0].Position.X - 500f;

        Assert.True(lightDelta > heavyDelta * 2f);
    }

    [Fact]
    public void SplitCommand_HalvesMassAndCreatesImpulseCell()
    {
        var world = new GameWorld();
        world.ClearFoodForTests();

        var player = world.RegisterPlayer("Splitter");
        world.StepTick();

        player.Cells[0].Position = new Vector2(1000f, 1000f);
        player.Cells[0].Mass = 60f;
        player.UpdateInput(1500f, 1000f, split: true, eject: false);

        world.StepTick();

        Assert.Equal(2, player.Cells.Count);
        Assert.InRange(player.Cells[0].Mass, 29.5f, 30.5f);
        Assert.InRange(player.Cells[1].Mass, 29.5f, 30.5f);
        Assert.True(player.Cells[1].BoostVelocity.X > 400f);
    }

    [Fact]
    public void EjectCommand_DecreasesMassAndSpawnsFood()
    {
        var world = new GameWorld();
        world.ClearFoodForTests();

        var player = world.RegisterPlayer("Ejector");
        world.StepTick();

        player.Cells[0].Position = new Vector2(1000f, 1000f);
        player.Cells[0].Mass = 50f;
        player.UpdateInput(1500f, 1000f, split: false, eject: true);

        world.StepTick();

        Assert.Single(world.Food);
        Assert.InRange(player.Cells[0].Mass, 35.5f, 36.5f);
    }

    [Fact]
    public void CellAbsorption_LargerCellEatsSmallerRival()
    {
        var world = new GameWorld();
        world.ClearFoodForTests();

        var eater = world.RegisterPlayer("Eater");
        var victim = world.RegisterPlayer("Victim");
        world.StepTick();

        eater.Cells[0].Position = new Vector2(1000f, 1000f);
        eater.Cells[0].Mass = 60f;
        eater.UpdateInput(1000f, 1000f, false, false);

        victim.Cells[0].Position = new Vector2(1004f, 1000f);
        victim.Cells[0].Mass = 25f;
        victim.UpdateInput(1004f, 1000f, false, false);

        world.StepTick();

        Assert.False(victim.IsAlive);
        Assert.True(eater.Cells[0].Mass > 84f);
    }

    [Fact]
    public void CellAbsorption_DoesNotEatRival_WhenMassRatioInsufficient()
    {
        var world = new GameWorld();
        world.ClearFoodForTests();

        var p1 = world.RegisterPlayer("P1");
        var p2 = world.RegisterPlayer("P2");
        world.StepTick();

        p1.Cells[0].Position = new Vector2(1000f, 1000f);
        p1.Cells[0].Mass = 26f;
        p1.UpdateInput(1000f, 1000f, false, false);

        p2.Cells[0].Position = new Vector2(1001f, 1000f);
        p2.Cells[0].Mass = 25f;
        p2.UpdateInput(1001f, 1000f, false, false);

        world.StepTick();

        Assert.True(p1.IsAlive);
        Assert.True(p2.IsAlive);
    }
}