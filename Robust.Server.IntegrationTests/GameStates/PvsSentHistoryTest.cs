// Mono Start - Adapted from space-wizards/RobustToolbox ac435b7b5 (metalgearsloth)
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.UnitTesting;
using Is = Robust.UnitTesting.Is;

namespace Robust.Server.IntegrationTests.GameStates;

public sealed class PvsSentHistoryTest : RobustIntegrationTest
{
    [TestCase(19)]
    [TestCase(20)]
    [TestCase(21)]
    [TestCase(59)]
    [TestCase(60)]
    [TestCase(61)]
    [TestCase(90, 90)]
    [TestCase(1025, 1025)]
    public async Task SkippedAckUpdatesVisibleEntities(int gap, int threshold = 60)
    {
        await using var pair = await StartConnectedPair();
        var (client, server) = pair;
        var pvs = server.System<PvsSystem>();
        var states = server.ResolveDependency<IServerGameStateManager>();
        var net = client.ResolveDependency<IClientNetManager>();
        var players = server.PlayerMan;
        var ents = server.EntMan;

        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.CfgMan.SetCVar(CVars.NetPvsAsync, false);
        });
        await RunTicksSync(server, client, 10);

        var session = players.Sessions.First();
        EntityUid entity = default;
        await server.WaitPost(() =>
        {
            var map = server.System<SharedMapSystem>().CreateMap();
            var coords = new EntityCoordinates(map, default);
            var player = ents.SpawnAttachedTo(null, coords);
            entity = ents.SpawnAttachedTo(null, coords);
            players.SetAttachedEntity(session, player);
            players.JoinGame(session);
        });
        await RunTicksSync(server, client, 30);
        await server.WaitPost(() => server.CfgMan.SetCVar(CVars.NetForceAckThreshold, threshold));
        await server.WaitRunTicks(3);

        var data = pvs.PlayerData[session];
        var lastAck = data.LastReceivedAck;
        var lastSent = data.PreviouslySent.Keys.Max();
        await server.WaitRunTicks((int) (lastAck.Value + (uint) gap - lastSent.Value));
        var sent = lastAck + 2;
        var expected = gap > threshold ? lastAck + (uint) gap : sent;
        Assert.That(data.LastReceivedAck, Is.EqualTo(gap > threshold ? expected : lastAck));
        Assert.That(data.PreviouslySent.Capacity, Is.LessThanOrEqualTo(pvs.SentHistorySize));
        Assert.That(data.Overflow.HasValue, Is.EqualTo(gap > pvs.SentHistorySize));

        await server.WaitPost(() => states.ClientAck!(session, sent));
        await server.WaitRunTicks(1);
        await server.WaitAssertion(() =>
        {
            Assert.That(data.LastReceivedAck, Is.EqualTo(expected));
            var index = ents.GetComponent<MetaDataComponent>(entity).PvsData.Index;
            Assert.That(data.DataMemory.GetRef(index).EntityLastAcked, Is.EqualTo(expected));
        });

        await server.WaitPost(() => server.CfgMan.SetCVar(CVars.NetForceAckThreshold, 10));
        Assert.That(data.PreviouslySent.Capacity, Is.LessThanOrEqualTo(pvs.SentHistorySize));
        await RunTicksSync(server, client, 12);
        Assert.That(data.LastReceivedAck, Is.GreaterThan(expected));
        await client.WaitPost(() => net.ClientDisconnect(""));
        await server.WaitRunTicks(5);
        Assert.That(pvs.PlayerData.ContainsKey(session), Is.False);
        Assert.That(data.PreviouslySent.Count, Is.Zero);
    }

    [Test]
    public async Task ShorterThresholdRejectsRetiredIndices()
    {
        await using var pair = await StartConnectedPair();
        var (client, server) = pair;
        var pvs = server.System<PvsSystem>();
        var states = server.ResolveDependency<IServerGameStateManager>();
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
            states.ClientAck!(session, sent);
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
}
// Mono End
