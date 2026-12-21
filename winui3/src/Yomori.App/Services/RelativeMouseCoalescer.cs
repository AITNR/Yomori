// -*- coding: utf-8 -*-
// 相对鼠标模式的高频增量合并器与 Win32 Raw Input / WH_MOUSE_LL 结构解析（纯 BCL，便于回归单测）。
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Yomori.Services;

internal static class RelativeMouseButtons
{
    public const int Left = 1 << 0;
    public const int Right = 1 << 1;
    public const int Middle = 1 << 2;
    public const int X1 = 1 << 3;
    public const int X2 = 1 << 4;
    public const int All = Left | Right | Middle | X1 | X2;
}

internal readonly record struct RelativeMousePacket(
    int Dx,
    int Dy,
    int DownMask,
    int UpMask,
    int Wheel,
    bool ReleaseAll);

/// <summary>
/// 高频相对鼠标事件合并器：
/// - 连续移动与滚轮在待发尾槽中 O(1) 累加并夹紧，防止高回报率鼠标刷爆 TCP；
/// - 鼠标按放发生时先把此前积攒的位移压入有序队列，保证「移动先于点击」；
/// - <see cref="RequestReleaseAll"/> 清空旧队列并优先输出 <c>releaseAll=true</c>，退出时绝不留卡键。
/// </summary>
internal sealed class RelativeMouseCoalescer
{
    public const int MaxDeltaPerPacket = 10_000;
    public const int MaxWheelPerPacket = 2_880;
    public const int MaxQueuedEvents = 128;

    private readonly object _gate = new();
    private readonly Queue<RelativeMousePacket> _events = new(16);
    private int _pendingDx;
    private int _pendingDy;
    private int _pendingWheel;
    private int _heldButtons;
    private bool _releaseAll;

    public int HeldButtons
    {
        get { lock (_gate) return _heldButtons; }
    }

    public bool HasPending
    {
        get { lock (_gate) return _releaseAll || _events.Count > 0 || _pendingDx != 0 || _pendingDy != 0 || _pendingWheel != 0; }
    }

    public void AddMove(int dx, int dy)
    {
        if (dx == 0 && dy == 0) return;
        lock (_gate)
        {
            if (_releaseAll) return;
            _pendingDx = ClampLong((long)_pendingDx + dx, -MaxDeltaPerPacket, MaxDeltaPerPacket);
            _pendingDy = ClampLong((long)_pendingDy + dy, -MaxDeltaPerPacket, MaxDeltaPerPacket);
        }
    }

    public void AddWheel(int wheelDelta)
    {
        if (wheelDelta == 0) return;
        lock (_gate)
        {
            if (_releaseAll) return;
            _pendingWheel = ClampLong((long)_pendingWheel + wheelDelta, -MaxWheelPerPacket, MaxWheelPerPacket);
        }
    }

    public bool RecordButton(int buttonBit, bool isDown)
    {
        var bit = buttonBit & RelativeMouseButtons.All;
        if (bit == 0) return false;
        lock (_gate)
        {
            if (_releaseAll) return false;
            if (_pendingDx != 0 || _pendingDy != 0 || _pendingWheel != 0)
            {
                EnqueueEventLocked(new RelativeMousePacket(_pendingDx, _pendingDy, 0, 0, _pendingWheel, false), urgent: false);
                _pendingDx = 0;
                _pendingDy = 0;
                _pendingWheel = 0;
            }
            if (isDown) _heldButtons |= bit;
            else _heldButtons &= ~bit;
            EnqueueEventLocked(new RelativeMousePacket(0, 0, isDown ? bit : 0, isDown ? 0 : bit, 0, false), urgent: !isDown);
            return true;
        }
    }

    public void RequestReleaseAll()
    {
        lock (_gate)
        {
            _events.Clear();
            _pendingDx = 0;
            _pendingDy = 0;
            _pendingWheel = 0;
            _heldButtons = 0;
            _releaseAll = true;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _events.Clear();
            _pendingDx = 0;
            _pendingDy = 0;
            _pendingWheel = 0;
            _heldButtons = 0;
            _releaseAll = false;
        }
    }

    public bool TryDequeue(out RelativeMousePacket packet)
    {
        lock (_gate)
        {
            if (_releaseAll)
            {
                _releaseAll = false;
                packet = new RelativeMousePacket(0, 0, 0, 0, 0, true);
                return true;
            }
            if (_events.Count > 0)
            {
                packet = _events.Dequeue();
                return true;
            }
            if (_pendingDx != 0 || _pendingDy != 0 || _pendingWheel != 0)
            {
                packet = new RelativeMousePacket(_pendingDx, _pendingDy, 0, 0, _pendingWheel, false);
                _pendingDx = 0;
                _pendingDy = 0;
                _pendingWheel = 0;
                return true;
            }
            packet = default;
            return false;
        }
    }

    private void EnqueueEventLocked(RelativeMousePacket item, bool urgent)
    {
        if (_events.Count >= MaxQueuedEvents)
        {
            if (!urgent) return;
            _events.Dequeue();
        }
        _events.Enqueue(item);
    }

    private static int ClampLong(long value, int min, int max) =>
        value < min ? min : (value > max ? max : (int)value);
}

/// <summary>
/// Win32 <c>RAWINPUT</c>（鼠标）与 <c>MSLLHOOKSTRUCT</c> 的精确内存布局与解析函数。
/// </summary>
internal static class RelativeMouseNativeLayout
{
    public const uint RimTypeMouse = 0;
    public const ushort MouseMoveAbsolute = 0x0001;
    public const uint LlmhfInjectedMask = 0x00000003u;

    public const int WmMouseMove = 0x0200;
    public const int WmLButtonDown = 0x0201;
    public const int WmLButtonUp = 0x0202;
    public const int WmRButtonDown = 0x0204;
    public const int WmRButtonUp = 0x0205;
    public const int WmMButtonDown = 0x0207;
    public const int WmMButtonUp = 0x0208;
    public const int WmMouseWheel = 0x020A;
    public const int WmXButtonDown = 0x020B;
    public const int WmXButtonUp = 0x020C;

    [StructLayout(LayoutKind.Sequential)]
    internal struct RawInputHeader
    {
        public uint Type;
        public uint Size;
        public IntPtr Device;
        public IntPtr WParam;
    }

    [StructLayout(LayoutKind.Explicit)]
    internal struct RawMouse
    {
        [FieldOffset(0)] public ushort Flags;
        [FieldOffset(4)] public ushort ButtonFlags;
        [FieldOffset(6)] public ushort ButtonData;
        [FieldOffset(8)] public uint RawButtons;
        [FieldOffset(12)] public int LastX;
        [FieldOffset(16)] public int LastY;
        [FieldOffset(20)] public uint ExtraInformation;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RawInputMouse
    {
        public RawInputHeader Header;
        public RawMouse Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MsllHookStruct
    {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    public static bool TryParseRawMouse(ReadOnlySpan<byte> buffer, out int dx, out int dy)
    {
        dx = 0;
        dy = 0;
        if (!MemoryMarshal.TryRead<RawInputMouse>(buffer, out var raw)) return false;
        if (raw.Header.Type != RimTypeMouse) return false;
        if ((raw.Mouse.Flags & MouseMoveAbsolute) != 0) return false;
        if (raw.Mouse.LastX == 0 && raw.Mouse.LastY == 0) return false;
        dx = raw.Mouse.LastX;
        dy = raw.Mouse.LastY;
        return true;
    }

    /// <summary>
    /// 映射 <c>WH_MOUSE_LL</c> 消息。返回 true 表示应在本地拦截该消息；
    /// 对 <see cref="WmMouseMove"/> 返回 true 且输出全 0（本地抑制光标移动，增量改由 WM_INPUT 采集）。
    /// </summary>
    public static bool TryMapHookMouseMessage(
        int message, uint mouseData, uint flags, out int downMask, out int upMask, out int wheel)
    {
        downMask = 0;
        upMask = 0;
        wheel = 0;
        if ((flags & LlmhfInjectedMask) != 0) return false;

        switch (message)
        {
            case WmMouseMove:
                return true;
            case WmLButtonDown:
                downMask = RelativeMouseButtons.Left;
                return true;
            case WmLButtonUp:
                upMask = RelativeMouseButtons.Left;
                return true;
            case WmRButtonDown:
                downMask = RelativeMouseButtons.Right;
                return true;
            case WmRButtonUp:
                upMask = RelativeMouseButtons.Right;
                return true;
            case WmMButtonDown:
                downMask = RelativeMouseButtons.Middle;
                return true;
            case WmMButtonUp:
                upMask = RelativeMouseButtons.Middle;
                return true;
            case WmXButtonDown:
                downMask = MapXButton((ushort)(mouseData >> 16));
                return downMask != 0;
            case WmXButtonUp:
                upMask = MapXButton((ushort)(mouseData >> 16));
                return upMask != 0;
            case WmMouseWheel:
                wheel = unchecked((short)(mouseData >> 16));
                return true;
            default:
                return false;
        }
    }

    private static int MapXButton(ushort xButton) => xButton switch
    {
        1 => RelativeMouseButtons.X1,
        2 => RelativeMouseButtons.X2,
        _ => 0,
    };
}
