using System.Numerics;
using Dalamud.Plugin.Services;
using Ocelot.Chain.Extensions;
using Ocelot.Chain.Middleware.Chain;
using Ocelot.Chain.Middleware.Step;
using Ocelot.Chain.Steps;
using Ocelot.Extensions;
using Ocelot.Ipc.VNavmesh;
using Ocelot.Services.Logger;
using Ocelot.Services.Pathfinding;

namespace Ocelot.Chain.Recipes;

public class
    PathfindToChain(
    IChainFactory chains,
    IPathfinder pathfinder,
    IVNavmeshIpc vnav,
    IObjectTable objects,
    ILogger<PathfindToChain> logger
) : ChainRecipe<PathfinderConfig>(chains)
{
    private static readonly TimeSpan NavmeshReadyTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MovementStartTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MovementCompleteTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan StuckTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan StalledDiagnosticInterval = TimeSpan.FromSeconds(3);

    public override string Name { get; } = "Pathfind to Chain";

    protected override IChain Compose(IChain chain, PathfinderConfig pathfinderConfig)
    {
        DateTime lastProgressAt = DateTime.UtcNow;
        DateTime nextDiagnosticAt = lastProgressAt + StalledDiagnosticInterval;
        Vector3 lastProgressPos = Vector3.NaN;
        bool waypointsLogged = false;

        return chain
            .UseMiddleware<LogChainMiddleware>()
            .UseMiddleware(new RetryChainMiddleware(logger)
            {
                DelayMs = 500,
                MaxAttempts = 2,
            })
            .UseStepMiddleware<RunOnMainThreadMiddleware>()
            .UseStepMiddleware<LogStepMiddleware>()
            .Then(new WaitUntilStep(_ => new ValueTask<bool>(vnav.IsNavmeshReady()), NavmeshReadyTimeout, name: "Wait for navmesh"))
            .Then(context =>
            {
                if (context.GetData<int>("ChainAttempt") > 1
                    && pathfinderConfig.RetryDistanceThreshold > pathfinderConfig.DistanceThreshold)
                {
                    pathfinderConfig = pathfinderConfig with
                    {
                        DistanceThreshold = pathfinderConfig.RetryDistanceThreshold,
                    };
                    logger.Debug("Path retry uses widened arrival threshold {Threshold}", pathfinderConfig.DistanceThreshold);
                }

                if (IsAtDestination(pathfinderConfig))
                {
                    return new ValueTask<StepResult>(StepResult.Break());
                }

                return new ValueTask<StepResult>(StepResult.Success());
            }, "Distance Check")
            .Then(_ =>
            {
                // Path.Stop doesn't cancel a path that is still being planned.
                pathfinder.Stop();
                vnav.Stop();
                return StepResult.Success();
            }, "Stop prior movement")
            .Then(new WaitUntilStep(
                _ =>
                {
                    if (vnav.IsPathfinding())
                    {
                        pathfinder.Stop();
                        vnav.Stop();
                        return new ValueTask<bool>(false);
                    }

                    return new ValueTask<bool>(true);
                },
                MovementStartTimeout,
                name: "Wait for pathfind slot"))
            .Then(_ =>
            {
                pathfinder.Stop();
                vnav.Stop();
                pathfinder.PathfindAndMoveTo(pathfinderConfig);
                pathfinderConfig.WhileMoving?.Invoke();
                lastProgressAt = DateTime.UtcNow;
                nextDiagnosticAt = lastProgressAt + StalledDiagnosticInterval;
                lastProgressPos = PlayerPosition();
                waypointsLogged = false;
                return StepResult.Success();
            }, "Start Pathfinder")
            .Then(new WaitUntilStep(_ => new ValueTask<bool>(IsAtDestination(pathfinderConfig) || pathfinder.GetState() != PathfindingState.Idle),
                MovementStartTimeout,
                name: "Wait for movement start"))
            .Then(new WaitUntilStep(_ =>
                {
                    LogWaypointsOnce(ref waypointsLogged, pathfinderConfig);
                    if (IsAtDestination(pathfinderConfig))
                    {
                        return new ValueTask<bool>(true);
                    }

                    if (HasStoppedMoving())
                    {
                        return new ValueTask<bool>(true);
                    }

                    Vector3 pos = PlayerPosition();
                    pathfinderConfig.WhileMoving?.Invoke();
                    if (!float.IsNaN(pos.X))
                    {
                        if (float.IsNaN(lastProgressPos.X) || pos.Distance2D(lastProgressPos) > 1f)
                        {
                            lastProgressPos = pos;
                            lastProgressAt = DateTime.UtcNow;
                            nextDiagnosticAt = lastProgressAt + StalledDiagnosticInterval;
                        }
                        else if (DateTime.UtcNow >= nextDiagnosticAt)
                        {
                            IReadOnlyList<Vector3> remaining = vnav.ListWaypoints();
                            Vector3 next = remaining.Count > 0 ? remaining[0] : Vector3.NaN;
                            Vector3 targetMesh = NearestMeshPoint(pathfinderConfig.To());
                            logger.Debug(
                                "Path progress stalled: elapsed={Elapsed:F1}s, player={Player:F2}, lastProgress={LastProgress:F2}, requested={Requested:F2}, resolved={Resolved:F2}, next={Next:F2}, final={Final:F2}, targetMesh={TargetMesh:F2}, targetMeshDelta={TargetMeshDelta:F2}, turn={Turn:F1}, remaining={Remaining:F2}, state={State}, vnavRunning={Running}, vnavPathfinding={Pathfinding}, waypoints={Waypoints}",
                                DateTime.UtcNow - lastProgressAt,
                                pos,
                                lastProgressPos,
                                pathfinderConfig.To(),
                                ResolvedDestination(pathfinderConfig),
                                next,
                                remaining.Count > 0 ? remaining[^1] : Vector3.NaN,
                                targetMesh,
                                float.IsNaN(targetMesh.X) ? float.NaN : Vector3.Distance(pathfinderConfig.To(), targetMesh),
                                TurnAngle(lastProgressPos, pos, next),
                                DistanceToDestination(pathfinderConfig),
                                pathfinder.GetState(),
                                vnav.IsRunning(),
                                vnav.IsPathfinding(),
                                FormatWaypoints(remaining));
                            nextDiagnosticAt = DateTime.UtcNow + StalledDiagnosticInterval;
                        }

                        if (DateTime.UtcNow - lastProgressAt >= StuckTimeout)
                        {
                            logger.Warning("Pathfind appears stuck (no movement for {Seconds}s). Dist={Distance:F2}",
                                StuckTimeout.TotalSeconds, DistanceToDestination(pathfinderConfig));
                            return new ValueTask<bool>(true);
                        }
                    }

                    return new ValueTask<bool>(false);
                },
                MovementCompleteTimeout,
                name: "Wait for movement complete"))
            .Then(_ =>
            {
                Vector3 requested = pathfinderConfig.To();
                Vector3 resolved = ResolvedDestination(pathfinderConfig);
                float remaining = DistanceToDestination(pathfinderConfig);
                if (remaining > ArrivalThreshold(pathfinderConfig) || requested.Distance2D(resolved) > 0.1f)
                {
                    logger.Debug(
                        "Path arrival check: requested={Requested}, resolved={Resolved}, player={Player}, remaining={Remaining}, threshold={Threshold}",
                        requested,
                        resolved,
                        PlayerPosition(),
                        remaining,
                        ArrivalThreshold(pathfinderConfig));
                }

                if (!IsAtDestination(pathfinderConfig))
                {
                    // Check before Stop(): afterwards it always looks idle.
                    bool stoppedEarly = HasStoppedMoving();
                    pathfinder.Stop();
                    vnav.Stop();

                    if (stoppedEarly)
                    {
                        logger.Debug(
                            "Pathfind stopped before destination (Distance={Distance:F2}) — treating as cancel",
                            DistanceToDestination(pathfinderConfig));
                        return new ValueTask<StepResult>(StepResult.Canceled());
                    }

                    logger.Warning(
                        "Pathfind did not reach destination. Distance={Distance:F2}, State={State}, VnavRunning={Running}, VnavPathfinding={Pathfinding}, NavmeshReady={NavmeshReady}",
                        DistanceToDestination(pathfinderConfig),
                        pathfinder.GetState(),
                        vnav.IsRunning(),
                        vnav.IsPathfinding(),
                        vnav.IsNavmeshReady());

                    return new ValueTask<StepResult>(StepResult.Failure("Did not reach destination"));
                }

                return new ValueTask<StepResult>(StepResult.Success());
            }, "Destination Check");
    }

    private void LogWaypointsOnce(ref bool logged, PathfinderConfig config)
    {
        if (logged || !vnav.IsRunning())
        {
            return;
        }

        logged = true;
        logger.Debug(
            "Path waypoints: player={Player:F2}, requested={Requested:F2}, resolved={Resolved:F2}, waypoints={Waypoints}",
            PlayerPosition(),
            config.To(),
            ResolvedDestination(config),
            FormatWaypoints(vnav.ListWaypoints()));
    }

    private Vector3 NearestMeshPoint(Vector3 position) =>
        vnav.TryFindPointOnMesh(position, 5f, 5f, out Vector3 point) ? point : Vector3.NaN;

    private static string FormatWaypoints(IEnumerable<Vector3> waypoints) =>
        string.Join(" -> ", waypoints.Select(p => p.ToString("F2")));

    private static float TurnAngle(Vector3 previous, Vector3 current, Vector3 next)
    {
        Vector3 incoming = current - previous;
        Vector3 outgoing = next - current;
        incoming.Y = 0f;
        outgoing.Y = 0f;
        if (incoming.LengthSquared() < 0.01f || outgoing.LengthSquared() < 0.01f)
        {
            return float.NaN;
        }

        return MathF.Acos(Math.Clamp(Vector3.Dot(Vector3.Normalize(incoming), Vector3.Normalize(outgoing)), -1f, 1f))
               * 180f / MathF.PI;
    }

    private bool HasStoppedMoving() =>
        pathfinder.GetState() == PathfindingState.Idle && !vnav.IsRunning() && !vnav.IsPathfinding();

    private Vector3 PlayerPosition() => objects.LocalPlayer?.Position ?? Vector3.NaN;

    private float ArrivalThreshold(PathfinderConfig config)
    {
        return config.DistanceThreshold > 0f ? config.DistanceThreshold : 2f;
    }

    private Vector3 ResolvedDestination(PathfinderConfig config)
    {
        Vector3 destination = config.To();
        if (config.ShouldSnapToFloor)
        {
            destination = pathfinder.SnapToMesh(destination, config.FloorSnapExtents);
        }

        return destination;
    }

    private float DistanceToDestination(PathfinderConfig config)
    {
        Vector3 destination = ResolvedDestination(config);
        Vector3 player = PlayerPosition();
        if (float.IsNaN(player.X))
        {
            return float.MaxValue;
        }

        if (!config.AllowFlying)
        {
            return player.Distance2D(destination);
        }

        return Vector3.Distance(player, destination);
    }

    private bool IsAtDestination(PathfinderConfig config)
    {
        return DistanceToDestination(config) <= ArrivalThreshold(config);
    }
}
