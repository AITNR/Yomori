using System;
using System.IO;
using System.Text.Json;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Graphics;
using Windows.Storage.Streams;
using Yomori.Models;
using Yomori.Services;
using Path = System.IO.Path;

namespace Yomori.Views;

public sealed partial class TasksPage
{
    private bool _capturingSubtaskScreenshot;

    private void UpdateSubtaskScreenshotPanel(SubtaskConfig? draft)
    {
        SubtaskScreenshotPanel.Visibility = draft is null ? Visibility.Collapsed : Visibility.Visible;
        SubtaskScreenshotPreview.Source = null;
        SubtaskScreenshotStatus.Text = string.Empty;
        if (draft is null || string.IsNullOrWhiteSpace(draft.ProfilePath)) return;

        var preview = Path.ChangeExtension(draft.ProfilePath, ".preview.png");
        if (File.Exists(preview))
        {
            SubtaskScreenshotPreview.Source = new BitmapImage(new Uri(Path.GetFullPath(preview)));
        }
    }

    private bool IsEditingScreenshot(SubtaskConfig draft) =>
        _isPageLoaded && !VM.IsRunning && ReferenceEquals(_editingSubtaskDraft, draft)
        && SubtaskKindBox.SelectedIndex == 0;

    private async void OnCaptureSubtaskScreenshot(object sender, RoutedEventArgs e)
    {
        if (_capturingSubtaskScreenshot || _editingSubtaskDraft is not { } draft || !IsEditingScreenshot(draft)) return;

        _capturingSubtaskScreenshot = true;
        SubtaskScreenshotButton.IsEnabled = false;
        SubtaskScreenshotStatus.Text = "请在 Windows 选择器中选择应用窗口。";
        var diagnosticId = Guid.NewGuid().ToString("N")[..12];
        var showingPreview = false;
        try
        {
            if (App.MainWindow is not { } owner) return;
            using var snapshot = await SubtaskWindowCapture.PickAndCaptureAsync(owner.NativeHandle, diagnosticId);
            if (snapshot is null) return;
            showingPreview = true;
            await RunOnUiThreadAsync<Task>(async () =>
            {
                if (!IsEditingScreenshot(draft)) return;
                SubtaskScreenshotStatus.Text = string.Empty;
                var bitmap = new BitmapImage();
                using var png = new MemoryStream();
                snapshot.Image.Save(png, System.Drawing.Imaging.ImageFormat.Png);
                using var stream = new InMemoryRandomAccessStream();
                using (var writer = new DataWriter(stream))
                {
                    writer.WriteBytes(png.ToArray());
                    await writer.StoreAsync();
                    writer.DetachStream();
                }
                await RunOnUiThreadAsync<Task>(() => DecodeAndEditScreenshotAsync(draft, snapshot, bitmap, stream, diagnosticId)).Unwrap();
            }).Unwrap();
        }
        catch (Exception ex)
        {
            if (showingPreview) FailureLog.Write("subtask-capture.show-preview", ex, diagnosticId);
            DispatchToUi(() =>
            {
                if (IsEditingScreenshot(draft)) ShowToggleNotice($"无法截屏：{ex.Message}", "知道了", null);
            });
        }
        finally
        {
            DispatchToUi(() =>
            {
                _capturingSubtaskScreenshot = false;
                SubtaskScreenshotButton.IsEnabled = true;
                SubtaskScreenshotStatus.Text = string.Empty;
            });
        }
    }

    private async Task DecodeAndEditScreenshotAsync(SubtaskConfig draft, SubtaskWindowCapture.Snapshot snapshot,
        BitmapImage bitmap, InMemoryRandomAccessStream stream, string diagnosticId)
    {
        stream.Seek(0);
        await bitmap.SetSourceAsync(stream);
        await RunOnUiThreadAsync<Task>(() => EditScreenshotAsync(draft, snapshot, bitmap, diagnosticId)).Unwrap();
    }

    private Task EditScreenshotAsync(SubtaskConfig draft, SubtaskWindowCapture.Snapshot snapshot, BitmapImage bitmap,
        string diagnosticId)
    {
        if (!IsEditingScreenshot(draft)) return Task.CompletedTask;
        var image = new Image { Source = bitmap, Stretch = Stretch.Fill, IsHitTestVisible = false };
        var surface = new Grid { Background = new SolidColorBrush(Microsoft.UI.Colors.Black) };
        var overlay = new Canvas { IsHitTestVisible = false };
        var marker = new Ellipse
        {
            Width = 12, Height = 12, Fill = new SolidColorBrush(Microsoft.UI.Colors.Red),
            Stroke = new SolidColorBrush(Microsoft.UI.Colors.White), StrokeThickness = 1,
            Visibility = Visibility.Collapsed,
        };
        surface.Children.Add(image);
        surface.Children.Add(overlay);
        overlay.Children.Add(marker);

        var save = new Button { Content = "保存", IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(8) };
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Children.Add(surface);
        root.Children.Add(save);
        Grid.SetRow(save, 1);

        var window = new Window { Title = "选取点击位置", Content = root };
        if (window.AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
        }
        var bounds = snapshot.CaptureBounds;
        window.AppWindow.Move(new PointInt32(bounds.Left, bounds.Top));
        var area = DisplayArea.GetFromWindowId(window.AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var width = snapshot.Image.Width;
        var height = snapshot.Image.Height;
        var scale = Math.Min(1, Math.Min(Math.Max(1, area.Width - 24) / (double)width,
            Math.Max(1, area.Height - 120) / (double)height));
        window.AppWindow.ResizeClient(new SizeInt32(Math.Max(1, (int)(width * scale)), Math.Max(1, (int)(height * scale))));
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        // 将保存栏的实际高度加入客户区，让图片区域保持截图尺寸。
        root.Loaded += (_, _) =>
        {
            var dpi = GetDpiForWindow(hwnd) / 96.0;
            if (dpi <= 0) dpi = 1;
            window.AppWindow.ResizeClient(new SizeInt32(Math.Max(1, (int)(width * scale)),
                Math.Max(1, (int)(height * scale)) + (int)Math.Ceiling((save.ActualHeight + 16) * dpi)));
            var size = window.AppWindow.Size;
            window.AppWindow.Move(new PointInt32(
                Math.Clamp(bounds.Left, area.X, Math.Max(area.X, area.X + area.Width - size.Width)),
                Math.Clamp(bounds.Top, area.Y, Math.Max(area.Y, area.Y + area.Height - size.Height))));
        };

        var x = 0.0;
        var y = 0.0;
        void PlaceMarker()
        {
            Canvas.SetLeft(marker, x * surface.ActualWidth - marker.Width / 2);
            Canvas.SetTop(marker, y * surface.ActualHeight - marker.Height / 2);
        }
        surface.PointerPressed += (_, args) =>
        {
            var point = args.GetCurrentPoint(surface);
            if (!point.Properties.IsLeftButtonPressed || surface.ActualWidth <= 0 || surface.ActualHeight <= 0) return;
            x = Math.Clamp(point.Position.X / surface.ActualWidth, 0, 1);
            y = Math.Clamp(point.Position.Y / surface.ActualHeight, 0, 1);
            PlaceMarker();
            marker.Visibility = Visibility.Visible;
            save.IsEnabled = true;
        };
        surface.SizeChanged += (_, _) => PlaceMarker();
        save.Click += (_, _) =>
        {
            if (!IsEditingScreenshot(draft)) { window.Close(); return; }
            try
            {
                if (SaveScreenshotPoint(draft, snapshot, x, y, diagnosticId)) window.Close();
            }
            catch (Exception ex)
            {
                FailureLog.Write("subtask-capture.confirm-point", ex, diagnosticId);
                ShowToggleNotice($"无法保存截图：{ex.Message}", "知道了", null);
            }
        };
        var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult(true);
        window.Activate();
        return closed.Task;
    }

    private bool SaveScreenshotPoint(SubtaskConfig draft, SubtaskWindowCapture.Snapshot snapshot, double x, double y,
        string diagnosticId)
    {
        if (_editingSubtaskParent is not { } parent) return false;
        var index = parent.Subtasks.FindIndex(step => step.Id == draft.Id);
        if (index < 0) return false;

        var directory = Path.Combine(AppPaths.BaseDir, "gui_profiles");
        var profile = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".json");
        var preview = Path.ChangeExtension(profile, ".preview.png");
        var image = snapshot.Image;
        var (windowX, windowY) = snapshot.ToWindowRelative(x, y);
        var payload = new
        {
            version = 2,
            window = new { process = snapshot.Process + ".exe", titleContains = snapshot.Title },
            imageSize = new { w = snapshot.WindowBounds.Width, h = snapshot.WindowBounds.Height },
            coordinateSpace = "windowRect",
            steps = new[] { new { kind = "annotated", xRel = windowX, yRel = windowY, ms = 0 } },
        };
        var saved = false;
        var stage = "create-profile-directory";
        try
        {
            Directory.CreateDirectory(directory);
            stage = "render-marker";
            var ratio = Math.Min(1.0, 960.0 / Math.Max(image.Width, image.Height));
            using var marked = new System.Drawing.Bitmap(image, Math.Max(1, (int)(image.Width * ratio)),
                Math.Max(1, (int)(image.Height * ratio)));
            using (var graphics = System.Drawing.Graphics.FromImage(marked))
            {
                graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                var left = (float)(marked.Width * x - 6);
                var top = (float)(marked.Height * y - 6);
                graphics.FillEllipse(System.Drawing.Brushes.Red, left, top, 12, 12);
                graphics.DrawEllipse(System.Drawing.Pens.White, left, top, 12, 12);
            }
            stage = "write-marker-preview";
            marked.Save(preview, System.Drawing.Imaging.ImageFormat.Png);
            stage = "write-profile";
            File.WriteAllText(profile, JsonSerializer.Serialize(payload));
            stage = "save-subtask";
            var updated = parent.Subtasks.ToList();
            updated[index] = draft.Clone();
            updated[index].ProfilePath = profile;
            updated[index].Sanitize();
            saved = SaveSubtasksWithUndo(parent, updated);
            if (!saved)
            {
                FailureLog.Write("subtask-capture.save-subtask-rejected", correlation: diagnosticId);
                ShowToggleNotice("截图定位未能保存，请停止执行后重试。", "知道了", null);
                return false;
            }
            stage = "refresh-saved-marker";
            draft.ProfilePath = profile;
            UpdateSubtaskScreenshotPanel(draft);
            return true;
        }
        catch (Exception ex)
        {
            FailureLog.Write($"subtask-capture.{stage}", ex, diagnosticId);
            ShowToggleNotice(saved ? $"截图已保存，无法刷新预览：{ex.Message}" : $"无法保存截图：{ex.Message}", "知道了", null);
            return saved;
        }
        finally
        {
            if (!saved)
            {
                try { File.Delete(profile); }
                catch (Exception ex) { FailureLog.Write("subtask-capture.cleanup-profile", ex, diagnosticId); }
                try { File.Delete(preview); }
                catch (Exception ex) { FailureLog.Write("subtask-capture.cleanup-preview", ex, diagnosticId); }
            }
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);
}
