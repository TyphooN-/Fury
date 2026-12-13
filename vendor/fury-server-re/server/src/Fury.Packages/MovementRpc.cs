using Fury.Net;

namespace Fury.Packages;

/// <summary>One decoded client movement call on its PlayerController actor channel.
/// The two signatures are the shipped script's
/// <c>Engine.PlayerController.ServerMove</c> and <c>DualServerMove</c>
/// (<c>research/decompiled/Engine/PlayerController.uc:1086,1131</c>).</summary>
public sealed record MovementRpc(
    string FunctionName,
    float? TimeStamp0,
    (float X, float Y, float Z)? InAccel0,
    byte? PendingFlags,
    int? View0,
    float? TimeStamp,
    (float X, float Y, float Z)? InAccel,
    (float X, float Y, float Z)? ClientLoc,
    byte? NewFlags,
    byte? ClientRoll,
    int? View)
{
    /// <summary>The newest move represented by this call, which is the timestamp
    /// <c>ClientAckGoodMove</c> must return to clear the client's saved moves.</summary>
    public float? LatestTimeStamp => TimeStamp ?? TimeStamp0;
}

/// <summary>Read the client-to-server movement RPC payload. RPC parameters use
/// one presence bit per non-bool parameter, followed by the property's normal
/// net serializer; this is confirmed in <c>wire-format.md</c> §6 / m4 7o(10).
/// A successful decode must consume exactly <see cref="IncomingBunch.DataBits"/>.</summary>
public static class MovementRpcDecoder
{
    public static bool TryDecodeAll(
        IncomingBunch bunch, ClassNetCache cache, out IReadOnlyList<MovementRpc> movements, out string? error)
    {
        movements = Array.Empty<MovementRpc>();
        error = null;
        if (bunch.ChIndex == 0 || bunch.BOpen || bunch.BClose)
            return false;

        try
        {
            var r = new BitReader(bunch.PayloadBytes);
            var decoded = new List<MovementRpc>();
            while (r.BitPos < bunch.DataBits)
            {
                int handle = (int)r.ReadInt((uint)cache.GetMaxIndex());
                var field = cache.GetFromIndex(handle);
                MovementRpc? movement = field?.Name switch
                {
                    "ServerMove" => ReadServerMove(r),
                    "DualServerMove" => ReadDualServerMove(r),
                    _ => null,
                };
                if (movement is null)
                {
                    if (decoded.Count == 0)
                        return false;
                    movements = decoded;
                    error = $"movement stream stopped at unsupported trailing handle {handle} ({field?.Name ?? "unknown"})";
                    return true;
                }
                decoded.Add(movement);
            }
            if (r.BitPos != bunch.DataBits)
                throw new InvalidOperationException(
                    $"movement stream consumed {r.BitPos} of {bunch.DataBits} payload bits");
            movements = decoded;
            return true;
        }
        catch (InvalidOperationException ex)
        {
            movements = Array.Empty<MovementRpc>();
            error = ex.Message;
            return false;
        }
    }

    private static MovementRpc ReadServerMove(BitReader r)
    {
        float? timeStamp = Present(r, ValueSerializer.ReadFloat);
        var accel = Present(r, ValueSerializer.ReadVectorCompressed);
        var location = Present(r, ValueSerializer.ReadVectorCompressed);
        byte? flags = Present(r, ValueSerializer.ReadByte);
        byte? roll = Present(r, ValueSerializer.ReadByte);
        int? view = Present(r, ValueSerializer.ReadInt32);
        return new MovementRpc("ServerMove", null, null, null, null,
            timeStamp, accel, location, flags, roll, view);
    }

    private static MovementRpc ReadDualServerMove(BitReader r)
    {
        float? timeStamp0 = Present(r, ValueSerializer.ReadFloat);
        var accel0 = Present(r, ValueSerializer.ReadVectorCompressed);
        byte? pendingFlags = Present(r, ValueSerializer.ReadByte);
        int? view0 = Present(r, ValueSerializer.ReadInt32);
        float? timeStamp = Present(r, ValueSerializer.ReadFloat);
        var accel = Present(r, ValueSerializer.ReadVectorCompressed);
        var location = Present(r, ValueSerializer.ReadVectorCompressed);
        byte? flags = Present(r, ValueSerializer.ReadByte);
        byte? roll = Present(r, ValueSerializer.ReadByte);
        int? view = Present(r, ValueSerializer.ReadInt32);
        return new MovementRpc("DualServerMove", timeStamp0, accel0, pendingFlags, view0,
            timeStamp, accel, location, flags, roll, view);
    }

    private static T? Present<T>(BitReader r, Func<BitReader, T> read) where T : struct
        => r.ReadBit() ? read(r) : null;
}
