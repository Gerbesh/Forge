namespace Forge;

/// <summary>Four-way grid with unit edge costs. Cell indices are z * Width + x.
/// CanEnter must describe a stable map throughout the search.</summary>
public readonly record struct GridQuery(int Width, int Height, int Start, int Goal,
    Func<int, bool> CanEnter, bool PreferPositiveZ = true);

/// <summary>Cells omit the start and include the goal. Null means unreachable.
/// Expanded counts valid queue removals, including the terminating cell.</summary>
public readonly record struct GridPath(int[]? Cells, int Expanded);

public interface IGridNavigation
{
    string Id { get; }
    GridPath Search(GridQuery query);
}

public static class GridNavigation
{
    private static readonly IGridNavigation Bfs = new BreadthFirst();
    private static readonly IGridNavigation AStar = new ManhattanSearch();

    public static IGridNavigation Create(string id) => id switch
    {
        "bfs" => Bfs,
        "astar" => AStar,
        _ => throw new ArgumentException($"Unknown navigation solver '{id}'. Expected bfs or astar.", nameof(id))
    };

    private abstract class Solver(string id) : IGridNavigation
    {
        public string Id => id;

        // Search backwards to obtain the minimum cost to the goal. Both solvers then
        // pick the first downhill neighbor in the same order, independent of frontier
        // ordering. A restored route is therefore always a suffix of the original.
        public GridPath Search(GridQuery q)
        {
            ArgumentNullException.ThrowIfNull(q.CanEnter);
            long area = (long)q.Width * q.Height;
            if (q.Width < 1 || q.Height < 1 || area > Array.MaxLength
                || q.Start < 0 || q.Start >= area || q.Goal < 0 || q.Goal >= area)
                throw new ArgumentOutOfRangeException(nameof(q), "Invalid grid dimensions or endpoints.");
            if (!q.CanEnter(q.Start) || !q.CanEnter(q.Goal)) return new(null, 0);

            var cost = new int[(int)area];
            Array.Fill(cost, -1);
            cost[q.Goal] = 0;
            int expanded = Measure(q, cost);
            if (cost[q.Start] < 0) return new(null, expanded);
            var path = new int[cost[q.Start]];
            Span<int> neighbors = stackalloc int[4];
            int current = q.Start;
            for (int step = 0; step < path.Length; step++)
            {
                int count = Neighbors(q, current, neighbors);
                int i = 0;
                while (i < count && cost[neighbors[i]] != cost[current] - 1) i++;
                if (i == count) throw new InvalidOperationException("Broken navigation cost field.");
                path[step] = current = neighbors[i];
            }
            return new(path, expanded);
        }

        protected abstract int Measure(GridQuery q, int[] cost);

        protected static int Neighbors(GridQuery q, int cell, Span<int> result)
        {
            int x = cell % q.Width, z = cell / q.Width, count = 0;
            if (x + 1 < q.Width) result[count++] = cell + 1;
            if (x > 0) result[count++] = cell - 1;
            if (q.PreferPositiveZ && z + 1 < q.Height) result[count++] = cell + q.Width;
            if (z > 0) result[count++] = cell - q.Width;
            if (!q.PreferPositiveZ && z + 1 < q.Height) result[count++] = cell + q.Width;
            return count;
        }
    }

    private sealed class BreadthFirst() : Solver("bfs")
    {
        protected override int Measure(GridQuery q, int[] cost)
        {
            int expanded = 0;
            var queue = new Queue<int>();
            queue.Enqueue(q.Goal);
            Span<int> neighbors = stackalloc int[4];
            while (queue.TryDequeue(out int current))
            {
                expanded++;
                if (current == q.Start) break;
                int count = Neighbors(q, current, neighbors);
                foreach (int next in neighbors[..count])
                {
                    if (cost[next] >= 0 || !q.CanEnter(next)) continue;
                    cost[next] = cost[current] + 1;
                    queue.Enqueue(next);
                }
            }
            return expanded;
        }
    }

    private sealed class ManhattanSearch() : Solver("astar")
    {
        protected override int Measure(GridQuery q, int[] cost)
        {
            int Heuristic(int cell) => Math.Abs(cell % q.Width - q.Start % q.Width)
                + Math.Abs(cell / q.Width - q.Start / q.Width);

            // Smaller g first at equal f settles all equally short alternatives before
            // the start. Index is the final tie break, including on symmetric maps.
            int expanded = 0;
            var open = new PriorityQueue<int, (long Estimate, int Cost, int Index)>();
            open.Enqueue(q.Goal, (Heuristic(q.Goal), 0, q.Goal));
            Span<int> neighbors = stackalloc int[4];
            while (open.TryDequeue(out int current, out var priority))
            {
                if (priority.Cost != cost[current]) continue;
                expanded++;
                if (current == q.Start) break;
                int count = Neighbors(q, current, neighbors);
                int candidate = priority.Cost + 1;
                foreach (int next in neighbors[..count])
                {
                    if ((cost[next] >= 0 && cost[next] <= candidate) || !q.CanEnter(next)) continue;
                    cost[next] = candidate;
                    open.Enqueue(next, ((long)candidate + Heuristic(next), candidate, next));
                }
            }
            return expanded;
        }
    }
}
