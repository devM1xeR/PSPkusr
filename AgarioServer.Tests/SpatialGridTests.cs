using System.Numerics;
using AgarioServer.Core;
using Xunit;

namespace AgarioServer.Tests;

public class SpatialGridTests
{
    [Fact]
    public void Query_ReturnsOnlyEntitiesInsideAoIRegion()
    {
        var grid = new SpatialGrid<Cell>(4000f, 4000f, 200f);
        var nearCell = new Cell { Id = 1, Position = new Vector2(1000f, 1000f), Mass = 25f };
        var farCell = new Cell { Id = 2, Position = new Vector2(3500f, 3500f), Mass = 25f };

        grid.Insert(nearCell, nearCell.Position, nearCell.Radius);
        grid.Insert(farCell, farCell.Position, farCell.Radius);

        var results = new List<Cell>();
        grid.Query(new Vector2(1050f, 1050f), 200f, 200f, results);

        Assert.Contains(nearCell, results);
        Assert.DoesNotContain(farCell, results);
    }

    [Fact]
    public void Query_IncludesLargeCell_WhoseEdgeOverlapsBoundary()
    {
        var grid = new SpatialGrid<Cell>(4000f, 4000f, 200f);
        // Масса 2000 -> радиус ~106. Центр в X=1000 (вне [1050..1450]), но край достаёт до X=1106
        var bigCell = new Cell { Id = 1, Position = new Vector2(1000f, 1000f), Mass = 2000f };
        grid.Insert(bigCell, bigCell.Position, bigCell.Radius);

        var results = new List<Cell>();
        grid.Query(new Vector2(1250f, 1000f), 200f, 200f, results);

        Assert.Contains(bigCell, results);
    }

    [Fact]
    public void Clear_RemovesAllEntities()
    {
        var grid = new SpatialGrid<FoodPellet>(4000f, 4000f, 200f);
        var food = new FoodPellet { Id = 1, Position = new Vector2(500f, 500f), Mass = 1.5f };
        grid.Insert(food, food.Position, 5f);

        grid.Clear();
        var results = new List<FoodPellet>();
        grid.Query(new Vector2(500f, 500f), 300f, 300f, results);

        Assert.Empty(results);
    }
}