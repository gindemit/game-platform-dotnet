using System.Buffers;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Text;
using GamePlatform.Features.Quests;
using MessagePack;

namespace GamePlatform.Transport.Http
{
    internal sealed class QuestMessagePackCodec
    {
        public byte[] EncodeRequest() => new byte[] { 0x80 };

        public byte[] EncodeResponse(QuestListResponse value)
        {
            if (value == null)
                throw new ArgumentNullException(nameof(value));
            var buffer = new ArrayBufferWriter<byte>();
            var writer = new MessagePackWriter(buffer);
            writer.WriteMapHeader(3);
            writer.WriteString(Encoding.UTF8.GetBytes("protocolVersion"));
            writer.WriteInt32(value.ProtocolVersion);
            writer.WriteString(Encoding.UTF8.GetBytes("serverTime"));
            writer.WriteInt64(value.ServerTimeMilliseconds);
            writer.WriteString(Encoding.UTF8.GetBytes("quests"));
            writer.WriteArrayHeader(value.Quests.Count);
            foreach (var quest in value.Quests)
            {
                writer.WriteMapHeader(5);
                writer.WriteString(Encoding.UTF8.GetBytes("occurrenceKey"));
                writer.WriteString(Encoding.UTF8.GetBytes(quest.OccurrenceKey));
                writer.WriteString(Encoding.UTF8.GetBytes("questId"));
                writer.WriteString(Encoding.UTF8.GetBytes(quest.QuestId));
                writer.WriteString(Encoding.UTF8.GetBytes("status"));
                writer.WriteString(Encoding.UTF8.GetBytes(quest.Status));
                writer.WriteString(Encoding.UTF8.GetBytes("expiresAtMilliseconds"));
                if (quest.ExpiresAtMilliseconds.HasValue)
                    writer.WriteInt64(quest.ExpiresAtMilliseconds.Value);
                else
                    writer.WriteNil();
                writer.WriteString(Encoding.UTF8.GetBytes("claimState"));
                writer.WriteString(Encoding.UTF8.GetBytes(quest.ClaimState));
            }
            writer.Flush();
            return buffer.WrittenSpan.ToArray();
        }

        public QuestListResponse DecodeResponse(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0 || bytes.Length > 262144)
                throw new FormatException();
            var reader = new MessagePackReader(new ReadOnlyMemory<byte>(bytes));
            if (reader.ReadMapHeader() != 3)
                throw new FormatException();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int protocolVersion = 0;
            long serverTime = 0;
            IReadOnlyList<QuestOccurrence>? quests = null;
            for (int i = 0; i < 3; i++)
            {
                string key = reader.ReadString() ?? throw new FormatException();
                if (!seen.Add(key))
                    throw new FormatException();
                switch (key)
                {
                    case "protocolVersion":
                        protocolVersion = reader.ReadInt32();
                        break;
                    case "serverTime":
                        serverTime = ReadTimestamp(ref reader);
                        break;
                    case "quests":
                        quests = ReadQuests(ref reader);
                        break;
                    default:
                        throw new FormatException();
                }
            }
            if (!reader.End || quests == null)
                throw new FormatException();
            return new QuestListResponse(protocolVersion, serverTime, quests);
        }

        private static IReadOnlyList<QuestOccurrence> ReadQuests(ref MessagePackReader reader)
        {
            int count = reader.ReadArrayHeader();
            if (count < 0 || count > 64)
                throw new FormatException();
            var quests = new List<QuestOccurrence>(count);
            var occurrenceKeys = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < count; i++)
            {
                if (reader.ReadMapHeader() != 5)
                    throw new FormatException();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                string? occurrenceKey = null;
                string? questId = null;
                string? status = null;
                string? claimState = null;
                long? expiresAtMilliseconds = null;
                for (int j = 0; j < 5; j++)
                {
                    string key = reader.ReadString() ?? throw new FormatException();
                    if (!seen.Add(key))
                        throw new FormatException();
                    switch (key)
                    {
                        case "occurrenceKey":
                            occurrenceKey = reader.ReadString();
                            break;
                        case "questId":
                            questId = reader.ReadString();
                            break;
                        case "status":
                            status = reader.ReadString();
                            break;
                        case "expiresAtMilliseconds":
                            expiresAtMilliseconds = reader.TryReadNil() ? null : ReadTimestamp(ref reader);
                            break;
                        case "claimState":
                            claimState = reader.ReadString();
                            break;
                        default:
                            throw new FormatException();
                    }
                }
                if (occurrenceKey == null || questId == null || status == null || claimState == null)
                    throw new FormatException();
                if (!occurrenceKeys.Add(occurrenceKey))
                    throw new FormatException();
                quests.Add(new QuestOccurrence(occurrenceKey, questId, status, expiresAtMilliseconds, claimState));
            }
            return new ReadOnlyCollection<QuestOccurrence>(quests);
        }

        private static long ReadTimestamp(ref MessagePackReader reader)
        {
            long value = reader.ReadInt64();
            if (value < 0 || value > 253_402_300_799_999L)
                throw new FormatException();
            return value;
        }
    }
}
