using System;
using System.ComponentModel;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Yomori.Views;

public sealed partial class SettingsPage
{
    // Text 只作草稿。尤其是端口和帧率，不能在每次输入或滚轮事件中重新配置服务。
    private sealed record NumberField(TextBox Box, int Min, int Max, Func<int> Read, Action<int> Commit);
    private NumberField[] _numberFields = Array.Empty<NumberField>();
    private NumberField? _editingNumber;
    private int _numberBeforeEdit;
    private int _wheelRemainder;

    private void InitializeNumberFields()
    {
        _numberFields = new[]
        {
            new NumberField(ShutdownDelayBox, 0, 86400, () => VM.Config.ShutdownDelaySeconds,
                value => VM.Config.ShutdownDelaySeconds = value),
            new NumberField(ConnectTimeoutBox, 15, 600, () => VM.RdpSettings.ConnectTimeoutSeconds,
                value => VM.RdpSettings.ConnectTimeoutSeconds = value),
            new NumberField(ExternalLogKeepBox, 1, 365, () => VM.Config.ExternalLogKeepFiles, SaveExternalLogKeep),
            new NumberField(McpPortBox, 1024, 65535, () => VM.Config.McpPort, SaveMcpPort),
            new NumberField(WindowVideoFpsBox, 1, 60, () => VM.Config.McpWindowVideoFps, SaveWindowVideoFps),
        };
        foreach (var field in _numberFields)
        {
            var box = field.Box;
            box.GotFocus += (_, _) => BeginNumberEdit(field);
            box.LostFocus += (_, _) =>
            {
                if (_editingNumber == field && box.FocusState == FocusState.Unfocused) EndNumberEdit();
            };
            box.PreviewKeyDown += OnNumberKeyDown;
            box.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(OnNumberWheel), true);
        }

        // 点不可聚焦的卡片或空白时也能退出；不拦截按钮点击、拖选和滚动手势。
        AddHandler(TappedEvent, new TappedEventHandler(OnSettingsTapped), true);
        var queue = DispatcherQueue;
        void OnNumberChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName is "ShutdownDelaySeconds" or "ConnectTimeoutSeconds" or "ExternalLogKeepFiles"
                or "McpPort" or "McpWindowVideoFps" or null or "")
                queue.TryEnqueue(SyncNumberFields);
        }
        Loaded += (_, _) =>
        {
            VM.Config.PropertyChanged -= OnNumberChanged;
            VM.Config.PropertyChanged += OnNumberChanged;
            VM.RdpSettings.PropertyChanged -= OnNumberChanged;
            VM.RdpSettings.PropertyChanged += OnNumberChanged;
            SyncNumberFields();
        };
        Unloaded += (_, _) =>
        {
            VM.Config.PropertyChanged -= OnNumberChanged;
            VM.RdpSettings.PropertyChanged -= OnNumberChanged;
            _editingNumber = null;
        };
    }

    private void SyncNumberFields()
    {
        if (_unloaded) return;
        foreach (var field in _numberFields)
        {
            var value = field.Read();
            if (field == _editingNumber)
            {
                if (field.Box.IsEnabled && value == _numberBeforeEdit) continue;
                // 外部同步优先；仍聚焦时从新值开始下一次编辑。
                _numberBeforeEdit = value;
                _wheelRemainder = 0;
                if (!field.Box.IsEnabled) _editingNumber = null;
            }
            field.Box.Text = value.ToString(CultureInfo.InvariantCulture);
        }
    }

    private void BeginNumberEdit(NumberField field)
    {
        if (_unloaded || !field.Box.IsEnabled || _editingNumber == field) return;
        EndNumberEdit();
        _editingNumber = field;
        _numberBeforeEdit = field.Read();
        _wheelRemainder = 0;
        // 等首次鼠标定位光标后再全选；不干扰后续单击和局部选择。
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_editingNumber == field && field.Box.SelectionLength == 0) field.Box.SelectAll();
        });
    }

    private void EndNumberEdit(bool cancel = false, bool moveFocus = false)
    {
        if (_editingNumber is not { } field) return;
        _editingNumber = null; // 移焦和回填可能再次引发 LostFocus。
        if (_unloaded) return;
        var box = field.Box;
        var current = field.Read();
        if (!cancel && !_syncing && IsLoaded && box.IsEnabled && current == _numberBeforeEdit)
        {
            if (!TryReadNumber(box, out var value) || value < field.Min || value > field.Max)
            {
                ShowSettingsStatus($"请输入 {field.Min}–{field.Max} 的整数，已恢复原值。");
            }
            else if (value != current)
            {
                field.Commit(value);
            }
        }
        box.Text = field.Read().ToString(CultureInfo.InvariantCulture);
        if (moveFocus && box.FocusState != FocusState.Unfocused) SettingsScroll.Focus(FocusState.Programmatic);
    }

    private static bool TryReadNumber(TextBox box, out int value) =>
        int.TryParse(box.Text, NumberStyles.None, CultureInfo.InvariantCulture, out value);

    private void OnSettingsTapped(object sender, TappedRoutedEventArgs e)
    {
        if (_editingNumber is not { Box: var box }) return;
        var p = e.GetPosition(box);
        if (p.X < 0 || p.Y < 0 || p.X >= box.ActualWidth || p.Y >= box.ActualHeight)
            EndNumberEdit(moveFocus: true);
    }

    private void OnNumberKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_editingNumber is not { } field || field.Box != sender) return;
        switch (e.Key)
        {
            case VirtualKey.Enter:
            case VirtualKey.Escape:
                e.Handled = true;
                EndNumberEdit(cancel: e.Key == VirtualKey.Escape, moveFocus: true);
                break;
            case VirtualKey.Up:
            case VirtualKey.Down:
                e.Handled = true;
                StepNumber(field, e.Key == VirtualKey.Up ? 1 : -1);
                break;
        }
    }

    private void OnNumberWheel(object sender, PointerRoutedEventArgs e)
    {
        if (_editingNumber is not { } field || field.Box != sender || !field.Box.IsEnabled) return;
        var point = e.GetCurrentPoint(field.Box);
        var p = point.Position;
        if (point.Properties.IsHorizontalMouseWheel || p.X < 0 || p.Y < 0 ||
            p.X >= field.Box.ActualWidth || p.Y >= field.Box.ActualHeight) return;
        e.Handled = true;
        _wheelRemainder += point.Properties.MouseWheelDelta;
        var steps = _wheelRemainder / 120;
        _wheelRemainder %= 120;
        if (steps != 0) StepNumber(field, steps);
    }

    private void StepNumber(NumberField field, int steps)
    {
        var start = TryReadNumber(field.Box, out var value) ? value : _numberBeforeEdit;
        var next = Math.Clamp((long)start + steps, field.Min, field.Max);
        field.Box.Text = next.ToString(CultureInfo.InvariantCulture);
        field.Box.SelectAll();
    }
}
