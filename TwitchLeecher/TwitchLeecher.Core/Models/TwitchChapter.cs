using System;
using System.Collections.Generic;

namespace TwitchLeecher.Core.Models
{
    // One stretch of a VOD played in one game; times count from the start of the VOD.
    public record TwitchChapter(TimeSpan Start, TimeSpan End, string Game)
    {
        // Twitch only gives start times: each chapter runs until the next one starts, cut to the part [from, to]
        public static List<TwitchChapter> Split(IList<(TimeSpan Start, string Game)> starts, TimeSpan from, TimeSpan to)
        {
            var chapters = new List<TwitchChapter>();

            for (int i = 0; i < starts.Count; i++)
            {
                TimeSpan start = starts[i].Start < from ? from : starts[i].Start;
                TimeSpan end = i + 1 < starts.Count && starts[i + 1].Start < to ? starts[i + 1].Start : to;

                if (end > start)
                {
                    chapters.Add(new TwitchChapter(start, end, starts[i].Game));
                }
            }

            return chapters;
        }
    }
}
