using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Yomori.Services;

internal static class WtsSessionQuery
{
    internal static string? ReadString(IntPtr server, uint session, int attribute, string? correlation)
    {
        if (!TryQuery(server, session, attribute, correlation, out var buffer, out var bytes)) return null;
        try
        {
            var value = ReadTerminatedString(buffer, bytes);
            if (value is null) ReportInvalidBuffer(session, attribute, bytes, correlation);
            return value;
        }
        catch (Exception error)
        {
            FailureLog.Write("rdp-session.decode-wts-attribute", error, correlation, unchecked((int)session),
                FailureLog.Level.Warning, observations: attribute);
            return null;
        }
        finally { NativeMethods.WTSFreeMemory(buffer); }
    }

    internal static ushort? ReadProtocol(IntPtr server, uint session, string? correlation)
    {
        const int attribute = NativeMethods.WtsClientProtocolType;
        if (!TryQuery(server, session, attribute, correlation, out var buffer, out var bytes)) return null;
        try
        {
            if (bytes >= sizeof(ushort)) return unchecked((ushort)Marshal.ReadInt16(buffer));
            ReportInvalidBuffer(session, attribute, bytes, correlation);
            return null;
        }
        catch (Exception error)
        {
            FailureLog.Write("rdp-session.decode-wts-attribute", error, correlation, unchecked((int)session),
                FailureLog.Level.Warning, observations: attribute);
            return null;
        }
        finally { NativeMethods.WTSFreeMemory(buffer); }
    }

    internal static string? ReadTerminatedString(IntPtr buffer, uint bytes)
    {
        if (buffer == IntPtr.Zero || bytes < sizeof(char) || bytes % sizeof(char) != 0 || bytes > int.MaxValue) return null;
        var text = Marshal.PtrToStringUni(buffer, (int)(bytes / sizeof(char)));
        var end = text.IndexOf('\0');
        return end < 0 ? null : text[..end];
    }

    private static bool TryQuery(IntPtr server, uint session, int attribute, string? correlation,
        out IntPtr buffer, out uint bytes)
    {
        try
        {
            if (!NativeMethods.WTSQuerySessionInformationW(server, session, attribute, out buffer, out bytes))
            {
                var error = Marshal.GetLastPInvokeError();
                FailureLog.Write("rdp-session.query-wts-attribute", new Win32Exception(error), correlation, unchecked((int)session),
                    FailureLog.Level.Warning, observations: attribute);
                return false;
            }

            if (buffer != IntPtr.Zero) return true;
            ReportInvalidBuffer(session, attribute, bytes, correlation);
        }
        catch (Exception error)
        {
            buffer = IntPtr.Zero;
            bytes = 0;
            FailureLog.Write("rdp-session.query-wts-attribute", error, correlation, unchecked((int)session),
                FailureLog.Level.Warning, observations: attribute);
        }
        return false;
    }

    private static void ReportInvalidBuffer(uint session, int attribute, uint bytes, string? correlation)
    {
        var operation = attribute switch
        {
            NativeMethods.WtsUserName => "rdp-session.wts-user-buffer-invalid",
            NativeMethods.WtsDomainName => "rdp-session.wts-domain-buffer-invalid",
            NativeMethods.WtsClientName => "rdp-session.wts-client-buffer-invalid",
            _ => "rdp-session.wts-protocol-buffer-invalid",
        };
        FailureLog.Write(operation, correlation: correlation, code: unchecked((int)session), level: FailureLog.Level.Warning,
            observations: (int)Math.Min(bytes, int.MaxValue));
    }
}
