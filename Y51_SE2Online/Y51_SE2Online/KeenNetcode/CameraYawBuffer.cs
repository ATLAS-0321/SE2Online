using System;
using System.Collections.Generic;

namespace Y51_SE2Online.KeenNetcode;

/// <summary>Yaw shown by the camera while the server-driven body catches up.</summary>
internal sealed class CameraYawBuffer
{
    private const long InputExpiryMs = 250;
    private readonly LinkedList<(long Time, float Angle)> _pending = new();

    internal float Angle { get; private set; }

    internal void Add(long now, float yaw)
    {
        _pending.AddLast((now, yaw));
        Angle += yaw;
    }

    internal void Reconcile(float observed, long now)
    {
        while (_pending.First is { } node)
        {
            var input = node.Value;
            bool expired = now - input.Time >= InputExpiryMs;
            if (!expired && (observed == 0 || MathF.Sign(observed) != MathF.Sign(input.Angle)))
                break;

            if (expired || Math.Abs(observed) >= Math.Abs(input.Angle))
            {
                _pending.RemoveFirst();
                Angle -= input.Angle;
                if (!expired) observed -= input.Angle;
                continue;
            }

            node.Value = (input.Time, input.Angle - observed);
            Angle -= observed;
            break;
        }
        if (_pending.Count == 0) Angle = 0;
    }

    internal void Clear()
    {
        _pending.Clear();
        Angle = 0;
    }
}
