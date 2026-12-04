// QuickLook.Plugin.MsczViewer v1.0.0
//
// Instant embedded-thumbnail preview plus optional high-resolution page-1 rendering
// and on-demand WAV playback using the MuseScore command-line exporter.
//
// The embedded thumbnail is always the baseline: if MuseScore is not installed,
// or any background render fails, the plugin continues to show the thumbnail.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using QuickLook.Common.Plugin;
using QuickLook.Plugin.PDFViewer;

namespace QuickLook.Plugin.MsczViewer
{
    public class Plugin : IViewer
    {
        private const string ThumbnailEntryName = "Thumbnails/thumbnail.png";
        private const int PdfRenderTimeoutSeconds = 30;
        private const int ThumbnailTimeoutSeconds = 10;
        private const int AudioTimeoutSeconds = 90;
        private const int CacheMaxAgeDays = 7;
        private const long CacheMaxBytes = 500L * 1024L * 1024L;
        private const long MaxEmbeddedThumbnailBytes = 20L * 1024L * 1024L;

        private readonly object _stateLock = new object();
        private FrameworkElement _content;
        private CancellationTokenSource _previewCts;
        private MediaPlayer _media;
        private PdfViewerControl _pdfControl;
        private MemoryStream _pdfBuffer;
        private Grid _layout;
        private Border _footer;
        private StackPanel _footerContent;
        private DispatcherTimer _positionTimer;
        private Slider _positionSlider;
        private TextBlock _elapsedText;
        private TextBlock _durationText;
        private bool _isDragging;
        private long _viewGeneration;
        private string _currentPath;

        private static readonly object LocatorLock = new object();
        private static string _cachedMuseScorePath;
        private static bool _locatorHasRun;
        private static readonly SemaphoreSlim MuseScoreExportLock = new SemaphoreSlim(1, 1);

        public int Priority => 0;

        public void Init()
        {
            // Cache discovery is lazy, but doing it once here means the first
            // preview doesn't need to perform registry/filesystem work.
            Task.Run(() =>
            {
                MuseScoreLocator.Find();

                try
                {
                    CacheManager.Cleanup();
                }
                catch
                {
                    // Cache cleanup is strictly best-effort.
                }
            });
        }

        public bool CanHandle(string path)
        {
            return !string.IsNullOrEmpty(path)
                && !Directory.Exists(path)
                && path.EndsWith(".mscz", StringComparison.OrdinalIgnoreCase);
        }

        public void Prepare(string path, ContextObject context)
        {
            context.PreferredSize = GetSensibleWindowSize(850, 1100);
            context.Title = Path.GetFileName(path);
        }

        public void View(string path, ContextObject context)
        {
            CancellationToken token;
            long generation;

            lock (_stateLock)
            {
                CancelActivePreview_NoLock();
                _previewCts = new CancellationTokenSource();
                token = _previewCts.Token;
                generation = ++_viewGeneration;
                _currentPath = path;
            }

            BitmapImage thumbnail = null;
            string failureReason = null;

            try
            {
                thumbnail = LoadEmbeddedThumbnail(path);
            }
            catch (Exception ex)
            {
                failureReason = ex.Message;
            }

            // Baseline UI is attached immediately. No MuseScore subprocess is
            // allowed to delay the embedded thumbnail.
            RunOnUiThread(() =>
            {
                if (!IsCurrent(generation))
                    return;

                if (thumbnail != null)
                {
                    BuildPreviewUi(path, context, thumbnail, generation, token);
                }
                else
                {
                    var message = failureReason == null
                        ? "This MuseScore file doesn't contain an embedded thumbnail.\n" +
                          "(Open and save it once in MuseScore to generate one.)"
                        : "Could not read this MuseScore file:\n" + failureReason;

                    var text = new TextBlock
                    {
                        Text = message,
                        TextWrapping = TextWrapping.Wrap,
                        TextAlignment = TextAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        FontSize = 16,
                        Margin = new Thickness(24)
                    };

                    _content = new Grid { Children = { text } };
                    context.Title = Path.GetFileName(path);
                    context.PreferredSize = new Size(520, 220);
                    context.ViewerContent = _content;
                    context.IsBusy = false;
                }
            });

            // If there is no embedded image, the high-res render is still useful:
            // it can provide the preview that v1 could not.
            Task.Run(async () =>
            {
                try
                {
                    await RenderHighResThumbnailAsync(path, context, generation, token).ConfigureAwait(false);
                }
                catch
                {
                    // Never degrade the baseline preview because of a render error.
                }
            });
        }

        private void BuildPreviewUi(
            string path,
            ContextObject context,
            BitmapImage thumbnail,
            long generation,
            CancellationToken token)
        {
            var image = new Image
            {
                Source = thumbnail,
                Stretch = Stretch.Uniform,
                SnapsToDevicePixels = true,
                UseLayoutRounding = true
            };

            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);

            var playbackButton = CreatePlaybackButton(path, context, generation, token);
            _footerContent = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };
            _footerContent.Children.Add(playbackButton);

            _footer = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(245, 245, 245, 245)),
                Child = _footerContent
            };

            _layout = new Grid();
            _layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            _layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var scroll = new ScrollViewer
            {
                Content = image,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            Grid.SetRow(scroll, 0);
            _layout.Children.Add(scroll);

            Grid.SetRow(_footer, 1);
            _layout.Children.Add(_footer);

            _content = _layout;
            context.Title = Path.GetFileName(path);
            context.PreferredSize = GetSensibleWindowSize(thumbnail.PixelWidth, thumbnail.PixelHeight);
            context.ViewerContent = _content;
            context.IsBusy = false;
        }

        private Button CreatePlaybackButton(
            string path,
            ContextObject context,
            long generation,
            CancellationToken token)
        {
            var button = new Button
            {
                Content = "▶ Render Playback",
                Padding = new Thickness(12, 7, 12, 7),
                Margin = new Thickness(8, 6, 8, 8),
                ToolTip = "Render this score to audio using MuseScore"
            };

            button.Click += async (s, e) =>
            {
                await StartPlaybackRenderAsync(path, context, button, generation, token);
            };

            return button;
        }

        private async Task RenderHighResThumbnailAsync(
            string path,
            ContextObject context,
            long generation,
            CancellationToken token)
        {
            string museScore = MuseScoreLocator.Find();
            if (string.IsNullOrEmpty(museScore) || token.IsCancellationRequested)
                return;

            string cachePath = CacheManager.GetPdfPath(path);

            if (!File.Exists(cachePath))
            {
                string workDirectory = Path.Combine(
                    Path.GetTempPath(),
                    "QuickLook.MsczViewer",
                    "work",
                    Guid.NewGuid().ToString("N"));

                Directory.CreateDirectory(workDirectory);

                try
                {
                    string outputPdf = Path.Combine(workDirectory, "score.pdf");

                    // MuseScore can export the complete score to PDF in one operation.
                    // The resulting PDF is then handed to QuickLook's existing PDF
                    // viewer, giving us the same multi-page navigation/zoom experience
                    // as a normal PDF preview.
                    bool success = await MuseScoreProcess.RunMuseScoreExportAsync(
                        museScore,
                        path,
                        outputPdf,
                        Enumerable.Empty<string>(),
                        TimeSpan.FromSeconds(PdfRenderTimeoutSeconds),
                        token).ConfigureAwait(false);

                    if (!success || !File.Exists(outputPdf) || !IsNonEmptyFile(outputPdf))
                        return;

                    CacheManager.AtomicCopy(outputPdf, cachePath);
                }
                finally
                {
                    CacheManager.TryDeleteDirectory(workDirectory);
                }
            }

            if (token.IsCancellationRequested || !IsCurrent(generation) || !File.Exists(cachePath))
                return;

            RunOnUiThread(() =>
            {
                if (token.IsCancellationRequested || !IsCurrent(generation))
                    return;

                TryReplacePreviewWithPdf(cachePath, context, generation);
            });
        }

        private void TryReplacePreviewWithPdf(string pdfPath, ContextObject context, long generation)
        {
            try
            {
                if (_layout == null || !IsCurrent(generation) || !File.Exists(pdfPath))
                    return;

                // Use QuickLook's PDF viewer directly. This follows the same
                // integration pattern used by QuickLook's own PostScriptViewer:
                // attach PdfViewerControl to the visual tree first, then call
                // LoadPdf from its dispatcher at Loaded priority.
                var pdfControl = new PdfViewerControl();
                var buffer = new MemoryStream(File.ReadAllBytes(pdfPath), false);

                var oldContent = _layout.Children
                    .OfType<FrameworkElement>()
                    .FirstOrDefault(x => Grid.GetRow(x) == 0);

                if (oldContent != null)
                    _layout.Children.Remove(oldContent);

                Grid.SetRow(pdfControl, 0);
                _layout.Children.Insert(0, pdfControl);

                DisposePdfViewer();
                _pdfBuffer = buffer;
                _pdfControl = pdfControl;
                context.ViewerContent = _layout;

                pdfControl.Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        if (!IsCurrent(generation) || _pdfControl != pdfControl)
                            return;

                        pdfControl.LoadPdf(_pdfBuffer);

                        int totalPages = pdfControl.TotalPages;
                        context.Title = totalPages > 0
                            ? $"1 / {totalPages}: {Path.GetFileName(_currentPath)}"
                            : Path.GetFileName(_currentPath);
                    }
                    catch
                    {
                        RestoreEmbeddedThumbnail(_currentPath, context, generation);
                    }
                }), DispatcherPriority.Loaded);
            }
            catch
            {
                // Keep the working embedded-thumbnail preview if the PDF viewer
                // cannot be constructed or attached.
            }
        }

        private void RestoreEmbeddedThumbnail(string path, ContextObject context, long generation)
        {
            if (string.IsNullOrEmpty(path) || !IsCurrent(generation) || _layout == null)
                return;

            try
            {
                var thumbnail = LoadEmbeddedThumbnail(path);
                if (thumbnail == null)
                    return;

                var image = new Image
                {
                    Source = thumbnail,
                    Stretch = Stretch.Uniform,
                    SnapsToDevicePixels = true,
                    UseLayoutRounding = true
                };

                RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);

                var scroll = new ScrollViewer
                {
                    Content = image,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                };
                Grid.SetRow(scroll, 0);

                var oldContent = _layout.Children
                    .OfType<FrameworkElement>()
                    .FirstOrDefault(x => Grid.GetRow(x) == 0);

                if (oldContent != null)
                    _layout.Children.Remove(oldContent);

                _layout.Children.Insert(0, scroll);
                DisposePdfViewer();
                context.ViewerContent = _layout;
                context.Title = Path.GetFileName(path);
            }
            catch
            {
            }
        }

        private async Task StartPlaybackRenderAsync(
            string path,
            ContextObject context,
            Button button,
            long generation,
            CancellationToken token)
        {
            if (token.IsCancellationRequested || !IsCurrent(generation))
                return;

            string museScore = MuseScoreLocator.Find();
            if (string.IsNullOrEmpty(museScore))
                return;

            var progressPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };

            var spinner = new ProgressBar
            {
                IsIndeterminate = true,
                Width = 90,
                Height = 14,
                Margin = new Thickness(0, 0, 8, 0)
            };

            var elapsed = new TextBlock
            {
                Text = "Rendering audio... 0s",
                VerticalAlignment = VerticalAlignment.Center
            };

            progressPanel.Children.Add(spinner);
            progressPanel.Children.Add(elapsed);

            RunOnUiThread(() =>
            {
                if (IsCurrent(generation))
                {
                    button.Content = progressPanel;
                    button.IsEnabled = false;
                }
            });

            var started = DateTime.UtcNow;
            string audioPath = CacheManager.GetAudioPath(path);

            try
            {
                if (!File.Exists(audioPath))
                {
                    string workDirectory = Path.Combine(
                        Path.GetTempPath(),
                        "QuickLook.MsczViewer",
                        "work",
                        Guid.NewGuid().ToString("N"));

                    Directory.CreateDirectory(workDirectory);

                    try
                    {
                        string outputBase = Path.Combine(workDirectory, "render.wav");

                        // A 250 ms timer is unnecessary during the render because
                        // the render status itself is intentionally indeterminate.
                        // Update the elapsed text from the worker task instead.
                        var elapsedTask = UpdateRenderElapsedAsync(
                            elapsed, started, generation, token);

                        bool success = await MuseScoreProcess.RunMuseScoreExportAsync(
                            museScore,
                            path,
                            outputBase,
                            Enumerable.Empty<string>(),
                            TimeSpan.FromSeconds(AudioTimeoutSeconds),
                            token).ConfigureAwait(false);

                        if (!success)
                        {
                            ShowPlaybackError(button, "Couldn't render audio — MuseScore may have failed to process this file.", generation);
                            return;
                        }

                        string wav = FindFirstRenderedWav(workDirectory, outputBase);
                        if (string.IsNullOrEmpty(wav))
                        {
                            ShowPlaybackError(button, "Couldn't render audio — no WAV file was produced.", generation);
                            return;
                        }

                        CacheManager.AtomicCopy(wav, audioPath);
                    }
                    finally
                    {
                        CacheManager.TryDeleteDirectory(workDirectory);
                    }
                }

                if (token.IsCancellationRequested || !IsCurrent(generation))
                    return;

                ShowPlayer(audioPath, context, generation);
            }
            catch (OperationCanceledException)
            {
                // Preview was closed or superseded.
            }
            catch
            {
                ShowPlaybackError(button, "Couldn't render audio — please try again.", generation);
            }
        }

        private async Task UpdateRenderElapsedAsync(
            TextBlock target,
            DateTime started,
            long generation,
            CancellationToken token)
        {
            while (!token.IsCancellationRequested && IsCurrent(generation))
            {
                await Task.Delay(500, token).ConfigureAwait(false);

                int seconds = (int)(DateTime.UtcNow - started).TotalSeconds;

                RunOnUiThread(() =>
                {
                    if (IsCurrent(generation))
                        target.Text = "Rendering audio... " + seconds + "s";
                });
            }
        }

        private void ShowPlaybackError(Button button, string message, long generation)
        {
            RunOnUiThread(() =>
            {
                if (!IsCurrent(generation))
                    return;

                var panel = new StackPanel();

                panel.Children.Add(new TextBlock
                {
                    Text = message,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 6)
                });

                var retry = new Button
                {
                    Content = "↻ Retry",
                    Padding = new Thickness(10, 4, 10, 4),
                    HorizontalAlignment = HorizontalAlignment.Left
                };

                retry.Click += async (s, e) =>
                {
                    string currentPath;
                    CancellationToken currentToken;

                    lock (_stateLock)
                    {
                        currentPath = _currentPath;
                        currentToken = _previewCts != null
                            ? _previewCts.Token
                            : CancellationToken.None;
                    }

                    if (!string.IsNullOrEmpty(currentPath) && IsCurrent(generation))
                        await StartPlaybackRenderAsync(
                            currentPath,
                            null,
                            retry,
                            generation,
                            currentToken);
                };

                panel.Children.Add(retry);
                button.Content = panel;
                button.IsEnabled = true;
            });
        }

        private void ShowPlayer(string audioPath, ContextObject context, long generation)
        {
            RunOnUiThread(() =>
            {
                if (!IsCurrent(generation))
                    return;

                StopAndDetachMedia();

                _media = new MediaPlayer { Volume = 1.0 };

                var playPause = new Button
                {
                    Content = "▶",
                    Width = 34,
                    Height = 28,
                    Margin = new Thickness(0, 0, 4, 0),
                    ToolTip = "Play / Pause"
                };

                var stop = new Button
                {
                    Content = "■",
                    Width = 34,
                    Height = 28,
                    Margin = new Thickness(0, 0, 6, 0),
                    ToolTip = "Stop"
                };

                _positionSlider = new Slider
                {
                    Minimum = 0,
                    Maximum = 1,
                    Value = 0,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0, 6, 0),
                    IsMoveToPointEnabled = true,
                    MinWidth = 220
                };

                _positionSlider.PreviewMouseLeftButtonDown += (s, e) => _isDragging = true;
                _positionSlider.PreviewMouseLeftButtonUp += (s, e) =>
                {
                    _isDragging = false;
                    SeekFromSlider();
                };

                _elapsedText = new TextBlock
                {
                    Text = "0:00",
                    VerticalAlignment = VerticalAlignment.Center,
                    MinWidth = 42
                };

                _durationText = new TextBlock
                {
                    Text = "0:00",
                    VerticalAlignment = VerticalAlignment.Center,
                    MinWidth = 42
                };

                playPause.Click += (s, e) =>
                {
                    if (_media == null)
                        return;

                    if (_media.CanPause && _media.Position > TimeSpan.Zero && _media.Position < GetMediaDuration())
                    {
                        _media.Pause();
                        playPause.Content = "▶";
                    }
                    else
                    {
                        _media.Play();
                        playPause.Content = "⏸";
                        StartPositionTimer();
                    }
                };

                stop.Click += (s, e) =>
                {
                    if (_media == null)
                        return;

                    _media.Stop();
                    _media.Position = TimeSpan.Zero;
                    playPause.Content = "▶";
                    UpdatePosition();
                };

                _footerContent = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 5, 8, 5)
                };
                _footerContent.Children.Add(playPause);
                _footerContent.Children.Add(stop);
                _footerContent.Children.Add(_elapsedText);
                _footerContent.Children.Add(_positionSlider);
                _footerContent.Children.Add(_durationText);

                if (_footer != null)
                    _footer.Child = _footerContent;

                _media.MediaOpened += (s, e) =>
                {
                    RunOnUiThread(() =>
                    {
                        if (!IsCurrent(generation))
                            return;

                        UpdateDuration();
                        _media.Play();
                        playPause.Content = "⏸";
                        StartPositionTimer();
                    });
                };

                _media.MediaEnded += (s, e) =>
                {
                    RunOnUiThread(() =>
                    {
                        if (_positionTimer != null)
                            _positionTimer.Stop();

                        if (_media != null)
                            _media.Position = TimeSpan.Zero;

                        playPause.Content = "▶";
                        UpdatePosition();
                    });
                };

                _media.MediaFailed += (s, e) =>
                {
                    RunOnUiThread(() =>
                    {
                        if (IsCurrent(generation) && _durationText != null)
                            _durationText.Text = "Playback unavailable";
                    });
                };

                try
                {
                    _media.Open(new Uri(audioPath, UriKind.Absolute));
                }
                catch
                {
                    _durationText.Text = "Playback unavailable";
                }
            });
        }

        private TimeSpan GetMediaDuration()
        {
            return _media != null && _media.NaturalDuration.HasTimeSpan
                ? _media.NaturalDuration.TimeSpan
                : TimeSpan.Zero;
        }

        private void SeekFromSlider()
        {
            if (_media == null || !_media.NaturalDuration.HasTimeSpan || _positionSlider == null)
                return;

            double fraction = _positionSlider.Maximum <= 0
                ? 0
                : _positionSlider.Value / _positionSlider.Maximum;

            _media.Position = TimeSpan.FromTicks(
                (long)(_media.NaturalDuration.TimeSpan.Ticks * Math.Max(0, Math.Min(1, fraction))));

            UpdatePosition();
        }

        private void StartPositionTimer()
        {
            if (_positionTimer != null)
                _positionTimer.Stop();

            _positionTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(250)
            };

            _positionTimer.Tick += (s, e) =>
            {
                if (!_isDragging)
                    UpdatePosition();
            };

            _positionTimer.Start();
        }

        private void UpdateDuration()
        {
            if (_media == null || _durationText == null || !_media.NaturalDuration.HasTimeSpan)
                return;

            TimeSpan duration = _media.NaturalDuration.TimeSpan;

            if (_positionSlider != null)
                _positionSlider.Maximum = Math.Max(1, duration.TotalMilliseconds);

            _durationText.Text = FormatTime(duration);
        }

        private void UpdatePosition()
        {
            if (_media == null)
                return;

            TimeSpan position = _media.Position;

            if (_elapsedText != null)
                _elapsedText.Text = FormatTime(position);

            if (_positionSlider != null && !_isDragging &&
                _media.NaturalDuration.HasTimeSpan)
            {
                _positionSlider.Value = Math.Min(
                    _positionSlider.Maximum,
                    position.TotalMilliseconds);
            }
        }

        private static string FormatTime(TimeSpan time)
        {
            return time.TotalHours >= 1
                ? time.ToString(@"h\:mm\:ss")
                : time.ToString(@"m\:ss");
        }

        public void Cleanup()
        {
            lock (_stateLock)
            {
                _viewGeneration++;
                CancelActivePreview_NoLock();
                _currentPath = null;
            }

            RunOnUiThread(() =>
            {
                StopAndDetachMedia();
                DisposePdfViewer();
                _layout = null;
                _footer = null;
                _footerContent = null;
                _content = null;
            });
        }

        private void CancelActivePreview_NoLock()
        {
            if (_previewCts == null)
                return;

            try { _previewCts.Cancel(); }
            catch { }

            _previewCts.Dispose();
            _previewCts = null;
        }

        private bool IsCurrent(long generation)
        {
            lock (_stateLock)
            {
                return generation == _viewGeneration
                    && _previewCts != null
                    && !_previewCts.IsCancellationRequested;
            }
        }

        private void DisposePdfViewer()
        {
            if (_pdfControl != null)
            {
                try { _pdfControl.Dispose(); } catch { }
                _pdfControl = null;
            }

            if (_pdfBuffer != null)
            {
                try { _pdfBuffer.Dispose(); } catch { }
                _pdfBuffer = null;
            }
        }

        private void StopAndDetachMedia()
        {
            if (_positionTimer != null)
            {
                _positionTimer.Stop();
                _positionTimer = null;
            }

            if (_media != null)
            {
                try { _media.Stop(); } catch { }
                try { _media.Close(); } catch { }
                _media = null;
            }

            _positionSlider = null;
            _elapsedText = null;
            _durationText = null;
            _isDragging = false;
        }

        private static Image FindPreviewImage(FrameworkElement root)
        {
            if (root is Image image)
                return image;

            if (root is DependencyObject dependencyObject)
            {
                int count = VisualTreeHelper.GetChildrenCount(dependencyObject);

                for (int i = 0; i < count; i++)
                {
                    var child = VisualTreeHelper.GetChild(dependencyObject, i) as FrameworkElement;
                    var result = FindPreviewImage(child);

                    if (result != null)
                        return result;
                }
            }

            return null;
        }

        private static BitmapImage LoadEmbeddedThumbnail(string path)
        {
            using (var archive = ZipFile.OpenRead(path))
            {
                var entry = archive.Entries.FirstOrDefault(e =>
                        string.Equals(e.FullName.Replace('\\', '/'),
                            ThumbnailEntryName, StringComparison.OrdinalIgnoreCase))
                    ?? archive.Entries.FirstOrDefault(e =>
                        e.FullName.EndsWith("thumbnail.png", StringComparison.OrdinalIgnoreCase));

                if (entry == null)
                    return null;

                if (entry.Length <= 0 || entry.Length > MaxEmbeddedThumbnailBytes)
                    throw new InvalidDataException("The embedded thumbnail is missing or unexpectedly large.");

                using (var entryStream = entry.Open())
                using (var buffer = new MemoryStream())
                {
                    entryStream.CopyTo(buffer);
                    buffer.Position = 0;

                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.StreamSource = buffer;
                    bitmap.EndInit();
                    bitmap.Freeze();

                    return bitmap;
                }
            }
        }

        private static BitmapImage LoadBitmapFromFile(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = stream;
                bitmap.EndInit();
                bitmap.Freeze();
                return bitmap;
            }
        }

        private static string FindFirstRenderedPng(string directory, string requestedOutput)
        {
            var candidates = Directory.GetFiles(directory, "*.png", SearchOption.TopDirectoryOnly);

            if (File.Exists(requestedOutput))
                candidates = candidates
                    .OrderByDescending(p => string.Equals(p, requestedOutput, StringComparison.OrdinalIgnoreCase))
                    .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .ToArray();

            return candidates
                .Where(IsNonEmptyFile)
                .OrderBy(p => IsPageOneName(p) ? 0 : 1)
                .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }

        private static bool IsPageOneName(string path)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            return name.EndsWith("-1", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith("_1", StringComparison.OrdinalIgnoreCase)
                || name.Equals("render", StringComparison.OrdinalIgnoreCase);
        }

        private static string FindFirstRenderedWav(string directory, string requestedOutput)
        {
            if (File.Exists(requestedOutput) && IsNonEmptyFile(requestedOutput))
                return requestedOutput;

            return Directory.GetFiles(directory, "*.wav", SearchOption.TopDirectoryOnly)
                .Where(IsNonEmptyFile)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }

        private static bool IsNonEmptyFile(string path)
        {
            try { return new FileInfo(path).Length > 0; }
            catch { return false; }
        }

        private static Size GetSensibleWindowSize(int pixelWidth, int pixelHeight)
        {
            var workArea = SystemParameters.WorkArea;

            double maxWidth = Math.Max(workArea.Width * 0.6, 400);
            double maxHeight = Math.Max(workArea.Height * 0.85, 400);

            double scale = Math.Min(1.0,
                Math.Min(maxWidth / Math.Max(1, pixelWidth),
                         maxHeight / Math.Max(1, pixelHeight)));

            return new Size(
                Math.Max(pixelWidth * scale, 300),
                Math.Max(pixelHeight * scale, 300));
        }

        private static void RunOnUiThread(Action action)
        {
            var dispatcher = Application.Current?.Dispatcher;

            if (dispatcher == null || dispatcher.CheckAccess())
                action();
            else
                dispatcher.BeginInvoke(action);
        }

        private sealed class MuseScoreLocator
        {
            public static string Find()
            {
                lock (LocatorLock)
                {
                    if (_locatorHasRun)
                        return _cachedMuseScorePath;

                    _locatorHasRun = true;

                    var candidates = new List<string>();

                    string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                    string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

                    candidates.Add(Path.Combine(programFiles, "MuseScore 4", "bin", "MuseScore4.exe"));
                    candidates.Add(Path.Combine(programFiles, "MuseScore 3", "bin", "MuseScore3.exe"));

                    if (!string.IsNullOrEmpty(programFilesX86))
                    {
                        candidates.Add(Path.Combine(programFilesX86, "MuseScore 4", "bin", "MuseScore4.exe"));
                        candidates.Add(Path.Combine(programFilesX86, "MuseScore 3", "bin", "MuseScore3.exe"));
                    }

                    foreach (string candidate in candidates)
                    {
                        if (File.Exists(candidate))
                        {
                            _cachedMuseScorePath = candidate;
                            return _cachedMuseScorePath;
                        }
                    }

                    foreach (string executable in new[] { "MuseScore4.exe", "MuseScore3.exe", "mscore.exe" })
                    {
                        string fromPath = FindOnPath(executable);

                        if (!string.IsNullOrEmpty(fromPath))
                        {
                            _cachedMuseScorePath = fromPath;
                            return _cachedMuseScorePath;
                        }
                    }

                    _cachedMuseScorePath = FindAppPath("MuseScore4.exe")
                        ?? FindAppPath("MuseScore3.exe");

                    return _cachedMuseScorePath;
                }
            }

            private static string FindOnPath(string executable)
            {
                string path = Environment.GetEnvironmentVariable("PATH") ?? "";

                foreach (string directory in path.Split(Path.PathSeparator))
                {
                    try
                    {
                        if (string.IsNullOrWhiteSpace(directory))
                            continue;

                        string candidate = Path.Combine(directory.Trim(), executable);

                        if (File.Exists(candidate))
                            return candidate;
                    }
                    catch { }
                }

                return null;
            }

            private static string FindAppPath(string executable)
            {
                string[] registryPaths =
                {
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + executable,
                    @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths\" + executable
                };

                foreach (RegistryHive hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
                {
                    foreach (string registryPath in registryPaths)
                    {
                        try
                        {
                            using (var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default))
                            using (var key = baseKey.OpenSubKey(registryPath))
                            {
                                string value = key == null ? null : key.GetValue("") as string;

                                if (!string.IsNullOrEmpty(value) && File.Exists(value))
                                    return value;
                            }
                        }
                        catch { }
                    }
                }

                return null;
            }
        }

        private static class MuseScoreProcess
        {
            public static async Task<bool> RunMuseScoreExportAsync(
                string museScorePath,
                string inputPath,
                string outputPath,
                IEnumerable<string> extraArgs,
                TimeSpan timeout,
                CancellationToken cancellationToken)
            {
                // MuseScore versions can behave like a single-instance application.
                // Serialising CLI exports avoids the background high-res render and
                // an audio render fighting over the same MuseScore process/config.
                await MuseScoreExportLock.WaitAsync(cancellationToken).ConfigureAwait(false);

                try
                {
                    var args = new List<string>();
                    args.Add(Quote(inputPath));
                    args.Add("-o");
                    args.Add(Quote(outputPath));

                    if (extraArgs != null)
                        args.AddRange(extraArgs);

                    var psi = new ProcessStartInfo
                    {
                        FileName = museScorePath,
                        Arguments = string.Join(" ", args),
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        WorkingDirectory = Path.GetDirectoryName(inputPath)
                    };

                    using (var process = new Process { StartInfo = psi })
                    {
                        try
                        {
                            if (!process.Start())
                                return false;
                        }
                        catch
                        {
                            return false;
                        }

                        var stdout = process.StandardOutput.ReadToEndAsync();
                        var stderr = process.StandardError.ReadToEndAsync();

                        var exited = new TaskCompletionSource<bool>();
                        process.EnableRaisingEvents = true;
                        process.Exited += (s, e) => exited.TrySetResult(true);

                        Task timeoutTask = Task.Delay(timeout);
                        Task cancellationTask = Task.Delay(Timeout.Infinite, cancellationToken);

                        Task completed = await Task.WhenAny(exited.Task, timeoutTask, cancellationTask)
                            .ConfigureAwait(false);

                        if (completed != exited.Task)
                        {
                            TryKillProcessTree(process);
                            try { await exited.Task.ConfigureAwait(false); } catch { }
                            return false;
                        }

                        await Task.WhenAll(stdout, stderr).ConfigureAwait(false);

                        bool outputExists = File.Exists(outputPath) && IsNonEmptyFile(outputPath);
                        bool pngExists = Directory.GetFiles(
                                Path.GetDirectoryName(outputPath),
                                Path.GetFileNameWithoutExtension(outputPath) + "*.png",
                                SearchOption.TopDirectoryOnly)
                            .Any(IsNonEmptyFile);
                        bool wavExists = Directory.GetFiles(
                                Path.GetDirectoryName(outputPath),
                                Path.GetFileNameWithoutExtension(outputPath) + "*.wav",
                                SearchOption.TopDirectoryOnly)
                            .Any(IsNonEmptyFile);

                        return outputExists || pngExists || wavExists;
                    }
                }
                finally
                {
                    MuseScoreExportLock.Release();
                }
            }

            private static void TryKillProcessTree(Process process)
            {
                try
                {
                    if (process.HasExited)
                        return;
                }
                catch { return; }

                try
                {
                    // Process.Kill(entireProcessTree:true) is not available on
                    // .NET Framework 4.6.2, so use taskkill /T /F.
                    using (var killer = Process.Start(new ProcessStartInfo
                    {
                        FileName = "taskkill.exe",
                        Arguments = "/PID " + process.Id + " /T /F",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WindowStyle = ProcessWindowStyle.Hidden
                    }))
                    {
                        killer.WaitForExit(5000);
                    }
                }
                catch
                {
                    try { process.Kill(); } catch { }
                }
            }

            private static string Quote(string value)
            {
                // Windows command-line quoting for the simple file paths used here.
                return "\"" + value.Replace("\"", "\\\"") + "\"";
            }
        }

        private static class CacheManager
        {
            private static string Root =>
                Path.Combine(Path.GetTempPath(), "QuickLook.MsczViewer");

            private static string ThumbnailDirectory =>
                Path.Combine(Root, "thumbnails");

            private static string AudioDirectory =>
                Path.Combine(Root, "audio");

            private static string PdfDirectory =>
                Path.Combine(Root, "pdf");

            public static string GetThumbnailPath(string sourcePath)
            {
                EnsureDirectories();
                return Path.Combine(ThumbnailDirectory, GetKey(sourcePath) + ".png");
            }

            public static string GetAudioPath(string sourcePath)
            {
                EnsureDirectories();
                return Path.Combine(AudioDirectory, GetKey(sourcePath) + ".wav");
            }

            public static string GetPdfPath(string sourcePath)
            {
                EnsureDirectories();
                return Path.Combine(PdfDirectory, GetKey(sourcePath) + ".pdf");
            }

            public static void AtomicCopy(string source, string destination)
            {
                EnsureDirectories();

                string temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";

                try
                {
                    File.Copy(source, temp, true);

                    if (File.Exists(destination))
                        File.Delete(destination);

                    File.Move(temp, destination);
                }
                finally
                {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                }
            }

            public static void Cleanup()
            {
                EnsureDirectories();

                DateTime cutoff = DateTime.UtcNow.AddDays(-CacheMaxAgeDays);

                foreach (string file in Directory.GetFiles(Root, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(file) < cutoff)
                            File.Delete(file);
                    }
                    catch { }
                }

                var files = Directory.GetFiles(Root, "*", SearchOption.AllDirectories)
                    .Select(path =>
                    {
                        try
                        {
                            var info = new FileInfo(path);
                            return new CacheFile(info.FullName, info.Length, info.LastWriteTimeUtc);
                        }
                        catch
                        {
                            return null;
                        }
                    })
                    .Where(x => x != null)
                    .OrderBy(x => x.LastWriteUtc)
                    .ToList();

                long total = files.Sum(x => x.Length);

                foreach (var file in files)
                {
                    if (total <= CacheMaxBytes)
                        break;

                    try
                    {
                        File.Delete(file.Path);
                        total -= file.Length;
                    }
                    catch { }
                }

                TryDeleteEmptyDirectories(Path.Combine(Root, "work"));
            }

            private static void EnsureDirectories()
            {
                Directory.CreateDirectory(ThumbnailDirectory);
                Directory.CreateDirectory(AudioDirectory);
                Directory.CreateDirectory(PdfDirectory);
                Directory.CreateDirectory(Path.Combine(Root, "work"));
            }

            private static string GetKey(string sourcePath)
            {
                string fullPath = Path.GetFullPath(sourcePath);
                long ticks = File.GetLastWriteTimeUtc(fullPath).Ticks;
                string input = fullPath + "|" + ticks;

                using (var sha = SHA256.Create())
                {
                    byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(input));
                    return BitConverter.ToString(bytes)
                        .Replace("-", "")
                        .Substring(0, 16)
                        .ToLowerInvariant();
                }
            }

            public static void TryDeleteDirectory(string directory)
            {
                try
                {
                    if (Directory.Exists(directory))
                        Directory.Delete(directory, true);
                }
                catch { }
            }

            private static void TryDeleteEmptyDirectories(string directory)
            {
                try
                {
                    if (!Directory.Exists(directory))
                        return;

                    foreach (string child in Directory.GetDirectories(directory))
                        TryDeleteEmptyDirectories(child);

                    if (!Directory.EnumerateFileSystemEntries(directory).Any())
                        Directory.Delete(directory);
                }
                catch { }
            }

            private sealed class CacheFile
            {
                public CacheFile(string path, long length, DateTime lastWriteUtc)
                {
                    Path = path;
                    Length = length;
                    LastWriteUtc = lastWriteUtc;
                }

                public string Path { get; }
                public long Length { get; }
                public DateTime LastWriteUtc { get; }
            }
        }
    }
}
