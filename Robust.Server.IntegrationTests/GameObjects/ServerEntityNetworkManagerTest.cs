// SCM-start
using System.Reflection;
using Robust.Server.Player;
using Robust.Shared.Player;
// SCM-end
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
    internal sealed class ServerEntityNetworkManagerTest
    {
        // SCM-start
        /* SCM - Session readiness regression tests - Reject premature and stale entity messages.
        This code is licensed under AGPLv3. See AGPLv3.txt */
        [TestCase(false, 0u)]
        [TestCase(false, 1u)]
        [TestCase(true, 0u)]
        [TestCase(true, 1u)]
        public void MissingOrUnreadySessionMessagesAreDropped(bool hasSession, uint sequence)
        {
            var (manager, dispatch, channel, session, sequences) = CreateMessageDispatcher(hasSession);
            var received = 0;
            manager.ReceivedSystemMessage += (_, _) => received++;

            Assert.DoesNotThrow(() =>
            {
                for (var i = 0; i < 16; i++)
                    dispatch(new MsgEntity
                    {
                        MsgChannel = channel.Object,
                        Type = EntityMessageType.SystemMessage,
                        Sequence = sequence,
                        SystemMessage = new SessionTestEvent()
                    });
            });

            Assert.That(received, Is.Zero);
            Assert.That(sequences, Is.Empty);
            Assert.That(manager.GetLastMessageSequence(session.Object), Is.Zero);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void DisconnectedOrReplacedChannelMessagesAreDropped(bool replaced)
        {
            var (manager, dispatch, channel, session, sequences) = CreateMessageDispatcher();
            sequences.Add(session.Object, new() { LastProcessedSequence = 7 });
            if (replaced)
                session.SetupGet(s => s.Channel).Returns(new Mock<INetChannel>().Object);
            else
                channel.SetupGet(c => c.IsConnected).Returns(false);
            var received = 0;
            manager.ReceivedSystemMessage += (_, _) => received++;

            Assert.DoesNotThrow(() => dispatch(new MsgEntity
            {
                MsgChannel = channel.Object,
                Type = EntityMessageType.SystemMessage,
                Sequence = 8,
                SystemMessage = new SessionTestEvent()
            }));

            Assert.That(received, Is.Zero);
            Assert.That(manager.GetLastMessageSequence(session.Object), Is.EqualTo(7));
        }

        [Test]
        public void ReadySessionMessagesAreDispatchedAndSequenceDoesNotRegress()
        {
            var (manager, dispatch, channel, session, sequences) = CreateMessageDispatcher();
            sequences.Add(session.Object, default);
            var received = 0;
            manager.ReceivedSystemMessage += (_, _) => received++;

            foreach (var sequence in new uint[] { 2, 1, 1, 0 })
                dispatch(new MsgEntity
                {
                    MsgChannel = channel.Object,
                    Type = EntityMessageType.SystemMessage,
                    Sequence = sequence,
                    SystemMessage = new SessionTestEvent()
                });

            Assert.That(received, Is.EqualTo(6));
            Assert.That(manager.GetLastMessageSequence(session.Object), Is.EqualTo(2));
        }

        private static (ServerEntityManager Manager, Action<MsgEntity> Dispatch, Mock<INetChannel> Channel,
            Mock<ICommonSession> Session, Dictionary<ICommonSession, ServerEntityManager.SequencedMessageState> Sequences)
            CreateMessageDispatcher(bool hasSession = true)
        {
            var channel = new Mock<INetChannel>();
            channel.SetupGet(c => c.IsConnected).Returns(true);
            var session = new Mock<ICommonSession>();
            session.SetupGet(s => s.Channel).Returns(channel.Object);
            var players = new Mock<IPlayerManager>();
            ICommonSession? resolved = hasSession ? session.Object : null;
            players.Setup(p => p.TryGetSessionByChannel(channel.Object, out resolved)).Returns(hasSession);
            var manager = new ServerEntityManager();
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            typeof(ServerEntityManager).GetField("_playerManager", flags)!.SetValue(manager, players.Object);
            var sequences = (Dictionary<ICommonSession, ServerEntityManager.SequencedMessageState>) typeof(ServerEntityManager)
                .GetField("_sequencedMessageStates", flags)!.GetValue(manager)!;
            var dispatch = typeof(ServerEntityManager).GetMethod("DispatchEntityNetworkMessage", flags)!
                .CreateDelegate<Action<MsgEntity>>(manager);
            return (manager, dispatch, channel, session, sequences);
        }

        private sealed class SessionTestEvent : EntityEventArgs;
        // SCM-end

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
