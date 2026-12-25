// Mono Start
using System.Collections.Generic;
using Robust.Shared.GameObjects;
// Mono End
using Robust.Server.GameObjects;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Systems;

namespace Robust.Server.Physics
{
    internal sealed class BroadPhaseSystem : SharedBroadphaseSystem
    {
        // Mono Start
        private GridContactSystem? _contacts;

        internal override HashSet<EntityUid>? FlushGridContacts() => _contacts?.Flush();
        internal override void RefilterGrid(EntityUid uid) => _contacts?.Refilter(uid);
        // Mono End

        public override void Initialize()
        {
            base.Initialize();
            EntityManager.TrySystem(out _contacts); // Mono
            UpdatesBefore.Add(typeof(PhysicsSystem));
        }
    }
}
