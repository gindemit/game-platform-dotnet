using System;
using System.Text.RegularExpressions;

namespace GamePlatform.Features.Quests
{
    public sealed class QuestOccurrence
    {
        public QuestOccurrence(string occurrenceKey, string questId, string status, long? expiresAtMilliseconds, string claimState)
        {
            OccurrenceKey = SemanticKey(occurrenceKey, nameof(occurrenceKey));
            QuestId = SemanticKey(questId, nameof(questId));
            if (status != "active" && status != "completed")
                throw new ArgumentException("Invalid quest status.", nameof(status));
            if (claimState != "claimed" && claimState != "unclaimed")
                throw new ArgumentException("Invalid quest claim state.", nameof(claimState));
            if (expiresAtMilliseconds.HasValue && (expiresAtMilliseconds.Value < 0 || expiresAtMilliseconds.Value > 253_402_300_799_999L))
                throw new ArgumentOutOfRangeException(nameof(expiresAtMilliseconds));
            Status = status;
            ExpiresAtMilliseconds = expiresAtMilliseconds;
            ClaimState = claimState;
        }

        public string OccurrenceKey { get; }

        public string QuestId { get; }

        public string Status { get; }

        public long? ExpiresAtMilliseconds { get; }

        public string ClaimState { get; }

        private static string SemanticKey(string value, string name)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 128 ||
                !Regex.IsMatch(value, @"\A[A-Za-z0-9][A-Za-z0-9._:-]*\z", RegexOptions.CultureInvariant))
                throw new ArgumentException("Invalid semantic key.", name);
            return value;
        }
    }
}
