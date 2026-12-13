using System.Numerics;

namespace AgarioServer.Core;

/// <summary>
/// Равномерная пространственная сетка (Spatial Grid) для быстрого поиска
/// коллизий и выборки объектов в Area of Interest (AoI).
/// </summary>
public sealed class SpatialGrid<T> where T : class
{
    private readonly int _cols;
    private readonly int _rows;
    private readonly float _invCellSize;
    private readonly List<T>[] _buckets;
    private float _maxEntityRadius;

    public SpatialGrid(float worldWidth, float worldHeight, float cellSize)
    {
        _cols = (int)MathF.Ceiling(worldWidth / cellSize);
        _rows = (int)MathF.Ceiling(worldHeight / cellSize);
        _invCellSize = 1f / cellSize;

        _buckets = new List<T>[_cols * _rows];
        for (int i = 0; i < _buckets.Length; i++)
        {
            _buckets[i] = new List<T>(16);
        }
    }

    public void Clear()
    {
        for (int i = 0; i < _buckets.Length; i++)
        {
            _buckets[i].Clear();
        }
        _maxEntityRadius = 0f;
    }

    public void Insert(T item, Vector2 position, float radius = 0f)
    {
        if (radius > _maxEntityRadius)
            _maxEntityRadius = radius;

        int cx = Math.Clamp((int)(position.X * _invCellSize), 0, _cols - 1);
        int cy = Math.Clamp((int)(position.Y * _invCellSize), 0, _rows - 1);
        _buckets[cy * _cols + cx].Add(item);
    }

    /// <summary>
    /// Возвращает все объекты из ячеек сетки, пересекающих область [center ± halfExtents].
    /// Учитывает максимальный радиус сущностей, чтобы крупные клетки не пропадали на границе экрана.
    /// Потокобезопасно для параллельного чтения после завершения Insert().
    /// </summary>
    public void Query(Vector2 center, float halfWidth, float halfHeight, List<T> results)
    {
        results.Clear();

        float padW = halfWidth + _maxEntityRadius;
        float padH = halfHeight + _maxEntityRadius;

        int minX = Math.Clamp((int)((center.X - padW) * _invCellSize), 0, _cols - 1);
        int maxX = Math.Clamp((int)((center.X + padW) * _invCellSize), 0, _cols - 1);
        int minY = Math.Clamp((int)((center.Y - padH) * _invCellSize), 0, _rows - 1);
        int maxY = Math.Clamp((int)((center.Y + padH) * _invCellSize), 0, _rows - 1);

        for (int y = minY; y <= maxY; y++)
        {
            int rowOffset = y * _cols;
            for (int x = minX; x <= maxX; x++)
            {
                var bucket = _buckets[rowOffset + x];
                if (bucket.Count > 0)
                {
                    results.AddRange(bucket);
                }
            }
        }
    }
}