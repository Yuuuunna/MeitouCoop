using System.Numerics;

namespace Meitou.Simulation.Movement;

/// <summary>
/// Coalesces queued requests in place, so held steering cannot continually move a character to the back of the queue.
/// Player work has bounded priority, and short requests (<see cref="NearDistance"/>) run ahead of long cross-map searches within their class;
/// an already running search is never interrupted.
/// </summary>
internal sealed class PathRequestQueue
{
    /// <summary>
    /// Maximum consecutive player requests while ordinary work is waiting.
    /// </summary>
    const int UrgentBurstLimit = 4;

    /// <summary>
    /// Straight-line distance up to which a request is short (a follower's catch-up to its slot, or a fighter's way to its target).
    /// </summary>
    internal const float NearDistance = 1000;

    /// <summary>
    /// Protects queue membership, replacement, shutdown and blocking consumers.
    /// </summary>
    readonly object _gate = new();

    /// <summary>
    /// Short and long player requests in their original enqueue order.
    /// </summary>
    readonly LinkedList<PathRequest> _urgentNear = new(), _urgentFar = new();

    /// <summary>
    /// Short and long ordinary requests in their original enqueue order.
    /// </summary>
    readonly LinkedList<PathRequest> _ordinaryNear = new(), _ordinaryFar = new();

    /// <summary>
    /// The sole queued node per character; running requests are no longer members.
    /// </summary>
    readonly Dictionary<CharacterId, LinkedListNode<PathRequest>> _queued = [];

    /// <summary>
    /// Consecutive priority selections since the last ordinary selection.
    /// </summary>
    int _urgentRun;

    /// <summary>
    /// Whether <paramref name="request"/> belongs on the short-distance lane.
    /// </summary>
    static bool IsNear(in PathRequest request)
    {
        float dx = request.To.X - request.From.X, dz = request.To.Z - request.From.Z;
        return dx * dx + dz * dz <= NearDistance * NearDistance;
    }

    int UrgentCount => _urgentNear.Count + _urgentFar.Count;
    int OrdinaryCount => _ordinaryNear.Count + _ordinaryFar.Count;

    LinkedList<PathRequest> Lane(bool urgent, bool near) =>
        urgent ? (near ? _urgentNear : _urgentFar) : (near ? _ordinaryNear : _ordinaryFar);

    bool IsUrgentList(LinkedList<PathRequest>? list) => list == _urgentNear || list == _urgentFar;

    /// <summary>
    /// No more submissions are accepted; consumers drain remaining requests before returning null.
    /// </summary>
    bool _completed;

    /// <summary>
    /// Replaces a character's queued payload without losing its place, returning the superseded request if present.
    /// </summary>
    internal PathRequest? Enqueue(PathRequest request, bool urgent)
    {
        bool near = IsNear(request);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_completed, this);
            if (_queued.TryGetValue(request.Character, out var node))
            {
                var previous = node.Value;
                node.Value = request;
                bool effectiveUrgent = urgent || IsUrgentList(node.List);
                var target = Lane(effectiveUrgent, near);
                if (node.List != target)
                {
                    node.List!.Remove(node);
                    target.AddLast(node);
                    Monitor.PulseAll(_gate);
                }
                return previous;
            }

            _queued.Add(request.Character, Lane(urgent, near).AddLast(request));
            Monitor.PulseAll(_gate);
            return null;
        }
    }

    /// <summary>
    /// Blocks until eligible work is available. The reserved player worker never takes ordinary work, even during shutdown.
    /// </summary>
    internal PathRequest? Take(bool playerOnly = false)
    {
        lock (_gate)
        {
            while ((playerOnly ? UrgentCount : _queued.Count) == 0 && !_completed) Monitor.Wait(_gate);
            if ((playerOnly ? UrgentCount : _queued.Count) == 0) return null;

            bool urgent = UrgentCount > 0 && (playerOnly || OrdinaryCount == 0 || _urgentRun < UrgentBurstLimit);
            var list = urgent
                ? (_urgentNear.Count > 0 ? _urgentNear : _urgentFar)
                : (_ordinaryNear.Count > 0 ? _ordinaryNear : _ordinaryFar);
            var request = list.First!.Value;
            list.RemoveFirst();
            _queued.Remove(request.Character);
            if (!playerOnly) _urgentRun = urgent ? Math.Min(_urgentRun + 1, UrgentBurstLimit) : 0;
            return request;
        }
    }

    /// <summary>
    /// Rejects new work and wakes every idle worker so disposal can join them.
    /// </summary>
    internal void Complete()
    {
        lock (_gate)
        {
            _completed = true;
            Monitor.PulseAll(_gate);
        }
    }
}
