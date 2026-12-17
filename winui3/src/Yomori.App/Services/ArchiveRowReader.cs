using System.Text;

namespace Yomori.Services;

/// <summary>
/// 单次历史归档快照。按字节计数，与磁盘检查点一致；不消费快照末尾的未完成行。
/// 即便一行超过上限，也要一直扫描到换行后再上报原始 End。
/// </summary>
internal sealed class ArchiveRowReader(Stream stream, long offset, long end)
{
    private const int MaxLine = 64 * 1024;
    private readonly byte[] _block = new byte[32 * 1024];
    private MemoryStream? _partial;
    private int _start;
    private int _length;
    internal long Position { get; private set; } = offset;
    internal bool ShortRead { get; private set; }

    private static string Decode(byte[] source, int start, int count)
    {
        // UTF-8 的多字节续字节不会是 CR。先排除行尾 CR，避免 CRLF 日志每行再复制一份字符串。
        while (count > 0 && source[start + count - 1] == 13) count--;
        return Encoding.UTF8.GetString(source, start, count);
    }

    internal bool Next(Func<bool> enabled, CancellationToken cancel, out string text)
    {
        text = string.Empty;
        var first = Position == 0;
        while (Position < end)
        {
            cancel.ThrowIfCancellationRequested();
            if (!enabled()) return false;
            if (_start == _length)
            {
                _length = stream.Read(_block, 0, (int)Math.Min(end - Position, _block.Length));
                _start = 0;
                if (_length == 0)
                {
                    ShortRead = true;
                    return false;
                }
            }

            var newline = Array.IndexOf(_block, (byte)10, _start, _length - _start);
            var count = (newline < 0 ? _length : newline) - _start;
            if (newline < 0 || _partial is { Length: > 0 })
            {
                _partial ??= new MemoryStream();
                _partial.Write(_block, _start, Math.Min(count, MaxLine - (int)_partial.Length));
                if (newline < 0)
                {
                    Position += count;
                    _start = _length;
                    continue;
                }
                text = Decode(_partial.GetBuffer(), 0, (int)_partial.Length);
                _partial.SetLength(0);
            }
            else
            {
                text = Decode(_block, _start, count);
            }
            Position += count + 1;
            _start = newline + 1;
            if (first) text = text.TrimStart('\uFEFF');
            return true;
        }
        return false;
    }
}
