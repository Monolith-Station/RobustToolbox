using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using Prometheus;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Player;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates
{
    /// <summary>
    /// Caching for dirty bodies
    /// </summary>
    internal sealed partial class PvsSystem
    {
        [Dependency] private IGameTiming _gameTiming = default!;

        /// <summary>
        /// Mono - if it's a new entity we need to GetEntityState from tick 0.
        /// </summary>
        private AddedEntities[] _addEntities = new AddedEntities[DirtyBufferSize];
        private HashSet<EntityUid>[] _dirtyEntities = new HashSet<EntityUid>[DirtyBufferSize];
        private int _currentIndex = 1;

        private void InitializeDirty()
        {
            for (var i = 0; i < DirtyBufferSize; i++)
            {
                _addEntities[i] = new AddedEntities(); // Mono
                _dirtyEntities[i] = new HashSet<EntityUid>(32);
            }
            EntityManager.EntityAdded += OnEntityAdd;
            EntityManager.EntityDirtied += OnEntityDirty;
        }

        private void ShutdownDirty()
        {
            EntityManager.EntityAdded -= OnEntityAdd;
            EntityManager.EntityDirtied -= OnEntityDirty;
        }

        private void OnEntityAdd(Entity<MetaDataComponent> e)
        {
            DebugTools.Assert(_currentIndex == _gameTiming.CurTick.Value % DirtyBufferSize ||
                _gameTiming.GetType().Name == "IGameTimingProxy");// Look I have NFI how best to excuse this assert if the game timing isn't real (a Mock<IGameTiming>).
            _addEntities[_currentIndex].Add(e);
        }

        private void OnEntityDirty(Entity<MetaDataComponent> uid)
        {
            if (uid.Comp.PvsData != PvsIndex.Invalid)
            {
                ref var meta = ref _metadataMemory.GetRef(uid.Comp.PvsData.Index);
                meta.LastModifiedTick = uid.Comp.EntityLastModifiedTick;
            }

            if (!_addEntities[_currentIndex].Contains(uid))
                _dirtyEntities[_currentIndex].Add(uid);
        }

        // Mono Start
        internal sealed class AddedEntities
        {
            private int _first;
            private int _count;
            private HashSet<EntityUid> _tail = new();

            public void Add(EntityUid uid)
            {
                if (_count == 0)
                    _first = uid.Id;

                var offset = (uint) (uid.Id - _first);
                if (offset == _count && _tail.Count == 0)
                    _count++;
                else if (offset >= _count)
                    _tail.Add(uid);
            }

            public bool Contains(EntityUid uid)
            {
                return (uint) (uid.Id - _first) < _count || _tail.Contains(uid);
            }

            public void Clear()
            {
                _count = 0;
                _tail.Clear();
            }

            public Enumerator GetEnumerator() => new(_first, _count, _tail.GetEnumerator());

            public struct Enumerator(int first, int count, HashSet<EntityUid>.Enumerator tail)
            {
                public EntityUid Current { get; private set; }

                public bool MoveNext()
                {
                    if (count > 0)
                    {
                        count--;
                        Current = new EntityUid(first++);
                        return true;
                    }

                    if (!tail.MoveNext())
                        return false;

                    Current = tail.Current;
                    return true;
                }
            }
        }

        private bool TryGetDirtyEntities(GameTick tick, [NotNullWhen(true)] out AddedEntities? addEntities, [NotNullWhen(true)] out HashSet<EntityUid>? dirtyEntities)
        {
            var currentTick = _gameTiming.CurTick;
            if (currentTick.Value - tick.Value >= DirtyBufferSize)
            {
                addEntities = null;
                dirtyEntities = null;
                return false;
            }

            var index = tick.Value % DirtyBufferSize;
            addEntities = _addEntities[index];
            dirtyEntities = _dirtyEntities[index];
            return true;
        }
        // Mono End

        private void CleanupDirty()
        {
            using var _ = Histogram.WithLabels("Clean Dirty").NewTimer();
            if (!CullingEnabled)
            {
                _seenAllEnts.Clear();
                foreach (var player in _sessions)
                {
                    _seenAllEnts.Add(player.Session);
                }
            }

            _currentIndex = ((int)_gameTiming.CurTick.Value + 1) % DirtyBufferSize;
            _addEntities[_currentIndex].Clear();
            _dirtyEntities[_currentIndex].Clear();
        }
    }
}
