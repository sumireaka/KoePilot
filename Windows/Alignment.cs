using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Foundation;
using Windows.Storage.Streams;
using Windows.Media.Ocr;
using Point = System.Windows.Point;
using Rect = System.Windows.Rect;

namespace KoePilot.Windows
{
    // Match text in the same JPEG the model saw, never a later or larger capture.
    internal static class Alignment
    {
        static string Fold(string value)
        {
            return System.Text.RegularExpressions.Regex.Replace((value??"").Normalize(System.Text.NormalizationForm.FormKC),
                @"\s+","").ToLowerInvariant();
        }

        internal sealed class Word { internal string Text; internal Rect Bounds; }
        static readonly SemaphoreSlim worker = new SemaphoreSlim(1, 1);
        internal static Task<List<Word>> Start(byte[] jpeg, CancellationToken token)
        {
            if (jpeg == null || !worker.Wait(0)) return null;
            return Task.Run(async delegate {
                try { return await Read(jpeg, token).ConfigureAwait(false); }
                catch (Exception) { return null; } // Optional system language pack.
                finally { worker.Release(); }
            });
        }

        static async Task<T> Finish<T>(IAsyncOperation<T> operation, CancellationToken token)
        {
            var info = (IAsyncInfo)operation;
            try
            {
                while (info.Status == AsyncStatus.Started)
                {
                    if (token.IsCancellationRequested) { info.Cancel(); token.ThrowIfCancellationRequested(); }
                    await Task.Delay(5).ConfigureAwait(false);
                }
                return operation.GetResults();
            }
            finally { info.Close(); }
        }

        internal static async Task<List<Word>> Read(byte[] jpeg, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var engine = OcrEngine.TryCreateFromUserProfileLanguages();
            if (engine == null) return null;
            using (var stream = new InMemoryRandomAccessStream())
            {
                using (var writer = new DataWriter(stream))
                {
                    writer.WriteBytes(jpeg);
                    await Finish<uint>(writer.StoreAsync(), token).ConfigureAwait(false);
                    writer.DetachStream();
                }
                stream.Seek(0);
                var decoder = await Finish<BitmapDecoder>(BitmapDecoder.CreateAsync(stream), token).ConfigureAwait(false);
                using (var bitmap = await Finish<SoftwareBitmap>(decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied), token).ConfigureAwait(false))
                {
                    var result = await Finish<OcrResult>(engine.RecognizeAsync(bitmap), token).ConfigureAwait(false);
                    var words = new List<Word>();
                    foreach (var line in result.Lines)
                    {
                        var row = new List<Word>();
                        foreach (var word in line.Words)
                        {
                            var r = word.BoundingRect;
                            row.Add(new Word { Text = Fold(word.Text), Bounds = new Rect(r.X,r.Y,r.Width,r.Height) });
                        }
                        if (row.Count > 1)
                        {
                            Rect r = row[0].Bounds;
                            foreach (var word in row) r.Union(word.Bounds);
                            words.Add(new Word { Text = Fold(line.Text), Bounds = r });
                        }
                        words.AddRange(row);
                    }
                    return words;
                }
            }
        }

        internal static bool Adjust(DesktopFrame frame, AgentAction action, List<Word> words)
        {
            if (words == null || action.Kind != "click" || frame.Width <= 0 || frame.Height <= 0) return false;
            string key = Fold(action.Label);
            if (key.Length < 2 || key.Length > 32 || Desktop.SensitiveControl(key)) return false;
            var matches = words.Where(w => w.Text == key).Take(2).ToList();
            if (matches.Count != 1) return false;
            var rect = matches[0].Bounds;
            if (rect.IsEmpty || rect.Width > frame.Width * .45 || rect.Height > 100) return false;
            var p = new Point(action.X * frame.Width / 1000.0, action.Y * frame.Height / 1000.0);
            var center = new Point(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);
            if (rect.Contains(p) || (center - p).Length > Math.Min(42, Math.Max(16, rect.Height * 1.6))) return false;
            int x = (int)Math.Round(center.X * 1000 / frame.Width), y = (int)Math.Round(center.Y * 1000 / frame.Height);
            if (x < 0 || x > 1000 || y < 0 || y > 1000) return false;
            action.X = x;
            action.Y = y;
            return true;
        }
    }
}
