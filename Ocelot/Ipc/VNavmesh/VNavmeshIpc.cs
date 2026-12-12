using System.Numerics;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Ocelot.Lifecycle;

namespace Ocelot.Ipc.VNavmesh;

public class VNavmeshIpc(IDalamudPluginInterface plugin) : IVNavmeshIpc, IOnUpdate
{
    private DateTime stopPlanningUntil = DateTime.MinValue;

    private readonly ICallGateSubscriber<bool> navIsReady = plugin.GetIpcSubscriber<bool>("vnavmesh.Nav.IsReady");

    private readonly ICallGateSubscriber<bool> isPathfinding = plugin.GetIpcSubscriber<bool>("vnavmesh.Nav.PathfindInProgress");

    private readonly ICallGateSubscriber<bool> simpleMovePathfindInProgress =
        plugin.GetIpcSubscriber<bool>("vnavmesh.SimpleMove.PathfindInProgress");

    private readonly ICallGateSubscriber<bool> isRunning = plugin.GetIpcSubscriber<bool>("vnavmesh.Path.IsRunning");

    private readonly ICallGateSubscriber<List<Vector3>> listWaypoints = plugin.GetIpcSubscriber<List<Vector3>>("vnavmesh.Path.ListWaypoints");

    private readonly ICallGateSubscriber<Vector3, bool, bool> pathfindAndMoveTo =
        plugin.GetIpcSubscriber<Vector3, bool, bool>("vnavmesh.SimpleMove.PathfindAndMoveTo");

    private readonly ICallGateSubscriber<Vector3, bool, float, bool> pathfindAndMoveCloseTo =
        plugin.GetIpcSubscriber<Vector3, bool, float, bool>("vnavmesh.SimpleMove.PathfindAndMoveCloseTo");

    private readonly ICallGateSubscriber<Vector3, bool, float, Vector3?> findPointOnFloor =
        plugin.GetIpcSubscriber<Vector3, bool, float, Vector3?>("vnavmesh.Query.Mesh.PointOnFloor");

    private readonly ICallGateSubscriber<Vector3, float, float, Vector3?> findPointOnMesh =
        plugin.GetIpcSubscriber<Vector3, float, float, Vector3?>("vnavmesh.Query.Mesh.NearestPoint");

    private readonly ICallGateSubscriber<object> stop = plugin.GetIpcSubscriber<object>("vnavmesh.Path.Stop");

    private readonly ICallGateSubscriber<Vector3, Vector3, bool, Task<List<Vector3>>> pathfind =
        plugin.GetIpcSubscriber<Vector3, Vector3, bool, Task<List<Vector3>>>("vnavmesh.Nav.Pathfind");

    private readonly ICallGateSubscriber<Vector3, Vector3, bool, float, Task<List<Vector3>>> pathfindWithTolerance =
        plugin.GetIpcSubscriber<Vector3, Vector3, bool, float, Task<List<Vector3>>>("vnavmesh.Nav.PathfindWithTolerance");

    private readonly ICallGateSubscriber<Vector3, Vector3, bool, CancellationToken, Task<List<Vector3>>> pathfindCancelable =
        plugin.GetIpcSubscriber<Vector3, Vector3, bool, CancellationToken, Task<List<Vector3>>>("vnavmesh.Nav.PathfindCancelable");

    private readonly ICallGateSubscriber<List<Vector3>, bool, object> followPath =
        plugin.GetIpcSubscriber<List<Vector3>, bool, object>("vnavmesh.Path.MoveTo");

    public bool IsAvailable()
    {
        try
        {
            return navIsReady.HasFunction && pathfindAndMoveTo.HasFunction;
        }
        catch
        {
            return false;
        }
    }

    public bool IsNavmeshReady()
    {
        if (!IsAvailable() || !navIsReady.HasFunction)
        {
            return false;
        }

        try
        {
            return navIsReady.InvokeFunc();
        }
        catch
        {
            return false;
        }
    }

    public bool IsPathfinding()
    {
        if (!IsAvailable())
        {
            return false;
        }

        try
        {
            if (simpleMovePathfindInProgress.HasFunction && simpleMovePathfindInProgress.InvokeFunc())
            {
                return true;
            }

            return isPathfinding.HasFunction && isPathfinding.InvokeFunc();
        }
        catch
        {
            return false;
        }
    }

    public bool IsRunning()
    {
        if (!IsAvailable())
        {
            return false;
        }

        try
        {
            return isRunning.HasFunction && isRunning.InvokeFunc();
        }
        catch
        {
            return false;
        }
    }

    public IReadOnlyList<Vector3> ListWaypoints()
    {
        if (!listWaypoints.HasFunction)
        {
            return [];
        }

        try
        {
            return listWaypoints.InvokeFunc();
        }
        catch
        {
            return [];
        }
    }

    public Task<List<Vector3>> Pathfind(Vector3 start, Vector3 end, bool fly, CancellationToken? cancel = null)
    {
        if (!(cancel != null ? pathfindCancelable.HasFunction : pathfind.HasFunction))
        {
            return Task.FromResult(new List<Vector3>());
        }

        try
        {
            return cancel != null
                ? pathfindCancelable.InvokeFunc(start, end, fly, cancel.Value)
                : pathfind.InvokeFunc(start, end, fly);
        }
        catch
        {
            return Task.FromResult(new List<Vector3>());
        }
    }

    public Task<List<Vector3>> Pathfind(Vector3 start, Vector3 end, bool fly, float range)
    {
        if (!pathfindWithTolerance.HasFunction)
        {
            return Task.FromResult(new List<Vector3>());
        }

        try
        {
            return pathfindWithTolerance.InvokeFunc(start, end, fly, range);
        }
        catch
        {
            return Task.FromResult(new List<Vector3>());
        }
    }

    public void FollowPath(List<Vector3> path, bool fly)
    {
        if (!followPath.HasAction)
        {
            return;
        }

        stopPlanningUntil = DateTime.MinValue;
        try
        {
            followPath.InvokeAction(path, fly);
        }
        catch
        {
        }
    }

    public bool PathfindAndMoveTo(Vector3 destination, bool shouldFly)
    {
        // SimpleMove refuses a new path while one is being planned, and Path.Stop doesn't cancel that.
        if (!pathfindAndMoveTo.HasFunction || IsSimpleMovePlanning())
        {
            return false;
        }

        stopPlanningUntil = DateTime.MinValue;
        try
        {
            return pathfindAndMoveTo.InvokeFunc(destination, shouldFly);
        }
        catch
        {
            return false;
        }
    }

    public bool PathfindAndMoveCloseTo(Vector3 destination, bool shouldFly, float range)
    {
        if (!pathfindAndMoveCloseTo.HasFunction || IsSimpleMovePlanning())
        {
            return false;
        }

        stopPlanningUntil = DateTime.MinValue;
        try
        {
            return pathfindAndMoveCloseTo.InvokeFunc(destination, shouldFly, range);
        }
        catch
        {
            return false;
        }
    }

    public Vector3 FindPointOnFloor(Vector3 origin, float halfExtentXZ) =>
        TryFindPointOnFloor(origin, halfExtentXZ, out Vector3 point) ? point : origin;

    public Vector3 FindPointOnMesh(Vector3 origin, float halfExtentXZ, float halfExtentY) =>
        TryFindPointOnMesh(origin, halfExtentXZ, halfExtentY, out Vector3 point) ? point : origin;

    public bool TryFindPointOnFloor(Vector3 origin, float halfExtentXZ, out Vector3 point)
    {
        point = origin;
        if (!findPointOnFloor.HasFunction)
        {
            return false;
        }

        try
        {
            if (findPointOnFloor.InvokeFunc(origin, false, halfExtentXZ) is not { } found)
            {
                return false;
            }

            point = found;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool TryFindPointOnMesh(Vector3 origin, float halfExtentXZ, float halfExtentY, out Vector3 point)
    {
        point = origin;
        if (!findPointOnMesh.HasFunction)
        {
            return false;
        }

        try
        {
            if (findPointOnMesh.InvokeFunc(origin, halfExtentXZ, halfExtentY) is not { } found)
            {
                return false;
            }

            point = found;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Stop()
    {
        if (!IsAvailable() || !stop.HasAction)
        {
            return;
        }

        try
        {
            stop.InvokeAction();
        }
        catch
        {
        }

        // Path.Stop doesn't cancel a path still being planned; you start walking once it is done.
        stopPlanningUntil = IsSimpleMovePlanning() ? DateTime.UtcNow.AddSeconds(30) : DateTime.MinValue;
    }

    public void Update()
    {
        if (stopPlanningUntil == DateTime.MinValue || IsSimpleMovePlanning() && DateTime.UtcNow < stopPlanningUntil)
        {
            return;
        }

        stopPlanningUntil = DateTime.MinValue;
        if (IsRunning())
        {
            Stop();
        }
    }

    private bool IsSimpleMovePlanning()
    {
        try
        {
            return simpleMovePathfindInProgress.HasFunction && simpleMovePathfindInProgress.InvokeFunc();
        }
        catch
        {
            return false;
        }
    }
}
