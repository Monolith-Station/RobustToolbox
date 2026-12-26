using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.UnitTesting;
using Is = Robust.UnitTesting.Is;

namespace Robust.Server.IntegrationTests.GameStates;

public sealed class PvsSentHistoryTest : RobustIntegrationTest
{
    /// <summary>
    /// Checks that an ack from a high-ping client marks entities as acked as long as it is within <see cref="CVars.NetForceAckThreshold"/>.
    /// </summary>
    [Test]
    [TestCase(10)]
    [TestCase(21)] // Mono
    [TestCase(60)]
    [TestCase(90)]
    [TestCase(1026)] // Mono
    public async Task LateAckMarksEntitiesAcked(int threshold)
    {
        await using var pair = await StartConnectedPair();
        var (client, server) = pair;

        var sEntMan = server.EntMan;
        var sPlayerMan = server.PlayerMan;
        var pvs = server.System<PvsSystem>();

        server.Post(() => server.CfgMan.SetCVar(CVars.NetPVS, true));
        await RunTicksSync(server, client, 10);

        EntityUid sEnt = default;
        await server.WaitPost(() =>
        {
            var map = server.System<SharedMapSystem>().CreateMap();
            var coords = new EntityCoordinates(map, default);
            var player = sEntMan.SpawnAttachedTo(null, coords);
            sEnt = sEntMan.SpawnAttachedTo(null, coords);
            var session = sPlayerMan.Sessions.First();
            sPlayerMan.SetAttachedEntity(session, player);
            sPlayerMan.JoinGame(session);
        });

        await RunTicksSync(server, client, 40);

        await server.WaitPost(() => server.CfgMan.SetCVar(CVars.NetForceAckThreshold, threshold));
        // Mono Start
        threshold = Math.Min(threshold, 1023);
        Assert.That(pvs.ForceAckThreshold, Is.EqualTo(threshold));
        // Mono End

        // Only run the server from here so that the client stops acking.
        await server.WaitRunTicks(3);

        var session = sPlayerMan.Sessions.First();
        var data = pvs.PlayerData[session];
        var lastAck = data.LastReceivedAck;

        // The oldest unacked state is kept separately if the history overflows so use the one after it.
        var sentTick = lastAck + 2;
        Assert.That(data.PreviouslySent.Capacity, Is.EqualTo(PvsSystem.DirtyBufferSize)); // Mono

        // Run up to the tick before the server would force an ack.
        var lastSent = data.PreviouslySent.Keys.Max();
        await server.WaitRunTicks((int) (lastAck.Value + (uint) threshold - lastSent.Value));
        Assert.That(data.LastReceivedAck, NUnit.Framework.Is.EqualTo(lastAck));
        // Mono Start
        Assert.That(data.PreviouslySent.Capacity, Is.LessThanOrEqualTo(pvs.SentHistorySize));
        Assert.That(data.Overflow, Is.Null);
        // Mono End

        await server.WaitPost(() => pvs.OnClientAck(session, sentTick));
        await server.WaitRunTicks(1);

        await server.WaitAssertion(() =>
        {
            Assert.That(data.LastReceivedAck, NUnit.Framework.Is.EqualTo(sentTick));
            var index = sEntMan.GetComponent<MetaDataComponent>(sEnt).PvsData;
            Assert.That(data.DataMemory.GetRef(index.Index).EntityLastAcked, NUnit.Framework.Is.EqualTo(sentTick));
        });

        // Mono Start
        await server.WaitPost(() => server.CfgMan.SetCVar(CVars.NetForceAckThreshold, 10));
        Assert.That(data.PreviouslySent.Capacity, Is.LessThanOrEqualTo(pvs.SentHistorySize));
        // Mono End
    }

    // Mono Start
    [Test]
    public void AddedEntitiesPreserveOrderAcrossGapsAndReuse()
    {
        var added = new PvsSystem.AddedEntities();
        var seen = new List<int>();
        Check([], []);
        Check([10, 11, 12, 11, 14, 9, 13, 14, 12, 18], [10, 11, 12, 14, 9, 13, 18]);
        Check([7], [7]);
        Check([25, 26, 27], [25, 26, 27]);

        void Check(int[] ids, int[] expected)
        {
            added.Clear();
            foreach (var id in ids)
                added.Add(new EntityUid(id));

            for (var id = 0; id <= 28; id++)
                Assert.That(added.Contains(new EntityUid(id)), Is.EqualTo(expected.Contains(id)));

            for (var i = 0; i < 2; i++)
            {
                seen.Clear();
                foreach (var uid in added)
                    seen.Add(uid.Id);

                Assert.That(seen, Is.EqualTo(expected));
            }
        }
    }

    [Test]
    public async Task LatestAckReleasesEntryBudget()
    {
        await using var pair = await StartConnectedPair();
        var (client, server) = pair;
        var pvs = server.System<PvsSystem>();
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.CfgMan.SetCVar(CVars.NetPvsAsync, false);
        });
        await RunTicksSync(server, client, 10);
        var session = server.PlayerMan.Sessions.First();
        EntityCoordinates coords = default;
        await server.WaitPost(() =>
        {
            var map = server.System<SharedMapSystem>().CreateMap();
            coords = new EntityCoordinates(map, default);
            var player = server.EntMan.SpawnAttachedTo(null, coords);
            server.PlayerMan.SetAttachedEntity(session, player);
            server.PlayerMan.JoinGame(session);
        });
        await RunTicksSync(server, client, 30);
        await server.WaitRunTicks(3);
        var older = server.Timing.CurTick - 1;
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPvsUnackedEnterBudget, 4);
            for (var i = 0; i < 8; i++)
                server.EntMan.SpawnAttachedTo(null, coords);
        });
        await server.WaitRunTicks(1);
        var data = pvs.PlayerData[session];
        Assert.That(data.Budget.NewCount, Is.EqualTo(4));
        await server.WaitPost(() => pvs.OnClientAck(session, older));
        await server.WaitRunTicks(1);
        Assert.That(data.LastReceivedAck, Is.EqualTo(older));
        Assert.That(data.Budget.NewCount, Is.Zero);
        Assert.That(data.Budget.EnteringSent, Is.EqualTo(4));
        await server.WaitPost(() => pvs.OnClientAck(session, server.Timing.CurTick - 1));
        await server.WaitRunTicks(1);
        Assert.That(data.Budget.NewCount, Is.EqualTo(4));
    }

    [Test]
    public async Task ReliableAckSurvivesContinuousDeletions()
    {
        await using var pair = await StartConnectedPair();
        var (client, server) = pair;
        var pvs = server.System<PvsSystem>();
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.CfgMan.SetCVar(CVars.NetPvsAsync, false);
            server.CfgMan.SetCVar(CVars.NetForceAckThreshold, 0);
        });
        await RunTicksSync(server, client, 10);
        var session = server.PlayerMan.Sessions.First();
        EntityUid player = default;
        await server.WaitPost(() =>
        {
            var map = server.System<SharedMapSystem>().CreateMap();
            player = server.EntMan.SpawnAttachedTo(null, new EntityCoordinates(map, default));
            server.PlayerMan.SetAttachedEntity(session, player);
            server.PlayerMan.JoinGame(session);
        });
        await RunTicksSync(server, client, 10);
        for (var i = 0; i < 5; i++)
        {
            await server.WaitPost(() =>
            {
                var victim = server.EntMan.SpawnAttachedTo(null, new EntityCoordinates(player, default));
                server.EntMan.DeleteEntity(victim);
            });
            await server.WaitRunTicks(1);
        }
        await server.WaitAssertion(() =>
        {
            var data = pvs.PlayerData[session];
            var index = server.EntMan.GetComponent<MetaDataComponent>(player).PvsData.Index;
            Assert.That(data.DataMemory.GetRef(index).EntityLastAcked, Is.EqualTo(server.Timing.CurTick - 2));
        });
    }

    [Test]
    public async Task ShorterThresholdRejectsRetiredIndices()
    {
        await using var pair = await StartConnectedPair();
        var (client, server) = pair;
        var pvs = server.System<PvsSystem>();
        var ents = server.EntMan;
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.CfgMan.SetCVar(CVars.NetPvsAsync, true);
            server.CfgMan.SetCVar(CVars.NetForceAckThreshold, 60);
        });
        await RunTicksSync(server, client, 10);
        var session = server.PlayerMan.Sessions.First();
        var victims = new List<EntityUid>();
        await server.WaitPost(() =>
        {
            var map = server.System<SharedMapSystem>().CreateMap();
            var coords = new EntityCoordinates(map, default);
            var player = ents.SpawnAttachedTo(null, coords);
            for (var i = 0; i < 20; i++)
                victims.Add(ents.SpawnAttachedTo(null, coords));
            server.PlayerMan.SetAttachedEntity(session, player);
            server.PlayerMan.JoinGame(session);
        });
        await RunTicksSync(server, client, 30);
        await server.WaitRunTicks(60 - (int) server.Timing.CurTick.Value);
        var data = pvs.PlayerData[session];
        var sent = server.Timing.CurTick - 1;
        var index = ents.GetComponent<MetaDataComponent>(victims[0]).PvsData;
        Assert.That(data.PreviouslySent[sent], Does.Contain(index));
        await server.WaitPost(() =>
        {
            foreach (var victim in victims)
                ents.DeleteEntity(victim);
        });
        await server.WaitRunTicks(20);
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetForceAckThreshold, 10);
            Assert.That(data.PreviouslySent.ContainsKey(sent), Is.True);
            pvs.OnClientAck(session, sent);
        });
        await server.WaitRunTicks(1);
        await server.WaitAssertion(() =>
        {
            Assert.That(data.DataMemory.GetRef(index.Index).LastSeen.Value, Is.Zero);
            Assert.That(data.DataMemory.GetRef(index.Index).EntityLastAcked.Value, Is.Zero);
        });
        await RunTicksSync(server, client, 15);
        Assert.That(data.LastReceivedAck, Is.GreaterThan(sent));
    }
    // Mono End
}
