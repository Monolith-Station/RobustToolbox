// Mono Start
using System.Numerics;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.UnitTesting;
using Is = Robust.UnitTesting.Is;

namespace Robust.Server.IntegrationTests.GameStates;

public sealed class PvsToggleTest : RobustIntegrationTest
{
    [TestCase(true, false)]
    [TestCase(true, true)]
    [TestCase(false, true)]
    public async Task UnculledBaseline(bool startCulled, bool asyncSend)
    {
        await using var pair = await StartConnectedPair();
        var (client, server) = pair;
        await RunTicksSync(server, client, 10);
        var session = server.PlayerMan.Sessions.First();
        var pvs = server.System<PvsSystem>();
        EntityUid distant = default;
        EntityUid nearby = default;
        EntityUid player = default;
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPvsAsync, asyncSend);
            server.CfgMan.SetCVar(CVars.NetPVS, startCulled);
            var map = server.System<SharedMapSystem>().CreateMap();
            player = server.EntMan.SpawnAttachedTo(null, new EntityCoordinates(map, Vector2.Zero));
            distant = server.EntMan.SpawnAttachedTo(null, new EntityCoordinates(map, new Vector2(200, 0)));
            nearby = server.EntMan.SpawnAttachedTo(null, new EntityCoordinates(map, Vector2.One));
        });
        await RunTicksSync(server, client, 25);
        await server.WaitPost(() =>
        {
            server.PlayerMan.SetAttachedEntity(session, player);
            server.PlayerMan.JoinGame(session);
        });
        var net = server.EntMan.GetNetEntity(distant);
        if (startCulled)
        {
            await RunTicksSync(server, client, 30);
            Assert.That(client.EntMan.TryGetEntity(net, out _), Is.False);
            await server.WaitPost(() => server.CfgMan.SetCVar(CVars.NetPVS, false));
        }

        await server.WaitRunTicks(1);
        var data = pvs.PlayerData[session];
        var baseline = server.Timing.CurTick - 1;
        Assert.That(data.ForceSendReliably, Is.True);
        var position = new Vector2(201, 2);
        await server.WaitPost(() => server.System<SharedTransformSystem>().SetLocalPosition(distant, position));
        await server.WaitRunTicks(1);
        Assert.That(data.FromTick, Is.EqualTo(baseline));
        Assert.That(data.ForceSendReliably, Is.False);
        await RunTicksSync(server, client, 12);
        Assert.That(client.EntMan.TryGetEntity(net, out var uid), Is.True);
        Assert.That(client.Transform(uid!.Value).LocalPosition, Is.EqualTo(position));

        var removed = server.EntMan.GetNetEntity(nearby);
        Assert.That(client.EntMan.TryGetEntity(removed, out _), Is.True);
        await server.WaitPost(() =>
        {
            server.EntMan.DeleteEntity(nearby);
            server.CfgMan.SetCVar(CVars.NetPVS, true);
        });
        await RunTicksSync(server, client, 12);
        Assert.That(client.EntMan.TryGetEntity(removed, out _), Is.False);
        Assert.That(client.EntMan.TryGetEntity(net, out _), Is.False);
        Assert.That(client.PlayerMan.LocalEntity, Is.EqualTo(client.EntMan.GetEntity(server.EntMan.GetNetEntity(player))));

        await server.WaitPost(() => server.CfgMan.SetCVar(CVars.NetPVS, false));
        await server.WaitRunTicks(1);
        await server.WaitPost(() => server.CfgMan.SetCVar(CVars.NetPVS, true));
        await RunTicksSync(server, client, 12);
        Assert.That(client.EntMan.TryGetEntity(net, out _), Is.False);

        await server.WaitPost(() => server.CfgMan.SetCVar(CVars.NetPVS, false));
        await RunTicksSync(server, client, 12);
        Assert.That(client.EntMan.TryGetEntity(net, out _), Is.True);
        await server.WaitPost(() => server.EntMan.DeleteEntity(distant));
        await RunTicksSync(server, client, 12);
        Assert.That(client.EntMan.TryGetEntity(net, out _), Is.False);
    }
}
// Mono End
