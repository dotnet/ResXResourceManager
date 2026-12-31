namespace ResXManager.Translators;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Limits the number of characters sent per minute. Keep one instance per translator, so the limit also holds across sessions.
/// </summary>
public sealed class CharacterThrottle(Func<TimeSpan, CancellationToken, Task> delay, Func<DateTime>? clock = null)
{
    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.UtcNow);
    private readonly List<(DateTime Expires, int Characters)> _sent = [];

    /// <summary>Waits until the characters may be sent. A limit of zero or less means unlimited.</summary>
    public async Task WaitAsync(int characters, int maxCharactersPerMinute, CancellationToken cancellationToken)
    {
        if (maxCharactersPerMinute <= 0)
            return;

        while (true)
        {
            TimeSpan waitTime;

            lock (_sent)
            {
                var now = _clock();
                _sent.RemoveAll(item => item.Expires <= now);

                if (_sent.Count == 0 || _sent.Sum(item => item.Characters) + characters <= maxCharactersPerMinute)
                {
                    // A single text larger than the limit can't be split, so it blocks proportionally longer.
                    var minutes = Math.Max(1.0, (double)characters / maxCharactersPerMinute);
                    _sent.Add((now.AddMinutes(minutes), characters));
                    return;
                }

                waitTime = _sent.Min(item => item.Expires) - now;
            }

            // Round up, timers may fire slightly early.
            await delay(TimeSpan.FromMilliseconds(Math.Ceiling(waitTime.TotalMilliseconds) + 1), cancellationToken).ConfigureAwait(false);
        }
    }
}
