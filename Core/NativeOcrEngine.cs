using System.Drawing.Imaging;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace GhostStage.Core;

internal sealed record OcrWordBox(string Text, int RelX, int RelY, int Width, int Height);

/// <summary>
/// Zero-dependency offline OCR powered by Windows 10/11 built-in Windows.Media.Ocr.
/// Enables AppMapEngine to discover and click buttons inside 100% custom-drawn (zero-UIA) apps
/// without ever calling a cloud vision model.
/// </summary>
internal static class NativeOcrEngine
{
    private static readonly Lazy<OcrEngine?> Engine = new(() =>
        OcrEngine.TryCreateFromUserProfileLanguages()
        ?? OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("en-US")));

    public static bool IsAvailable => Engine.Value is not null;

    public static List<OcrWordBox> RecognizeBitmap(Bitmap bmp)
    {
        var results = new List<OcrWordBox>();
        var ocr = Engine.Value;
        if (ocr is null) return results;

        try
        {
            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Png);
            byte[] pngBytes = ms.ToArray();

            using var ras = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(ras.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(pngBytes);
                writer.StoreAsync().AsTask().GetAwaiter().GetResult();
                writer.FlushAsync().AsTask().GetAwaiter().GetResult();
            }

            var decoder = BitmapDecoder.CreateAsync(ras).AsTask().GetAwaiter().GetResult();
            using var softBmp = decoder.GetSoftwareBitmapAsync().AsTask().GetAwaiter().GetResult();
            var ocrResult = ocr.RecognizeAsync(softBmp).AsTask().GetAwaiter().GetResult();

            foreach (var line in ocrResult.Lines)
            {
                if (line.Words.Count == 0) continue;

                // Record full line box (best for multi-word buttons like "Submit Order" or Chinese labels)
                double minX = line.Words.Min(w => w.BoundingRect.X);
                double minY = line.Words.Min(w => w.BoundingRect.Y);
                double maxX = line.Words.Max(w => w.BoundingRect.X + w.BoundingRect.Width);
                double maxY = line.Words.Max(w => w.BoundingRect.Y + w.BoundingRect.Height);
                int lw = Math.Max(1, (int)(maxX - minX));
                int lh = Math.Max(1, (int)(maxY - minY));
                string lineText = line.Text.Trim();
                if (!string.IsNullOrWhiteSpace(lineText))
                {
                    results.Add(new OcrWordBox(lineText, (int)minX + lw / 2, (int)minY + lh / 2, lw, lh));
                }

                // Also record individual words when line has multiple words
                if (line.Words.Count > 1)
                {
                    foreach (var w in line.Words)
                    {
                        string wt = w.Text.Trim();
                        if (wt.Length < 2) continue;
                        var r = w.BoundingRect;
                        results.Add(new OcrWordBox(wt, (int)(r.X + r.Width / 2), (int)(r.Y + r.Height / 2), (int)r.Width, (int)r.Height));
                    }
                }
            }
        }
        catch
        {
            // Never crash on transient OCR error
        }

        return results;
    }
}
