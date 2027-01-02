using System;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Yomori.Views;

public sealed partial class SettingsPage
{
    // Text 只作草稿。尤其是端口和帧率，不能在每次输入或滚轮事件中重新配置服务。
    private sealed record NumberField(TextBox Box, int Min, int Max, Func<int> Read, Func<int, Task> Commit);
    private NumberField[] _numberFields = Array.Empty<NumberField>();
    private NumberField? _editingNumber;
    private readonly System.Collections.Generic.HashSet<NumberField> _conflictingNumbers = new();
    private long _numberGeneration;
    private int _numberBeforeEdit;
    private int _wheelRemainder;

    private void InitializeNumberFields()
    {
        _numberFields = new[]
        {
            new NumberField(ShutdownDelayBox, 0, 86400, () => VM.CaptureSettingsUiSnapshot().ShutdownDelaySeconds,
                value => VM.SetShutdownDelaySecondsAsync(value)),
            new NumberField(ConnectTimeoutBox, Models.RdpConfig.MinConnectTimeout, Models.RdpConfig.MaxConnectTimeout, () => VM.CaptureSettingsUiSnapshot().ConnectTimeoutSeconds,
                value => VM.SetConnectTimeoutSecondsAsync(value)),
            new NumberField(ExternalLogKeepBox, 1, 365, () => VM.CaptureSettingsUiSnapshot().ExternalLogKeepFiles,
                SaveExternalLogKeep),
            new NumberField(McpPortBox, 1024, 65535, () => VM.CaptureMcpUiSnapshot().Port, SaveMcpPort),
            new NumberField(WindowVideoFpsBox, 1, 60, () => VM.CaptureMcpUiSnapshot().WindowVideoFps,
                SaveWindowVideoFps),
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
        void OnNumberChanged()
        {
            var generation = _loadGeneration;
            queue.TryEnqueue(() =>
            {
                if (IsCurrentLoad(generation)) SyncNumberFields();
            });
        }
        Loaded += (_, _) =>
        {
            VM.SettingsNumericValuesChanged -= OnNumberChanged;
            VM.SettingsNumericValuesChanged += OnNumberChanged;
            SyncNumberFields();
        };
        Unloaded += (_, _) =>
        {
            VM.SettingsNumericValuesChanged -= OnNumberChanged;
            _editingNumber = null;
            _conflictingNumbers.Clear();
            VM.SetSettingsDraft("number", false);
        };
    }

    private void SyncNumberFields()
    {
        if (_unloaded) return;
        foreach (var field in _numberFields)
        {
            var value = field.Read();
            if (field == _editingNumber && field.Box.IsEnabled) continue;
            if (field == _editingNumber) _editingNumber = null;
            if (_conflictingNumbers.Contains(field) && field.Box.IsEnabled &&
                (!TryReadNumber(field.Box, out var draft) || draft != value)) continue;
            _conflictingNumbers.Remove(field);
            field.Box.Text = value.ToString(CultureInfo.InvariantCulture);
        }
        VM.SetSettingsDraft("number", _editingNumber != null || _conflictingNumbers.Count != 0);
    }

    private void BeginNumberEdit(NumberField field)
    {
        if (_unloaded || !field.Box.IsEnabled || _editingNumber == field) return;
        EndNumberEdit();
        _editingNumber = field;
        _numberGeneration = VM.SettingsGeneration;
        VM.SetSettingsDraft("number", true);
        _numberBeforeEdit = field.Read();
        _wheelRemainder = 0;
        // 等首次鼠标定位光标后再全选；不干扰后续单击和局部选择。
        var generation = _loadGeneration;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (IsCurrentLoad(generation) && _editingNumber == field && field.Box.SelectionLength == 0)
                field.Box.SelectAll();
        });
    }

    private async void EndNumberEdit(bool cancel = false, bool moveFocus = false, bool explicitSubmit = false)
    {
        if (_editingNumber is not { } field) return;
        _editingNumber = null; // 移焦和回填可能再次引发 LostFocus。
        if (_unloaded) return;
        var box = field.Box;
        var current = field.Read();
        var conflict = _conflictingNumbers.Remove(field);
        VM.SetSettingsDraft("number", _conflictingNumbers.Count != 0);
        if (!cancel && !_syncing && IsLoaded && box.IsEnabled)
        {
            if (!TryReadNumber(box, out var value) || value < field.Min || value > field.Max)
            {
                ShowSettingsStatus($"请输入 {field.Min}–{field.Max} 的整数，已恢复原值。");
            }
            else if (value != current && (conflict || value != _numberBeforeEdit))
            {
                if (_numberGeneration != VM.SettingsGeneration || current != _numberBeforeEdit || (conflict && !explicitSubmit))
                {
                    _conflictingNumbers.Add(field);
                    VM.SetSettingsDraft("number", true);
                    ShowSettingsStatus($"后台当前值为 {current}，已保留输入。请重新聚焦后按 Enter 确认，或按 Esc 放弃。");
                    if (moveFocus && box.FocusState != FocusState.Unfocused) SettingsScroll.Focus(FocusState.Programmatic);
                    return;
                }
                var generation = _loadGeneration;
                await field.Commit(value);
                if (!IsCurrentLoad(generation) || _editingNumber == field) return;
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
                EndNumberEdit(cancel: e.Key == VirtualKey.Escape, moveFocus: true, explicitSubmit: e.Key == VirtualKey.Enter);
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
