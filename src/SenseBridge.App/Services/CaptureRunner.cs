using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SenseBridge.App.Localization;
using SenseBridge.App.ViewModels;
using SenseBridge.Diagnostics;
using Serilog;

namespace SenseBridge.App.Services;

/// <summary>
/// Walks the pages of the off-screen window (<see cref="CaptureOptions"/>) and saves each as a PNG drawn on the solid
/// window colour (the Mica backdrop is Windows' own and is not in a picture). Then the window closes, and with it the
/// demo's background process. <c>layout.txt</c> next to the pictures lists every text that is cut off or drawn over
/// something (<see cref="LayoutAudit"/>).
/// </summary>
internal sealed class CaptureRunner(MainWindow window, ShellViewModel shell, OnboardingViewModel onboarding, CaptureOptions options)
{
    /// <summary>Long enough for a page to be built, get its data and draw its first live frames.</summary>
    private static readonly TimeSpan PageSettle = TimeSpan.FromMilliseconds(900);

    private readonly List<string> _faults = [];
    private int _saved;

    public async Task RunAsync()
    {
        try
        {
            // The demo controller connects and starts sending first.
            await Task.Delay(TimeSpan.FromSeconds(2));
            var pages = shell.NavItems.Select(n => n.Key).Append(shell.SettingsItem.Key).ToList();
            foreach (var language in options.Languages)
            {
                Loc.Instance.SetLanguage(language);
                foreach (var (width, height) in options.Sizes)
                {
                    window.Width = width;
                    window.Height = height;
                    var folder = Path.Combine(options.Directory, language, string.Create(CultureInfo.InvariantCulture, $"{width}x{height}"));
                    foreach (var page in pages)
                    {
                        shell.Navigate(page);
                        await Task.Delay(PageSettle);
                        SaveAll(folder, page);
                        Audit(window.CaptureRoot, folder, page);
                        await SaveRestAsync(folder, page);
                    }
                    // The first-run tour, step by step, over the last page.
                    onboarding.Open();
                    for (var step = 0; step < OnboardingViewModel.StepCount; step++)
                    {
                        // From the purpose step on, the pictures show a choice and what it leads to.
                        if (step == 2) onboarding.Purposes[(int)OnboardingPurpose.XboxGames].IsSelected = true;
                        onboarding.Step = step;
                        await Task.Delay(TimeSpan.FromMilliseconds(350));
                        var name = string.Create(CultureInfo.InvariantCulture, $"onboarding-{step + 1}");
                        SaveAll(folder, name);
                        // The tour lies over the page, so it is looked at on its own.
                        Audit(window.CaptureTour, folder, name);
                    }
                    onboarding.IsOpen = false;
                }
            }
            await File.WriteAllLinesAsync(Path.Combine(options.Directory, "layout.txt"), _faults);
            Log.Information("Capture: {Count} pictures in {Folder}, {Faults} layout faults", _saved, options.Directory, _faults.Count);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Log.Error(ex, "Capture failed");
        }
        finally
        {
            window.Close();
        }
    }

    private void Audit(FrameworkElement root, string folder, string name)
    {
        root.UpdateLayout();
        var where = Path.GetRelativePath(options.Directory, Path.Combine(folder, name));
        _faults.AddRange(LayoutAudit.Find(root).Select(fault => $"{where}: {fault}"));
    }

    /// <summary>A page longer than the window: one more picture per screenful further down (page-2, page-3…), then back up.</summary>
    private async Task SaveRestAsync(string folder, string page)
    {
        if (window.CaptureScroller is not { ScrollableHeight: > 1 } scroller) return;
        for (var part = 2; part <= 8 && scroller.VerticalOffset < scroller.ScrollableHeight - 1; part++)
        {
            // A little overlap, so nothing falls between two pictures.
            scroller.ScrollToVerticalOffset(Math.Min(scroller.ScrollableHeight, scroller.VerticalOffset + scroller.ViewportHeight - 48));
            await Task.Delay(TimeSpan.FromMilliseconds(250));
            SaveAll(folder, string.Create(CultureInfo.InvariantCulture, $"{page}-{part}"));
        }
        scroller.ScrollToVerticalOffset(0);
    }

    private void SaveAll(string folder, string name)
    {
        foreach (var scale in options.Scales)
            Save(window.CaptureRoot, Path.Combine(folder, string.Create(CultureInfo.InvariantCulture, $"{name}@{scale}x.png")), scale);
    }

    private void Save(FrameworkElement root, string path, double scale)
    {
        window.PrepareCapture();
        root.UpdateLayout();
        var (width, height) = (root.ActualWidth, root.ActualHeight);
        // Through a brush, so the picture starts at the element's corner wherever the window chrome placed it.
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
            context.DrawRectangle(new VisualBrush(root) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null,
                new Rect(0, 0, width, height));
        var bitmap = new RenderTargetBitmap((int)Math.Round(width * scale), (int)Math.Round(height * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var file = File.Create(path)) encoder.Save(file);
        _saved++;
    }
}
