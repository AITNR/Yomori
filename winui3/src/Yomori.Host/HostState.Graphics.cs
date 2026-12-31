using Yomori.Backend.Windows;
using Yomori.Contracts;

namespace Yomori.Host;

internal sealed partial class HostState
{
    private readonly bool _allowGraphics;
    private readonly Dictionary<Guid, GraphicsSession> _surfaces = new();
    private readonly Dictionary<Guid, SurfaceView> _seen = new();
    private readonly Dictionary<Guid, int> _viewers = new();

    private string StartSurface(Command command)
    {
        var target = _config.Target(command.Channel, command.Name);
        if (command.Method == "surface-prepare")
        {
            if (_surfaces.Count >= 16 || _surfaces.Values.Any(s => s.Target.Channel == target.Channel ||
                (s.Target.Host == target.Host && string.Equals(s.Target.User, target.User, StringComparison.OrdinalIgnoreCase))))
                throw new InvalidOperationException("目标已有图形宿主或已达数量上限，请接回原画面。");
            var session = new GraphicsSession(command.Operation, target);
            _surfaces.Add(session.Instance, session);
            return session.Instance.ToString("N");
        }
        if (!_surfaces.TryGetValue(command.Instance, out var previous) || previous.Target != target)
            throw new InvalidOperationException("目标或图形进程已改变，未连接。");
        previous.Confirm();
        return previous.Instance.ToString("N");
    }
    private Reply SurfaceControl(Guid id, Command c, int peer)
    {
        if (!_surfaces.TryGetValue(c.Instance, out var session) || session.Target.Channel != c.Channel)
            return Failure(id, "stale", "graphics", "原图形进程已退出或通道已改变。", "请刷新。");
        try
        {
            session.Expire();
            if (c.Method == "surface-close")
            {
                if (c.Enabled != true || _active.HasValue) return Busy(id);
                session.Close();
            }
            else if (c.Method == "surface-mount")
            {
                if (_maintenance || _blocked) return Busy(id);
                session.Mount(c.Lease, false);
                _viewers[c.Instance] = peer;
            }
            else
            {
                if (_viewers.GetValueOrDefault(c.Instance) != peer) throw new InvalidOperationException("此窗口不再拥有画面。");
                if (c.Method == "surface-renew") session.Mount(c.Lease, true);
                else { session.Unmount(c.Lease); _viewers.Remove(c.Instance); }
            }
            if (c.Method != "surface-renew") Changed(c.Method, c.Channel);
            return new(id, Position, Surface: session.View);
        }
        catch (InvalidOperationException ex)
        { return Failure(id, "stale", "graphics", ex.Message, "请核对显示窗口和通道后重新接入。"); }
    }
    private void TickSurfaces()
    {
        foreach (var (id, session) in _surfaces.ToArray())
        {
            session.Expire();
            var current = session.View;
            if (session.Ended)
            {
                _surfaces.Remove(id);
                _seen.Remove(id);
                _viewers.Remove(id);
                if (current.Error != null) Warn(current.Channel + " · " + current.Error);
                session.Dispose();
                Changed("surface-ended", current.Channel);
            }
            else if (_seen.GetValueOrDefault(id) != current)
            {
                _seen[id] = current;
                Changed("surface", current.Channel);
            }
        }
    }
    public void Dispose()
    {
        foreach (var session in _surfaces.Values) session.Close();
        foreach (var session in _surfaces.Values) session.Dispose();
    }
}
