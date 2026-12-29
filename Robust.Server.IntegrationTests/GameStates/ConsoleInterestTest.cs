// Mono Start
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Player;
using Robust.Shared.Timing;
using Robust.UnitTesting;
using Is = Robust.UnitTesting.Is;

namespace Robust.Server.IntegrationTests.GameStates;

public sealed class ConsoleInterestTest : RobustIntegrationTest
{
    private enum Key : byte { A, B }
    private sealed class TestState : BoundUserInterfaceState;

    [Test]
    public async Task StateFollowsEachViewerAndKey()
    {
        var server = StartServer();
        await server.WaitIdleAsync();
        var em = server.EntMan;
        var ui = server.System<SharedUserInterfaceSystem>();
        var viewer = new DummySession(default, "viewer", new SessionData(default, "viewer"));
        var bystander = new DummySession(default, "bystander", new SessionData(default, "bystander"));
        EntityUid console = default;
        UserInterfaceComponent component = default!;
        await server.WaitPost(() =>
        {
            var map = server.System<SharedMapSystem>().CreateMap();
            var coords = new EntityCoordinates(map, default);
            console = em.SpawnAttachedTo(null, coords);
            viewer.AttachedEntity = em.SpawnAttachedTo(null, coords);
            bystander.AttachedEntity = em.SpawnAttachedTo(null, coords);
            ui.SetUi(console, Key.A, new InterfaceData("A"));
            ui.SetUi(console, Key.B, new InterfaceData("B"));
            ui.SetUiState(console, Key.A, new TestState());
            ui.SetUiState(console, Key.B, new TestState());
            component = em.GetComponent<UserInterfaceComponent>(console);
        });
        await server.WaitRunTicks(3);
        var ack = server.Timing.CurTick - 1;
        await server.WaitAssertion(() =>
        {
            var initial = Full(viewer);
            Assert.That(initial.States, Is.Empty);
            ui.OpenUi(console, Key.A, viewer);
            var opened = (UserInterfaceComponentState) em.GetComponentState(em.EventBus, component, viewer, ack)!;
            Assert.That(opened.States.Keys, Is.EquivalentTo(new[] { Key.A }));
            Assert.That(initial.States, Is.Empty);
            Assert.That(Full(viewer).States.Keys, Is.EquivalentTo(new[] { Key.A }));
            Assert.That(Full(bystander).States, Is.Empty);
            Assert.That(Full(null).States.Count, Is.EqualTo(2));
        });
        await server.WaitRunTicks(1);
        ack = server.Timing.CurTick - 1;
        await server.WaitAssertion(() =>
        {
            ui.SetUiState(console, Key.A, new TestState());
            var delta = (UserInterfaceStatesDeltaState) em.GetComponentState(em.EventBus, component, viewer, ack)!;
            Assert.That(delta.States.Keys, Is.EquivalentTo(new[] { Key.A }));
            Assert.That(em.GetComponentState(em.EventBus, component, bystander, ack), Is.Null);
            ui.CloseUi(console, Key.A, viewer);
            var close = (UserInterfaceComponentState) em.GetComponentState(em.EventBus, component, viewer, ack)!;
            Assert.That(close.States, Is.Empty);
            Assert.That(close.Actors, Is.Empty);
        });

        UserInterfaceComponentState Full(ICommonSession? session) =>
            (UserInterfaceComponentState) em.GetComponentState(em.EventBus, component, session, GameTick.Zero)!;
    }
}
// Mono End
