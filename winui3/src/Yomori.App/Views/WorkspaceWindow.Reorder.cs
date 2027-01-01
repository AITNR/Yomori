using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace Yomori;

internal sealed partial class WorkspaceWindow
{
    private async Task ReorderAsync()
    {
        RequireClean();
        var slot = EditingSlot ?? throw new InvalidOperationException("请先选择要编辑的时段。");
        var basis = View;
        var version = basis.Profile?.Version ?? throw new InvalidOperationException("请刷新工作区设置。");
        var scope = _scope;
        var list = new StackPanel { Spacing = 6 };
        var summary = Text(14, "拖到某一步的上半区或下半区，或拖到通道末尾。每次确认移动一步。");
        var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = "调整当前时段队列",
            Content = new StackPanel { Spacing = 10, Children = { summary, new ScrollViewer { Content = list, MaxHeight = 380 } } },
            PrimaryButtonText = "确认移动", IsPrimaryButtonEnabled = false, CloseButtonText = "取消" };
        Item? drag = null;
        (Item Source, string Channel, int Index)? move = null;
        foreach (var channel in _items.Select(i => i.Channel).Concat(_channels).Distinct())
        {
            var steps = _items.Where(i => i.Channel == channel).ToArray();
            list.Children.Add(Text(16, ChannelName(channel) + (steps.FirstOrDefault()?.Enabled == false ? "（队列已停用）" : "")));
            foreach (var item in steps) AddTarget(item);
            AddTarget(null);

            void AddTarget(Item? item)
            {
                var row = Text(14, item == null ? "＋ 放到通道末尾" :
                    $"≡  {item.Index + 1}. {EntryName(item.Id, item.Seconds, item.Before)}{(item.Active ? "" : "（已停用）")}");
                row.IsTextSelectionEnabled = false;
                row.Padding = new Thickness(8);
                row.AllowDrop = true;
                if (item != null)
                {
                    row.CanDrag = true;
                    row.DragStarting += (_, e) =>
                    {
                        drag = item;
                        move = null;
                        dialog.IsPrimaryButtonEnabled = false;
                        summary.Text = "请放到目标位置。";
                        e.Data.RequestedOperation = DataPackageOperation.Move;
                        e.Data.SetText("Yomori.WorkspaceEntry");
                    };
                    row.DropCompleted += (_, _) => drag = null;
                }
                row.DragOver += (_, e) =>
                {
                    if (drag == null) return;
                    e.AcceptedOperation = DataPackageOperation.Move;
                    e.Handled = true;
                };
                row.Drop += (_, e) =>
                {
                    if (drag is not { } source) return;
                    e.Handled = true;
                    drag = null;
                    int index = item == null ? steps.Length : item.Index + (e.GetPosition(row).Y >= row.ActualHeight / 2 ? 1 : 0);
                    if (channel == source.Channel && index > source.Index) index--;
                    if (channel == source.Channel && index == source.Index) { summary.Text = "位置没有变化。"; return; }
                    move = (source, channel, index);
                    summary.Text = $"将{ChannelName(source.Channel)}第 {source.Index + 1} 步移到{ChannelName(channel)}第 {index + 1} 步。";
                    dialog.IsPrimaryButtonEnabled = true;
                };
                list.Children.Add(row);
            }
        }
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || move is not { } selected) return;
        var from = selected.Source;
        await SendAsync(new("move-entry", Guid.NewGuid(), basis.Revision, slot.Id, from.Id, Scope: scope,
            FromChannel: from.Channel, Index: from.Index, Channel: selected.Channel, Destination: selected.Index, Version: version));
        _entries.SelectedIndex = Array.FindIndex(_items, i => i.Channel == selected.Channel && i.Index == selected.Index && i.Id == from.Id);
    }
}
