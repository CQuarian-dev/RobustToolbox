// LuaM-start
using System.Reflection;
using Robust.Server.Player;
using Robust.Shared.Player;
// LuaM-end
using Moq;
using NUnit.Framework;
using Robust.Server.GameObjects;
using Robust.Shared.GameObjects;
using Robust.Shared.Network;
using Robust.Shared.Network.Messages;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.IntegrationTests.GameObjects
{
    internal sealed class ServerEntityNetworkManagerTest
    {
        // LuaM-start
        /* LuaCorp - Session readiness regression tests - Reject premature and stale entity messages.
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
            sequences.Add(session.Object, 7);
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
            sequences.Add(session.Object, 0);
            var received = 0;
            manager.ReceivedSystemMessage += (_, _) => received++;

            foreach (var sequence in new uint[] { 13, 4, 0 })
                dispatch(new MsgEntity
                {
                    MsgChannel = channel.Object,
                    Type = EntityMessageType.SystemMessage,
                    Sequence = sequence,
                    SystemMessage = new SessionTestEvent()
                });

            Assert.That(received, Is.EqualTo(6));
            Assert.That(manager.GetLastMessageSequence(session.Object), Is.EqualTo(13));
        }

        private static (ServerEntityManager Manager, Action<MsgEntity> Dispatch, Mock<INetChannel> Channel,
            Mock<ICommonSession> Session, Dictionary<ICommonSession, uint> Sequences)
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
            var sequences = (Dictionary<ICommonSession, uint>) typeof(ServerEntityManager)
                .GetField("_lastProcessedSequencesCmd", flags)!.GetValue(manager)!;
            var dispatch = typeof(ServerEntityManager).GetMethod("DispatchEntityNetworkMessage", flags)!
                .CreateDelegate<Action<MsgEntity>>(manager);
            return (manager, dispatch, channel, session, sequences);
        }

        private sealed class SessionTestEvent : EntityEventArgs;
        // LuaM-end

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
    }
}
