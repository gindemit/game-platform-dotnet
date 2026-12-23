using System;

namespace GamePlatform.Sync
{
    /// <summary>
    /// Delay before the next sync cycle: the plain interval after success, then doubling with up to 20% jitter while
    /// cycles fail. A server's Retry-After is always honoured. Not thread-safe; one loop owns one instance.
    /// </summary>
    public sealed class SyncRetryBackoff
    {
        private readonly TimeSpan interval;
        private readonly TimeSpan maximum;
        private readonly Func<double> random;
        private int failures;

        /// <param name="interval">Delay after a successful cycle and base of the backoff.</param>
        /// <param name="maximum">Upper bound of the backoff before jitter.</param>
        /// <param name="random">Returns a value from 0 up to 1.</param>
        public SyncRetryBackoff(TimeSpan interval, TimeSpan maximum, Func<double> random)
        {
            if (interval <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(interval));
            if (maximum < interval || maximum > TimeSpan.FromDays(1))
                throw new ArgumentOutOfRangeException(nameof(maximum));
            this.interval = interval;
            this.maximum = maximum;
            this.random = random ?? throw new ArgumentNullException(nameof(random));
        }

        public TimeSpan NextAfterSuccess()
        {
            failures = 0;
            return interval;
        }

        public TimeSpan NextAfterFailure(TimeSpan? retryAfter)
        {
            failures = Math.Min(failures + 1, 21);
            var delay = Delay();
            return retryAfter.HasValue && retryAfter.Value > delay ? retryAfter.Value : delay;
        }

        /// <summary>Repeats the current backoff step after a cycle that neither failed nor made progress.</summary>
        public TimeSpan NextWithoutProgress() => failures == 0 ? interval : Delay();

        private TimeSpan Delay()
        {
            // 2^20 intervals already exceeds the largest allowed maximum for any interval above 82 ms.
            var exponential = interval.TotalMilliseconds * Math.Pow(2, failures - 1);
            return TimeSpan.FromMilliseconds(Math.Min(maximum.TotalMilliseconds, exponential) * (0.8 + 0.4 * random()));
        }
    }
}
