using System.Numerics;

namespace PhotoCleanup.Core.Grouping;

/// <summary>
/// Metric tree over Hamming distance, keyed on a fixed-length block of 64-bit words.
///
/// Comparing every fingerprint with every other is O(n^2): at 300,000 items that is 45 billion
/// comparisons. A BK-tree exploits the triangle inequality to prune whole subtrees, turning a
/// threshold query into roughly O(log n) expected work.
///
/// One word per item is an image dHash; N words is a video fingerprint of N sampled frames.
/// Summing per-frame Hamming distances is itself a valid metric, so the same tree serves both.
///
/// Deliberately in-memory: Hamming distance is not a sargable SQL predicate, so pushing this into
/// T-SQL would degrade to a full scan per probe.
/// </summary>
public sealed class BkTree
{
    private sealed class Node(ulong[] hash)
    {
        public readonly ulong[] Hash = hash;
        public readonly List<long> Ids = [];
        public readonly Dictionary<int, Node> Children = [];
    }

    private Node? _root;
    public int Count { get; private set; }

    public void Add(ulong[] hash, long id)
    {
        Count++;
        if (_root is null)
        {
            _root = new Node(hash);
            _root.Ids.Add(id);
            return;
        }

        var current = _root;
        while (true)
        {
            var d = Distance(current.Hash, hash);
            if (d == 0) { current.Ids.Add(id); return; }

            if (current.Children.TryGetValue(d, out var child)) { current = child; continue; }

            var node = new Node(hash);
            node.Ids.Add(id);
            current.Children[d] = node;
            return;
        }
    }

    public void Add(ulong hash, long id) => Add([hash], id);

    /// <summary>All stored ids whose fingerprint is within <paramref name="maxDistance"/> of the probe.</summary>
    public List<(long Id, int Distance)> Search(ulong[] hash, int maxDistance)
    {
        var results = new List<(long, int)>();
        if (_root is null) return results;

        var stack = new Stack<Node>();
        stack.Push(_root);

        while (stack.Count > 0)
        {
            var node = stack.Pop();
            var d = Distance(node.Hash, hash);

            if (d <= maxDistance)
                foreach (var id in node.Ids)
                    results.Add((id, d));

            // Triangle inequality: any descendant reachable within maxDistance must sit at an edge
            // distance in [d - maxDistance, d + maxDistance]. Everything else is pruned.
            var lo = d - maxDistance;
            var hi = d + maxDistance;
            foreach (var (edge, child) in node.Children)
                if (edge >= lo && edge <= hi)
                    stack.Push(child);
        }

        return results;
    }

    public List<(long Id, int Distance)> Search(ulong hash, int maxDistance) => Search([hash], maxDistance);

    public static int Distance(ulong[] a, ulong[] b)
    {
        var n = Math.Min(a.Length, b.Length);
        var d = 0;
        for (var i = 0; i < n; i++) d += BitOperations.PopCount(a[i] ^ b[i]);
        // Mismatched lengths should not happen within one group type, but if it does, treat the
        // surplus as maximally different rather than silently comparing short.
        d += Math.Abs(a.Length - b.Length) * 64;
        return d;
    }
}
