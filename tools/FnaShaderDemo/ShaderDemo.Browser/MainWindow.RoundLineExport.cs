using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ShaderDemo.Browser;

public partial class MainWindow
{
    // The scene is rendered on the WPF dispatcher; PNG encoding and FFmpeg run asynchronously.
    private async Task ShowRoundLineExportDialog(Window owner, FrameworkElement canvas,
        double durationSeconds, Action beginExport, Action<double> renderAtTime, Action endExport)
    {
        var bg = new SolidColorBrush(Color.FromRgb(17, 24, 39));
        var fg = new SolidColorBrush(Color.FromRgb(220, 232, 247));
        var muted = new SolidColorBrush(Color.FromRgb(153, 177, 204));
        var panelBrush = new SolidColorBrush(Color.FromRgb(30, 44, 64));
        var dialog = new Window
        {
            Title = "RoundLine / Export Studio", Owner = owner,
            Width = 660, Height = 730, MinWidth = 560, MinHeight = 590,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = bg, Foreground = fg, FontFamily = new FontFamily("Segoe UI")
        };
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var root = new StackPanel { Margin = new Thickness(24) };
        scroll.Content = root; dialog.Content = scroll;
        root.Children.Add(new TextBlock { Text = "EXPORT STUDIO", FontSize = 25, FontWeight = FontWeights.Bold });
        root.Children.Add(new TextBlock { Text = "Render your light show to PNG frames, GIF or MP4. Export can be cancelled.",
            Foreground = muted, Margin = new Thickness(0, 2, 0, 14), TextWrapping = TextWrapping.Wrap });
        TextBlock Section(string title)
        {
            var t = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(125, 195, 255)), Margin = new Thickness(0, 13, 0, 6) };
            root.Children.Add(t); return t;
        }
        Button ActionButton(string title, Action action)
        {
            var b = new Button { Content = title, Background = panelBrush, Foreground = fg,
                BorderBrush = new SolidColorBrush(Color.FromRgb(76, 107, 148)),
                Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 0, 7, 7), Cursor = System.Windows.Input.Cursors.Hand };
            b.Click += (_, _) => action(); return b;
        }
        TextBox Field(string value, int width)
        {
            return new TextBox { Text = value, Width = width, Background = panelBrush,
                Foreground = fg, BorderBrush = muted, Padding = new Thickness(7), Margin = new Thickness(0, 0, 10, 0) };
        }
        Section("Output formats");
        var formatRow = new WrapPanel(); root.Children.Add(formatRow);
        CheckBox Format(string title, bool initial)
        {
            var c = new CheckBox { Content = title, IsChecked = initial, Foreground = fg,
                Margin = new Thickness(0, 4, 22, 5) };
            formatRow.Children.Add(c); return c;
        }
        var png = Format("Keep PNG frames", true);
        var gif = Format("Animated GIF", true);
        var mp4 = Format("MP4 (H.264)", true);
        Section("Frame rate and output size");
        var settings = new WrapPanel(); root.Children.Add(settings);
        settings.Children.Add(new TextBlock { Text = "FPS", Foreground = muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0) });
        var fpsBox = Field("24", 55); settings.Children.Add(fpsBox);
        settings.Children.Add(new TextBlock { Text = "Scale", Foreground = muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0) });
        var scaleBox = new ComboBox { Width = 110, Background = panelBrush, Foreground = fg };
        foreach (var s in new[] { "50%", "100%", "150%", "200%" }) scaleBox.Items.Add(s);
        scaleBox.SelectedItem = "100%"; settings.Children.Add(scaleBox);
        root.Children.Add(new TextBlock { Text = $"Sequence duration: {durationSeconds:0.0}s. Frame rendering uses the existing safe WPF canvas.",
            Foreground = muted, Margin = new Thickness(0, 7, 0, 0) });
        Section("Output folder");
        var folderRow = new DockPanel(); root.Children.Add(folderRow);
        var folder = Field(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "FnaShaderDemo", "Exports", DateTime.Now.ToString("yyyyMMdd-HHmmss")), 480);
        folder.MinWidth = 250; folder.HorizontalAlignment = HorizontalAlignment.Stretch;
        DockPanel.SetDock(folder, Dock.Left); folderRow.Children.Add(folder);
        var browse = ActionButton("Browse…", () =>
        {
            var picker = new Microsoft.Win32.OpenFolderDialog { Title = "Select export folder" };
            if (picker.ShowDialog(dialog) == true) folder.Text = picker.FolderName;
        });
        folderRow.Children.Add(browse);
        Section("FFmpeg");
        var ffmpegStatus = new TextBlock { Text = "Checking for FFmpeg…", Foreground = muted, TextWrapping = TextWrapping.Wrap };
        root.Children.Add(ffmpegStatus);
        var ffmpegRow = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) }; root.Children.Add(ffmpegRow);
        string? ffmpegPath = null;
        bool installing = false, running = false;
        CancellationTokenSource? cancellation = null;
        async Task<string?> LocateFfmpeg()
        {
            try
            {
                var psi = new ProcessStartInfo("where.exe", "ffmpeg") { UseShellExecute = false,
                    RedirectStandardOutput = true, CreateNoWindow = true };
                using var process = Process.Start(psi);
                if (process == null) return null;
                string? path = await process.StandardOutput.ReadLineAsync();
                await process.WaitForExitAsync();
                return process.ExitCode == 0 && path != null && File.Exists(path) ? path : null;
            }
            catch { return null; }
        }
        async Task CheckFfmpeg()
        {
            ffmpegPath = await LocateFfmpeg();
            ffmpegStatus.Text = ffmpegPath == null
                ? "FFmpeg not detected on PATH. PNG export still works; install FFmpeg for GIF/MP4."
                : $"Ready: {ffmpegPath}";
        }
        var checkButton = ActionButton("Detect FFmpeg", () => _ = CheckFfmpeg());
        ffmpegRow.Children.Add(checkButton);
        var locateButton = ActionButton("Choose ffmpeg.exe", () =>
        {
            var picker = new OpenFileDialog { Filter = "FFmpeg executable|ffmpeg.exe|Executable|*.exe" };
            if (picker.ShowDialog(dialog) == true)
            {
                ffmpegPath = picker.FileName;
                ffmpegStatus.Text = $"Ready: {ffmpegPath}";
            }
        });
        ffmpegRow.Children.Add(locateButton);
        var installButton = ActionButton("Install FFmpeg (winget)", () => { });
        ffmpegRow.Children.Add(installButton);
        var status = new TextBlock { Text = "Ready to export", Foreground = fg, Margin = new Thickness(0, 12, 0, 6), TextWrapping = TextWrapping.Wrap };
        root.Children.Add(status);
        var progress = new ProgressBar { Height = 15, Minimum = 0, Maximum = 100, Value = 0 };
        root.Children.Add(progress);
        var actions = new WrapPanel { Margin = new Thickness(0, 13, 0, 0) }; root.Children.Add(actions);
        var exportButton = ActionButton("▶ Start export", () => { });
        var cancelButton = ActionButton("Cancel export", () => cancellation?.Cancel());
        cancelButton.IsEnabled = false;
        actions.Children.Add(exportButton); actions.Children.Add(cancelButton);
        actions.Children.Add(ActionButton("Open folder", () =>
        {
            if (Directory.Exists(folder.Text)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder.Text}\"") { UseShellExecute = true });
        }));
        installButton.Click += async (_, _) =>
        {
            if (installing || running) return;
            if (MessageBox.Show(dialog, "Install FFmpeg using Windows Package Manager (winget)?\n\nThis downloads and installs a third-party package. Continue?",
                    "Install FFmpeg", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            installing = true; installButton.IsEnabled = false;
            status.Text = "Installing FFmpeg with winget. Please wait…"; progress.IsIndeterminate = true;
            try
            {
                var psi = new ProcessStartInfo("winget", "install --id Gyan.FFmpeg -e --source winget --accept-package-agreements --accept-source-agreements")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                using var process = Process.Start(psi) ?? throw new InvalidOperationException("winget could not be started.");
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();
                var output = await stdout; var error = await stderr;
                status.Text = process.ExitCode == 0 ? "FFmpeg installed. Detect it or choose ffmpeg.exe if PATH hasn't refreshed."
                    : $"winget exited with code {process.ExitCode}: {error.Trim().Take(220).Aggregate("", (a, c) => a + c)}";
                await CheckFfmpeg();
            }
            catch (Exception ex) { status.Text = $"Installation failed: {ex.Message}"; }
            finally { installing = false; installButton.IsEnabled = true; progress.IsIndeterminate = false; }
        };
        // A dialog can be closed only when it is not rendering or installing.
        dialog.Closing += (_, e) =>
        {
            if (running || installing) { e.Cancel = true; cancellation?.Cancel(); status.Text = "Stopping…"; }
        };
        exportButton.Click += async (_, _) =>
        {
            if (running || installing) return;
            if (!int.TryParse(fpsBox.Text, out int fps) || fps < 1 || fps > 60)
            { MessageBox.Show(dialog, "FPS must be between 1 and 60."); return; }
            int frames = (int)Math.Ceiling(durationSeconds * fps);
            if (frames < 1 || frames > 7200)
            { MessageBox.Show(dialog, "Export is limited to 7,200 frames."); return; }
            double scale = scaleBox.SelectedItem?.ToString() switch { "50%" => .5, "150%" => 1.5, "200%" => 2, _ => 1 };
            if ((gif.IsChecked == true || mp4.IsChecked == true) && (ffmpegPath == null || !File.Exists(ffmpegPath)))
            { MessageBox.Show(dialog, "Choose or install FFmpeg, or uncheck GIF and MP4 to export PNG frames only."); return; }
            if (png.IsChecked != true && gif.IsChecked != true && mp4.IsChecked != true)
            { MessageBox.Show(dialog, "Select at least one output format."); return; }
            string destination = folder.Text.Trim();
            if (string.IsNullOrWhiteSpace(destination)) return;
            cancellation = new CancellationTokenSource();
            var token = cancellation.Token;
            running = true; beginExport(); exportButton.IsEnabled = false; cancelButton.IsEnabled = true;
            installButton.IsEnabled = false; progress.Value = 0;
            try
            {
                Directory.CreateDirectory(destination);
                // RenderTargetBitmap must run on WPF's UI thread; yield every frame so Cancel and repaint work.
                for (int i = 0; i < frames; i++)
                {
                    token.ThrowIfCancellationRequested();
                    renderAtTime(i / (double)fps);
                    canvas.UpdateLayout();
                    int w = Math.Max(2, (int)Math.Round(canvas.ActualWidth * scale));
                    int h = Math.Max(2, (int)Math.Round(canvas.ActualHeight * scale));
                    // Bitmap scaling is applied to the rendered canvas, not the scene's coordinates.
                    var bitmap = new RenderTargetBitmap(w, h, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
                    bitmap.Render(canvas);
                    bitmap.Freeze();
                    string framePath = System.IO.Path.Combine(destination, $"frame_{i:00000}.png");
                    // Frozen bitmap is safe to encode on a worker thread, keeping the dialog responsive.
                    await Task.Run(() =>
                    {
                        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                        using var stream = File.Create(framePath); encoder.Save(stream);
                    }, token);
                    progress.Value = 80.0 * (i + 1) / frames;
                    status.Text = $"Rendering frame {i + 1:N0} / {frames:N0}  •  {progress.Value:0}%";
                    await Dispatcher.Yield(DispatcherPriority.Background);
                }
                async Task Encode(string outputName, string filters, string codec)
                {
                    token.ThrowIfCancellationRequested();
                    status.Text = $"FFmpeg: encoding {outputName}…";
                    var psi = new ProcessStartInfo(ffmpegPath!) { WorkingDirectory = destination,
                        UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
                    foreach (var arg in new[] { "-y", "-framerate", fps.ToString(), "-i", "frame_%05d.png" }) psi.ArgumentList.Add(arg);
                    if (filters.Length > 0) { psi.ArgumentList.Add("-vf"); psi.ArgumentList.Add(filters); }
                    if (codec.Length > 0) { psi.ArgumentList.Add("-c:v"); psi.ArgumentList.Add(codec); }
                    psi.ArgumentList.Add(outputName);
                    using var process = Process.Start(psi) ?? throw new InvalidOperationException("FFmpeg could not start.");
                    var errors = process.StandardError.ReadToEndAsync();
                    var output = process.StandardOutput.ReadToEndAsync();
                    using var registration = token.Register(() => { try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { } });
                    await process.WaitForExitAsync(token);
                    await output;
                    string errorText = await errors;
                    if (process.ExitCode != 0) throw new InvalidOperationException($"FFmpeg failed ({process.ExitCode}): {errorText[^Math.Min(500, errorText.Length)..]}");
                }
                if (mp4.IsChecked == true)
                {
                    // Even dimensions required for yuv420p.
                    await Encode("roundline.mp4", "pad=ceil(iw/2)*2:ceil(ih/2)*2,format=yuv420p", "libx264");
                    progress.Value = 90;
                }
                if (gif.IsChecked == true)
                {
                    await Encode("roundline.gif", "fps=15,scale=640:-2:flags=lanczos", "gif");
                }
                if (png.IsChecked != true)
                {
                    status.Text = "Removing intermediate PNG frames…";
                    foreach (var path in Directory.EnumerateFiles(destination, "frame_*.png"))
                    { token.ThrowIfCancellationRequested(); File.Delete(path); }
                }
                progress.Value = 100;
                status.Text = $"Export complete! Files saved in {destination}";
            }
            catch (OperationCanceledException) { status.Text = "Export cancelled. Any completed files remain in the output folder."; }
            catch (Exception ex) { status.Text = $"Export failed: {ex.Message}"; }
            finally
            {
                endExport(); running = false; exportButton.IsEnabled = true; cancelButton.IsEnabled = false;
                installButton.IsEnabled = true; cancellation.Dispose(); cancellation = null;
            }
        };
        dialog.Show();
        await CheckFfmpeg();
    }
}
