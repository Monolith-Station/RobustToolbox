// Mono Start
using System;
using System.Collections.Generic;
using System.Threading;
using Stopwatch = System.Diagnostics.Stopwatch;
using Prometheus;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.Map.Components;
using Robust.Shared.Network.Messages;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

internal sealed partial class PvsSystem
{
    private TimeSpan _profileEnd;
    private TimeSpan _profileNow;
    private TimeSpan _profileEpoch;
    private int _profileFailed;
    private int _profileSample = -1;
    private bool _profileCulling;
    private ChangeSampler? _changeSampler;

    internal int ProfileSeconds => Volatile.Read(ref _profileFailed) == 0
        ? Math.Max(0, (int) Math.Ceiling((_profileEnd - _gameTiming.RealTime).TotalSeconds))
        : 0;

    internal void SetProfileSeconds(int seconds)
    {
        _profileEnd = seconds == 0 ? TimeSpan.Zero : _gameTiming.RealTime + TimeSpan.FromSeconds(seconds);
        Volatile.Write(ref _profileFailed, 0);
    }

    private void BeginProfileTick()
    {
        _profileSample = -1;
        if (_profileEnd == TimeSpan.Zero || _sessions.Length == 0)
            return;

        _profileNow = _gameTiming.RealTime;
        if (Volatile.Read(ref _profileFailed) != 0 || _profileEnd <= _profileNow || !_configManager.GetCVar(CVars.MetricsEnabled))
        {
            _profileEnd = TimeSpan.Zero;
            return;
        }

        _profileEpoch = _profileEnd;
        _profileCulling = CullingEnabled;
        _profileSample = System.Random.Shared.Next(_sessions.Length);
    }

    private void ProfileFailure(Exception exception)
    {
        if (Interlocked.Exchange(ref _profileFailed, 1) == 0)
            Log.Error($"Stopped PVS profiling after {exception.GetType().Name}.");
    }

    private sealed class Phase(string name)
    {
        public Histogram.Child Framed = ProfileMetrics.FramedBytes.WithLabels(name);
        public Counter.Child Raw = ProfileMetrics.RawBytes.WithLabels(name);
    }

    private static class ProfileMetrics
    {
        public static Histogram FramedBytes = Metrics.CreateHistogram("robust_pvs_framed_bytes",
            "Written MsgState bytes before encryption and fragmentation by entry activity.",
            new HistogramConfiguration { LabelNames = ["phase"], Buckets = Histogram.ExponentialBuckets(64, 2, 13) });
        public static Counter RawBytes = Metrics.CreateCounter("robust_pvs_raw_bytes_total",
            "Uncompressed GameState bytes for written messages.", "phase");
        public static Phase Initial = new("initial");
        public static Phase Reset = new("reset");
        public static Phase Unculled = new("unculled");
        public static Phase Enter = new("enter");
        public static Phase Pending = new("pending");
        public static Phase Steady = new("steady");
        public static Histogram Rate = Metrics.CreateHistogram("robust_pvs_recipient_bytes_per_second",
            "Written MsgState rate over complete five-second recipient windows, before encryption and fragmentation.",
            new HistogramConfiguration { Buckets = [1000, 2500, 4000, 5000, 7500, 10000, 20000, 50000, 100000, 200000, 500000] });
        public static Histogram AckAge = Metrics.CreateHistogram("robust_pvs_ack_ticks",
            "Ticks since the state baseline, excluding initial and full states.",
            new HistogramConfiguration { Buckets = [1, 2, 3, 4, 5, 6, 8, 10, 15, 20, 30, 60, 120] });
        public static Counter Rows = Metrics.CreateCounter("robust_pvs_rows_total",
            "Rows prepared across recipients. Entry categories are subsets of entities.", "kind");
        public static Counter.Child Entities = Rows.WithLabels("entities");
        public static Counter.Child Players = Rows.WithLabels("players");
        public static Counter.Child Deletions = Rows.WithLabels("deletions");
        public static Counter.Child New = Rows.WithLabels("new");
        public static Counter.Child Returning = Rows.WithLabels("returning");
        public static Counter.Child PendingRows = Rows.WithLabels("pending");
        public static Counter Reliable = Metrics.CreateCounter("robust_pvs_reliable_total", "Reliable state messages written.");
        public static Counter Samples = Metrics.CreateCounter("robust_pvs_samples_total", "Component sampling attempts.", "result");
        public static Counter SampleBytes = Metrics.CreateCounter("robust_pvs_sample_raw_bytes_total",
            "Raw GameState bytes selected for component sampling.", "result");
        public static Counter SampleSeconds = Metrics.CreateCounter("robust_pvs_sample_seconds_total",
            "Elapsed worker time spent measuring component changes.");
        public static Summary Changes = Metrics.CreateSummary("robust_pvs_component_bytes",
            "Raw bytes per sampled ComponentChange, before whole-state compression.", "component");
        public static Summary Groups = Metrics.CreateSummary("robust_pvs_group_bytes",
            "Sampled ComponentChange bytes by entity group, state kind and modification tick.", "group", "kind", "age");
        public static Counter Chunks = Metrics.CreateCounter("robust_pvs_sample_chunks_total",
            "Tile chunk records in sampled states, including deletions.", "kind");
    }

    private void ProfileWritten(PvsSession data, MsgState message, GameTick tick)
    {
        try
        {
            var phase = data.RequestedFull ? ProfileMetrics.Reset : data.FromTick == GameTick.Zero ? ProfileMetrics.Initial :
                !_profileCulling || data.DisableCulling ? ProfileMetrics.Unculled : data.Budget.EnterCount > 0 ? ProfileMetrics.Enter :
                data.Budget.EnteringSent > 0 ? ProfileMetrics.Pending : ProfileMetrics.Steady;
            phase.Framed.Observe(message.MsgSize);
            phase.Raw.Inc(message.StateStream.Length);
            if (data.FromTick != GameTick.Zero)
                ProfileMetrics.AckAge.Observe(tick.Value - data.FromTick.Value);
            if (message.ShouldSendReliably())
                ProfileMetrics.Reliable.Inc();

            if (data.ProfileWindow.Observe(_profileEpoch, _profileNow, tick, message.MsgSize) is { } rate)
                ProfileMetrics.Rate.Observe(rate);
        }
        catch (Exception e)
        {
            ProfileFailure(e);
        }
    }

    private void ProfilePrepared(PvsSession data, int index)
    {
        try
        {
            ProfileMetrics.Entities.Inc(data.States.Count);
            ProfileMetrics.Players.Inc(data.PlayerStates.Count);
            ProfileMetrics.Deletions.Inc(data.Deletions.Count);
            if (_profileCulling && !data.DisableCulling)
            {
                var budget = data.Budget;
                ProfileMetrics.New.Inc(budget.NewCount);
                ProfileMetrics.Returning.Inc(budget.EnterCount - budget.NewCount);
                ProfileMetrics.PendingRows.Inc(budget.EnteringSent - budget.EnterCount);
            }

            if (index == _profileSample)
                SampleChanges(data);
        }
        catch (Exception e)
        {
            ProfileFailure(e);
        }
    }

    private void SampleChanges(PvsSession data)
    {
        var start = Stopwatch.GetTimestamp();
        var length = data.StateStream!.Length;
        var result = "error";
        try
        {
            if (length > 65536 || data.States.Count > 512 || data.Chunks.Count > 1024)
                result = "large";
            else
            {
                _changeSampler ??= new ChangeSampler();
                result = _changeSampler.Measure(this, data) ? "measured" : "large";
            }
        }
        finally
        {
            ProfileMetrics.Samples.WithLabels(result).Inc();
            ProfileMetrics.SampleBytes.WithLabels(result).Inc(length);
            ProfileMetrics.SampleSeconds.Inc(Stopwatch.GetElapsedTime(start).TotalSeconds);
        }
    }

    private sealed class ChangeSampler : SaneStream
    {
        private long _length;
        private HashSet<EntityUid> _roots = new();
        private Dictionary<ushort, Summary.Child> _components = new();
        private Dictionary<(string, string, string), Summary.Child> _groups = new();

        public override bool CanWrite => true;
        public override long Length => _length;
        public override long Position { get => _length; set => throw new NotSupportedException(); }
        public override void WriteByte(byte value) => _length++;
        public override void Write(ReadOnlySpan<byte> buffer) => _length += buffer.Length;

        public bool Measure(PvsSystem system, PvsSession data)
        {
            _roots.Clear();
            var count = 0;
            foreach (var state in data.States)
            {
                count += state.ComponentChanges.Value?.Count ?? 0;
                if (count > 512)
                    return false;
            }

            if (count == 0)
                return true;

            foreach (var (chunk, _) in data.Chunks)
                _roots.Add(chunk.Root.Owner);

            foreach (var state in data.States)
            {
                if (state.ComponentChanges.Value is not { Count: > 0 } changes)
                    continue;

                var uid = system.GetEntity(state.NetEntity);
                var group = !system.HasComp<MapGridComponent>(uid) ? "other" :
                    !system._profileCulling || data.DisableCulling ? "grid_unculled" :
                    _roots.Contains(uid) ? "grid_with_chunk" : "grid_without_chunk";
                foreach (var change in changes)
                {
                    _length = 0;
                    system._serializer.SerializeDirect(this, change);
                    if (!_components.TryGetValue(change.NetID, out var component))
                    {
                        var name = system.EntityManager.ComponentFactory.GetComponentName(change.NetID);
                        _components.Add(change.NetID, component = ProfileMetrics.Changes.WithLabels(name));
                    }
                    component.Observe(_length);

                    var kind = change.State switch { null => "empty", IComponentDeltaState => "delta", _ => "full" };
                    var age = change.LastModifiedTick == system._gameTiming.CurTick ? "current" : "older";
                    if (!_groups.TryGetValue((group, kind, age), out var bucket))
                    {
                        bucket = ProfileMetrics.Groups.WithLabels(group, kind, age);
                        _groups.Add((group, kind, age), bucket);
                    }
                    bucket.Observe(_length);
                    if (change.State is MapGridComponentState full)
                        ProfileMetrics.Chunks.WithLabels("full").Inc(full.FullGridData.Count);
                    else if (change.State is MapGridComponentDeltaState { ChunkData: { } chunks })
                        ProfileMetrics.Chunks.WithLabels("delta").Inc(chunks.Count);
                }
            }

            return true;
        }
    }
}
// Mono End
