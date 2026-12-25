// Mono Start
using System.Numerics;
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Timing;
using Robust.UnitTesting;
using Is = Robust.UnitTesting.Is;

namespace Robust.Server.IntegrationTests.GameStates;

public sealed class LockedRotationTest : RobustIntegrationTest
{
    [Test]
    public async Task MovementKeepsUnackedRotationAndLockChanges()
    {
        var server = StartServer();
        await server.WaitIdleAsync();
        var em = server.EntMan;
        var transforms = server.System<SharedTransformSystem>();
        EntityUid uid = default;
        TransformComponent xform = default!;
        await server.WaitPost(() =>
        {
            var map = server.System<SharedMapSystem>().CreateMap();
            uid = em.SpawnAttachedTo(null, new EntityCoordinates(map, Vector2.Zero));
            xform = em.GetComponent<TransformComponent>(uid);
            transforms.SetLocalRotation(uid, new Angle(0.5), xform);
        });
        await server.WaitRunTicks(4);
        var before = server.Timing.CurTick - 1;
        var locked = server.Timing.CurTick;
        await server.WaitPost(() => transforms.SetNoLocalRotation(uid, true, xform));
        await server.WaitRunTicks(1);
        await server.WaitAssertion(() =>
        {
            var initial = (TransformComponentState) em.GetComponentState(em.EventBus, xform, null, GameTick.Zero)!;
            transforms.SetLocalPositionRotation(uid, Vector2.One, new Angle(1), xform);
            var movement = Delta(locked);
            Assert.That(movement.ChangedFields, Is.EqualTo(1UL << SharedTransformSystem.TransformLocalPositionIndex));
            var applied = movement.CreateNewFullState(initial);
            Assert.That(applied.LocalPosition, Is.EqualTo(Vector2.One));
            Assert.That(applied.NoLocalRotation);
            Assert.That(applied.Rotation, Is.EqualTo(Angle.Zero));
            var combined = Delta(before);
            Assert.That(combined.IsChanged(SharedTransformSystem.TransformLocalRotationIndex));
            Assert.That(combined.Rotation, Is.EqualTo(Angle.Zero));
            Assert.That(combined.IsChanged(SharedTransformSystem.TransformNoLocalRotationIndex));
            Assert.That(combined.NoLocalRotation);
            Assert.That(em.GetComponentState(em.EventBus, xform, null, GameTick.Zero), Is.TypeOf<TransformComponentState>());
        });
        await server.WaitRunTicks(1);
        await server.WaitPost(() =>
        {
            transforms.SetNoLocalRotation(uid, false, xform);
            transforms.SetLocalPositionRotation(uid, Vector2.Zero, new Angle(1), xform);
        });
        await server.WaitRunTicks(1);
        await server.WaitAssertion(() =>
        {
            transforms.SetLocalPositionRotation(uid, Vector2.One, xform.LocalRotation, xform);
            var unlocked = Delta(server.Timing.CurTick - 1);
            Assert.That(unlocked.IsChanged(SharedTransformSystem.TransformLocalRotationIndex));
            Assert.That(unlocked.Rotation, Is.EqualTo(new Angle(1)));
        });

        TransformComponentDeltaState Delta(GameTick tick) =>
            (TransformComponentDeltaState) em.GetComponentState(em.EventBus, xform, null, tick)!;
    }
}
// Mono End
