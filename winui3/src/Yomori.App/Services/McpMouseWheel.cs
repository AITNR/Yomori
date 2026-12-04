using System;
using System.Threading.Tasks;
using Yomori.Models;

namespace Yomori.Services;

/// <summary>
/// 受控垂直滚轮序列：先移动到目标坐标并确认派发回执，再按格（1 格 = 120 旋转单位）逐条下发并等待回执。
/// 正值向上滚动，负值向下滚动，不把多格合并为单次大脉冲，避免游戏 UI 列表吞滚动。
/// </summary>
internal static class McpMouseWheel
{
    internal const int MoveSettleMilliseconds = 70;
    internal const int StepDelayMilliseconds = 25;
    internal const int MaxSteps = 100;

    internal static async Task ExecuteAsync(
        Func<uint, ushort, ushort, Task<bool>> send,
        Func<Task> validate,
        ushort x,
        ushort y,
        int delta,
        Func<int, Task>? delay = null)
    {
        if (delta == 0 || Math.Abs((long)delta) > MaxSteps)
        {
            throw new ArgumentOutOfRangeException(nameof(delta), $"delta 必须是非零且绝对值不超过 {MaxSteps} 的整数。");
        }

        delay ??= milliseconds => Task.Delay(milliseconds);
        await validate().ConfigureAwait(false);

        if (!await send(YcnPointerFlags.Move, x, y).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Wheel pointer movement was not dispatched.");
        }

        await delay(MoveSettleMilliseconds).ConfigureAwait(false);
        await validate().ConfigureAwait(false);

        var (flags, units, _) = RdpInputMapper.MapWheel(delta > 0 ? (int)YcnPointerFlags.WheelUnitsPerDetent : -(int)YcnPointerFlags.WheelUnitsPerDetent);
        var wire = flags | units;
        var steps = Math.Abs(delta);

        for (var i = 0; i < steps; i++)
        {
            if (i > 0)
            {
                await delay(StepDelayMilliseconds).ConfigureAwait(false);
                await validate().ConfigureAwait(false);
            }

            if (!await send(wire, x, y).ConfigureAwait(false))
            {
                throw new InvalidOperationException($"Wheel step {i + 1}/{steps} was not dispatched.");
            }
        }
    }
}
