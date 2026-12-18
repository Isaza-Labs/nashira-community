namespace nashira_backend.Services.Net;

/// <summary>The answer of one <see cref="ExceptionGraph.Search"/>.</summary>
internal enum ExceptionGraphOutcome
{
    /// <summary>Every exception in the graph was examined and none matched.</summary>
    NotFound,

    /// <summary>A matching exception is in the graph.</summary>
    Found,

    /// <summary>A limit stopped the search; whether the graph holds a match is not known.</summary>
    Incomplete,
}

/// <summary>
/// The one bounded walk of an exception graph that every refusal search uses: the egress refusal
/// (<see cref="EgressRefusedException.Find"/>), the redirect refusal (<see cref="RedirectRefusedException.Search"/>)
/// and the interrupted redirect check (<see cref="RedirectRefusedException.FromInterruptedCheck"/>).
/// Because they share the walk and its limits, and the walk visits the same exceptions in the same
/// order whatever it is looking for, a search that examined the whole graph without a match means any
/// other search of that graph also finishes (it finds its own match or examines everything too). So a
/// caller that asks for an egress refusal first, and is told the graph was searched in full, never
/// meets an incomplete redirect search of the same graph.
/// </summary>
internal static class ExceptionGraph
{
    /// <summary>
    /// Levels searched: the failure itself is level 0, and levels 0 through <c>MaxDepth - 1</c> are
    /// examined. An exception on the last level that still has children leaves the search incomplete.
    /// </summary>
    internal const int MaxDepth = 8;

    /// <summary>The most distinct exceptions examined in one search, however the graph is shaped.</summary>
    internal const int MaxNodes = 64;

    /// <summary>
    /// The most child links followed in one search. Links to an exception that was already examined cost
    /// nothing against <see cref="MaxNodes"/>, so this is what bounds a very wide or repetitive list.
    /// </summary>
    internal const int MaxLinks = 256;

    /// <summary>
    /// Depth-first, children in order (inner exceptions, and every child of an <see cref="AggregateException"/>).
    /// Each distinct exception is examined once per depth: references are compared, so a repeated child costs
    /// a link, not a node, and an exception reached again by a shorter path is searched again from there,
    /// so what is found does not depend on which path got to it first. One node budget, one link budget and
    /// one depth limit cover the whole graph.
    /// </summary>
    internal static ExceptionGraphOutcome Search(Exception? error, Func<Exception, bool> match, out Exception? found)
    {
        found = null;
        if (error is null) return ExceptionGraphOutcome.NotFound;

        var depthOf = new Dictionary<Exception, int>(ReferenceEqualityComparer.Instance);
        var cutShort = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var path = new Stack<SearchFrame>();
        var links = 0;

        Exception? entering = error;
        var enteringDepth = 0;
        while (true)
        {
            if (entering is not null)
            {
                var node = entering;
                var depth = enteringDepth;
                entering = null;

                if (depthOf.TryGetValue(node, out var seenAt))
                {
                    // Already searched from here or from a shallower point: nothing new below it.
                    if (seenAt <= depth) continue;
                }
                else if (depthOf.Count >= MaxNodes)
                {
                    return ExceptionGraphOutcome.Incomplete;
                }
                depthOf[node] = depth;

                if (match(node))
                {
                    found = node;
                    return ExceptionGraphOutcome.Found;
                }

                var children = ChildrenOf(node);
                if (children.Count == 0)
                {
                    cutShort.Remove(node);
                }
                else if (depth + 1 >= MaxDepth)
                {
                    cutShort.Add(node);
                }
                else
                {
                    cutShort.Remove(node);
                    path.Push(new SearchFrame(depth, children));
                }
                continue;
            }

            if (path.Count == 0) break;
            var frame = path.Peek();
            if (frame.Next >= frame.Children.Count)
            {
                path.Pop();
                continue;
            }
            if (++links > MaxLinks) return ExceptionGraphOutcome.Incomplete;
            entering = frame.Children[frame.Next++];
            enteringDepth = frame.Depth + 1;
        }

        // An exception whose children sat below the depth limit, and that was not searched again from a
        // shallower point, leaves the answer open.
        return cutShort.Count > 0 ? ExceptionGraphOutcome.Incomplete : ExceptionGraphOutcome.NotFound;
    }

    private static IReadOnlyList<Exception> ChildrenOf(Exception error) => error switch
    {
        AggregateException aggregate => aggregate.InnerExceptions,
        { InnerException: { } inner } => [inner],
        _ => [],
    };

    private sealed class SearchFrame(int depth, IReadOnlyList<Exception> children)
    {
        public int Depth { get; } = depth;
        public IReadOnlyList<Exception> Children { get; } = children;
        public int Next { get; set; }
    }
}
