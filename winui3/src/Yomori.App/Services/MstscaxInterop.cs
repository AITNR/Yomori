// -*- coding: utf-8 -*-
using System;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Yomori.Services;

/// <summary>
/// mstscax（MsTscAx ActiveX 控件）的 CLSID 探测与 IDispatch 晚绑定调用。
///
/// <para><b>为什么走 IDispatch 晚绑定，而不是 [ComImport] 接口：</b>
/// MsTscAx 的对外接口是 dual（IDispatch + vtable），vtable 前 7 个槽是 IUnknown/IDispatch。
/// 手写 [ComImport] 要精确复刻上百个方法的顺序，任何一处错位都是运行时静默调错函数；
/// 而整个 P1 只需要读十几个属性 + 调 Connect/Disconnect，晚绑定的那点开销可以忽略。</para>
///
/// <para><b>为什么不用 WinForms 的 AxHost：</b>见 <see cref="NativeMethods.AtlAxAttachControl"/> 的注释。</para>
/// </summary>
internal static class MstscaxInterop
{
    /// <summary>
    /// 控件 CLSID 候选，**用 NotSafeForScripting 版本**。
    ///
    /// <para>依据 castorix 的 WinUI3_ActiveX_MSRDP（微软 issue #4670 里的可运行示例）：
    /// 他用的是 <c>CLSID_MsRdpClient11NotSafeForScripting</c>，窗口文本传 <c>"{GUID}"</c>。
    /// 只有 NotSafeForScripting 版本才暴露 vtable 接口（明文密码等非脚本成员）。</para>
    ///
    /// <para>⚠️ 窗口文本格式是 <c>"{GUID}"</c>（大括号包 GUID），**不带 `CLSID:` 前缀** ——
    /// 带前缀时本机 atl.dll 会把名字当成 URL，静默回退成 IE/WebBrowser 容器并返回 S_OK，
    /// 靠「有没有 ATL: 子窗口」才能发现。</para>
    /// </summary>
    internal static readonly (string WindowText, string Clsid)[] Candidates =
    {
        // 参考程序以这个精确的 MsRdpClient11NotSafeForScripting CLSID 激活 AtlAxWin。
        // 不用版本 ProgID 替代：ATL 的窗口文本解析与 COM CLSID 激活路径需要保持一致。
        ("{1DF7C823-B2D4-4B54-975A-F2AC5D7CF8B8}", "{1DF7C823-B2D4-4B54-975A-F2AC5D7CF8B8}"),
        ("MsTscAx.MsTscAx.12", "{1DF7C823-B2D4-4B54-975A-F2AC5D7CF8B8}"),
        // MsRdpClient10NotSafeForScripting
        ("{A0C63C30-F08D-4AB4-907C-34905D770C7D}", "{A0C63C30-F08D-4AB4-907C-34905D770C7D}"),
        ("MsTscAx.MsTscAx.11", "{A0C63C30-F08D-4AB4-907C-34905D770C7D}"),
    };

    /// <summary>控件自身窗口的类名前缀（<c>ATL:00007FF....</c>）。用来在宿主窗口下把它找出来。</summary>
    internal const string ControlClassPrefix = "ATL:";

    /// <summary>
    /// <c>IID_IMsRdpClientNonScriptable</c>（MS Learn: 2f079c4c-87b2-4afd-97ab-20cdb43038ae）。
    /// 密码设置方法只在这个**非脚本**接口的 vtable 上，IDispatch 里没有
    /// （实测 <c>AdvancedSettings.ClearTextPassword</c> 返回 <c>DISP_E_UNKNOWNNAME</c>）。
    /// </summary>
    internal static readonly Guid IidNonScriptable = new("2f079c4c-87b2-4afd-97ab-20cdb43038ae");

    /// <summary><c>put_ClearTextPassword</c> 在 IUnknown 之后第 1 个 = slot 3。
    /// vtable 顺序依据 mstsclib_h：put_ClearTextPassword / put|get_PortablePassword /
    /// put|get_PortableSalt / put|get_BinaryPassword / put|get_BinarySalt / ResetPassword / …</summary>
    private const int SlotPutClearTextPassword = 3;
    // IUnknown (3) + IMsTscNonScriptable (10) + NotifyRedirectDeviceChange (1).
    private const int SlotSendKeys = 14;

    /// <summary>通过公开的非脚本接口向当前远程会话投递物理键。</summary>
    internal static unsafe (int InterfaceStatus, int SendStatus) SendPhysicalKey(object ocx, int keyData, bool down, string? correlation)
    {
        IntPtr punk = IntPtr.Zero;
        IntPtr nonScriptable = IntPtr.Zero;
        try
        {
            punk = Marshal.GetIUnknownForObject(ocx);
            var iid = IidNonScriptable;
            var hr = Marshal.QueryInterface(punk, ref iid, out nonScriptable);
            if (hr != 0 || nonScriptable == IntPtr.Zero)
            {
                return (hr != 0 ? hr : unchecked((int)0x80004003), 0);
            }

            short keyUp = down ? (short)0 : (short)-1; // VARIANT_BOOL
            var vtable = *(IntPtr**)nonScriptable;
            var sendKeys = (delegate* unmanaged[Stdcall]<IntPtr, int, short*, int*, int>)vtable[SlotSendKeys];
            hr = sendKeys(nonScriptable, 1, &keyUp, &keyData);
            return (0, hr);
        }
        catch (Exception ex)
        {
            FailureLog.Write("mstscax-input.com-send-keys-call", ex, correlation);
            return (0, ex.HResult == 0 ? -1 : ex.HResult);
        }
        finally
        {
            ReleaseInputInterface(nonScriptable, "mstscax-input.release-send-keys-interface", correlation);
            ReleaseInputInterface(punk, "mstscax-input.release-send-keys-unknown", correlation);
        }
    }

    private static void ReleaseInputInterface(IntPtr pointer, string operation, string? correlation)
    {
        if (pointer == IntPtr.Zero) return;
        try { Marshal.Release(pointer); }
        catch (Exception ex) { FailureLog.Write(operation, ex, correlation); }
    }

    /// <summary>
    /// <c>IID_IMsRdpExtendedSettings</c>（MS Learn: 302D8188-0052-4807-806A-362B628F9AC5）。
    ///
    /// <para>命名属性集合。全项目只有它一个入口能写 <c>EnableZoom</c> ——
    /// 而 <c>EnableZoom</c> 决定了 SmartSizing 能不能把画面**放大**到远端分辨率之上。</para>
    /// </summary>
    internal static readonly Guid IidExtendedSettings = new("302D8188-0052-4807-806A-362B628F9AC5");

    /// <summary>
    /// <c>IMsRdpExtendedSettings</c> 的 vtable 只有两个方法（都在 IUnknown 之后）：
    /// <c>put_Property(BSTR, VARIANT*)</c> / <c>get_Property(BSTR, VARIANT*)</c>。
    /// </summary>
    [ComImport]
    [Guid("302D8188-0052-4807-806A-362B628F9AC5")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMsRdpExtendedSettings
    {
        [PreserveSig]
        int put_Property([MarshalAs(UnmanagedType.BStr)] string name,
            [In, MarshalAs(UnmanagedType.Struct)] ref object value);

        [PreserveSig]
        int get_Property([MarshalAs(UnmanagedType.BStr)] string name,
            [MarshalAs(UnmanagedType.Struct)] out object value);
    }

    /// <summary>
    /// 写一个扩展命名属性（<c>IMsRdpExtendedSettings::put_Property</c>）。
    ///
    /// <para><b>为什么要它：</b><c>SmartSizing</c> 默认只允许**缩小** —— 显示区域比远端桌面大时，
    /// mstscax 会按原像素居中绘制，四周留背景（全屏看上去就是「窗口全屏了但画面没铺满」）。
    /// 微软文档明确：向 <c>EnableZoom</c> 写 True 之后，SmartSizing 才允许把画面放大到
    /// 本机分辨率之上。该属性**必须在 Connect 之前写**，且只写不读。</para>
    /// </summary>
    internal static bool TrySetExtendedProperty(object ocx, string name, object value, Action<string>? log = null)
    {
        try
        {
            if (ocx is not IMsRdpExtendedSettings settings)
            {
                log?.Invoke("[mstscax] 控件不支持 IMsRdpExtendedSettings（写不了扩展属性）");
                return false;
            }

            var boxed = value;
            var hr = settings.put_Property(name, ref boxed);
            log?.Invoke(hr == 0
                ? $"[mstscax] 扩展属性 {name}={value} 已写入"
                : $"[mstscax] 写扩展属性 {name} 失败 0x{hr:X8}");
            return hr == 0;
        }
        catch (Exception ex)
        {
            FailureLog.Write("mstscax-interop.set-extended-property", ex,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            log?.Invoke($"[mstscax] 写扩展属性 {name} 异常: {ex.GetType().Name} 0x{ex.HResult:X8}");
            return false;
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PutClearTextPasswordFn(IntPtr self, IntPtr clearTextPassword);

    // ---------------- OLE 就地激活 ----------------

    private static readonly Guid IidOleObject = new("00000112-0000-0000-C000-000000000046");

    private const int OleIverbInPlaceActivate = -5;
    private const int SlotDoVerb = 11;   // IUnknown(3) + IOleObject 里 DoVerb 之前的 7 个方法

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DoVerbFn(IntPtr self, int iVerb, IntPtr lpmsg, IntPtr pActiveSite,
        int lindex, IntPtr hwndParent, IntPtr lprcPosRect);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    /// <summary>
    /// 手动补一次 <c>IOleObject::DoVerb(OLEIVERB_INPLACEACTIVATE)</c>。
    ///
    /// <para><b>为什么需要：</b>实测 <c>AtlAxAttachControl</c> 之后控件窗口是有的、参数也设进去了
    /// （Server/UserName 回读正确）、密码也下发了，但 <c>Connect()</c> 之后状态永远停在
    /// 「连接中」，控件下连一个子窗口都不长 —— 典型的「控件没被就地激活、内部会话管理器没起来」。
    /// 补上这一步再 Connect。</para>
    /// </summary>
    internal static bool TryActivateInPlace(object ocx, IntPtr hostHwnd, int width, int height,
        Action<string>? log = null)
    {
        IntPtr punk = IntPtr.Zero;
        try
        {
            punk = Marshal.GetIUnknownForObject(ocx);

            var iid = IidOleObject;
            var hr = Marshal.QueryInterface(punk, ref iid, out var oleObj);
            if (hr != 0 || oleObj == IntPtr.Zero)
            {
                log?.Invoke($"[mstscax] QI IOleObject 失败 0x{hr:X8}");
                return false;
            }

            try
            {
                var fn = Marshal.ReadIntPtr(Marshal.ReadIntPtr(oleObj), SlotDoVerb * IntPtr.Size);
                var doVerb = Marshal.GetDelegateForFunctionPointer<DoVerbFn>(fn);

                var rectSize = Marshal.SizeOf<Rect>();
                var rect = Marshal.AllocHGlobal(rectSize);
                try
                {
                    Marshal.StructureToPtr(new Rect { Left = 0, Top = 0, Right = width, Bottom = height },
                        rect, false);

                    hr = doVerb(oleObj, OleIverbInPlaceActivate, IntPtr.Zero, IntPtr.Zero, -1, hostHwnd, rect);
                }
                finally { Marshal.FreeHGlobal(rect); }

                log?.Invoke($"[mstscax] DoVerb(INPLACEACTIVATE) => 0x{hr:X8}");
                return hr == 0;
            }
            finally { Marshal.Release(oleObj); }
        }
        catch (Exception ex)
        {
            FailureLog.Write("mstscax-interop.activate-control", ex, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            log?.Invoke($"[mstscax] 就地激活异常: {ex.GetType().Name} 0x{ex.HResult:X8}");
            return false;
        }
        finally
        {
            if (punk != IntPtr.Zero) { Marshal.Release(punk); }
        }
    }

    /// <summary>
    /// 下发明文密码。**只走内存，绝不记录内容**。
    ///
    /// <para>调用成功后 mstscax 才能真正认证；此前所有其它参数（Server/UserName/分辨率）
    /// 都能从 IDispatch 设，唯独密码设不了。</para>
    /// </summary>
    internal static bool TrySetClearTextPassword(object ocx, string password, Action<string>? log = null)
    {
        if (string.IsNullOrEmpty(password)) { return false; }

        IntPtr punk = IntPtr.Zero;
        try
        {
            punk = Marshal.GetIUnknownForObject(ocx);

            var iid = IidNonScriptable;
            var hr = Marshal.QueryInterface(punk, ref iid, out var nonScriptable);
            if (hr != 0 || nonScriptable == IntPtr.Zero)
            {
                log?.Invoke($"[mstscax] QI IMsRdpClientNonScriptable 失败 0x{hr:X8}");
                return false;
            }

            try
            {
                var fn = Marshal.ReadIntPtr(Marshal.ReadIntPtr(nonScriptable), SlotPutClearTextPassword * IntPtr.Size);
                var put = Marshal.GetDelegateForFunctionPointer<PutClearTextPasswordFn>(fn);

                var bstr = Marshal.StringToBSTR(password);
                try
                {
                    hr = put(nonScriptable, bstr);
                }
                finally
                {
                    // ⚠️ **不能**马上 FreeBSTR：mstscax 可能只保存了指针而不是拷贝，
                    // 提前释放会让密码变成空串 → TCP 连上后立刻被认证拒绝。
                    // 代价是泄漏一个短字符串（每路一次），换来密码真的生效。
                    // 只有在 put 明确失败时才释放。
                    if (hr != 0) { Marshal.FreeBSTR(bstr); }
                }

                log?.Invoke(hr == 0
                    ? "[mstscax] 已下发密码（内容不记录）"
                    : $"[mstscax] 下发密码失败 0x{hr:X8}");
                return hr == 0;
            }
            finally { Marshal.Release(nonScriptable); }
        }
        catch (Exception ex)
        {
            FailureLog.Write("mstscax-interop.set-credential", code: ex.HResult,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            log?.Invoke($"[mstscax] 下发密码异常: {ex.GetType().Name} 0x{ex.HResult:X8}");
            return false;
        }
        finally
        {
            if (punk != IntPtr.Zero) { Marshal.Release(punk); }
        }
    }

    private const BindingFlags Get = BindingFlags.GetProperty | BindingFlags.Public | BindingFlags.Instance;
    private const BindingFlags Set = BindingFlags.SetProperty | BindingFlags.Public | BindingFlags.Instance;
    private const BindingFlags Call = BindingFlags.InvokeMethod | BindingFlags.Public | BindingFlags.Instance;

    /// <summary>创建控件实例。任一 CLSID 成功即返回；全部失败返回 null。</summary>
    internal static object? CreateControl(out Guid usedClsid, out string usedProgId, Action<string>? log)
    {
        usedClsid = Guid.Empty;
        usedProgId = string.Empty;

        foreach (var (progId, clsidText) in Candidates)
        {
            try
            {
                var clsid = new Guid(clsidText);
                var type = Type.GetTypeFromCLSID(clsid, throwOnError: false);
                if (type is null)
                {
                    log?.Invoke($"[mstscax] {progId} 无类型信息");
                    continue;
                }

                var instance = Activator.CreateInstance(type);
                if (instance is null)
                {
                    log?.Invoke($"[mstscax] {progId} Activator 返回 null");
                    continue;
                }

                usedClsid = clsid;
                usedProgId = progId;
                log?.Invoke($"[mstscax] 已创建控件 {progId}");
                return instance;
            }
            catch (Exception ex)
            {
                FailureLog.Write("mstscax-interop.create-control", ex,
                    level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                // 常见：CLASS_E_CLASSNOTAVAILABLE(0x80040111)——该版本不在本机注册
                log?.Invoke($"[mstscax] {progId} 创建失败 0x{ex.HResult:X8}");
            }
        }

        return null;
    }

    /// <summary>设属性。成员不存在时返回 false 而不抛。</summary>
    internal static bool TrySet(object target, Type type, string member, object? value, Action<string>? log = null)
    {
        try
        {
            type.InvokeMember(member, Set, null, target, new[] { value });
            return true;
        }
        catch (Exception ex)
        {
            FailureLog.Write("mstscax-interop.set-member", ex, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            log?.Invoke($"[mstscax] 设 {member} 失败: {ex.GetType().Name} 0x{ex.HResult:X8}");
            return false;
        }
    }

    /// <summary>读属性。失败返回 null。</summary>
    internal static object? TryGet(object target, Type type, string member, Action<string>? log = null)
    {
        try
        {
            return type.InvokeMember(member, Get, null, target, null);
        }
        catch (Exception ex)
        {
            FailureLog.Write("mstscax-interop.get-member", ex, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            log?.Invoke($"[mstscax] 读 {member} 失败: {ex.GetType().Name} 0x{ex.HResult:X8}");
            return null;
        }
    }

    /// <summary>调方法。失败返回 false。</summary>
    internal static bool TryCall(object target, Type type, string method, object?[]? args = null,
        Action<string>? log = null)
    {
        try
        {
            type.InvokeMember(method, Call, null, target, args);
            return true;
        }
        catch (Exception ex)
        {
            FailureLog.Write("mstscax-interop.call-member", ex, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            log?.Invoke($"[mstscax] 调 {method} 失败: {ex.GetType().Name} 0x{ex.HResult:X8}");
            return false;
        }
    }
}
