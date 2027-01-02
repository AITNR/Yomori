using System.IO;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using Yomori.Contracts;

namespace Yomori;

internal sealed partial class WorkspaceWindow
{
    private async Task ShowShotsAsync()
    {
        var batch = _runIds.ElementAtOrDefault(_runs.SelectedIndex) ?? throw new InvalidOperationException("请先选择已结束的批次。");
        var epoch = View.Position.Epoch;
        var items = (await ReadAsync(new("shots", Target: batch), epoch)).Shots ?? [];
        if (items.Length == 0) throw new InvalidOperationException("此批次没有已归档的代理截图，请核对截图授权和工作区配置。");
        string Caption(ShotInfo row) => ChannelName(row.Channel) + " · " + (row.Stage switch
        {
            "before_kill" => "超时处理前", "after_kill" => "超时处理后", _ => "日志异常"
        });
        var picker = new ComboBox { ItemsSource = items.Select(Caption).ToArray(), SelectedIndex = 0, MinWidth = 280 };
        var choose = new ContentDialog { XamlRoot = Content.XamlRoot, Title = "选择通道和截图阶段", Content = picker,
            PrimaryButtonText = "查看", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        if (await choose.ShowAsync() != ContentDialogResult.Primary || _closed.IsCancellationRequested) return;
        var shot = items.ElementAtOrDefault(picker.SelectedIndex) ?? throw new InvalidOperationException("请重新选择截图。");
        if (shot.Size is < 45 or > 9 * 1024 * 1024) throw new InvalidDataException("截图大小超出限制。");
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream))
        {
            int offset = 0;
            while (offset < shot.Size)
            {
                var part = (await ReadAsync(new("shot-part", Target: batch, Channel: shot.Channel, Name: shot.Stage, Offset: offset), epoch)).ImageChunk;
                if (part == null || part.Length == 0 || part.Length > shot.Size - offset) throw new InvalidDataException("截图数据不完整。");
                writer.WriteBytes(part);
                offset += part.Length;
            }
            if (await writer.StoreAsync() != shot.Size || !await writer.FlushAsync()) throw new IOException("无法载入截图。");
            writer.DetachStream();
        }
        stream.Seek(0);
        var bitmap = new BitmapImage { DecodePixelWidth = 1280 };
        await bitmap.SetSourceAsync(stream);
        if (_closed.IsCancellationRequested || View.Position.Epoch != epoch) return;
        var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = Caption(shot),
            Content = new Image { Source = bitmap, MaxHeight = 540, Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform }, CloseButtonText = "关闭" };
        await dialog.ShowAsync();
    }
}
