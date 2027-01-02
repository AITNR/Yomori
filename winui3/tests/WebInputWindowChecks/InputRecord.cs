namespace WebInputWindowChecks;

// All rectangles and WM_MOUSE coordinates are physical pixels. Client is relative to the DWM frame.
internal readonly record struct Surface(Size Frame, Rectangle Client, int Dpi)
{
    private static bool ValidSide(int n) => n is >= 64 and <= 8192 && (n & 1) == 0;
    internal bool Valid => Dpi > 0 && ValidSide(Frame.Width) && ValidSide(Frame.Height) &&
        Client.Width >= 3 && Client.Height >= 3 && new Rectangle(Point.Empty, Frame).Contains(Client);

    internal Point Target(int index)
    {
        static int Pixel(int part, int length) => part switch { 0 => 0, 1 => length / 2, _ => length - 1 };
        return new(Pixel(index % 3, Client.Width), Pixel(index / 3, Client.Height));
    }

    internal Point FramePoint(Point client) => new(Client.X + client.X, Client.Y + client.Y);
}

[Flags]
internal enum Button { None = 0, Left = 1, Right = 2, Shift = 4, Key = 8 }

// Only one W5 action may be held, optionally preceded by Shift. Do not infer a release from focus loss.
internal sealed class InputRecord
{
    private const Button Mouse = Button.Left | Button.Right;
    private readonly Queue<string> _recent = new();
    private Point _last;
    private bool _drag;

    internal Button Held { get; private set; }
    internal int Received { get; private set; }
    internal int Downs { get; private set; }
    internal int Ups { get; private set; }
    internal int Releases { get; private set; }
    internal int UnpairedUps { get; private set; }
    internal int Moves { get; private set; }
    internal int DragMoves { get; private set; }
    internal int Drags { get; private set; }
    internal int Errors { get; private set; }
    internal int Misses { get; private set; }
    internal int[] Hits { get; } = new int[9];
    internal IEnumerable<string> Recent => _recent;

    internal static bool Supported(int msg) => msg is 0x100 or 0x101 or 0x200 or 0x201 or 0x202 or 0x204 or 0x205;

    internal void Observe(Surface surface, int msg, nint flags, nint data)
    {
        if (!Supported(msg)) return;
        Received++;
        var button = msg switch
        {
            0x100 or 0x101 => flags == 16 ? Button.Shift : Button.Key,
            0x201 or 0x202 => Button.Left,
            0x204 or 0x205 => Button.Right,
            _ => Button.None
        };
        bool up = msg is 0x101 or 0x202 or 0x205;
        bool move = msg == 0x200;
        if (move) Moves++;
        else if (up) Ups++;
        else Downs++;

        // Never keep virtual keys, scan codes, text or keyboard message parameters.
        string action = move ? "Move" : $"{button} {(up ? "up" : "down")}";
        Point point = default;
        if (msg >= 0x200)
        {
            point = new(unchecked((short)data), unchecked((short)(data >> 16)));
            action += $" ({point.X},{point.Y})";
            if (!surface.Valid || (uint)point.X >= surface.Client.Width || (uint)point.Y >= surface.Client.Height)
            {
                Add(action + " 越界", true);
                return;
            }
            var expected = up ? Held & ~button : Held | button;
            if (flags != (int)(expected & (Mouse | Button.Shift)))
            {
                Add(action + " 按钮状态不符", true);
                return;
            }
        }

        if (move)
        {
            if (Held != Button.None && ((Held & Mouse) == 0 || point == _last))
            {
                Add(action + " 无效移动", true);
                return;
            }
            if ((Held & Mouse) != 0)
            {
                DragMoves++;
                _drag = true;
                _last = point;
            }
        }
        else if (!up)
        {
            if (Held != Button.None && (Held != Button.Shift || button == Button.Shift))
            {
                Add(action + " 重复或乱序按下", true);
                return;
            }
            Held |= button;
            _last = point;
            _drag = false;
        }
        else
        {
            if ((Held & button) == 0)
            {
                UnpairedUps++;
                Add(action + " 没有对应按下", true);
                return;
            }
            if ((button == Button.Shift && Held != Button.Shift) || ((button & Mouse) != 0 && point != _last))
            {
                Add(action + " 释放顺序或坐标错误", true);
                return;
            }
            Held &= ~button;
            Releases++;
            if ((button & Mouse) != 0)
            {
                if (_drag) Drags++;
                else
                {
                    int hit = 0;
                    while (hit < Hits.Length && surface.Target(hit) != point) hit++;
                    if (hit == Hits.Length) Misses++;
                    else Hits[hit]++;
                }
            }
        }
        Add(action, false);
    }

    private void Add(string description, bool error)
    {
        if (error) Errors++;
        if (_recent.Count == 5) _recent.Dequeue();
        _recent.Enqueue($"#{Received}  {description}");
    }
}
