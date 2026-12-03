using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace GamePlatform.Features.Quests
{
    public sealed class QuestListResponse
    {
        public QuestListResponse(int protocolVersion, long serverTimeMilliseconds, IReadOnlyList<QuestOccurrence> quests)
        {
            if (protocolVersion != 1)
                throw new ArgumentOutOfRangeException(nameof(protocolVersion));
            if (serverTimeMilliseconds < 0 || serverTimeMilliseconds > 253_402_300_799_999L)
                throw new ArgumentOutOfRangeException(nameof(serverTimeMilliseconds));
            if (quests == null)
                throw new ArgumentNullException(nameof(quests));
            int count = quests.Count;
            if (count < 0 || count > 64)
                throw new ArgumentException("Invalid quest list.", nameof(quests));
            var snapshot = new QuestOccurrence[count];
            var keys = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < snapshot.Length; i++)
            {
                var quest = quests[i] ?? throw new ArgumentException("Invalid quest list.", nameof(quests));
                if (!keys.Add(quest.OccurrenceKey))
                    throw new ArgumentException("Duplicate occurrence key.", nameof(quests));
                snapshot[i] = quest;
            }
            ProtocolVersion = protocolVersion;
            ServerTimeMilliseconds = serverTimeMilliseconds;
            Quests = new ReadOnlyCollection<QuestOccurrence>(snapshot);
        }

        public int ProtocolVersion { get; }

        public long ServerTimeMilliseconds { get; }

        public IReadOnlyList<QuestOccurrence> Quests { get; }
    }
}
