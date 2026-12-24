using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace TwitchLeecher.Services.Services
{
    // Closed captions that streamers send inside the picture data (CEA-608, first channel): Twitch has no subtitle file.
    internal static class Captions
    {
        private const int TS_PACKET = 188;

        // The times in the stream are this much later than in the video, so that they are never below zero.
        public const int OFFSET_SECONDS = 60;

        // A cue is at most two lines, and its words don't take longer than this to say.
        private const int MAX_LINE_CHARS = 42;
        private const int MAX_CUE_SECONDS = 6;
        private const int MAX_WORD_GAP_SECONDS = 3;

        // More words than fit on a caption screen, so everything that can still be on it is compared.
        private const int SCREEN_WORDS = 60;

        private static readonly Regex _cueRegex = new Regex(
            @"^\d+\r?\n(\d+):(\d\d):(\d\d),(\d{3}) --> (\d+):(\d\d):(\d\d),(\d{3})[^\n]*\n", RegexOptions.Multiline);

        #region Reading

        // Reads an MPEG-TS stream with one video track and writes its caption bytes as a Scenarist (.scc) file, which
        // ffmpeg can turn into text. Reading only these bytes is about 50 times faster than decoding the picture.
        public static bool WriteScc(Stream ts, TextWriter scc, bool hevc)
        {
            scc.Write("Scenarist_SCC V1.0\n");

            // frames arrive in decoding order, captions belong in display order
            PriorityQueue<(long Pts, string Pairs), long> frames = new PriorityQueue<(long, string), long>();
            MemoryStream pes = new MemoryStream();
            byte[] packet = new byte[TS_PACKET];
            bool any = false;

            void WriteFrame()
            {
                (long pts, string pairs) = frames.Dequeue();
                long frame = Math.Max(0, pts - OFFSET_SECONDS * 90000) * 30 / 90000;
                scc.Write(string.Format(CultureInfo.InvariantCulture, "\n{0:00}:{1:00}:{2:00}:{3:00}\t{4}\n",
                    frame / 108000, frame / 1800 % 60, frame / 30 % 60, frame % 30, pairs));
                any = true;
            }

            void EndPes()
            {
                ReadOnlySpan<byte> data = pes.GetBuffer().AsSpan(0, (int)pes.Length);

                if (data.Length > 14 && (data[7] & 0x80) != 0)
                {
                    long pts = (long)(data[9] & 0x0E) << 29 | (long)data[10] << 22 | (long)(data[11] & 0xFE) << 14 |
                               (long)data[12] << 7 | (long)data[13] >> 1;
                    int start = 9 + data[8];
                    string pairs = start < data.Length ? ReadPairs(data[start..], hevc) : "";

                    if (pairs.Length > 0)
                    {
                        frames.Enqueue((pts, pairs), pts);
                    }

                    if (frames.Count > 32)
                    {
                        WriteFrame();
                    }
                }

                pes.SetLength(0);
            }

            while (ts.ReadAtLeast(packet, TS_PACKET, false) == TS_PACKET)
            {
                if (packet[0] != 0x47)
                {
                    throw new InvalidDataException("The caption data could not be read.");
                }

                int offset = (packet[3] & 0x20) != 0 ? 5 + packet[4] : 4;

                if ((packet[3] & 0x10) == 0 || offset >= TS_PACKET)
                {
                    continue;
                }

                if ((packet[1] & 0x40) != 0)
                {
                    EndPes();

                    // tables also start here; only video packets have a 00 00 01 Ex start
                    if (offset + 4 > TS_PACKET || packet[offset] != 0 || packet[offset + 1] != 0 ||
                        packet[offset + 2] != 1 || (packet[offset + 3] & 0xF0) != 0xE0)
                    {
                        continue;
                    }
                }
                else if (pes.Length == 0)
                {
                    continue;
                }

                pes.Write(packet, offset, TS_PACKET - offset);
            }

            EndPes();

            while (frames.Count > 0)
            {
                WriteFrame();
            }

            return any;
        }

        // The caption byte pairs of one frame, as hex words ("9420 c8e9"); empty when it has none.
        private static string ReadPairs(ReadOnlySpan<byte> frame, bool hevc)
        {
            StringBuilder pairs = new StringBuilder();
            ReadOnlySpan<byte> startCode = new byte[] { 0, 0, 1 };
            int next = frame.IndexOf(startCode);

            while (next >= 0)
            {
                frame = frame[(next + 3)..];
                next = frame.IndexOf(startCode);
                ReadOnlySpan<byte> nal = next < 0 ? frame : frame[..next];
                int header = hevc ? 2 : 1;

                if (nal.Length > header && (hevc ? (nal[0] >> 1 & 0x3F) == 39 : (nal[0] & 0x1F) == 6))
                {
                    ReadSei(Unescape(nal[header..]), pairs);
                }
            }

            return pairs.ToString();
        }

        // 00 00 03 in the stream stands for 00 00
        private static ReadOnlySpan<byte> Unescape(ReadOnlySpan<byte> data)
        {
            byte[] result = new byte[data.Length];
            int length = 0, zeros = 0;

            foreach (byte b in data)
            {
                if (zeros >= 2 && b == 3)
                {
                    zeros = 0;
                    continue;
                }

                zeros = b == 0 ? zeros + 1 : 0;
                result[length++] = b;
            }

            return result.AsSpan(0, length);
        }

        private static void ReadSei(ReadOnlySpan<byte> sei, StringBuilder pairs)
        {
            while (sei.Length > 2)
            {
                int type = ReadSeiNumber(ref sei);
                int size = ReadSeiNumber(ref sei);

                if (size > sei.Length)
                {
                    return;
                }

                ReadOnlySpan<byte> payload = sei[..size];
                sei = sei[size..];

                // registered user data, United States, ATSC "GA94", caption data
                if (type != 4 || size < 10 || !payload.StartsWith(new byte[] { 0xB5, 0, 0x31, 0x47, 0x41, 0x39, 0x34, 3 }))
                {
                    continue;
                }

                int count = payload[8] & 0x1F;

                for (int i = 10; count > 0 && i + 3 <= size; i += 3, count--)
                {
                    // valid, first field, and not just padding (80 80)
                    if ((payload[i] & 0x07) == 4 && ((payload[i + 1] | payload[i + 2]) & 0x7F) != 0)
                    {
                        pairs.Append(pairs.Length > 0 ? " " : "").Append(Convert.ToHexStringLower(payload.Slice(i + 1, 2)));
                    }
                }
            }
        }

        private static int ReadSeiNumber(ref ReadOnlySpan<byte> sei)
        {
            int value = 0;

            while (sei.Length > 0)
            {
                byte b = sei[0];
                sei = sei[1..];
                value += b;

                if (b != 0xFF)
                {
                    break;
                }
            }

            return value;
        }

        #endregion Reading

        #region Tidying

        private sealed class Word
        {
            public string Text;
            public TimeSpan Start;
            public TimeSpan End;

            // the screen it came with had nothing in common with the one before
            public bool StartsBlock;
        }

        // Live captions show the whole caption screen again for every new word. This puts the words into one text, each once,
        // and cuts that into normal subtitles that end with the video. Returns null when there is no text.
        public static string Tidy(string srt, TimeSpan length)
        {
            List<Word> words = new List<Word>();
            string[] shown = Array.Empty<string>();
            TimeSpan shownSince = TimeSpan.Zero, shownUntil = TimeSpan.Zero;

            foreach ((TimeSpan start, TimeSpan end, string text) in ParseCues(srt))
            {
                string[] screen = text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);

                if (screen.Length == 0)
                {
                    continue;
                }

                // after a pause the same text is usually a new caption
                bool afterPause = start - shownUntil > TimeSpan.FromSeconds(1);
                shownUntil = end;

                // the words that are gone for a moment come back, or the next screen corrects them
                if (!afterPause && screen.Length < shown.Length && screen.SequenceEqual(shown.Take(screen.Length)))
                {
                    continue;
                }

                int count = words.Count;
                AddScreen(words, screen, start, end, afterPause);

                // a first guess that was replaced at once by something else
                if (!afterPause && start - shownSince < TimeSpan.FromSeconds(0.5) && words.Count == count + screen.Length &&
                    count >= shown.Length && count > 0 && words[count].StartsBlock && words[count - shown.Length].StartsBlock)
                {
                    words.RemoveRange(count - shown.Length, shown.Length);
                }

                shown = screen;
                shownSince = start;
            }

            words.RemoveAll(w => w.Start >= length);
            return words.Count == 0 ? null : WriteCues(words, length);
        }

        private static IEnumerable<(TimeSpan Start, TimeSpan End, string Text)> ParseCues(string srt)
        {
            MatchCollection matches = _cueRegex.Matches(srt);

            for (int i = 0; i < matches.Count; i++)
            {
                Match m = matches[i];
                int textStart = m.Index + m.Length;
                int textEnd = i + 1 < matches.Count ? matches[i + 1].Index : srt.Length;
                int[] n = Enumerable.Range(1, 8).Select(g => int.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture)).ToArray();
                TimeSpan start = new TimeSpan(0, n[0], n[1], n[2], n[3]);
                TimeSpan end = new TimeSpan(0, n[4], n[5], n[6], n[7]);

                // two screens at the same moment come as one cue; {\an7} starts each of them
                foreach (string screen in srt[textStart..textEnd].Split(@"{\an7}"))
                {
                    string text = Regex.Replace(screen, @"</?(font|i|b|u)\b[^>]*>|\{\\[^}]*\}", "");
                    yield return (start, end, Regex.Replace(text, @"(?<=\w)‘(?=\w)", "'"));
                }
            }
        }

        // Finds where the screen fits onto the end of the text so far. From there on the screen wins: it can correct words
        // that were already shown, and it brings the new ones.
        private static void AddScreen(List<Word> words, string[] screen, TimeSpan start, TimeSpan end,
            bool afterPause)
        {
            int first = Math.Max(0, words.Count - SCREEN_WORDS);
            int n = words.Count - first, m = screen.Length;

            // Alignment of words[first + i ..] with screen[.. j]: a match counts 1, a changed, extra or missing word -1.
            // It may begin at any word, and must use up all words; the rest of the screen is new.
            int[,] score = new int[n + 1, m + 1];

            for (int j = 1; j <= m; j++)
            {
                score[0, j] = -j;
            }

            for (int i = 1; i <= n; i++)
            {
                for (int j = 1; j <= m; j++)
                {
                    score[i, j] = Math.Max(score[i - 1, j - 1] + (Same(words[first + i - 1], screen[j - 1]) ? 1 : -1),
                        Math.Max(score[i - 1, j], score[i, j - 1]) - 1);
                }
            }

            int used = Enumerable.Range(0, m + 1).MaxBy(j => score[n, j]);
            int best = score[n, used];

            // walk back to see which words are the same, so they keep their times
            Word[] old = new Word[m];
            int row = n, col = used, matches = 0;

            while (row > 0 && col > 0)
            {
                bool same = Same(words[first + row - 1], screen[col - 1]);

                if (score[row, col] == score[row - 1, col - 1] + (same ? 1 : -1))
                {
                    row--;
                    col--;

                    if (same)
                    {
                        old[col] = words[first + row];
                        matches++;
                    }
                }
                else if (score[row, col] == score[row - 1, col] - 1)
                {
                    row--;
                }
                else
                {
                    col--;
                }
            }

            // a plain continuation is certain; with changed words a chance likeness ("one of the ...") must not eat text
            // after a pause only a longer piece that goes on with new words is the same text
            bool fits = best > 0 && (best == matches || best >= 3) && (!afterPause || best >= 4 && used < m);

            if (fits)
            {
                words.RemoveRange(first + row, n - row);
            }
            else
            {
                old = new Word[m];
            }

            int added = words.Count;

            for (int j = 0; j < m; j++)
            {
                words.Add(new Word
                {
                    Text = screen[j],
                    Start = old[j]?.Start ?? start,
                    End = end,
                    StartsBlock = old[j]?.StartsBlock ?? (!fits && j == 0)
                });
            }

            // a corrected word stands among older ones, so it can't start after them
            for (int j = words.Count - 2; j >= added; j--)
            {
                if (words[j].Start > words[j + 1].Start)
                {
                    words[j].Start = words[j + 1].Start;
                }
            }
        }

        private static bool Same(Word word, string text) =>
            string.Equals(word.Text, text, StringComparison.OrdinalIgnoreCase);

        private static string WriteCues(List<Word> words, TimeSpan length)
        {
            List<List<Word>> cues = new List<List<Word>>();

            foreach (Word word in words)
            {
                List<Word> cue = cues.LastOrDefault();

                if (cue == null || word.StartsBlock || word.Start - cue[^1].Start > TimeSpan.FromSeconds(MAX_WORD_GAP_SECONDS) ||
                    // words that came together stay together: they have only one start time
                    word.Start > cue[^1].Start && (word.Start - cue[0].Start > TimeSpan.FromSeconds(MAX_CUE_SECONDS) ||
                                                   Wrap(cue.Append(word)).Count(c => c == '\n') > 1))
                {
                    cues.Add(cue = new List<Word>());
                }

                cue.Add(word);
            }

            StringBuilder srt = new StringBuilder();

            for (int i = 0; i < cues.Count; i++)
            {
                TimeSpan start = cues[i][0].Start;
                Word last = cues[i][^1];

                // the caption screen can stay up long after the last word
                TimeSpan end = Min(last.End, last.Start + TimeSpan.FromSeconds(MAX_CUE_SECONDS));
                end = end < start + TimeSpan.FromSeconds(1) ? start + TimeSpan.FromSeconds(1) : end;

                if (i + 1 < cues.Count && cues[i + 1][0].Start > start)
                {
                    end = Min(end, cues[i + 1][0].Start);
                }

                end = Min(end, length);
                srt.Append(i + 1).Append('\n').Append(Time(start)).Append(" --> ").Append(Time(end)).Append('\n')
                    .Append(Wrap(cues[i])).Append("\n\n");
            }

            return srt.ToString();
        }

        private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

        private static string Time(TimeSpan t) =>
            ((int)t.TotalHours).ToString("00", CultureInfo.InvariantCulture) + t.ToString(@"\:mm\:ss\,fff", CultureInfo.InvariantCulture);

        private static string Wrap(IEnumerable<Word> words)
        {
            StringBuilder result = new StringBuilder();
            int line = 0;

            foreach (string word in words.Select(w => w.Text))
            {
                if (line > 0)
                {
                    bool wrap = line + 1 + word.Length > MAX_LINE_CHARS;
                    result.Append(wrap ? '\n' : ' ');
                    line = wrap ? 0 : line + 1;
                }

                result.Append(word);
                line += word.Length;
            }

            return result.ToString();
        }

        #endregion Tidying
    }
}
