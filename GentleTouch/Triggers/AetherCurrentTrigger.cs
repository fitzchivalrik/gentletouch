using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Plugin.Services;
using ObjectKind = Dalamud.Game.ClientState.Objects.Enums.ObjectKind;

namespace GentleTouch.Triggers;

internal class AetherCurrentTrigger : VibrationTrigger
{
    private readonly HashSet<string> _aetherCurrentNameWhitelist = new()
    {
        "Aether Current", "Windätherquelle", "Vent éthéré", "風脈の泉"
    };

    // TODO (Chiv) Change to Get/Set and update on config change?
    private readonly Func<int>    _getMaxAetherCurrentSenseDistanceSquared;
    private readonly IObjectTable _objects;

    private IEnumerator<VibrationPattern.Step?>? _enumerator;

    private AetherCurrentTrigger(Func<int> getMaxAetherCurrentSenseDistance, IObjectTable objects, int priority, VibrationPattern pattern)
        : base(priority, pattern) =>
        (_getMaxAetherCurrentSenseDistanceSquared, _objects)
        = (getMaxAetherCurrentSenseDistance, objects);

    internal static AetherCurrentTrigger CreateAetherCurrentTrigger(
        Func<int>    getMaxAetherCurrentSenseDistance
      , IObjectTable objects
    )
    {
        return new AetherCurrentTrigger(
            getMaxAetherCurrentSenseDistance, objects,
            -1, new VibrationPattern
            {
                Infinite = true, Name = "AetherSense", Steps = new VibrationPattern.Step[]
                {
                    new(15, 15), new(0, 0)
                }
            }
        );
    }


    internal protected override IEnumerator<VibrationPattern.Step?> GetEnumerator()
    {
        if (_enumerator is not null) return _enumerator;
        _enumerator = CreateEnumerator();
        return _enumerator;
    }

    private float DistanceToClosestAetherCurrent(Vector3 localPlayerPosition)
    {
        var distanceSquared = float.MaxValue;
        foreach (var obj in _objects)
        {
            if (obj.ObjectKind != ObjectKind.EventObj || !obj.IsTargetable ||
                !_aetherCurrentNameWhitelist.Contains(obj.Name.TextValue))
            {
                continue;
            }
            distanceSquared = MathF.Min(distanceSquared, Vector3.DistanceSquared(localPlayerPosition, obj.Position));
        }

        return distanceSquared;
    }

    private IEnumerator<VibrationPattern.Step?> CreateEnumerator()
    {
        while (true)
        {
            if (_objects.LocalPlayer is not { } localPlayer)
            {
                yield return null;
                continue;
            }

            var distanceSquared = DistanceToClosestAetherCurrent(localPlayer.Position);

            if (distanceSquared > _getMaxAetherCurrentSenseDistanceSquared())
            {
                yield return null;
                continue;
            }

            var nextTimeStep = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 200L;
            yield return Pattern.Steps[0];
            while (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < nextTimeStep)
            {
                yield return null;
            }

            // Silence after the vibration depends on distance to Aether Current
            var msTillNextStep = Math.Max((long)(800L * (distanceSquared / _getMaxAetherCurrentSenseDistanceSquared())),
                10L);
            nextTimeStep = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + msTillNextStep;
            yield return Pattern.Steps[1];
            while (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < nextTimeStep)
            {
                yield return null;
            }
        }
        // ReSharper disable once IteratorNeverReturns
    }
}
