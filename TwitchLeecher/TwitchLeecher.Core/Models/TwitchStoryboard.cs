using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;

namespace TwitchLeecher.Core.Models
{
    // A VOD's seek-preview sprite sheets: frame i shows second i * Interval, laid out left to right,
    // top to bottom, Cols x Rows frames of Width x Height pixels per image.
    public record TwitchStoryboard(List<Uri> Images, int Interval, int Cols, int Rows, int Width, int Height, int Count)
    {
        // The pictures from the start to the end of a video of this length, empty when there are none.
        // Call it on the UI thread: the cut pictures belong to the thread that makes them. Loading and decoding do not run there.
        public async Task<List<CroppedBitmap>> LoadFramesAsync(TimeSpan length)
        {
            List<CroppedBitmap> frames = new List<CroppedBitmap>();

            if (Interval <= 0 || Cols <= 0 || Rows <= 0)
            {
                return frames;
            }

            Bitmap[] sheets = await Task.Run(() => Task.WhenAll(Images.Select(ImageHelper.LoadFromWeb)));
            int perSheet = Cols * Rows;
            // the storyboard pads to a fixed count; frames past the end of the video are blank
            int count = Math.Min(Count, (int)Math.Ceiling(length.TotalSeconds / Interval));

            for (int i = 0; i < count; i++)
            {
                Bitmap sheet = i / perSheet < sheets.Length ? sheets[i / perSheet] : null;
                int index = i % perSheet;
                PixelRect rect = new PixelRect(index % Cols * Width, index / Cols * Height, Width, Height);

                if (sheet == null || rect.Right > sheet.PixelSize.Width || rect.Bottom > sheet.PixelSize.Height)
                {
                    break;
                }

                frames.Add(new CroppedBitmap(sheet, rect));
            }

            return frames;
        }

        // which of count pictures belongs to a position from 0 (start of the video) to 1 (end)
        public static int FrameIndex(double position, int count) => Math.Clamp((int)(position * count), 0, count - 1);
    }
}
