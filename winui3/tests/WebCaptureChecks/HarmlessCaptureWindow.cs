using System.Runtime.InteropServices;

// Only capture the HWND created on this STA. No window lookup, activation or external target.
sealed class HarmlessCaptureWindow : IDisposable
{
    private readonly Thread _thread;
    private readonly PatternForm _form;
    private readonly uint _ownerThread;
    public string Title { get; } = $"Yomori 采集专测 {Guid.NewGuid():N}";
    public nint Hwnd { get; }
    public static readonly Size InitialSize = new(320, 180);
    public static readonly Size Resized = new(480, 270);

    public HarmlessCaptureWindow()
    {
        var ready = new TaskCompletionSource<(PatternForm, nint, uint)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _thread = new Thread(() =>
        {
            try
            {
                if (SetThreadDpiAwarenessContext(-4) == 0) throw new InvalidOperationException("DPI context failed.");
                using var form = new PatternForm { Text = Title };
                form.Shown += (_, _) => ready.SetResult((form, form.Handle, GetCurrentThreadId()));
                Application.Run(form);
            }
            catch (Exception error) { ready.TrySetException(error); }
        }) { IsBackground = true, Name = "WebCapture pattern window" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        (_form, Hwnd, _ownerThread) = ready.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
    }

    public void Draw(Size size, int number)
    {
        if (GetWindowThreadProcessId(Hwnd, out var pid) != _ownerThread || pid != Environment.ProcessId)
            throw new InvalidOperationException("Unexpected pattern window owner.");
        _form.Invoke(() =>
        {
            if (!_form.IsHandleCreated || _form.Handle != Hwnd || _form.Text != Title || !_form.Visible)
                throw new InvalidOperationException("Pattern window identity changed.");
            _form.Number = number;
            _form.ClientSize = size;
            _form.Refresh();
            Marshal.ThrowExceptionForHR(DwmFlush());
        });
    }

    public void Dispose()
    {
        if (_thread.IsAlive) _form.Invoke(_form.Close);
        if (!_thread.Join(TimeSpan.FromSeconds(5)) || !_form.IsDisposed)
            throw new InvalidOperationException("Pattern window did not shut down.");
    }

    internal static Color Tile(int number) => (number % 4) switch
    {
        1 => Color.Red, 2 => Color.Lime, 3 => Color.Blue, _ => Color.Yellow
    };

    private sealed class PatternForm : Form
    {
        public int Number { get; set; } = 1;
        public PatternForm()
        {
            StartPosition = FormStartPosition.Manual;
            Location = new Point(32, 32);
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = InitialSize;
            DoubleBuffered = true;
        }

        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                parameters.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
                return parameters;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var w = ClientSize.Width;
            var h = ClientSize.Height;
            e.Graphics.Clear(Tile(Number));
            using var contrast = new SolidBrush(Tile(Number + 1));
            e.Graphics.FillRectangle(contrast, w / 2, 0, w / 2, h / 2);
            for (int bit = 0; bit < 4; bit++)
                e.Graphics.FillRectangle((Number & (1 << bit)) != 0 ? Brushes.White : Brushes.Black,
                    bit * w / 4, h / 2, w / 4, h / 2);
        }
    }

    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();
}
