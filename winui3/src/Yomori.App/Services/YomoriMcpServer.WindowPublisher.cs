using System.ComponentModel;
using Yomori.Models;
using Buffer = Yomori.Services.ReadOnlyFrameBuffer;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    // MCP owns domain validation and fan-out. The same two-slot reader also serves
    // a local subscription without requiring a listener or exporting a client pipe.
    private sealed class WindowPublisher(YomoriMcpServer host, GroupKey key, FrameStream stream,
        RdpChannel channel, string user, VideoCounters counters)
    {
        private WindowVideoRun? _run;
        private RdpEmbeddedClient? _surface;
        private RdpConfig? _rdp;
        private int _revoked;
        private long _nextValidation;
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

        internal async Task<Buffer.Frame> NextAsync(CancellationToken token)
        {
            if (_run == null || Environment.TickCount64 >= _nextValidation) await ValidateDomainAsync(token).ConfigureAwait(false);
            _run ??= new WindowVideoRun(stream.Server, Source, key.Window.Executable, stream.Slot, key.Window.UserSid,
                () => host._windowVideoFps, () => Invalid || stream.Invalid || key.Video.IsCancellationRequested, counters);
            var frame = await _run.NextAsync(token).ConfigureAwait(false);
            if (!frame.IsIdle)
            {
                if (frame.Sequence <= stream.Last) throw new InvalidOperationException("窗口视频源时间倒退");
                stream.Last = frame.Sequence;
            }
            return frame;
        }

        internal void Publish(Action publish) => _run!.Publish(publish);

        internal async Task StopAsync()
        {
            try
            {
                if (_run != null) await _run.StopAsync().ConfigureAwait(false);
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
                _run = null;
            }
        }
    }
}
