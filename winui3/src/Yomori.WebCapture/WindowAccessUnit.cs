namespace Yomori.WebCapture;

// The hardware transform can omit parameter sets after the first IDR. WebCapture requires
// them before the slices of every frame. Only reuse the pair from this encoder instance.
internal sealed class WindowAccessUnit
{
    private byte[]? _headers;

    internal byte[] Read(ReadOnlySpan<byte> packet, bool requireIdr, out bool idr)
    {
        if (packet.Length is < 5 or > WebCaptureValidation.MaxAnnexBBytes) throw Invalid();
        ReadOnlySpan<byte> start = [0, 0, 1];
        ReadOnlySpan<byte> sps = default, pps = default;
        var slice = 0;
        var insert = 0;
        for (var offset = 0; offset < packet.Length;)
        {
            var data = packet[offset..];
            var prefix = data.StartsWith(start) ? 3 : data[0] == 0 && data[1..].StartsWith(start) ? 4 : 0;
            if (prefix == 0 || data.Length < prefix + 2 || (data[prefix] & 0x80) != 0) throw Invalid();
            var next = data[prefix..].IndexOf(start);
            var end = next < 0 ? data.Length : prefix + next;
            if (next > 0 && data[end - 1] == 0) end--;
            if (end < prefix + 2) throw Invalid();
            var type = data[prefix] & 31;
            switch (type)
            {
                case 9 when offset == 0:
                    insert = end;
                    break;
                case 6:
                    break;
                case 7 when slice == 0 && sps.IsEmpty && end >= prefix + 5:
                    sps = data[..end];
                    break;
                case 8 when slice == 0 && !sps.IsEmpty && pps.IsEmpty:
                    pps = data[..end];
                    break;
                case 1 or 5 when slice == 0 || slice == type:
                    slice = type;
                    break;
                default:
                    throw Invalid();
            }
            offset += end;
        }

        idr = slice == 5;
        if (slice == 0 || ((requireIdr || _headers is null) && !idr) || sps.IsEmpty != pps.IsEmpty)
            throw Invalid();
        if (!sps.IsEmpty)
        {
            _headers = new byte[sps.Length + pps.Length];
            sps.CopyTo(_headers);
            pps.CopyTo(_headers.AsSpan(sps.Length));
            return packet.ToArray();
        }
        if (_headers is null || packet.Length + _headers.Length > WebCaptureValidation.MaxAnnexBBytes)
            throw Invalid();
        var result = new byte[packet.Length + _headers.Length];
        packet[..insert].CopyTo(result);
        _headers.CopyTo(result, insert);
        packet[insert..].CopyTo(result.AsSpan(insert + _headers.Length));
        return result;
    }

    private static InvalidDataException Invalid() => new("Invalid H.264 window access unit.");
}
