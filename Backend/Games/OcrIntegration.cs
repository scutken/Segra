using Serilog;
using ObsKit.NET.Sources;
using Segra.Backend.Recorder;
using System.Drawing.Imaging;
using System.Drawing.Drawing2D;
using global::Windows.Media.Ocr;
using Segra.Backend.Core.Models;
using System.Runtime.InteropServices;
using global::Windows.Graphics.Imaging;

namespace Segra.Backend.Games
{
    /// <summary>
    /// Base class for game integrations that use OCR to detect on-screen events.
    /// Subclasses only need to provide configuration via <see cref="GetConfig"/>.
    /// </summary>
    internal abstract class OcrIntegration : Integration, IDisposable
    {
        private CancellationTokenSource? _cts;
        private readonly OcrEngine _ocrEngine;
        private readonly OcrConfig _config;
        private readonly Dictionary<BookmarkType, DateTime> _lastEventTime;
        private readonly Dictionary<BookmarkType, PendingEvent> _pendingEvents = new();

        private readonly record struct PendingEvent(
            string Keyword,
            IReadOnlyList<string> ExcludeFragments,
            DateTime DetectedAtUtc,
            DateTime DetectedAtLocal);

        protected record OcrConfig
        {
            public required string LogPrefix { get; init; }
            // Read on every poll, null for integrations that only read the screen in OnPoll
            public required CropRegion? CropRegion { get; init; }
            public required IReadOnlyList<OcrKeyword> Keywords { get; init; }
            // 0 = grayscale only, no binarization
            public int Threshold { get; init; } = 150;
            // Brightest channel instead of luma, so saturated text like red passes the threshold
            public bool MaxChannel { get; init; }
            // Crops are resized as if the game ran at this height, 0 = native size
            public int ReferenceHeight { get; init; }
            public int PollIntervalMs { get; init; } = 250;
            public TimeSpan EventCooldown { get; init; } = TimeSpan.FromSeconds(5);
            public TimeSpan ExcludeCheckWindow { get; init; } = TimeSpan.FromSeconds(1.5);
            public TimeSpan TimeCompensation { get; init; } = TimeSpan.FromSeconds(1);
        }

        protected record CropRegion(double X, double Y, double Width, double Height);

        protected record OcrKeyword
        {
            public required string Text { get; init; }
            public required BookmarkType BookmarkType { get; init; }
            public IReadOnlyList<string> ExcludeFragments { get; init; } = [];
            public TimeSpan? Cooldown { get; init; }
            // Cooldown restarts on every frame the text is seen, so a long-lived prompt fires once
            public bool ExtendCooldownWhileVisible { get; init; }
            // Exact and case-sensitive, for short words that fuzzy matching finds inside other words
            public bool MatchCase { get; init; }
        }

        protected abstract OcrConfig GetConfig();

        protected OcrIntegration()
        {
            _ocrEngine = OcrEngine.TryCreateFromUserProfileLanguages()
                         ?? OcrEngine.TryCreateFromLanguage(new global::Windows.Globalization.Language("en-US"))
                         ?? throw new InvalidOperationException("No OCR engine available");

            _config = GetConfig();

            // Initialize per-event-type cooldown tracking from configured keywords
            _lastEventTime = _config.Keywords
                .Select(k => k.BookmarkType)
                .Distinct()
                .ToDictionary(bt => bt, _ => DateTime.MinValue);
        }

        public override Task Start()
        {
            _cts = new CancellationTokenSource();
            Log.Information($"[{_config.LogPrefix}] Starting OCR integration");

            _ = Task.Run(() => MonitorLoop(_cts.Token));
            return Task.CompletedTask;
        }

        public override Task Shutdown()
        {
            Log.Information($"[{_config.LogPrefix}] Shutting down OCR integration");
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            Shutdown().Wait();
        }

        private async Task MonitorLoop(CancellationToken token)
        {
            // Wait for an active capture source (game capture, or window/display fallback)
            string activeSourceKind = string.Empty;
            while (!token.IsCancellationRequested)
            {
                if (OBSService.TryGetOcrCaptureInfo(out _, out _, out activeSourceKind))
                    break;

                await Task.Delay(1000, token).ConfigureAwait(false);
            }

            Log.Information($"[{_config.LogPrefix}] Capture source ready ({activeSourceKind}), starting OCR monitor");

            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (!OBSService.TryGetOcrCaptureInfo(out uint srcW, out uint srcH, out string sourceKind))
                    {
                        await Task.Delay(1000, token).ConfigureAwait(false);
                        continue;
                    }

                    if (sourceKind != activeSourceKind)
                    {
                        activeSourceKind = sourceKind;
                        Log.Information($"[{_config.LogPrefix}] OCR capture source switched to {activeSourceKind}");
                    }

                    var source = new CaptureSource(srcW, srcH);

                    if (ShouldPoll())
                    {
                        var result = _config.CropRegion == null ? null : await Recognize(source, _config.CropRegion, _config.Threshold).ConfigureAwait(false);
                        if (result != null)
                            ProcessText(result.Text);

                        await OnPoll(source).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Log.Warning($"[{_config.LogPrefix}] OCR monitor error: {ex.Message}");
                }

                await Task.Delay(_config.PollIntervalMs, token).ConfigureAwait(false);
            }
        }

        protected readonly record struct CaptureSource(uint Width, uint Height)
        {
            public ScreenshotData? TakeScreenshot(uint x, uint y, uint width, uint height) =>
                OBSService.TakeOcrScreenshot(x, y, width, height);
        }

        /// <summary>
        /// Runs after the main region on every poll, for integrations that read more of the screen.
        /// </summary>
        protected virtual Task OnPoll(CaptureSource source) => Task.CompletedTask;

        /// <summary>
        /// Whether to read the screen on this poll, for integrations that know when the game is in a menu.
        /// </summary>
        protected virtual bool ShouldPoll() => true;

        protected readonly record struct OcrToken(string Text, double X, double Y, double Width, double Height)
        {
            public double Right => X + Width;
        }

        /// <summary>
        /// Captures a region of the game and runs OCR on it, rotated clockwise by the given degrees.
        /// Local contrast keeps only what is brighter than its surroundings, for light text over bright scenery,
        /// and drops long horizontal lines like the outlines of boxed labels.
        /// Min channel isolates white text over colored backgrounds like the Overwatch kill feed.
        /// Returns null when no frame is available.
        /// </summary>
        protected async Task<OcrResult?> Recognize(CaptureSource source, CropRegion crop, int threshold, float rotation = 0, bool localContrast = false, bool minChannel = false)
        {
            var srcW = source.Width;
            var srcH = source.Height;
            if (srcW == 0 || srcH == 0)
                return null;

            var cropX = (uint)(srcW * crop.X);
            var cropY = (uint)(srcH * crop.Y);
            var cropW = (uint)(srcW * crop.Width);
            var cropH = (uint)(srcH * crop.Height);

            var screenshot = source.TakeScreenshot(cropX, cropY, cropW, cropH);
            if (screenshot == null)
                return null;

            var pixels = screenshot.Pixels;
            int w = (int)screenshot.Width;
            int h = (int)screenshot.Height;

            var grays = new byte[w * h];
            for (int i = 0; i < grays.Length; i++)
            {
                byte b = pixels[i * 4], g = pixels[i * 4 + 1], r = pixels[i * 4 + 2];
                grays[i] = minChannel
                    ? Math.Min(r, Math.Min(g, b))
                    : _config.MaxChannel ? Math.Max(r, Math.Max(g, b)) : (byte)((r * 77 + g * 150 + b * 29) >> 8);
            }

            // At 1080p: 6 px radius (about half a letter) and lines from 25 px
            if (localContrast)
            {
                SubtractLocalMean(grays, w, h, Math.Max((int)srcH / 180, 1));
                EraseHorizontalLines(grays, w, h, Math.Max((int)srcH * 25 / 1080, 2));
            }

            // Preprocess: grayscale + threshold to isolate bright notification text
            using var bitmap = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            var bmpData = bitmap.LockBits(
                new Rectangle(0, 0, w, h),
                ImageLockMode.WriteOnly,
                System.Drawing.Imaging.PixelFormat.Format32bppArgb);

            try
            {
                for (int y = 0; y < h; y++)
                {
                    var dstPtr = bmpData.Scan0 + y * bmpData.Stride;

                    for (int x = 0; x < w; x++)
                    {
                        byte gray = grays[y * w + x];
                        byte val = threshold <= 0 ? gray : gray >= threshold ? (byte)255 : (byte)0;

                        Marshal.WriteByte(dstPtr, x * 4, val);       // B
                        Marshal.WriteByte(dstPtr, x * 4 + 1, val);   // G
                        Marshal.WriteByte(dstPtr, x * 4 + 2, val);   // R
                        Marshal.WriteByte(dstPtr, x * 4 + 3, 255);   // A
                    }
                }
            }
            finally
            {
                bitmap.UnlockBits(bmpData);
            }

            // Scale to the reference height, Windows OCR misses small text at low resolutions
            var scale = _config.ReferenceHeight > 0 ? (double)_config.ReferenceHeight / srcH : 1;
            using var transformed = scale != 1 || rotation != 0 ? Transform(bitmap, scale, rotation) : null;

            // Convert Bitmap to SoftwareBitmap for Windows OCR
            using var softwareBitmap = await BitmapToSoftwareBitmap(transformed ?? bitmap).ConfigureAwait(false);
            if (softwareBitmap == null)
                return null;

            return await _ocrEngine.RecognizeAsync(softwareBitmap);
        }

        /// <summary>
        /// Matches the main region's text against the configured keywords.
        /// </summary>
        protected virtual void ProcessText(string text)
        {
            // Process pending events even when OCR text is empty
            ProcessPendingEvents(text ?? "");

            if (string.IsNullOrWhiteSpace(text))
                return;

            Log.Debug($"[{_config.LogPrefix}] OCR text: {text}");

            foreach (var keyword in _config.Keywords)
            {
                if (keyword.MatchCase ? !text.Contains(keyword.Text, StringComparison.Ordinal) : !FuzzyContains(text, keyword.Text))
                    continue;

                var now = DateTime.UtcNow;
                if (now - _lastEventTime[keyword.BookmarkType] < (keyword.Cooldown ?? _config.EventCooldown))
                {
                    if (keyword.ExtendCooldownWhileVisible)
                        _lastEventTime[keyword.BookmarkType] = now;
                    continue;
                }

                if (keyword.ExcludeFragments.Count > 0)
                {
                    // If exclude fragment already visible on this frame, skip entirely
                    if (keyword.ExcludeFragments.Any(f => text.Contains(f, StringComparison.OrdinalIgnoreCase)))
                        break;

                    // Defer: wait for ExcludeCheckWindow before confirming
                    if (!_pendingEvents.ContainsKey(keyword.BookmarkType))
                    {
                        _pendingEvents[keyword.BookmarkType] = new PendingEvent(
                            keyword.Text, keyword.ExcludeFragments, now, DateTime.Now);
                        Log.Debug($"[{_config.LogPrefix}] Pending '{keyword.Text}' detection, waiting for confirmation");
                    }
                }
                else
                {
                    // No exclude fragments, confirm immediately
                    _lastEventTime[keyword.BookmarkType] = now;
                    AddBookmark(keyword.BookmarkType);
                    Log.Information($"[{_config.LogPrefix}] Detected '{keyword.Text}' in OCR text -> {keyword.BookmarkType}");
                }
                break;
            }
        }

        // Subtracts the mean of the surrounding box and amplifies what is left
        private static void SubtractLocalMean(byte[] grays, int w, int h, int radius)
        {
            var sums = new long[(w + 1) * (h + 1)];
            for (int y = 0; y < h; y++)
            {
                long rowSum = 0;
                for (int x = 0; x < w; x++)
                {
                    rowSum += grays[y * w + x];
                    sums[(y + 1) * (w + 1) + x + 1] = sums[y * (w + 1) + x + 1] + rowSum;
                }
            }

            for (int y = 0; y < h; y++)
            {
                int y0 = Math.Max(y - radius, 0), y1 = Math.Min(y + radius + 1, h);
                for (int x = 0; x < w; x++)
                {
                    int x0 = Math.Max(x - radius, 0), x1 = Math.Min(x + radius + 1, w);
                    long sum = sums[y1 * (w + 1) + x1] - sums[y0 * (w + 1) + x1] - sums[y1 * (w + 1) + x0] + sums[y0 * (w + 1) + x0];
                    int mean = (int)(sum / ((x1 - x0) * (y1 - y0)));
                    grays[y * w + x] = (byte)Math.Clamp((grays[y * w + x] - mean) * 6, 0, 255);
                }
            }
        }

        // Letters only have short horizontal strokes, longer lines are box outlines that stop OCR from finding the text
        private static void EraseHorizontalLines(byte[] grays, int w, int h, int minLength)
        {
            for (int y = 0; y < h; y++)
            {
                int start = 0;
                for (int x = 0; x <= w; x++)
                {
                    if (x < w && grays[y * w + x] >= 40)
                        continue;
                    if (x - start >= minLength)
                        Array.Clear(grays, y * w + start, x - start);
                    start = x + 1;
                }
            }
        }

        // The canvas grows to fit the rotated image, uncovered corners stay black
        private static Bitmap Transform(Bitmap bitmap, double scale, float rotation)
        {
            float w = (float)(bitmap.Width * scale);
            float h = (float)(bitmap.Height * scale);
            double radians = rotation * Math.PI / 180;
            float cos = (float)Math.Abs(Math.Cos(radians));
            float sin = (float)Math.Abs(Math.Sin(radians));

            var result = new Bitmap(
                (int)(w * cos + h * sin),
                (int)(w * sin + h * cos),
                System.Drawing.Imaging.PixelFormat.Format32bppArgb);

            using var graphics = Graphics.FromImage(result);
            graphics.Clear(Color.Black);
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            graphics.TranslateTransform(result.Width / 2f, result.Height / 2f);
            graphics.RotateTransform(rotation);
            graphics.DrawImage(bitmap, -w / 2, -h / 2, w, h);
            return result;
        }

        private static async Task<SoftwareBitmap?> BitmapToSoftwareBitmap(Bitmap bitmap)
        {
            using var stream = new global::Windows.Storage.Streams.InMemoryRandomAccessStream();
            using var memoryStream = new MemoryStream();

            bitmap.Save(memoryStream, ImageFormat.Bmp);
            memoryStream.Position = 0;

            await memoryStream.CopyToAsync(stream.AsStreamForWrite()).ConfigureAwait(false);
            stream.Seek(0);

            var decoder = await BitmapDecoder.CreateAsync(stream);
            var softwareBitmap = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);

            return softwareBitmap;
        }

        protected static bool ContainsCjk(string text)
        {
            foreach (char c in text)
            {
                if (IsCjk(c))
                    return true;
            }
            return false;
        }

        protected static bool IsCjk(char c) =>
            c is (>= '\u4E00' and <= '\u9FFF')
              or (>= '\u3400' and <= '\u4DBF')
              or (>= '\u3040' and <= '\u30FF')
              or (>= '\uAC00' and <= '\uD7AF');

        /// <summary>
        /// Merges adjacent OCR words within a single line when Windows CJK OCR splits characters
        /// (or mixed Latin/CJK glyphs) into separate single-character words with tiny horizontal gaps.
        /// </summary>
        protected static List<OcrToken> MergeLineTokens(OcrLine line)
        {
            var tokens = new List<OcrToken>();
            var words = line.Words.OrderBy(w => w.BoundingRect.X).ToList();
            if (words.Count == 0)
                return tokens;

            var text = words[0].Text;
            double left = words[0].BoundingRect.X;
            double top = words[0].BoundingRect.Y;
            double right = left + words[0].BoundingRect.Width;
            double bottom = top + words[0].BoundingRect.Height;

            for (int i = 1; i < words.Count; i++)
            {
                var w = words[i];
                double wLeft = w.BoundingRect.X;
                double wRight = wLeft + w.BoundingRect.Width;
                double wTop = w.BoundingRect.Y;
                double wBottom = wTop + w.BoundingRect.Height;
                double refHeight = Math.Max(bottom - top, w.BoundingRect.Height);
                double gap = wLeft - right;

                // Windows CJK OCR inserts tiny spaces between adjacent Hanzi or misread mixed glyphs;
                // keep genuinely separate columns (e.g. rank badge, damage numbers, opponent name) split.
                bool cjkBoundary = ContainsCjk(text) || ContainsCjk(w.Text);
                bool shouldMerge = gap <= refHeight * (cjkBoundary ? 0.45 : 0.25);

                if (shouldMerge)
                {
                    text += w.Text;
                    right = Math.Max(right, wRight);
                    top = Math.Min(top, wTop);
                    bottom = Math.Max(bottom, wBottom);
                }
                else
                {
                    tokens.Add(new OcrToken(text, left, top, right - left, bottom - top));
                    text = w.Text;
                    left = wLeft;
                    top = wTop;
                    right = wRight;
                    bottom = wBottom;
                }
            }

            tokens.Add(new OcrToken(text, left, top, right - left, bottom - top));
            return tokens;
        }

        protected static List<OcrToken> MergeLineTokens(OcrResult? result)
        {
            var tokens = new List<OcrToken>();
            if (result == null)
                return tokens;

            foreach (var line in result.Lines)
                tokens.AddRange(MergeLineTokens(line));

            return tokens;
        }

        /// <summary>
        /// Checks if the OCR text contains a fuzzy match for the keyword.
        /// Splits OCR text into sliding windows of the keyword's word count and
        /// checks Levenshtein distance against a threshold.
        /// </summary>
        protected static bool FuzzyContains(string text, string keyword)
        {
            // Exact match first (fast path)
            if (text.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                return true;

            // Windows CJK OCR inserts spaces between characters (e.g. "消 灭 了"), so match spaceless for CJK keywords
            if (ContainsCjk(keyword))
            {
                var compactText = text.Replace(" ", "");
                var compactKeyword = keyword.Replace(" ", "");
                if (compactText.Contains(compactKeyword, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (compactKeyword.Length <= 2)
                    return false;
            }

            // Short keywords (<=5 chars): exact match only to avoid false positives
            if (keyword.Length <= 5)
                return false;

            var keywordLower = keyword.ToLowerInvariant();
            int maxAllowed = keyword.Length / 4;

            // OCR sometimes splits words (e.g. "DEMOL ION" for "DEMOLITION")
            // Try matching with spaces removed for single-word keywords
            var keywordWords = keyword.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (keywordWords.Length == 1)
            {
                var textNoSpaces = text.Replace(" ", "").ToLowerInvariant();
                // Slide a character window over the spaceless text
                int kwLen = keywordLower.Length;
                for (int i = 0; i <= textNoSpaces.Length - kwLen; i++)
                {
                    var window = textNoSpaces.Substring(i, kwLen);
                    if (LevenshteinDistance(window, keywordLower) <= maxAllowed)
                        return true;
                }
            }

            // Fuzzy: slide a window of keyword's word count over OCR words
            var textWords = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int windowSize = keywordWords.Length;

            if (textWords.Length < windowSize)
                return false;

            for (int i = 0; i <= textWords.Length - windowSize; i++)
            {
                var window = string.Join(' ', textWords, i, windowSize);
                if (LevenshteinDistance(window.ToLowerInvariant(), keywordLower) <= maxAllowed)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Computes the Levenshtein edit distance between two strings.
        /// </summary>
        protected static int LevenshteinDistance(string s, string t)
        {
            int n = s.Length, m = t.Length;
            if (n == 0) return m;
            if (m == 0) return n;

            // Use single-row optimization to avoid allocating full matrix
            var prev = new int[m + 1];
            var curr = new int[m + 1];

            for (int j = 0; j <= m; j++)
                prev[j] = j;

            for (int i = 1; i <= n; i++)
            {
                curr[0] = i;
                for (int j = 1; j <= m; j++)
                {
                    int cost = s[i - 1] == t[j - 1] ? 0 : 1;
                    curr[j] = Math.Min(
                        Math.Min(prev[j] + 1, curr[j - 1] + 1),
                        prev[j - 1] + cost);
                }
                (prev, curr) = (curr, prev);
            }

            return prev[m];
        }

        private void ProcessPendingEvents(string ocrText)
        {
            var now = DateTime.UtcNow;
            var toRemove = new List<BookmarkType>();

            foreach (var (bookmarkType, pending) in _pendingEvents)
            {
                // Cancel if an exclude fragment appeared on a subsequent frame
                if (ocrText.Length > 0 &&
                    pending.ExcludeFragments.Any(f => ocrText.Contains(f, StringComparison.OrdinalIgnoreCase)))
                {
                    Log.Debug($"[{_config.LogPrefix}] Cancelled pending '{pending.Keyword}' — exclude fragment detected");
                    toRemove.Add(bookmarkType);
                    continue;
                }

                // Confirm after the check window passes without cancellation
                if (now - pending.DetectedAtUtc >= _config.ExcludeCheckWindow)
                {
                    // Another keyword (e.g. "+100") may have already fired for this type
                    if (now - _lastEventTime[bookmarkType] < _config.EventCooldown)
                    {
                        Log.Debug($"[{_config.LogPrefix}] Dropped pending '{pending.Keyword}' — already bookmarked by another keyword");
                        toRemove.Add(bookmarkType);
                        continue;
                    }

                    _lastEventTime[bookmarkType] = pending.DetectedAtUtc;
                    AddBookmark(bookmarkType, pending.DetectedAtLocal);
                    Log.Information($"[{_config.LogPrefix}] Confirmed '{pending.Keyword}' in OCR text -> {bookmarkType}");
                    toRemove.Add(bookmarkType);
                }
            }

            foreach (var key in toRemove)
                _pendingEvents.Remove(key);
        }

        protected void AddBookmark(BookmarkType type, DateTime? detectionTime = null)
        {
            var recording = AppState.Instance.Recording;
            if (recording == null)
            {
                Log.Warning($"[{_config.LogPrefix}] No recording active, skipping {type} bookmark");
                return;
            }

            var bookmark = new Bookmark
            {
                Type = type,
                Time = (detectionTime ?? DateTime.Now) - recording.StartTime - _config.TimeCompensation
            };
            recording.AddBookmark(bookmark);
            Log.Information($"[{_config.LogPrefix}] BOOKMARK ADDED: {type} at {bookmark.Time}");
        }
    }
}
