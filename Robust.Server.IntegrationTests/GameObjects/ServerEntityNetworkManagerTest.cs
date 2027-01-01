using Moq;
using NUnit.Framework;
using Robust.Client.GameStates;
using Robust.Server.GameObjects;
using Robust.Shared.GameObjects;
using Robust.Shared.Input;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Network.Messages;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.IntegrationTests.GameObjects
{
    // Mono Start
    internal sealed class MessageAdmissionTest : Robust.UnitTesting.RobustIntegrationTest
    {
        private static FullInputCmdMessage Input(GameTick tick, uint sequence)
        {
            return new FullInputCmdMessage(tick, 0, new KeyFunctionId(0), BoundKeyState.Down,
                NetCoordinates.Invalid, ScreenCoordinates.Invalid, NetEntity.Invalid) { InputSequence = sequence };
        }

        [Test]
        public void TickLimit()
        {
            var now = new GameTick(200);
            Assert.That(ServerEntityManager.ClampSourceTick(GameTick.Zero, now, 100), Is.EqualTo(GameTick.Zero));
            Assert.That(ServerEntityManager.ClampSourceTick(now + 100, now, 100), Is.EqualTo(now + 100));
            Assert.That(ServerEntityManager.ClampSourceTick(now + 101, now, 100), Is.EqualTo(now + 100));
            Assert.That(ServerEntityManager.ClampSourceTick(GameTick.MaxValue, now, 0), Is.EqualTo(now));
            Assert.That(ServerEntityManager.ClampSourceTick(GameTick.MaxValue, GameTick.MaxValue - 1, 100), Is.EqualTo(GameTick.MaxValue));
        }

        [RedundantPredictiveEvent]
        private sealed class TestPrediction : EntityEventArgs;

        [TestCase(false)]
        [TestCase(true)]
        public async Task RedundantCommandDispatchesAtLeadLimit(bool predictive)
        {
            await using var pair = await StartConnectedPair();
            var (client, server) = pair;
            await RunTicksSync(server, client, 5);
            var manager = (ServerEntityManager) server.EntMan;
            var expected = GameTick.Zero;
            var dispatched = new List<GameTick>();
            await server.WaitPost(() =>
            {
                server.CfgMan.SetCVar(Robust.Shared.CVars.NetEntityMsgMaxTickLead, 3);
                var now = server.Timing.CurTick;
                expected = now + 3;
                var batch = new MsgInputCmds { MsgChannel = server.PlayerMan.Sessions.Single().Channel };
                EntityEventArgs payload = predictive ? new TestPrediction() : Input(now + 50, 1);
                batch.Commands.Add(predictive
                    ? new SequencedPredictiveEvent { Tick = now + 50, Sequence = 1, Event = payload }
                    : payload);
                manager.ReceivedSystemMessage += (_, msg) =>
                {
                    if (ReferenceEquals(msg, payload))
                        dispatched.Add(server.Timing.CurTick);
                };
                manager.HandleInputCmds(batch);
                manager.HandleInputCmds(batch);
            });
            await RunTicksSync(server, client, 6);
            Assert.That(dispatched, Is.EqualTo(new[] { expected }));
        }

        [Test]
        public async Task ClampAndRejectAtCapacity()
        {
            await using var pair = await StartConnectedPair();
            var (client, server) = pair;
            await RunTicksSync(server, client, 5);
            var channel = server.PlayerMan.Sessions.Single().Channel;
            var manager = (ServerEntityManager) server.EntMan;
            await server.WaitPost(() =>
            {
                var tick = server.Timing.CurTick + 150;
                var batch = new MsgInputCmds { MsgChannel = channel };
                batch.Commands.Add(Input(tick, 1));
                manager.HandleInputCmds(batch);
                manager.HandleInputCmds(batch);
                Assert.That(manager.PendingMessageCount, Is.EqualTo(1));

                var entity = new MsgEntity { MsgChannel = channel, SourceTick = tick };
                manager.HandleEntityNetworkMessage(entity);
                Assert.That(manager.PendingMessageCount, Is.EqualTo(2));
                Assert.That(entity.SourceTick, Is.EqualTo(server.Timing.CurTick + 100));
                for (var i = 2; i < manager.MaxPendingMessages; i++)
                    manager.HandleEntityNetworkMessage(entity);
                manager.HandleInputCmds(batch);
                Assert.That(manager.PendingMessageCount, Is.EqualTo(manager.MaxPendingMessages));
                manager.HandleEntityNetworkMessage(entity);

                manager.HandleEntityNetworkMessage(entity);
                Assert.That(manager.PendingMessageCount, Is.Zero);
            });
            await RunTicksSync(server, client, 3);
            Assert.That(channel.IsConnected, Is.False);
        }

        [Test]
        public async Task OtherSessionStillDispatches()
        {
            await using var pair = await StartConnectedPair(userName: "First");
            var (first, server) = pair;
            await RunTicksSync(server, first, 5);
            var rejected = server.PlayerMan.Sessions.Single().Channel;
            var second = StartClient();
            await ConnectClient(server, second, "Second");
            await RunTicksSync(server, second, 5);
            var kept = server.PlayerMan.Sessions.Single(s => s.Channel != rejected);
            var manager = (ServerEntityManager) server.EntMan;
            await server.WaitPost(() =>
            {
                var tick = server.Timing.CurTick;
                manager.HandleEntityNetworkMessage(new MsgEntity { MsgChannel = rejected, SourceTick = tick + 100 });
                manager.HandleInputCmds(new MsgInputCmds { MsgChannel = kept.Channel, Commands = { Input(tick + 2, 1) } });
                Assert.That(manager.PendingMessageCount, Is.EqualTo(2));
                for (var i = 0; i < manager.MaxPendingMessages; i++)
                    manager.HandleEntityNetworkMessage(new MsgEntity { MsgChannel = rejected, SourceTick = tick + 151 });
                Assert.That(manager.PendingMessageCount, Is.EqualTo(1));
            });
            await RunTicksSync(server, first, 5);
            Assert.That(rejected.IsConnected, Is.False);
            Assert.That(kept.Channel.IsConnected, Is.True);
            Assert.That(manager.GetLastMessageSequence(kept), Is.EqualTo(1));
            Assert.That(manager.PendingMessageCount, Is.Zero);
            await server.WaitPost(() => manager.HandleEntityNetworkMessage(new MsgEntity
            {
                MsgChannel = kept.Channel,
                SourceTick = server.Timing.CurTick + 100,
            }));
            Assert.That(manager.PendingMessageCount, Is.EqualTo(1));
            await DisconnectClient(server, second);
            Assert.That(manager.PendingMessageCount, Is.Zero);
        }

        [Test]
        public void RemovalKeepsOtherSendersOrdered()
        {
            var keep = new Mock<INetChannel>().Object;
            var drop = new Mock<INetChannel>().Object;
            var queue = new PriorityQueue<(ulong arrival, MsgEntity msg)>(new ServerEntityManager.MessageSequenceComparer());
            for (uint i = 0; i < 100; i++)
            {
                queue.Add((i, new MsgEntity { MsgChannel = i % 3 == 0 ? drop : keep, SourceTick = new GameTick(100 - i) }));
            }

            queue.RemoveWhere(drop, static (entry, channel) => ReferenceEquals(entry.msg.MsgChannel, channel));
            for (var i = 99; i >= 0; i--)
            {
                if (i % 3 != 0)
                    Assert.That(queue.Take().arrival, Is.EqualTo(i));
            }
            Assert.That(queue.Count, Is.Zero);
        }
    }
    // Mono End

    internal sealed class ServerEntityNetworkManagerTest
    {
        [Test]
        public void TestMessageSort()
        {
            var tickA = new GameTick(5);
            var tickB = new GameTick(3);
            var channel = new Mock<INetChannel>().Object;
            var msgA = new MsgEntity() {MsgChannel = channel, Type = EntityMessageType.SystemMessage, SourceTick = tickA, Sequence = 10};
            var msgB = new MsgEntity() {MsgChannel = channel, Type = EntityMessageType.SystemMessage, SourceTick = tickA, Sequence = 13};
            var msgC = new MsgEntity() {MsgChannel = channel, Type = EntityMessageType.SystemMessage, SourceTick = tickA, Sequence = 12};
            var msgD = new MsgEntity() {MsgChannel = channel, Type = EntityMessageType.SystemMessage, SourceTick = tickA, Sequence = 14};
            var msgE = new MsgEntity() {MsgChannel = channel, Type = EntityMessageType.SystemMessage, SourceTick = tickB, Sequence = 7};
            var msgF = new MsgEntity() {MsgChannel = channel, Type = EntityMessageType.SystemMessage, SourceTick = tickB, Sequence = 4};

            var pq = new PriorityQueue<(ulong, MsgEntity)>(new ServerEntityManager.MessageSequenceComparer())
            {
                (1, msgA),
                (2, msgB),
                (3, msgC),
                (4, msgD),
                (5, msgE),
                (6, msgF)
            };


            Assert.That(pq.Take().Item2, Is.EqualTo(msgF));
            Assert.That(pq.Take().Item2, Is.EqualTo(msgE));
            Assert.That(pq.Take().Item2, Is.EqualTo(msgA));
            Assert.That(pq.Take().Item2, Is.EqualTo(msgC));
            Assert.That(pq.Take().Item2, Is.EqualTo(msgB));
            Assert.That(pq.Take().Item2, Is.EqualTo(msgD));
        }

        /// <summary>
        /// Non-predicted messages share sequence 0, so same-tick ones must keep their arrival order.
        /// </summary>
        [Test]
        public void TestUnsequencedMessagesKeepArrivalOrder()
        {
            var channel = new Mock<INetChannel>().Object;
            var pq = new PriorityQueue<(ulong, MsgEntity)>(new ServerEntityManager.MessageSequenceComparer());
            var msgs = new MsgEntity[64];

            for (var i = 0; i < msgs.Length; i++)
            {
                msgs[i] = new MsgEntity {MsgChannel = channel, Type = EntityMessageType.SystemMessage, SourceTick = new GameTick(5)};
                pq.Add(((ulong) i + 1, msgs[i]));
            }

            foreach (var msg in msgs)
            {
                Assert.That(pq.Take().Item2, Is.EqualTo(msg));
            }
        }

        [Test]
        public void TestSequencedMessagesDoNotMoveBackwardsInTime()
        {
            var state = new ServerEntityManager.SequencedMessageState();
            var channel = new Mock<INetChannel>().Object;
            var function = new KeyFunctionId(0);
            var down = new MsgEntity()
            {
                MsgChannel = channel,
                Type = EntityMessageType.SystemMessage,
                SystemMessage = new FullInputCmdMessage(
                    new GameTick(120),
                    0,
                    function,
                    BoundKeyState.Down,
                    NetCoordinates.Invalid,
                    ScreenCoordinates.Invalid,
                    NetEntity.Invalid),
                SourceTick = new GameTick(120),
                Sequence = 100,
            };
            var up = new MsgEntity()
            {
                MsgChannel = channel,
                Type = EntityMessageType.SystemMessage,
                SystemMessage = new FullInputCmdMessage(
                    new GameTick(115),
                    0,
                    function,
                    BoundKeyState.Up,
                    NetCoordinates.Invalid,
                    ScreenCoordinates.Invalid,
                    NetEntity.Invalid),
                SourceTick = new GameTick(115),
                Sequence = 101,
            };

            Assert.That(state.Queue(down), Is.True);
            Assert.That(state.Queue(up), Is.True);
            Assert.That(up.SourceTick, Is.EqualTo(down.SourceTick));

            var pq = new PriorityQueue<(ulong, MsgEntity)>(new ServerEntityManager.MessageSequenceComparer())
            {
                (1, down),
                (2, up),
            };

            Assert.That(pq.Take().Item2, Is.EqualTo(down));
            Assert.That(pq.Take().Item2, Is.EqualTo(up));
        }

        [Test]
        public void TestSequencedMessagesRejectStaleSequences()
        {
            var state = new ServerEntityManager.SequencedMessageState();

            var first = new MsgEntity() {SourceTick = new GameTick(120), Sequence = 100};
            var duplicate = new MsgEntity() {SourceTick = new GameTick(121), Sequence = 100};
            var alreadyProcessed = new MsgEntity() {SourceTick = new GameTick(122), Sequence = 99};

            Assert.That(state.Queue(first), Is.True);
            Assert.That(state.Queue(duplicate), Is.False);

            var processedState = new ServerEntityManager.SequencedMessageState();
            Assert.That(processedState.MarkProcessed(99), Is.True);
            Assert.That(processedState.MarkProcessed(100), Is.True);
            Assert.That(processedState.Queue(alreadyProcessed), Is.False);
        }

        /// <summary>
        /// Input commands and other sequenced messages arrive on different channels, so the acknowledged sequence
        /// only moves past sequences that have all been processed.
        /// </summary>
        [Test]
        public void TestProcessedSequenceWaitsForGaps()
        {
            var state = new ServerEntityManager.SequencedMessageState();

            Assert.That(state.MarkProcessed(1), Is.True);
            Assert.That(state.MarkProcessed(3), Is.True);
            Assert.That(state.LastProcessedSequence, Is.EqualTo(1));

            // Late arrival of an earlier sequence is still allowed in.
            Assert.That(state.Queue(new MsgEntity {SourceTick = new GameTick(10), Sequence = 2}), Is.True);
            Assert.That(state.MarkProcessed(3), Is.False);

            Assert.That(state.MarkProcessed(2), Is.True);
            Assert.That(state.LastProcessedSequence, Is.EqualTo(3));
            Assert.That(state.MarkProcessed(2), Is.False);
        }

        /// <summary>
        /// A sequence that never arrives can't hold back the acknowledged sequence forever.
        /// </summary>
        [Test]
        public void TestProcessedSequenceGivesUpOnMissingSequence()
        {
            var state = new ServerEntityManager.SequencedMessageState();

            for (var i = 2u; i <= 258; i++)
            {
                Assert.That(state.MarkProcessed(i), Is.True);
            }

            Assert.That(state.LastProcessedSequence, Is.EqualTo(258));
            Assert.That(state.MarkProcessed(1), Is.False);
        }

        [Test]
        public void TestInputCommandsQueueInOrder()
        {
            var state = new ServerEntityManager.SequencedMessageState();
            var tick = new GameTick(10);

            Assert.That(state.QueueInput(0, 1, ref tick), Is.EqualTo(ServerEntityManager.InputQueueResult.Queue));
            Assert.That(state.QueueInput(1, 2, ref tick), Is.EqualTo(ServerEntityManager.InputQueueResult.Queue));

            // The same commands again in the next message are skipped and the new one after them is taken.
            var next = new GameTick(11);
            Assert.That(state.QueueInput(0, 1, ref next), Is.EqualTo(ServerEntityManager.InputQueueResult.Duplicate));
            Assert.That(state.QueueInput(1, 2, ref next), Is.EqualTo(ServerEntityManager.InputQueueResult.Duplicate));
            Assert.That(state.QueueInput(2, 3, ref next), Is.EqualTo(ServerEntityManager.InputQueueResult.Queue));
            Assert.That(state.LastQueuedInputSequence, Is.EqualTo(3));
        }

        [Test]
        public void TestInputCommandsStopAtGap()
        {
            var state = new ServerEntityManager.SequencedMessageState();
            var tick = new GameTick(10);

            Assert.That(state.QueueInput(0, 1, ref tick), Is.EqualTo(ServerEntityManager.InputQueueResult.Queue));

            // The message carrying 2 was lost and this one starts after it.
            Assert.That(state.QueueInput(2, 3, ref tick), Is.EqualTo(ServerEntityManager.InputQueueResult.Stop));
            Assert.That(state.LastQueuedInputSequence, Is.EqualTo(1));

            // If they're out of order then drop em.
            Assert.That(state.QueueInput(1, 1, ref tick), Is.EqualTo(ServerEntityManager.InputQueueResult.Stop));
        }

        [Test]
        public void TestInputCommandsDoNotMoveBackwardsInTime()
        {
            var state = new ServerEntityManager.SequencedMessageState();
            var down = new GameTick(120);
            var up = new GameTick(115);

            Assert.That(state.QueueInput(0, 1, ref down), Is.EqualTo(ServerEntityManager.InputQueueResult.Queue));
            Assert.That(state.QueueInput(1, 2, ref up), Is.EqualTo(ServerEntityManager.InputQueueResult.Queue));
            Assert.That(up, Is.EqualTo(new GameTick(120)));
        }
    }
}
