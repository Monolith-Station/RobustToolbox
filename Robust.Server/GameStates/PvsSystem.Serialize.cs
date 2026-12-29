using System;
using System.Threading.Tasks;
using Prometheus;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.IoC;
using Robust.Shared.Log;
using Robust.Shared.Network.Messages; // Mono
using Robust.Shared.Player;
using Robust.Shared.Serialization;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

internal sealed partial class PvsSystem
{
    [Dependency] private IRobustSerializer _serializer = default!;
    // Mono Start
    private bool _preload;
    private bool _cacheEntries;
    // Mono End

    /// <summary>
    /// Get and serialize <see cref="GameState"/> objects for each player. Compressing & sending the states is done later.
    /// </summary>
    private void SerializeStates()
    {
        using var _ = Histogram.WithLabels("Serialize States").NewTimer();
        var opts = new ParallelOptions {MaxDegreeOfParallelism = _parallelMgr.ParallelProcessCount};
        _oldestAck = GameTick.MaxValue.Value;
        BeginProfileTick(); // Mono
        Parallel.For(-1, _sessions.Length, opts, SerializeState);
    }

    /// <summary>
    /// Get and serialize a <see cref="GameState"/> for a single session (or update the current replay).
    /// </summary>
    private void SerializeState(int i)
    {
        try
        {
            var guid = i >= 0 ? _sessions[i].Session.UserId.UserId : default;
            ServerGameStateManager.PvsEventSource.Log.WorkStart(_gameTiming.CurTick.Value, i, guid);

            if (i >= 0)
                SerializeSessionState(_sessions[i], i); // Mono
            else
                _replay.Update();

            ServerGameStateManager.PvsEventSource.Log.WorkStop(_gameTiming.CurTick.Value, i, guid);
        }
        catch (Exception e) // Catch EVERY exception
        {
            var source = i >= 0 ? _sessions[i].Session.ToString() : "replays";
            Log.Log(LogLevel.Error, e, $"Caught exception while serializing game state for {source}.");
#if !EXCEPTION_TOLERANCE
            throw;
#endif
        }
    }

    /// <summary>
    /// Mono - Get and serialize a <see cref="GameState"/> for a single session.
    /// </summary>
    private void SerializeSessionState(PvsSession data, int index)
    {
        var state = ComputeSessionState(data);
        InterlockedHelper.Min(ref _oldestAck, data.FromTick.Value);
        DebugTools.AssertEqual(data.StateStream, null);

        // PVS benchmarks use dummy sessions.
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (data.Session.Channel is not DummyChannel)
        {
            data.StateStream = data.GetStateBuffer();
            // Mono Start
            data.EmptyState = null;
            data.Baseline = null;
            data.Packed = false;
            if (data.States.Count == 0 && data.Deletions.Count == 0 && data.PlayerStates.Count == 0)
                data.EmptyState = state;
            else
            {
                if ((_preload || _cacheEntries) && data.Budget.EnteringSent > 0 && !data.RequestedFull && data.Session.Channel != null)
                {
                    var baseline = StateBaseline.For(data.Session.Channel);
                    if (_preload && baseline.Templates is { } templates)
                        data.Packed = templates.Pack(state);
                    if (_cacheEntries)
                        data.Baseline = baseline;
                }

                _serializer.SerializeDirect(data.StateStream, state);
            }

            if (_profileSample >= 0)
                ProfilePrepared(data, index);
            // Mono End
        }

        ClearSessionState(data);
    }
}
