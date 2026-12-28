using System.ComponentModel;
using Yomori.Models;
using Buffer = Yomori.Services.ReadOnlyFrameBuffer;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    // One run owns a fresh pair, mapping and event. Only the producer task accesses
    // these objects. Status readers see managed counters, never the mapped view.
    private sealed class WindowPublisher(YomoriMcpServer host, GroupKey key, FrameStream stream,
        RdpChannel channel, string user, VideoCounters counters)
    {
        private DirectFrameSlot.BufferedPair? _pair;
        private WindowVideoControlBlock? _control;
        private RdpEmbeddedClient? _surface;
        private RdpConfig? _rdp;
        private int _revoked, _selected = -1;
        private long _nextValidation;
        private bool _started;
        private int Fps => host._windowVideoFps;
        private Buffer.Source Source => key.Window.Source;

        internal bool Invalid => Volatile.Read(ref _revoked) != 0 ||
            (_surface is { } surface && (surface.State != RdpClientState.Connected ||
            (!key.V2 && !ReferenceEquals(surface.DirectBridge, key.Bridge)))) ||
            channel.Id != Source.Channel || channel.User != user;

        private void Revoke() => Interlocked.Exchange(ref _revoked, 1);
        private void Changed(object? sender, PropertyChangedEventArgs args)
        {
            if (string.IsNullOrEmpty(args.PropertyName) || args.PropertyName is nameof(RdpChannel.User) or
                nameof(RdpChannel.Id) or nameof(RdpConfig.Channels) or nameof(RdpConfig.ClientMode)) Revoke();
        }
        private void SurfaceChanged()
        {
            if (!host._dispatcher.HasThreadAccess || !ReferenceEquals(_surface, host._desktop.GetSurfaceClient(Source.Channel))) Revoke();
        }
        private async Task ValidateDomainAsync(CancellationToken token)
        {
            var valid = await host.OnUiAsync(() =>
            {
                var desktop = host._desktop;
                var rdp = desktop.Settings();
                var surface = desktop.GetSurfaceClient(Source.Channel);
                if (token.IsCancellationRequested || !desktop.IsDirectGpuMode || surface?.State != RdpClientState.Connected ||
                    !ReferenceEquals(desktop.FindExistingAgentServer(channel), stream.Server) ||
                    !ReferenceEquals(rdp.Channels.SingleOrDefault(c => c?.Id == Source.Channel), channel)) return false;
                if (_surface == null)
                {
                    _surface = surface;
                    _rdp = rdp;
                    channel.PropertyChanged += Changed;
                    rdp.PropertyChanged += Changed;
                    desktop.Subscribe(SurfaceChanged);
                }
                return ReferenceEquals(surface, _surface) && ReferenceEquals(_rdp, rdp) && !Invalid;
            }).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!valid || stream.Invalid || key.Video.IsCancellationRequested)
                throw new InvalidOperationException("窗口视频所属通道已更换");
            _nextValidation = Environment.TickCount64 + 1000;
        }

        private async Task BeginAsync(CancellationToken token)
        {
            await ValidateDomainAsync(token).ConfigureAwait(false);
            _pair = new DirectFrameSlot.BufferedPair(stream.Slot, key.Window.UserSid);
            _control = new WindowVideoControlBlock(_pair.Resource(0), key.Window.UserSid, Source, Fps);
            _started = true; // even an unconfirmed start must be stopped by its unique name
            await stream.Server.StartWindowVideoAsync(Source.Generation, Source.Epoch, key.Window.Executable,
                Source.Binding, _pair.Resource(0), _pair.Resource(1), Source.Width, Source.Height, token).ConfigureAwait(false);
        }

        private static async Task WaitAsync(WaitHandle signal, CancellationToken token)
        {
            var wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var registered = ThreadPool.RegisterWaitForSingleObject(signal, static (state, _) =>
                ((TaskCompletionSource)state!).TrySetResult(), wake, 250, true);
            try { await wake.Task.WaitAsync(token).ConfigureAwait(false); }
            finally { registered.Unregister(null); }
        }

        internal async Task<Buffer.Frame> NextAsync(CancellationToken token)
        {
            if (_control == null) await BeginAsync(token).ConfigureAwait(false);
            var control = _control!;
            if (Environment.TickCount64 >= _nextValidation) await ValidateDomainAsync(token).ConfigureAwait(false);
            control.Check(Fps);
            if (control.Published == _seen) await WaitAsync(control.Signal, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            control.Check(Fps);
            if (Invalid || stream.Invalid || key.Video.IsCancellationRequested) throw new InvalidOperationException("窗口视频已撤销");
            counters.Observe(control.Published, control.Busy);
            var next = control.TakeLatest(i => _pair!.Consume(i, static () => { }));
            if (next is not { } frame) return Buffer.Frame.Idle(Source);
            _selected = frame.Index;
            _seen = control.Consumed;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (frame.Ticks <= stream.Last || frame.Utc <= 0 || frame.Utc > now || now - frame.Utc >= 5000)
                throw new InvalidOperationException("无效的窗口视频源时间");
            stream.Last = frame.Ticks;
            return new Buffer.Frame(Source, frame.Ticks, frame.Utc);
        }
        private long _seen;

        internal void Publish(Action publish)
        {
            int index = _selected;
            _pair!.Consume(index, () =>
            {
                _control!.Check(Fps);
                if (Invalid || stream.Invalid || key.Video.IsCancellationRequested) throw new InvalidOperationException("窗口视频已撤销");
                publish();
            });
            _control!.Release(index);
            counters.Received(stream.Last);
            _selected = -1;
        }

        internal async Task StopAsync()
        {
            try
            {
                _control?.Stop();
                if (_started) await stream.Server.StopWindowVideoAsync(Source.Generation, key.Window.Executable,
                    Source.Binding, _pair!.Resource(0)).ConfigureAwait(false);
            }
            finally
            {
                if (_rdp != null)
                {
                    channel.PropertyChanged -= Changed;
                    _rdp.PropertyChanged -= Changed;
                    host._desktop.Unsubscribe(SurfaceChanged);
                }
                _surface = null;
                _rdp = null;
                _started = false;
                _seen = 0;
                _control?.Dispose();
                _control = null;
                _pair?.Dispose();
                _pair = null;
            }
        }
    }
}
