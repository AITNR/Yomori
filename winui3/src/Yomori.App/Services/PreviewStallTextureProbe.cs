using System;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Yomori.Services;

/// <summary>UI-thread only. Stages tiles from the actual texture being presented, never from a second capture source.</summary>
internal sealed class PreviewStallTextureProbe(string channelId) : IDisposable
{
    private const int StillDrawing = unchecked((int)0x887A000A); // DXGI_ERROR_WAS_STILL_DRAWING
    private object? _owner;
    private long _requestedMs;
    private int _revision;
    private ID3D11Texture2D? _staging;
    private long _sourceMs;
    private int _width;
    private int _height;
    private bool _failed;
    private bool _loggedFailure;

    internal void Request(object owner, int revision, long nowMs)
    {
        Dispose();
        _owner = owner;
        _revision = revision;
        _requestedMs = nowMs;
    }

    internal void Cancel(object owner)
    {
        if (ReferenceEquals(owner, _owner)) Dispose();
    }

    internal void QueueForPresent(Windows.Graphics.Capture.Direct3D11CaptureFrame frame,
        ID3D11Device device, ID3D11DeviceContext context, ID3D11Texture2D source, int revision)
    {
        if (_owner is null || _revision != revision || _staging is not null || _failed) return;
        try
        {
            QueueTexture(device, context, source, frame.SystemRelativeTime.Ticks / TimeSpan.TicksPerMillisecond, revision);
        }
        catch (Exception error)
        {
            if (!_loggedFailure)
                FailureLog.Write("preview-stall.source-timestamp", error, channelId, level: FailureLog.Level.Warning, localOnly: true);
            MarkFailure();
        }
    }

    internal bool QueueTexture(ID3D11Device device, ID3D11DeviceContext context, ID3D11Texture2D source, long sourceMs, int revision)
    {
        if (_owner is null || _revision != revision || _staging is not null || _failed) return false;
        try
        {
            if (!PreviewStallDetector.IsFresh(sourceMs, _requestedMs, PreviewStallDetector.NowMs())) return false;
            var desc = source.Description;
            if (desc.Format != Format.B8G8R8A8_UNorm || desc.Width < 100 || desc.Height < 100 ||
                desc.ArraySize != 1 || desc.SampleDescription.Count != 1) return false;

            const int tile = PreviewStallDetector.Tile;
            const int side = PreviewStallDetector.Side;
            _staging = device.CreateTexture2D(new Texture2DDescription
            {
                Width = side, Height = side, MipLevels = 1, ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging, CPUAccessFlags = CpuAccessFlags.Read,
            });

            // Copy 16 small, evenly spaced patches of the same preview, not a full-frame readback.
            for (var gy = 0; gy < PreviewStallDetector.Grid; gy++)
            for (var gx = 0; gx < PreviewStallDetector.Grid; gx++)
            {
                var x = (int)(desc.Width * (gx + 1) / 5) - tile / 2;
                var y = (int)(desc.Height * (gy + 1) / 5) - tile / 2;
                var region = new Box(x, y, 0, x + tile, y + tile, 1);
                context.CopySubresourceRegion(_staging, 0, (uint)(gx * tile), (uint)(gy * tile), 0, source, 0, region);
            }
            _sourceMs = sourceMs;
            _width = (int)desc.Width;
            _height = (int)desc.Height;
            return true;
        }
        catch (Exception error)
        {
            if (!_loggedFailure)
                FailureLog.Write("preview-stall.readback", error, channelId, level: FailureLog.Level.Warning, localOnly: true);
            MarkFailure();
            return false;
        }
    }

    internal unsafe PreviewStallSample? TryTake(object owner, ID3D11DeviceContext context, int revision, long nowMs)
    {
        if (!ReferenceEquals(owner, _owner) || revision != _revision || _staging is not { } staging) return null;
        if (!PreviewStallDetector.IsFresh(_sourceMs, _requestedMs, nowMs))
        {
            Dispose();
            return null;
        }

        const int side = PreviewStallDetector.Side;
        try
        {
            // Normal presentation submits the copy. Never flush or block the preview on GPU readback.
            var result = context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.DoNotWait, out var mapped);
            if (result.Code == StillDrawing) return null;
            result.CheckError();
            try
            {
                if (mapped.DataPointer == IntPtr.Zero || mapped.RowPitch < (uint)(side * 4)) return null;
                var luma = new byte[side * side];
                var origin = (byte*)mapped.DataPointer;
                for (var y = 0; y < side; y++)
                for (var x = 0; x < side; x++)
                {
                    var p = origin + y * (int)mapped.RowPitch + x * 4;
                    luma[y * side + x] = (byte)((29 * p[0] + 150 * p[1] + 77 * p[2]) >> 8);
                }
                var sample = new PreviewStallSample(revision, _width, _height, _sourceMs, luma);
                _loggedFailure = false;
                return sample;
            }
            finally
            {
                context.Unmap(staging, 0);
                Dispose();
            }
        }
        catch (Exception error)
        {
            if (!_loggedFailure)
                FailureLog.Write("preview-stall.readback", error, channelId, level: FailureLog.Level.Warning, localOnly: true);
            MarkFailure();
            return null;
        }
    }

    private void MarkFailure()
    {
        Dispose();
        _failed = true;
        _loggedFailure = true;
    }

    public void Dispose()
    {
        _owner = null;
        _failed = false;
        _staging?.Dispose();
        _staging = null;
    }
}
