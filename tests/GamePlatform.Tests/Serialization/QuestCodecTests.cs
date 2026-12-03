using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using GamePlatform.Features.Quests;
using GamePlatform.Transport.Http;
using MessagePack;

namespace GamePlatform.Tests.Serialization
{
    public sealed class QuestCodecTests
    {
        private readonly QuestMessagePackCodec codec = new QuestMessagePackCodec();

        [Fact]
        public void QuestResponseRoundTripsThroughAFixedFixture()
        {
            var bytes = FixtureBytes();

            var response = codec.DecodeResponse(bytes);

            Assert.Equal(1, response.ProtocolVersion);
            Assert.Equal(1_789_555_200_000L, response.ServerTimeMilliseconds);
            Assert.Equal(("test.quest.first-clear", "test.quest.first-clear:occ-1", "active", null, "unclaimed"),
                (response.Quests[0].QuestId, response.Quests[0].OccurrenceKey, response.Quests[0].Status, response.Quests[0].ExpiresAtMilliseconds, response.Quests[0].ClaimState));
            Assert.Equal(("test.quest.daily", "test.quest.daily:2026-12-03", "completed", 1_789_641_600_000L, "claimed"),
                (response.Quests[1].QuestId, response.Quests[1].OccurrenceKey, response.Quests[1].Status, response.Quests[1].ExpiresAtMilliseconds, response.Quests[1].ClaimState));
            Assert.Equal(bytes, codec.EncodeResponse(response));
            Assert.Equal(new byte[] { 0x80 }, codec.EncodeRequest());
        }

        [Fact]
        public void QuestDecoderAcceptsTheBackendCandidateFixture()
        {
            // Backend createCoreV1Codec, candidate schema SHA-256
            // 409ed047cd7c637643f0d7a68a1b74fb880723e32d350c6f962a505d3c1b1c2b.
            const string responseHex =
                "83af70726f746f636f6c56657273696f6ecf0000000000000001aa73657276657254696d65cf0000019207941c00a671756573747392" +
                "85ad6f6363757272656e63654b6579b06461696c792e666c6f776572732e3031a771756573744964ad6461696c792e666c6f77657273" +
                "a6737461747573a6616374697665b56578706972657341744d696c6c697365636f6e6473c0aa636c61696d5374617465a9756e636c61696d6564" +
                "85ad6f6363757272656e63654b6579b06461696c792e666c6f776572732e3032a771756573744964ad6461696c792e666c6f77657273" +
                "a6737461747573a9636f6d706c65746564b56578706972657341744d696c6c697365636f6e6473cf0000019207941c01aa636c61696d5374617465a7636c61696d6564";
            var response = codec.DecodeResponse(Convert.FromHexString(responseHex));

            Assert.Equal(Convert.FromHexString("80"), codec.EncodeRequest());
            Assert.Equal(1, response.ProtocolVersion);
            Assert.Equal(1_726_704_000_000L, response.ServerTimeMilliseconds);
            Assert.Collection(response.Quests,
                first => Assert.Equal(("daily.flowers.01", "daily.flowers", "active", (long?)null, "unclaimed"),
                    (first.OccurrenceKey, first.QuestId, first.Status, first.ExpiresAtMilliseconds, first.ClaimState)),
                second => Assert.Equal(("daily.flowers.02", "daily.flowers", "completed", (long?)1_726_704_000_001L, "claimed"),
                    (second.OccurrenceKey, second.QuestId, second.Status, second.ExpiresAtMilliseconds, second.ClaimState)));
        }

        [Fact]
        public void QuestResponseRejectsTrailingAndDuplicateFields()
        {
            Assert.Throws<FormatException>(() => codec.DecodeResponse(WithTrailingInput()));
            Assert.Throws<FormatException>(() => codec.DecodeResponse(DuplicateFieldFixture()));
        }

        [Fact]
        public void QuestResponseModelRejectsDuplicateOccurrenceKeys()
        {
            var quest = new QuestOccurrence("test.quest.first-clear:occ-1", "test.quest.first-clear", "active", null, "unclaimed");

            Assert.Throws<ArgumentException>(() => new QuestListResponse(1, 1_789_555_200_000L, new[] { quest, quest }));
        }

        [Fact]
        public void QuestResponseCopiesTheSameEntriesItValidates()
        {
            var quest = new QuestOccurrence("daily:1", "daily", "active", null, "unclaimed");
            var source = new SingleReadList(quest);
            var response = new QuestListResponse(1, 0, source);
            Assert.Same(quest, Assert.Single(response.Quests));
            Assert.Equal(1, source.Reads);
            Assert.Throws<ArgumentException>(() => new QuestListResponse(1, 0, new QuestOccurrence[] { null! }));
        }

        [Fact]
        public void QuestDecoderAcceptsTheMaximumArrayAndTimestamp()
        {
            var response = codec.DecodeResponse(BoundedFixture(64, 1, 253_402_300_799_999L, "daily", 253_402_300_799_999L));
            Assert.Equal(64, response.Quests.Count);
            Assert.Equal(253_402_300_799_999L, response.ServerTimeMilliseconds);
            Assert.Equal(253_402_300_799_999L, response.Quests[63].ExpiresAtMilliseconds);
        }

        [Theory]
        [InlineData(65, 1, 0L, "daily", null, typeof(FormatException))]
        [InlineData(1, 2, 0L, "daily", null, typeof(ArgumentOutOfRangeException))]
        [InlineData(1, 1, -1L, "daily", null, typeof(FormatException))]
        [InlineData(1, 1, 253_402_300_800_000L, "daily", null, typeof(FormatException))]
        [InlineData(1, 1, 0L, "daily", -1L, typeof(FormatException))]
        [InlineData(1, 1, 0L, "daily", 253_402_300_800_000L, typeof(FormatException))]
        [InlineData(1, 1, 0L, "daily\n", null, typeof(ArgumentException))]
        public void QuestDecoderRejectsOutOfContractValues(int count, int version, long now, string questId, long? expiry, Type error)
        {
            Assert.Throws(error, () => codec.DecodeResponse(BoundedFixture(count, version, now, questId, expiry)));
        }

        [Theory]
        [InlineData("daily:1\n", "daily")]
        [InlineData("daily:1", "daily\n")]
        public void QuestOccurrenceRequiresBothKeysToMatchCompletely(string key, string id)
        {
            Assert.Throws<ArgumentException>(() => new QuestOccurrence(key, id, "active", null, "unclaimed"));
        }

        [Fact]
        public void QuestDecoderRejectsDuplicateOccurrencesOnTheWire()
        {
            Assert.Throws<FormatException>(() => codec.DecodeResponse(BoundedFixture(2, 1, 0, "daily", null, duplicate: true)));
        }

        private static byte[] BoundedFixture(int count, int version, long now, string questId, long? expiry, bool duplicate = false)
        {
            var buffer = new ArrayBufferWriter<byte>();
            var writer = new MessagePackWriter(buffer);
            writer.WriteMapHeader(3);
            writer.WriteString(Encoding.UTF8.GetBytes("protocolVersion"));
            writer.WriteInt64(version);
            writer.WriteString(Encoding.UTF8.GetBytes("serverTime"));
            writer.WriteInt64(now);
            writer.WriteString(Encoding.UTF8.GetBytes("quests"));
            writer.WriteArrayHeader(count);
            for (int i = 0; i < count; i++)
                WriteQuest(ref writer, "daily:" + (duplicate ? 0 : i), questId, "active", expiry, "unclaimed");
            writer.Flush();
            return buffer.WrittenSpan.ToArray();
        }

        private static byte[] FixtureBytes()
        {
            var buffer = new ArrayBufferWriter<byte>();
            var writer = new MessagePackWriter(buffer);
            writer.WriteMapHeader(3);
            writer.WriteString(Encoding.UTF8.GetBytes("protocolVersion"));
            writer.WriteInt32(1);
            writer.WriteString(Encoding.UTF8.GetBytes("serverTime"));
            writer.WriteInt64(1_789_555_200_000L);
            writer.WriteString(Encoding.UTF8.GetBytes("quests"));
            writer.WriteArrayHeader(2);
            WriteQuest(ref writer, "test.quest.first-clear:occ-1", "test.quest.first-clear", "active", null, "unclaimed");
            WriteQuest(ref writer, "test.quest.daily:2026-12-03", "test.quest.daily", "completed", 1_789_641_600_000L, "claimed");
            writer.Flush();
            return buffer.WrittenSpan.ToArray();
        }

        private static byte[] WithTrailingInput()
        {
            var bytes = FixtureBytes();
            var result = new byte[bytes.Length + 1];
            Buffer.BlockCopy(bytes, 0, result, 0, bytes.Length);
            result[^1] = 0xc0;
            return result;
        }

        private static byte[] DuplicateFieldFixture()
        {
            var buffer = new ArrayBufferWriter<byte>();
            var writer = new MessagePackWriter(buffer);
            writer.WriteMapHeader(3);
            writer.WriteString(Encoding.UTF8.GetBytes("protocolVersion"));
            writer.WriteInt32(1);
            writer.WriteString(Encoding.UTF8.GetBytes("protocolVersion"));
            writer.WriteInt32(1);
            writer.WriteString(Encoding.UTF8.GetBytes("quests"));
            writer.WriteArrayHeader(0);
            writer.Flush();
            return buffer.WrittenSpan.ToArray();
        }

        private static void WriteQuest(ref MessagePackWriter writer, string occurrenceKey, string questId, string status, long? expiresAtMilliseconds, string claimState)
        {
            writer.WriteMapHeader(5);
            writer.WriteString(Encoding.UTF8.GetBytes("occurrenceKey"));
            writer.WriteString(Encoding.UTF8.GetBytes(occurrenceKey));
            writer.WriteString(Encoding.UTF8.GetBytes("questId"));
            writer.WriteString(Encoding.UTF8.GetBytes(questId));
            writer.WriteString(Encoding.UTF8.GetBytes("status"));
            writer.WriteString(Encoding.UTF8.GetBytes(status));
            writer.WriteString(Encoding.UTF8.GetBytes("expiresAtMilliseconds"));
            if (expiresAtMilliseconds.HasValue)
                writer.WriteInt64(expiresAtMilliseconds.Value);
            else
                writer.WriteNil();
            writer.WriteString(Encoding.UTF8.GetBytes("claimState"));
            writer.WriteString(Encoding.UTF8.GetBytes(claimState));
        }

        private sealed class SingleReadList : IReadOnlyList<QuestOccurrence>
        {
            private readonly QuestOccurrence quest;

            public SingleReadList(QuestOccurrence quest) => this.quest = quest;

            public int Count => 1;
            public int Reads { get; private set; }
            public QuestOccurrence this[int index] => ++Reads == 1 ? quest : null!;

            public IEnumerator<QuestOccurrence> GetEnumerator()
            {
                yield return this[0];
            }

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }
    }
}
