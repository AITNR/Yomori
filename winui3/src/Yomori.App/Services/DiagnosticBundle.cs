using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Unicode;
using System.Xml;
using System.Xml.Linq;

namespace Yomori.Services;

/// <summary>Local-only support export. Project evidence into known fields; never copy raw logs or event XML.</summary>
internal static class DiagnosticBundle
{
    private const int MaxTailBytes = 256 * 1024;
    private const int MaxDumpBytes = 16 * 1024 * 1024;
    private const int MaxDumps = 4;
    private const int MaxDumpCandidates = 16;
    private const int MaxWindowsEventChars = 1_900_000;
    private const int MaxWindowsEventCandidates = 160;
    private static readonly TimeSpan Window = TimeSpan.FromDays(2);
    private const string CrashDumpSaved = "小型崩溃转储已保存（见诊断包 dumps/）";
    private const string UnreadableLine = "\uDC00";

    /// <summary>外置看门狗保存小型转储的目录（与 Yomori.Watchdog 的 PrivateDumpDir 一致）。</summary>
    internal static string DefaultDumpDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Yomori", "Diagnostics", "HangDumps");
    private static readonly Regex AgentFile = new(@"^agent-.+-(?<day>\d{4}-\d{2}-\d{2})\.log$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex PidLine = new(@"^\s*(?:PID\s*:|PID\s+|process id\s*:)\s*(\d+)(?:\s|$)", RegexOptions.CultureInvariant);
    private static readonly Regex WatchdogPid = new(@"\bpid=(\d+)\b", RegexOptions.CultureInvariant);
    private static readonly Regex CrashCode = new(@"\b0x[0-9a-fA-F]{8}\b", RegexOptions.CultureInvariant);
    private static readonly Regex ExceptionType = new(@"^\s*(?:--->\s*)?((?:System|Microsoft|WinRT|Yomori)(?:\.[a-zA-Z_][a-zA-Z0-9_]{0,70})+Exception)(?=\s|:|$)", RegexOptions.CultureInvariant);
    private static readonly Regex StackMethod = new(@"^\s*at ((?:System|Microsoft|WinRT|Yomori)\.[a-zA-Z0-9_.`+<>]{1,180})\(", RegexOptions.CultureInvariant);
    private static readonly Regex BuildVersion = new(@"\A\d+(?:\.\d+){1,3}(?:-[a-zA-Z0-9.-]{1,48})?(?:\+[a-fA-F0-9]{7,40})?\z", RegexOptions.CultureInvariant);
    private static readonly Regex SafeModule = new(@"\A(?:ycn_rdp|coreclr|ntdll|kernel32|kernelbase|windows\.ui\.xaml|microsoft\.ui\.xaml|combase|d3d11|dxgi|mstscax|freerdp[0-9-]*|winpr[0-9-]*)\.dll\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex SafeHex = new(@"\A(?:0x)?[0-9a-fA-F]{1,16}\z", RegexOptions.CultureInvariant);
    private static readonly string[] FullStamp = ["yyyy-MM-dd HH:mm:ss.fff", "yyyy-MM-dd HH:mm:ss"];
    private static readonly string[] NativeCrashStamp = ["yyyy-MM-dd HH:mm:ss.fff 'UTC'", "yyyy-MM-dd HH:mm:ss 'UTC'"];
    private static readonly string[] ClockStamp = ["HH:mm:ss.fff", "HH:mm:ss"];
    private static readonly (string Prefix, string Label)[] MainEvents =
    [
        ("[embed] 已挂上画面", "RDP 画面挂载"), ("[embed] 已摘除画面", "RDP 画面摘除"),
        ("[embed] D3D 渲染器初始化成功", "D3D 初始化成功"), ("[embed] D3D 初始化失败", "D3D 初始化失败"),
        ("[embed] Present 失败", "D3D 呈现失败"), ("[embed] 首帧重试耗尽", "RDP 首帧重试耗尽"),
        ("[embed] AVC444 GPU 直显呈现失败", "AVC444 D3D11 呈现失败"),
        ("连接建立：桌面", "RDP 画面连接建立"), ("连接断开：", "RDP 画面连接断开（非代理 TCP 状态）"),
        ("正在建立内嵌画面连接", "RDP 开始连接"), ("内嵌连接失败：", "RDP 内嵌连接失败"),
        ("代理已连接：", "主控记录代理 TCP 连接"), ("代理会话异常：", "主控记录代理 TCP 会话异常（不代表代理崩溃）"),
        ("===== SESSION START", "开始执行任务"), ("===== SESSION END", "任务执行结束"),
    ];
    private static readonly (string Prefix, string Label)[] AgentEvents =
    [
        ("代理启动：rust ", "Rust 代理启动"), ("已连接主控 ", "代理 TCP 已连接"),
        ("会话结束：主控断开连接", "代理 TCP 对端关闭（不代表进程崩溃）"),
        ("会话结束：主控结束会话", "代理收到主动结束会话请求"),
        ("连接主控失败：", "代理连接主控失败"), ("写会话帧失败，写线程退出", "代理 TCP 写入失败"),
        ("收到指令 ", "代理收到指令"), ("[收尾] 正在注销本会话", "代理准备按任务设置注销会话"),
    ];

    internal sealed record SystemEvent(int Id, DateTimeOffset At, string App,
        int? Pid, DateTimeOffset? StartedUtc, string? Version, string? Module, string? Code, string? Offset, string? ManagedType);
    internal sealed record SystemEvidence(string Status, IReadOnlyList<SystemEvent> Events);
    private sealed record Point(DateTimeOffset At, string Source, string Label, int? Pid = null, string? Detail = null, string? Correlation = null);
    private static readonly Regex TraceLine = new(@"\A(?:\[\d\d:\d\d:\d\d\] )?\[(?<utc>[^\]]{20,40})\] \[diag-v1\] (?<stage>[a-z_]{3,40}) (?<id>[a-fA-F0-9]{8}|[a-fA-F0-9]{12}) (?<task>[0-9]{1,7}) (?<value>-?[0-9]{1,19}) (?<ms>[0-9]{1,12}) (?<pid>[0-9]{1,10})\s*\z", RegexOptions.CultureInvariant);
    private static readonly Regex TailFailureLine = new(
        @"\A\[tail-failure-v1\] (?<stage>[a-zA-Z-]{3,40}) (?<id>[a-fA-F0-9]{12}) (?<token>[0-9]{1,20}) (?<state>baseline|first|repeated|cleared|ended) (?<code>-?[0-9]{1,10}) (?<count>[0-9]{1,10}) (?<ms>[0-9]{1,18}) (?<pid>[0-9]{1,10})\r?\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex FailureFile = new(@"\Afailures-\d{4}-\d{2}-\d{2}-(?<pid>[0-9]{1,10})\.log(?:\.1)?\z", RegexOptions.CultureInvariant);
    private static readonly Regex AgentFallbackFile = new(@"\Aagent-fallback-(?<day>\d{4}-\d{2}-\d{2})-[0-9]{1,10}\.log(?:\.1)?\z", RegexOptions.CultureInvariant);
    private static readonly Regex AgentLogWriteCode = new(@"\bos=Some\((?<code>-?[0-9]{1,10})\)\s*\z", RegexOptions.CultureInvariant);
    private static readonly Regex AgentLogRecovery = new(
        @"\Aagent-log\.pending-recovery pid=(?<pid>[0-9]{1,10}) restored=(?<restored>[0-9]{1,3}) pending=(?<pending>[0-9]{1,3}) dropped=(?<dropped>[0-9]{1,10})\s*\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex DirectGpuLine = new(
        @"\A\[direct-gpu\] pid=(?<pid>[0-9]{1,10}) session=(?<session>[0-9]{1,10}|unknown) control=\S{1,260} target=(?<width>[0-9]{1,5})x(?<height>[0-9]{1,5}) seq=(?<seq>[0-9]{1,20}) adapter_luid=(?:0x[0-9a-fA-F]{16}|unknown)(?: start_request=(?<request>[0-9a-fA-F]{12}))? stage=(?<stage>[a-z_]{3,40})(?: (?<fields>[^\r\n]{0,2048}))?\r?\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex DirectGpuCode = new(@"(?:\bhresult=|失败：)0x(?<code>[0-9a-fA-F]{8})(?![0-9a-fA-F])", RegexOptions.CultureInvariant);
    private static readonly Regex WindowGpuLine = new(
        @"\A\[window-wgc\] pid=(?<pid>[0-9]{1,10})(?: request=(?<request>[0-9a-fA-F]{12}))? stage=(?<stage>[a-z_]{3,40}) (?:hresult=0x(?<hresult>[0-9a-fA-F]{8})|win32=(?<win32>[0-9]{1,10})|result=(?<result>[0-9]{1,10}))\z",
        RegexOptions.CultureInvariant);
    private const string NativeDiagnosticPrefix = "[native-crash-diag] ";
    private static readonly Regex NativeCrashDiagnostic = new(
        @"\A\[native-crash-diag\] time=0x(?<time>[0-9a-fA-F]{1,16}) pid=(?<pid>[0-9]{1,10}) tid=(?<tid>[0-9]{1,10}) stage=(?<stage>[a-z-]{3,64}) code=0x(?<code>[0-9a-fA-F]{1,8})\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex DirectGpuField = new(
        @"(?:\A| )(?:(?<number>attempt|repeated|win32)=(?<value>[0-9]{1,20})|(?<text>api|next|after)=(?<token>[a-zA-Z0-9_:]{1,56}))(?= |\z)",
        RegexOptions.CultureInvariant);
    private static readonly Regex DirectGpuDesktopError = new(
        @"\Areason=input_desktop=unknown api=(OpenInputDesktop|GetUserObjectInformationW\(UOI_NAME\)) win32=([0-9]{1,10})\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex FailureLine = new(
        @"\A\[(?<at>[^\]]{20,40})\] \[failure-v1\] (?<stage>[a-z0-9.-]{3,80}) (?<pid>[0-9]{1,10}) (?<thread>[0-9]{1,10}) (?<run>[a-f0-9]{32}) (?<id>-|[a-f0-9A-F]{8}|[a-f0-9A-F]{12}|[a-f0-9A-F]{32}) (?<code>-|-?[0-9]{1,10})" +
        @"(?: (?<level>error|warning|info)(?: hresult=(?<hresult>0x[0-9a-fA-F]{8}))?(?: native=(?<native>-?[0-9]{1,10}))?(?: count=(?<count>[0-9]{1,10}))?(?: elapsed_ms=(?<elapsed>[0-9]{1,19}))?)?\s*\z",
        RegexOptions.CultureInvariant);
    private static readonly (string Field, string Title)[] FailureDetailFields =
    [
        ("level", "级别"), ("hresult", "HRESULT"), ("native", "原始错误码"), ("count", "次数"), ("elapsed", "耗时毫秒"),
    ];

    private static bool ReadTrace(string line, string source, bool agent, int? mainPid, DateTimeOffset from, DateTimeOffset to, List<Point> points)
    {
        var row = TraceLine.Match(line);
        if (!row.Success || !DateTimeOffset.TryParseExact(row.Groups["utc"].Value, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            || time < from || time > to || !int.TryParse(row.Groups["pid"].Value, out var pid) || pid <= 0 || (!agent && pid != mainPid)) return false;
        var stage = row.Groups["stage"].Value;
        var label = (agent, stage) switch
        {
            (false, "master_send") => "主控尝试下发",
            (false, "master_sent") => "主控已写入 TCP",
            (false, "master_blocked") => "主控未下发（1=离线，2=版本不支持）",
            (false, "master_write_failed") => "主控写入 TCP 失败（HRESULT）",
            (false, "master_ack") => "主控收到回执（1=接受，0=拒绝）",
            (false, "master_stop") => "主控已下发停止（1=紧急）",
            (true, "agent_stop") => "Rust 代理收到停止（1=紧急，2=无在跑任务）",
            (false, "rdp_connect") => "RDP 连接开始",
            (false, "rdp_connected") => "RDP 连接建立",
            (false, "rdp_closed") => "RDP 连接断开",
            (false, "rdp_attach") => "RDP 画面挂载",
            (false, "rdp_detach") => "RDP 画面摘除",
            (false, "rdp_failed") => "RDP 连接失败",
            (true, "agent_receive") => "Rust 代理收到命令",
            (true, "agent_start_instance_lock") => "代理创建单实例互斥锁失败（Win32 错误码）",
            (true, "agent_start_exe_query") => "代理读取自身可执行文件位置失败（系统错误码）",
            (true, "agent_start_key_empty") => "代理连接密钥文件为空，启动中止",
            (true, "agent_start_key_read") => "代理读取连接密钥失败，启动中止（系统错误码）",
            (true, "agent_token_open_failed") => "代理打开当前进程令牌失败（Win32 错误码）",
            (true, "agent_token_handle_missing") => "代理未取得当前进程令牌句柄",
            (true, "agent_token_query_failed") => "代理查询令牌提权状态失败（Win32 错误码）",
            (true, "agent_token_size_invalid") => "代理收到无效的令牌提权数据长度（值为实际字节数）",
            (true, "agent_token_close_failed") => "代理关闭当前进程令牌失败（Win32 错误码）",
            (true, "agent_reject") => "Rust 代理拒绝（1=忙，2=任务解析失败）",
            (true, "agent_ack_queue") => "Rust 代理回执入队（1=成功）",
            (true, "agent_command_window_release_failed") => "Rust 代理未能释放窗口输入，拒绝任务",
            (true, "agent_mcp_invalid_parameters") => "代理拒绝操作参数（1=多余窗口参数，2=缺少窗口参数，3=多余输入参数）",
            (true, "agent_mcp_request_queue_failed") => "代理桌面工作线程已退出，无法投递请求",
            (true, "agent_mcp_request_retired") => "代理连接结束，排队的桌面请求已取消",
            (true, "agent_mcp_reply_queue_failed") => "代理写入线程已退出，无法投递桌面回执",
            (true, "agent_mcp_window_release_failed") => "代理未能释放窗口输入",
            (true, "agent_window_request_rejected") => "代理拒绝窗口操作请求",
            (true, "agent_window_send_input") => "代理窗口输入未完全投递（值为 Win32 错误码）",
            (true, "agent_window_release_native") => "代理窗口输入释放失败（值为 Win32 错误码）",
            (true, "agent_window_release_retry") => "代理仍在重试释放窗口输入（值为 Win32 错误码）",
            (true, "agent_window_release_recovered") => "代理已完成窗口输入释放（值为此前 Win32 错误码）",
            (true, "agent_window_release_target_lost") => "代理无法继续核验窗口，开始释放输入",
            (true, "agent_gpu_request_rejected") => "代理未能交付显存请求结果",
            (true, "agent_gpu_export_queue_failed") => "代理未能排队导出显存帧（1=队列已满，2=发布线程退出）",
            (true, "agent_gpu_export_wake_failed") => "代理未能唤醒显存发布线程（状态锁不可用）",
            (true, "agent_gpu_export_wait_failed") => "代理等待桌面显存帧失败（1=超时，2=发布线程退出）",
            (true, "agent_gpu_export_source_failed") => "代理停止导出桌面显存帧（1=过期，2=无捕获源，3=发布器故障，4=发布器停止）",
            (true, "agent_gpu_export_reply_failed") => "代理未能向请求线程交付显存帧结果（1=回执队列已满，2=请求线程已离开）",
            (true, "agent_finished") => "Rust 代理任务结束（0=完成，1=有错误，2=已停止）",
            (true, "agent_log_dropped") => "代理日志帧投递失败",
            (true, "agent_log_delivery_failed") => "代理日志帧投递失败（1=离线，2=写线程退出，3=发送状态锁，4=日志序号锁）",
            (true, "agent_log_loss_total") => "代理本轮丢失的日志帧数",
            (true, "agent_log_pump_panic") => "代理日志抽水线程异常退出",
            (true, "agent_log_pump_start_failed") => "代理无法启动日志抽水线程（值为系统错误码）",
            (true, "agent_gpu_start_failed") => "代理未能启动显存直传",
            (true, "agent_gpu_start_invalid_payload") => "代理拒绝显存直传启动参数",
            (true, "agent_gpu_start_publisher_lock") => "代理读取显存发布器状态失败",
            (true, "agent_gpu_start_already_active") => "代理已有显存发布器在运行",
            (true, "agent_gpu_start_worker") => "代理创建显存发布线程失败（值为系统错误码）",
            (true, "agent_gpu_rebind_failed") => "代理未能换绑显存直传纹理",
            (true, "agent_gpu_reset_failed") => "代理未能重建 WGC 捕获",
            (true, "agent_gpu_command_publisher_lock") => "代理无法锁定显存发布器状态",
            (true, "agent_gpu_command_publisher_missing") => "代理找不到请求使用的显存发布器",
            (true, "agent_gpu_command_stale") => "代理收到旧显存发布器的命令",
            (true, "agent_gpu_command_invalid_texture") => "代理拒绝空的换绑纹理名",
            (true, "agent_gpu_command_caller_lock") => "代理无法串行提交显存命令",
            (true, "agent_gpu_command_pending_lock") => "代理无法访问待执行显存命令（1=提交，2=超时后尝试撤回）",
            (true, "agent_gpu_command_wake_failed") => "代理未能唤醒显存命令线程",
            (true, "agent_gpu_command_timeout") => "代理等待显存命令超时（1=已撤回，2=工作线程已领取）",
            (true, "agent_gpu_command_reply_disconnected") => "代理显存命令回执断开（1=初次等待，2=超时后继续等待）",
            (true, "agent_gpu_command_reply_lost") => "代理未能交付显存命令回执（1=执行成功，2=执行失败）",
            (true, "agent_gpu_command_worker_rejected") => "显存命令执行失败（1=恢复时仍用旧纹理，2=纹理挂载失败，3=换绑期间不能重建）",
            (true, "agent_gpu_command_worker_panicked") => "代理停止显存发布器时发现工作线程异常退出",
            (true, "agent_gpu_status_lock_failed") => "代理读取显存状态失败（值为字段位掩码）",
            (true, "agent_gpu_control_open") => "代理打开显存控制块失败（值为 Win32 错误码）",
            (true, "agent_gpu_control_map") => "代理映射显存控制块失败（值为 Win32 错误码）",
            (true, "agent_gpu_control_magic") => "代理拒绝显存控制块（值为实际魔数）",
            (true, "agent_gpu_control_version") => "代理拒绝显存控制块（值为实际版本）",
            (true, "agent_gpu_control_unmap") => "代理解除显存控制块映射失败（值为 Win32 错误码）",
            (true, "agent_gpu_control_close") => "代理关闭显存控制块句柄失败（值为 Win32 错误码）",
            (true, "agent_status_dropped") => "代理状态帧投递失败",
            (true, "agent_status_delivery_failed") => "代理状态帧投递失败（1=离线，2=写线程退出，3=发送状态锁）",
            (true, "agent_cache_failed") => "代理状态缓存写入失败",
            (true, "agent_stats_dropped") => "代理统计帧投递失败",
            (true, "agent_stats_delivery_failed") => "代理统计帧投递失败（1=离线，2=写线程退出，3=发送状态锁）",
            (true, "agent_stats_record_lock") => "代理无法登记任务耗时（状态锁故障）",
            (true, "agent_stats_publish_lock") => "代理无法取出本轮统计（状态锁故障）",
            (true, "agent_stats_round_overflow") => "代理本轮统计累计溢出",
            (true, "agent_stats_merge_overflow") => "代理合并统计历史时累计溢出",
            (true, "agent_stats_read_history") => "代理读取统计历史失败",
            (true, "agent_stats_json_truncated") => "代理统计历史 JSON 意外结束",
            (true, "agent_stats_json_bad_value") => "代理统计历史 JSON 的值不符合格式",
            (true, "agent_stats_json_invalid") => "代理统计历史 JSON 格式错误",
            (true, "agent_stats_history_invalid") => "代理统计历史累计值不合法",
            (true, "agent_stats_serialize_history") => "代理无法序列化统计历史",
            (true, "agent_stats_create_directory") => "代理创建统计目录失败",
            (true, "agent_stats_open_temporary") => "代理无法打开统计临时文件",
            (true, "agent_stats_write_history") => "代理写入统计历史失败",
            (true, "agent_stats_flush_history") => "代理刷新统计文件到磁盘失败",
            (true, "agent_stats_replace_history") => "代理替换统计历史失败",
            (true, "agent_stats_delete_temporary") => "代理删除统计临时文件失败",
            (true, "agent_stats_history_saved") => "代理已保存统计历史",
            (true, "agent_stats_history_not_saved") => "代理未保存本轮统计历史",
            (true, "agent_delayed_enter_start") => "代理无法启动延迟回车线程（值为系统错误码）",
            (true, "agent_subtask_panic") => "代理子任务线程异常退出",
            (true, "agent_subtask_terminate_failed") => "代理未能确认子任务进程已结束",
            (true, "agent_gui_replay_started") => "代理已启动 GUI 回放进程",
            (true, "agent_gui_script_entered") => "PowerShell 已进入 GUI 回放脚本",
            (true, "agent_gui_replay_start_failed") => "代理启动 GUI 回放失败（值为系统错误码）",
            (true, "agent_gui_replay_exit") => "代理 GUI 回放进程退出（值为退出码）",
            (true, "agent_gui_replay_exit_unreadable") => "代理 GUI 回放进程已退出，退出码不可读",
            (true, "agent_gui_replay_timeout") => "代理 GUI 回放超时（值为毫秒）",
            (true, "agent_gui_replay_terminate_failed") => "代理未能确认 GUI 回放进程已结束",
            (true, "agent_gui_stderr_reader_start") => "代理启动 PowerShell 错误流读取线程失败",
            (true, "agent_gui_stderr_unavailable") => "代理无法取得 PowerShell 错误管道",
            (true, "agent_gui_stderr_peek") => "代理探测 PowerShell 错误管道失败（值为 Win32 错误码）",
            (true, "agent_gui_stderr_read") => "代理读取 PowerShell 错误管道失败（值为 Win32 错误码）",
            (true, "agent_gui_stderr_drain_limit") => "代理停止读取退出后的 PowerShell 错误流（值为已读字节数）",
            (true, "agent_gui_stderr_bytes") => "代理收到 PowerShell 错误输出（值为字节数）",
            (true, "agent_gui_stderr_parser") => "PowerShell 解析错误（值为次数）",
            (true, "agent_gui_stderr_permission") => "PowerShell 安全或权限错误（值为次数）",
            (true, "agent_gui_stderr_arguments") => "PowerShell 参数或数据错误（值为次数）",
            (true, "agent_gui_stderr_not_found") => "PowerShell 对象或资源不可用（值为次数）",
            (true, "agent_gui_stderr_other") => "PowerShell 其他错误（值为次数）",
            (true, "agent_gui_ps_expected_expression") => "PowerShell 缺少值表达式（值为次数）",
            (true, "agent_gui_ps_unexpected_token") => "PowerShell 遇到意外标记（值为次数）",
            (true, "agent_gui_ps_missing_brace") => "PowerShell 缺少闭合大括号（值为次数）",
            (true, "agent_gui_ps_missing_string_end") => "PowerShell 字符串未闭合（值为次数）",
            (true, "agent_shutdown_failed") => "代理自动关机命令失败（值为退出码）",
            (true, "agent_shutdown_request") => "代理请求自动关机（值为延迟秒数）",
            (true, "agent_shutdown_accepted") => "系统接受代理关机请求（值为延迟秒数）",
            (true, "agent_shutdown_worker") => "代理启动关机工作线程失败（值为系统错误码）",
            (true, "agent_shutdown_spawn") => "代理启动关机命令失败（值为系统错误码）",
            (true, "agent_shutdown_wait") => "代理等待关机命令失败（值为系统错误码）",
            (true, "agent_wts_request") => "代理请求会话收尾（1=断开，2=注销）",
            (true, "agent_wts_accepted") => "系统接受代理会话收尾请求（1=断开，2=注销）",
            (true, "agent_wts_bye_failed") => "代理未能将注销通知加入发送队列",
            (true, "agent_wts_session_failed") => "代理未能取得可收尾的会话（值为系统错误码或 -1）",
            (true, "agent_wts_disconnect_err") => "代理断开会话失败（值为系统错误码）",
            (true, "agent_wts_logoff_failed") => "代理注销会话失败（值为系统错误码）",
            (true, "agent_tail_read_error") => "代理外部日志读取失败（值为系统错误码）",
            (true, "agent_tail_root_metadata") => "代理读取外部日志根目录属性失败（值为系统错误码）",
            (true, "agent_tail_list_directory") => "代理枚举外部日志目录失败（值为系统错误码）",
            (true, "agent_tail_file_metadata") => "代理读取外部日志文件属性失败（值为系统错误码）",
            (true, "agent_tail_check_anchor") => "代理读取外部日志跟尾边界失败（值为系统错误码）",
            (true, "agent_tail_detect_encoding") => "代理探测外部日志编码失败（值为系统错误码）",
            (true, "agent_tail_open_file") => "代理打开外部日志失败（值为系统错误码）",
            (true, "agent_tail_seek_file") => "代理定位外部日志读取位置失败（值为系统错误码）",
            (true, "agent_tail_read_recover") => "代理外部日志恢复读取（值为故障次数）",
            (true, "agent_tail_read_end") => "代理外部日志故障结束（值为故障次数）",
            (true, "agent_tail_missing_path") => "代理外部日志已启用但未配置采集路径",
            (true, "agent_tail_start_lock") => "代理无法登记外部日志采集器（状态锁故障）",
            (true, "agent_tail_stop_lock") => "代理无法移除外部日志采集器（状态锁故障）",
            (true, "agent_tail_pump_lock") => "代理停止轮询外部日志（状态锁故障）",
            (true, "agent_tail_set_process_lock") => "代理无法绑定外部日志截图进程（状态锁故障）",
            (true, "agent_tail_drain_limit") => "代理达到外部日志收尾上限，未能确认已经读完（值为最大读取批次）",
            (true, "agent_tail_file_limit") => "代理达到外部日志文件上限（值为文件数上限）",
            (true, "agent_shot_worker_panic") => "代理截图线程异常退出",
            (true, "agent_shot_worker_start") => "代理无法启动截图线程（系统错误码）",
            (true, "agent_shot_queue_tail_lock") => "代理无法查找截图请求的日志采集器（状态锁故障）",
            (true, "agent_shot_worker_tail_lock") => "代理无法复核截图仍属于当前任务（状态锁故障）",
            (true, "agent_shot_rate_lock") => "代理无法读取截图节流状态（状态锁故障）",
            (true, "agent_shot_process_lock") => "代理无法读取截图进程状态（状态锁故障）",
            (true, "agent_shot_process_poll") => "代理复核截图进程状态失败（值为系统错误码）",
            (true, "agent_shot_gdip_start") => "代理初始化截图 GDI+ 失败（GDI+ 状态码）",
            (true, "agent_shot_no_desktop") => "代理无法取得有效的虚拟桌面尺寸",
            (true, "agent_shot_get_dc") => "代理取得屏幕设备上下文失败（Win32 错误码）",
            (true, "agent_shot_create_dc") => "代理创建内存设备上下文失败（Win32 错误码）",
            (true, "agent_shot_create_bitmap") => "代理创建截图位图失败（Win32 错误码）",
            (true, "agent_shot_select_bitmap") => "代理选择截图位图失败（Win32 错误码）",
            (true, "agent_shot_bitblt") => "代理复制屏幕失败（Win32 错误码）",
            (true, "agent_shot_restore_bitmap") => "代理恢复设备上下文原位图失败（Win32 错误码）",
            (true, "agent_shot_delete_bitmap") => "代理释放截图位图失败（Win32 错误码）",
            (true, "agent_shot_delete_dc") => "代理释放内存设备上下文失败（Win32 错误码）",
            (true, "agent_shot_release_dc") => "代理释放屏幕设备上下文失败（Win32 错误码）",
            (true, "agent_shot_directory") => "代理创建截图目录失败（系统错误码）",
            (true, "agent_shot_open_temp") => "代理创建截图暂存文件失败（系统错误码）",
            (true, "agent_shot_create_image") => "代理创建 PNG 编码对象失败（GDI+ 状态码）",
            (true, "agent_shot_encode_png") => "代理编码或写入 PNG 失败（GDI+ 状态码）",
            (true, "agent_shot_dispose_image") => "代理释放 PNG 编码对象失败（GDI+ 状态码）",
            (true, "agent_shot_read_png") => "代理回读 PNG 失败（系统错误码）",
            (true, "agent_shot_empty_png") => "代理回读的 PNG 为空",
            (true, "agent_shot_publish") => "代理发布截图文件失败（系统错误码）",
            (true, "agent_shot_remove_temp") => "代理清理截图暂存文件失败（系统错误码）",
            (true, "agent_shot_queue_closed") => "代理截图发送队列已关闭",
            (true, "agent_shot_delivery_failed") => "代理截图回传失败（1=离线，2=写线程退出，3=发送状态锁）",
            (true, "agent_shot_frame_encode") => "代理截图帧序列化失败（Base64 字符数）",
            (true, "agent_shot_socket_write") => "代理写入截图帧失败（系统错误码）",
            (true, "agent_frame_encode_failed") => "代理无法编码会话帧",
            (true, "agent_frame_write_failed") => "代理写入会话帧失败（系统错误码）",
            (true, "agent_control_lock_failed") => "代理任务控制状态读取失败（1=停止，3=截图）",
            (true, "agent_control_unavailable") => "代理未找到可接收此次操作的任务（2=暂停，3=截图）",
            (true, "agent_runner_start_failed") => "代理无法启动任务线程（系统错误码）",
            (true, "agent_runner_start_cancelled") => "代理任务线程未进入执行",
            (true, "agent_command_cleanup_failed") => "代理清理任务状态失败（1=停止，3=截图，4=终态）",
            (true, "agent_proc_poll_error") => "代理读取进程状态失败（值为系统错误码）",
            (true, "agent_proc_child_poll_failed") => "代理查询子进程状态失败（值为系统错误码）",
            (true, "agent_proc_wait_status_failed") => "代理等待进程信号失败（值为 Win32 错误码）",
            (true, "agent_proc_wait_status_result") => "代理收到异常进程等待结果（值为 WaitForSingleObject 返回值）",
            (true, "agent_proc_read_exit_code_failed") => "代理读取已退出进程的退出码失败（值为 Win32 错误码）",
            (true, "agent_proc_tracking_missing") => "代理查询进程状态时发现登记丢失",
            (true, "agent_proc_poll_end") => "代理结束进程状态跟踪（值为故障次数）",
            (true, "agent_proc_poll_recover") => "代理恢复读取进程状态（值为故障次数）",
            (true, "agent_proc_snapshot_create") => "代理创建进程快照失败（Win32 错误码）",
            (true, "agent_proc_snapshot_first") => "代理读取首个进程快照条目失败（Win32 错误码）",
            (true, "agent_proc_snapshot_next") => "代理继续枚举进程快照失败（Win32 错误码）",
            (true, "agent_proc_snapshot_close") => "代理关闭进程快照句柄失败（Win32 错误码）",
            (true, "agent_proc_snapshot_end") => "代理进程快照故障结束（值为次数）",
            (true, "agent_proc_snapshot_recover") => "代理恢复进程快照访问（值为故障次数）",
            (true, "agent_proc_baseline_missing") => "代理无法建立完整的脚本启动前进程基准（值为已识别数）",
            (true, "agent_proc_current_session") => "代理读取当前会话失败（Win32 错误码）",
            (true, "agent_proc_target_session") => "代理读取目标进程会话失败（Win32 错误码）",
            (true, "agent_proc_open_candidate") => "代理打开候选进程失败（Win32 错误码）",
            (true, "agent_proc_query_times") => "代理读取候选进程启动时间失败（Win32 错误码）",
            (true, "agent_proc_query_image") => "代理读取进程镜像身份失败（Win32 错误码）",
            (true, "agent_proc_candidate_end") => "代理结束候选进程的故障跟踪（值为次数）",
            (true, "agent_proc_candidate_recover") => "代理恢复读取候选进程（值为故障次数）",
            (true, "agent_proc_taskkill_exit") => "代理 taskkill 返回失败（值为退出码）",
            (true, "agent_proc_taskkill_spawn") => "代理无法启动 taskkill（系统错误码）",
            (true, "agent_proc_taskkill_wait") => "代理等待 taskkill 失败（系统错误码）",
            (true, "agent_proc_taskkill_read_exit") => "代理未能读取 taskkill 退出码（Win32 错误码）",
            (true, "agent_proc_taskkill_timeout") => "代理等待 taskkill 超时（值为等待期限毫秒）",
            (true, "agent_proc_taskkill_wait_result") => "代理等待 taskkill 返回异常状态（值为 WaitForSingleObject 返回值）",
            (true, "agent_proc_taskkill_helper") => "代理开始回收 taskkill（值为辅助进程 PID）",
            (true, "agent_proc_taskkill_stop_failed") => "代理未能结束 taskkill（系统错误码）",
            (true, "agent_proc_taskkill_stopped") => "代理确认 taskkill 已退出（值为辅助进程 PID）",
            (true, "agent_proc_taskkill_stop_timeout") => "代理等待 taskkill 回收超时（值为等待期限毫秒）",
            (true, "agent_proc_taskkill_stop_wait") => "代理确认 taskkill 退出失败（Win32 错误码）",
            (true, "agent_proc_taskkill_stop_wait_result") => "代理回收 taskkill 时收到异常等待状态（值为 WaitForSingleObject 返回值）",
            (true, "agent_proc_open_terminate") => "代理打开待终止进程失败（Win32 错误码）",
            (true, "agent_proc_terminate") => "代理请求结束进程失败（Win32 错误码）",
            (true, "agent_proc_wait_terminate") => "代理等待进程退出失败（Win32 错误码）",
            (true, "agent_proc_wait_result") => "代理未收到进程退出信号（值为 Win32 等待结果）",
            (true, "agent_proc_close_terminate") => "代理释放终止用进程句柄失败（Win32 错误码）",
            (true, "agent_proc_tree_invalid_pid") => "代理未能清理进程树（PID 无效）",
            (true, "agent_proc_tree_unverified") => "代理无法确认整棵进程树已结束（值为已识别数）",
            (true, "agent_proc_tree_residual") => "代理清理后进程树仍有残留（值为存活数）",
            (true, "agent_proc_game_unverified") => "代理未能确认退出后关闭游戏的结果",
            (true, "agent_proc_cleanup_unverified") => "代理无法确认登记名单中的进程都已结束（值为已发现的残留进程数）",
            (true, "agent_proc_cleanup_tracking_missing") => "代理清理时未找到原进程登记",
            (true, "agent_proc_cleanup_scan_incomplete") => "代理清理前的进程枚举不完整（值为已匹配进程数）",
            (true, "agent_proc_cleanup_residual") => "代理清理复查发现残留进程",
            (true, "agent_proc_child_path") => "代理解析启动交接目标路径失败（系统错误码）",
            (true, "agent_proc_ok_worker_file") => "代理检查 OK 便携版工作进程文件失败（系统错误码，0=目标不是文件）",
            (true, "agent_proc_ok_entry_file") => "代理检查 OK 便携版入口文件失败（系统错误码，0=目标不是文件）",
            (true, "agent_proc_ok_worker_timeout") => "代理等待 OK 便携版启动交接超时",
            (true, "agent_window_ok_path") => "代理解析 OK 脚本路径失败（系统错误码）",
            (true, "agent_window_class") => "代理读取窗口类失败（Win32 错误码）",
            (true, "agent_window_owner") => "代理读取窗口所属进程失败（Win32 错误码）",
            (true, "agent_window_title_length") => "代理读取窗口标题长度失败（Win32 错误码）",
            (true, "agent_window_title_read") => "代理读取窗口标题失败（Win32 错误码）",
            (true, "agent_window_enum_ok") => "代理枚举 OK 脚本窗口失败（Win32 错误码）",
            (true, "agent_window_enum_titles") => "代理枚举可见窗口失败（Win32 错误码）",
            (true, "agent_window_enum_cleanup") => "代理查找待清理窗口失败（Win32 错误码）",
            (true, "agent_window_recovered") => "代理窗口查询故障结束并恢复查询（值为次数）",
            (true, "agent_window_observation_end") => "代理结束窗口或候选进程故障跟踪（值为次数）",
            (true, "agent_monitor_appearance_unverified") => "代理因查询故障无法确认监控目标出现",
            (true, "agent_desktop_send_input") => "代理桌面输入未完全投递（值为 Win32 错误码）",
            (true, "agent_desktop_send_drag") => "代理拖动步骤未完全投递（值为 Win32 错误码）",
            (true, "agent_desktop_send_release") => "代理松开输入未完全投递（值为 Win32 错误码）",
            (true, "agent_desktop_observe_failed") => "代理桌面截图未完成",
            (true, "agent_desktop_input_failed") => "代理桌面输入未完成",
            (true, "agent_desktop_unknown_operation") => "代理收到未知桌面操作",
            (true, "agent_desktop_dpi_per_monitor") => "代理无法启用每显示器 DPI 感知（值为 Win32 错误码）",
            (true, "agent_desktop_dpi_per_monitor_v1") => "代理沿用每显示器 DPI 感知 V1",
            (true, "agent_desktop_dpi_system_fallback") => "代理使用系统 DPI 感知",
            (true, "agent_desktop_dpi_system_failed") => "代理启用系统 DPI 感知失败",
            (true, "agent_desktop_gdiplus_start") => "代理初始化 GDI+ 失败（值为 GDI+ 状态）",
            (true, "agent_desktop_get_dc") => "代理获取屏幕设备上下文失败",
            (true, "agent_desktop_release_dc") => "代理释放屏幕设备上下文失败",
            (true, "agent_desktop_create_dc") => "代理创建内存设备上下文失败",
            (true, "agent_desktop_delete_dc") => "代理销毁内存设备上下文失败",
            (true, "agent_desktop_create_bitmap") => "代理创建截图位图失败",
            (true, "agent_desktop_delete_bitmap") => "代理删除截图位图失败",
            (true, "agent_desktop_select_bitmap") => "代理为截图选入位图失败",
            (true, "agent_desktop_restore_bitmap") => "代理还原截图设备上下文的位图失败",
            (true, "agent_desktop_bitblt_fallback") => "代理抓取分层窗口失败，尝试普通抓屏",
            (true, "agent_desktop_bitblt_failed") => "代理普通抓屏失败",
            (true, "agent_desktop_set_stretch_mode") => "代理设置截图缩放模式失败",
            (true, "agent_desktop_set_brush_origin") => "代理设置截图缩放原点失败",
            (true, "agent_desktop_stretchblt_failed") => "代理截图缩放失败",
            (true, "agent_desktop_create_png_image") => "代理创建 PNG 图像失败（值为 GDI+ 状态）",
            (true, "agent_desktop_create_png_stream") => "代理创建 PNG 内存流失败（值为 HRESULT）",
            (true, "agent_desktop_encode_png") => "代理编码 PNG 失败（值为 GDI+ 状态）",
            (true, "agent_desktop_dispose_png") => "代理释放 PNG 图像失败（值为 GDI+ 状态）",
            (true, "agent_desktop_seek_png") => "代理定位 PNG 流末尾失败（值为 HRESULT）",
            (true, "agent_desktop_get_png_buffer") => "代理读取 PNG 流的内存句柄失败（值为 HRESULT）",
            (true, "agent_desktop_png_buffer_size") => "代理读取 PNG 缓冲区大小失败",
            (true, "agent_desktop_invalid_png_length") => "代理取得无效的 PNG 流长度（值为字节数）",
            (true, "agent_desktop_lock_png") => "代理锁定 PNG 内存失败",
            (true, "agent_desktop_unlock_png") => "代理解锁 PNG 内存失败",
            (true, "monitor_cmd_spawn_failed") => "代理启动命令行监控失败（值为系统错误码）",
            (true, "monitor_cmd_wait_failed") => "代理等待命令行监控失败（值为系统错误码）",
            (true, "monitor_cmd_timeout") => "代理命令行监控超时（值为毫秒）",
            (true, "monitor_cmd_drain_timeout") => "代理收取命令行查询输出超时（值为查询预算毫秒）",
            (true, "monitor_cmd_read_failed") => "代理读取命令行监控结果失败（值为系统错误码）",
            (true, "monitor_cmd_stderr_read_failed") => "代理读取命令行查询错误流失败（值为系统错误码）",
            (true, "monitor_cmd_missing_pipe") => "代理无法获取命令行查询的输出管道",
            (true, "monitor_cmd_stderr") => "代理命令行查询产生错误输出（值为字节数）",
            (true, "monitor_cmd_cim_hresult") => "代理命令行查询失败（值为 HRESULT）",
            (true, "monitor_cmd_cim_status") => "代理命令行查询失败（值为 CIM 状态码）",
            (true, "monitor_cmd_invalid_output") => "代理命令行查询结果无效（值为字节数）",
            (true, "monitor_cmd_nonzero_exit") => "代理命令行监控返回失败（值为退出码）",
            (true, "monitor_cmd_kill_failed") => "代理停止命令行监控进程失败（值为系统错误码）",
            (true, "monitor_cmd_reap_failed") => "代理清理命令行监控进程失败（值为系统错误码）",
            (true, "monitor_cmd_reap_timeout") => "代理未能在停止后确认命令行查询进程退出（值为毫秒）",
            (true, "monitor_cmd_unconfirmed") => "代理命令行监控进入无法确认状态",
            (true, "monitor_cmd_recovered") => "代理命令行监控恢复（值为未确认观察次数）",
            (true, "monitor_cmd_observation_end") => "代理命令行监控结束时仍无法确认（值为未确认观察次数）",
            (true, "script_spawn") => "脚本进程已启动（值为子进程 PID）",
            (true, "script_start_path_unset") => "未设置脚本路径",
            (true, "script_start_path_invalid") => "无法解析脚本路径",
            (true, "script_start_path_stat_failed") => "读取脚本文件信息失败（系统错误码）",
            (true, "script_start_path_not_file") => "子任务脚本路径未指向文件",
            (true, "script_start_spawn_failed") => "创建脚本进程失败（系统错误码）",
            (true, "script_start_requires_elevation") => "普通启动要求管理员权限，代理尝试提权（Win32 错误码）",
            (true, "script_start_runas_selected") => "代理选择以管理员权限启动脚本",
            (true, "script_start_uac_cancelled") => "用户取消脚本的 UAC 确认（Win32 错误码）",
            (true, "script_start_runas_failed") => "提权启动脚本失败（Win32 错误码）",
            (true, "script_start_runas_no_handle") => "提权操作未返回脚本进程句柄",
            (true, "script_start_pid_failed") => "取得提权脚本进程 PID 失败（Win32 错误码）",
            (true, "script_start_handle_close_failed") => "关闭提权脚本进程句柄失败（Win32 错误码）",
            (true, "script_start_elevated") => "脚本已提权启动（值为子进程 PID）",
            (true, "script_exit") => "脚本进程已退出（值为退出码）",
            (true, "script_exit_unreadable") => "脚本进程已退出，退出码不可读（值为子进程 PID）",
            (true, "script_launch_unverified") => "脚本启动确认期结束，无法核验进程状态（值为子进程 PID）",
            (true, "script_relay_unverified") => "脚本接力确认期结束，进程枚举不完整",
            (true, "agent_subtask_exit_unreadable") => "代理子任务进程已退出，退出码不可读",
            (true, "script_launch_exit") => "脚本启动确认期进程退出（可能由其他实例接手；值为退出码）",
            (true, "task_finished") => "代理报告任务结束（1=异常）",
            (true, _) when stage.StartsWith("agent_", StringComparison.Ordinal) => DesktopProbeStage(stage[6..]),
            _ => null,
        };
        if (label is null) return false;
        var id = row.Groups["id"].Value.ToLowerInvariant();
        if (id.Length != (stage.StartsWith("rdp_", StringComparison.Ordinal) ? 8 : 12)) return false;
        if (agent && StatsHistoryDetail(stage, row) is { } statsDetail)
        {
            points.Add(new(time, source, label, pid, statsDetail, id));
            return true;
        }
        var subject = stage is "agent_window_release_native" or "agent_window_release_retry" or "agent_window_release_recovered" ? "失败次数" :
            stage == "agent_window_release_target_lost" ? "待释放输入数" :
            stage == "agent_window_send_input" ? "已投递输入数" :
            stage is "agent_proc_ok_worker_file" or "agent_proc_ok_entry_file" ? "任务" :
            stage.StartsWith("agent_proc_", StringComparison.Ordinal) || stage.StartsWith("agent_window_", StringComparison.Ordinal) ||
            stage.StartsWith("agent_gui_", StringComparison.Ordinal) ||
            stage is "agent_subtask_terminate_failed" or "agent_subtask_exit_unreadable" or
                "agent_shot_process_lock" or "agent_shot_process_poll" ? "目标进程PID" :
            stage.StartsWith("agent_wts_", StringComparison.Ordinal) ? "会话ID" :
            stage.StartsWith("agent_shot_worker_", StringComparison.Ordinal) || stage.StartsWith("agent_tail_", StringComparison.Ordinal) ||
            stage is "agent_shot_rate_lock" or "agent_shot_queue_tail_lock" ? "日志采集令牌" :
            stage.StartsWith("agent_shot_", StringComparison.Ordinal) ? "截图阶段（1=清理前，2=清理后，3=日志报错）" :
            stage.StartsWith("agent_desktop_send_", StringComparison.Ordinal) ? "已投递输入数" :
            stage.StartsWith("agent_gpu_command_", StringComparison.Ordinal) ? "显存命令（1=换绑，2=重建，3=停止）" : "任务";
        var detail = $"值={row.Groups["value"].Value}；耗时毫秒={row.Groups["ms"].Value}";
        if (!stage.StartsWith("agent_desktop_probe_", StringComparison.Ordinal) &&
            !stage.StartsWith("agent_window_probe_", StringComparison.Ordinal) &&
            !stage.StartsWith("agent_mcp_", StringComparison.Ordinal) &&
            !stage.StartsWith("agent_gpu_export_", StringComparison.Ordinal) &&
            stage is not ("agent_gpu_request_rejected" or "agent_window_request_rejected"))
            detail = $"{subject}={row.Groups["task"].Value}；{detail}";
        points.Add(new(time, source, label, pid, detail, id));
        return true;
    }

    private static string? StatsHistoryDetail(string stage, Match row)
    {
        var subject = row.Groups["task"].Value;
        var value = row.Groups["value"].Value;
        var detail = stage switch
        {
            "agent_stats_json_truncated" or "agent_stats_json_bad_value" or "agent_stats_json_invalid" => $"行={subject}；列={value}",
            "agent_stats_replace_history" => $"尝试={subject}；原始错误码={value}",
            "agent_stats_read_history" or "agent_stats_create_directory" or "agent_stats_open_temporary" or "agent_stats_write_history" or
                "agent_stats_flush_history" or "agent_stats_delete_temporary" => $"原始错误码={value}",
            "agent_stats_round_overflow" => $"本轮记录序号={subject}",
            "agent_stats_history_saved" => $"尝试={subject}；统计项数={value}",
            "agent_stats_history_not_saved" => $"本轮记录数={value}",
            _ => null,
        };
        return detail is null ? null : $"{detail}；耗时毫秒={row.Groups["ms"].Value}";
    }

    internal static async Task ExportAsync(string destination, string logDir, string dataDir, RunStamp? current, string markerStatus, string? dumpDir = null)
    {
        var correlation = Guid.NewGuid().ToString("N");
        try
        {
            var system = await ReadWindowsEventsAsync(correlation).ConfigureAwait(false);
            FailureLog.FlushPending(force: true);
            Export(destination, logDir, dataDir, current, markerStatus, DateTimeOffset.UtcNow, system,
                DiagnosticRun.ScopedDirectory(logDir), dumpDir, FailureLog.EmergencyDirectory, correlation);
        }
        catch (Exception error)
        {
            FailureLog.Write("diagnostic-bundle.export", error, correlation);
            throw;
        }
    }

    internal static void Export(string destination, string logDir, string dataDir, RunStamp? current,
        string markerStatus, DateTimeOffset now, SystemEvidence system, string? markerDir = null, string? dumpDir = null,
        string? emergencyDir = null, string? correlation = null)
    {
        FailureLog.FlushHandledRoutes();
        correlation ??= Guid.NewGuid().ToString("N");
        var fullPath = Path.GetFullPath(destination);
        if (!string.Equals(Path.GetExtension(fullPath), ".zip", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("诊断包必须保存为 .zip。", nameof(destination));
        if (Directory.Exists(fullPath) || (File.Exists(fullPath) && File.GetAttributes(fullPath).HasFlag(FileAttributes.ReparsePoint)))
            throw new IOException("不能覆盖链接或目录。");

        var previousStatus = DiagnosticRun.ReadPreviousForExport(markerDir ?? logDir, current, out var previous);
        var earliest = now - Window;
        var points = new List<Point>();
        var sources = new List<string>();
        var pending = FailureLog.ReadPendingSnapshot();
        var ownPid = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        var pendingHeaders = pending.Headers.ToHashSet(StringComparer.Ordinal);
        var persistedPending = new HashSet<string>(StringComparer.Ordinal);

        void RecordSourceFailure(string label, string operation, Exception error)
        {
            sources.Add($"{label}：无法读取或已跳过链接（HRESULT=0x{error.HResult:X8}）");
            FailureLog.Write(operation, error, correlation, level: FailureLog.Level.Warning);
        }

        bool Capture(string label, string file, Action<string[], DateTimeOffset> project, bool boundToRun = false)
        {
            try
            {
                var (lines, written, skippedBytes, shortRead, incompleteLastLine, invalidLines, readError) = Tail(file);
                var count = points.Count;
                project(lines, written);
                sources.Add($"{label}：已读取，提取 {points.Count - count} 条"
                    + (skippedBytes != 0 ? $"（文件超过读取上限，跳过开头 {skippedBytes} 字节）" : "")
                    + (shortRead && readError is null ? "（读取期间文件变短，保留完整行）" : "")
                    + (incompleteLastLine ? "（略过未结束的末行）" : "")
                    + (invalidLines > 0 ? $"（跳过 {invalidLines} 条无效 UTF-8 行）" : ""));
                if (invalidLines > 0)
                    FailureLog.Write("diagnostic-bundle.source-invalid-utf8", correlation: correlation,
                        level: FailureLog.Level.Warning, observations: invalidLines);
                if (readError is not null)
                {
                    sources.Add($"{label}：读取中断，保留此前完整行（HRESULT=0x{readError.HResult:X8}）");
                    FailureLog.Write("diagnostic-bundle.source-read-interrupted", readError, correlation, level: FailureLog.Level.Warning);
                }
                else if (shortRead)
                    FailureLog.Write("diagnostic-bundle.source-short-read", correlation: correlation, level: FailureLog.Level.Warning);
                return readError is null || lines.Length > 0;
            }
            catch (FileNotFoundException error)
            {
                sources.Add(label + "：文件不存在");
                if (boundToRun) FailureLog.Write("diagnostic-bundle.bound-log-missing", error, correlation, level: FailureLog.Level.Warning);
            }
            catch (DirectoryNotFoundException error)
            {
                sources.Add(label + "：目录不存在");
                if (boundToRun) FailureLog.Write("diagnostic-bundle.bound-log-directory-missing", error, correlation, level: FailureLog.Level.Warning);
            }
            catch (Exception error) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.diagnostic-bundle.capture.c9fd58ba", handledRoute: true);
                RecordSourceFailure(label, "diagnostic-bundle.read-source", error);
            }
            return false;
        }

        void CaptureFailureFiles(string directory, string label, Regex names, Action<string[], Match, DateTimeOffset> project)
        {
            const int Limit = 32;
            const int CandidateLimit = 64;
            try
            {
                EnsureLocalPath(directory);
                var files = new DirectoryInfo(directory).EnumerateFiles("*.log*",
                        new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false })
                    .Select(file => (File: file, Name: names.Match(file.Name)))
                    .Where(item => item.Name.Success && item.File.LastWriteTimeUtc >= earliest.UtcDateTime)
                    .OrderByDescending(item => item.File.LastWriteTimeUtc)
                    .ThenBy(item => item.File.Name, StringComparer.OrdinalIgnoreCase)
                    .Take(CandidateLimit + 1).ToArray();
                if (files.Length == 0) sources.Add(label + "：时间范围内没有可用文件");
                var captured = 0;
                var checkedCount = 0;
                foreach (var (file, name) in files.Take(CandidateLimit))
                {
                    if (captured == Limit) break;
                    checkedCount++;
                    var sourceLabel = $"{label}（{name.Value}）";
                    if (Capture(sourceLabel, file.FullName, (lines, written) => project(lines, name, written))) captured++;
                }
                if (checkedCount < files.Length)
                    sources.Add($"{label}：采集 {captured} 个文件，尝试读取 {checkedCount} 个，已达本次采集上限");
            }
            catch (DirectoryNotFoundException) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.diagnostic-bundle.capture-failure-fil.73cef277", handledRoute: true);
                sources.Add(label + "：目录不存在");
            }
            catch (FileNotFoundException) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.diagnostic-bundle.capture-failure-fil.1453ba64", handledRoute: true);
                sources.Add(label + "：目录不存在");
            }
            catch (Exception error) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.diagnostic-bundle.capture-failure-fil.7caf7698", handledRoute: true);
                RecordSourceFailure(label, "diagnostic-bundle.list-failure-logs", error);
            }
        }

        void CaptureHandledFailures(string[] lines, Match name, string label)
        {
            ReadFailures(lines, name.Groups["pid"].Value, label, current, previous, earliest, now, points);
            if (pendingHeaders.Count == 0 || name.Groups["pid"].Value != ownPid) return;
            foreach (var line in lines)
            {
                var header = line.TrimEnd('\r');
                if (pendingHeaders.Contains(header)) persistedPending.Add(header);
            }
        }

        foreach (var (run, label) in new[] { (previous, "上一次主控"), (current, "当前主控") })
        {
            var logFiles = run?.AllLogFiles();
            if (logFiles is null || logFiles.Count == 0) { sources.Add(label + "业务日志：未绑定进程实例"); continue; }
            foreach (var name in logFiles)
            {
                var sourceLabel = logFiles.Count == 1 ? label + "业务日志" : $"{label}业务日志（{name}）";
                Capture(sourceLabel, Path.Combine(logDir, name), (lines, written) =>
                    ReadMain(lines, label, run!, written, run!.EndedUtc ?? (run == previous ? current?.StartedUtc ?? now : now), earliest, points),
                    boundToRun: true);
            }
        }

        foreach (var file in new[] { "crash.log.1", "crash.log" })
            Capture(file, Path.Combine(logDir, file), (lines, _) => ReadCrash(lines, earliest, now, points));
        CaptureFailureFiles(Path.Combine(logDir, "failures"), "主程序故障日志", FailureFile,
            (lines, name, _) => CaptureHandledFailures(lines, name, "主程序故障日志"));
        CaptureFailureFiles(Path.Combine(dataDir, "watchdog", "failures"), "外置看门狗故障日志", FailureFile,
            (lines, name, _) => CaptureHandledFailures(lines, name, "外置看门狗故障日志"));
        if (emergencyDir is not null)
        {
            CaptureFailureFiles(emergencyDir, "主程序应急故障日志", FailureFile,
                (lines, name, _) => CaptureHandledFailures(lines, name, "主程序应急故障日志"));
            CaptureFailureFiles(emergencyDir, "本账户代理应急日志", AgentFallbackFile, (lines, name, written) =>
            {
                if (TryDay(name.Groups["day"].Value, out var day))
                    ReadAgent(lines, "本账户代理应急日志", day, written, earliest, now, points);
            });
            foreach (var file in new[] { "crash-fallback.log.1", "crash-fallback.log" })
                Capture("主程序应急崩溃日志", Path.Combine(emergencyDir, file), (lines, _) => ReadCrash(lines, earliest, now, points));
        }
        if (pending.Headers.Length > 0 || pending.Dropped > 0)
        {
            var count = points.Count;
            ReadFailures(pending.Headers.Where(header => !persistedPending.Contains(header)),
                ownPid, "主程序内存应急故障日志", current, previous, earliest, now, points);
            sources.Add($"内存应急队列：提取 {points.Count - count} 条尚未落盘的故障记录。"
                + (pending.Dropped > 0 ? $"队列超限丢弃 {pending.Dropped} 条。" : string.Empty));
        }
        if (pending.BusinessPending > 0 || pending.BusinessDropped > 0 || pending.BusinessTruncated > 0)
        {
            sources.Add($"业务日志应急缓冲：待补写 {pending.BusinessPending} 条，超限丢弃 {pending.BusinessDropped} 条，"
                + $"截断 {pending.BusinessTruncated} 条。诊断包仅统计条数。");
        }
        Capture("外置看门狗", Path.Combine(dataDir, "watchdog", "watchdog.log"), (lines, _) =>
        {
            foreach (var line in lines)
            {
                if (!SplitStamp(line, null, out var at, out var body) || at < earliest || at > now) continue;
                var state = body.StartsWith("UI 线程无响应（假死）", StringComparison.Ordinal) ? "UI 假死探测" :
                    body.StartsWith("UI 线程无响应已恢复", StringComparison.Ordinal) ? "UI 已恢复" :
                    body.StartsWith("UI 线程无响应观察结束", StringComparison.Ordinal) ? "UI 无响应目标已结束" :
                    body.StartsWith("已保存小型假死转储", StringComparison.Ordinal) ? "小型假死转储已保存（见诊断包 dumps/）" :
                    body.StartsWith("已保存小型崩溃转储", StringComparison.Ordinal) ? CrashDumpSaved :
                    body.StartsWith("小型转储失败", StringComparison.Ordinal) ? "小型转储失败" :
                    body.StartsWith("带异常上下文的转储失败", StringComparison.Ordinal) ? "异常上下文转储失败，重试线程栈转储" :
                    body.StartsWith("读取崩溃上下文失败", StringComparison.Ordinal) ? "读取崩溃上下文失败" :
                    body.StartsWith("崩溃上下文读取不完整", StringComparison.Ordinal) ? "崩溃上下文读取不完整" :
                    body.StartsWith("转储跳过：本地配额已满", StringComparison.Ordinal) ? "小型转储未采集：配额已满" : null;
                if (state is not null && MatchPid(WatchdogPid, body) is { } pid)
                    points.Add(new(at, "外置看门狗", state, pid, SafeCode(body)));
            }
        });

        try
        {
            const int AgentLogLimit = 16;
            const int AgentCandidateLimit = 32;
            var agentDir = Path.Combine(dataDir, "logs");
            EnsureLocalPath(agentDir);
            var files = Directory.EnumerateFiles(agentDir, "agent-*.log",
                    new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false })
                .Select(path => (Path: path, Match: AgentFile.Match(Path.GetFileName(path))))
                .Where(file => file.Match.Success && TryDay(file.Match.Groups["day"].Value, out var day)
                    && day <= now.LocalDateTime.Date)
                .Select(file => (file.Path, file.Match, Written: File.GetLastWriteTimeUtc(file.Path)))
                .Where(file => file.Written >= earliest.UtcDateTime)
                .OrderByDescending(file => file.Written)
                .ThenBy(file => file.Match.Value, StringComparer.OrdinalIgnoreCase)
                .Take(AgentCandidateLimit + 1).ToArray();
            if (files.Length == 0) sources.Add("本机 Rust 代理：时间范围内没有运行日志");
            var aliases = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var captured = 0;
            var checkedCount = 0;
            foreach (var file in files.Take(AgentCandidateLimit))
            {
                if (captured == AgentLogLimit) break;
                checkedCount++;
                var key = file.Match.Value[..file.Match.Groups["day"].Index];
                if (!aliases.TryGetValue(key, out var index)) aliases.Add(key, index = aliases.Count + 1);
                var label = $"本机代理 #{index}（按账户日志分组，非进程实例）";
                TryDay(file.Match.Groups["day"].Value, out var day);
                if (Capture($"{label} {day:yyyy-MM-dd}", file.Path, (lines, written) => ReadAgent(lines, label, day, written, earliest, now, points))) captured++;
            }
            if (checkedCount < files.Length)
                sources.Add($"本机 Rust 代理：采集 {captured} 个文件，尝试读取 {checkedCount} 个，已达本次采集上限");
        }
        catch (DirectoryNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.diagnostic-bundle.export.fa7cedd7", handledRoute: true);
            sources.Add("本机 Rust 代理：日志目录不存在");
        }
        catch (FileNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.diagnostic-bundle.export.46963f4b", handledRoute: true);
            sources.Add("本机 Rust 代理：日志目录不存在");
        }
        catch (Exception error) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.diagnostic-bundle.export.558aac8d", handledRoute: true);
            RecordSourceFailure("本机 Rust 代理日志", "diagnostic-bundle.list-agent-logs", error);
        }

        foreach (var (slot, label) in new[] { ("agent", "主槽"), ("agent_b", "备用槽") })
        foreach (var name in new[] { "startup_error.log", "crash.log" })
        {
            var source = $"本机代理{label} {name}";
            Capture(source, Path.Combine(dataDir, slot, name), (lines, _) =>
            {
                // Old slot logs carry only HH:mm:ss in Rust, possibly across days/accounts. Do not invent an event date/PID.
                var clue = Enumerable.Reverse(lines).Select(line => ProjectAgentSlotLine(line, name)).FirstOrDefault(text => text is not null);
                if (clue is not null) sources.Add(source + "：历史线索（时间、账户及进程无法关联）— " + clue);
            });
        }

        var windows = system.Events.Where(e => e.At >= earliest && e.At <= now).OrderBy(e => e.At).ToArray();
        string Scope(DateTimeOffset at, int? pid, DateTimeOffset? start = null)
        {
            foreach (var (run, label) in new[] { (previous, "上一次主控"), (current, "当前主控") })
            {
                if (run is null || pid != run.Pid || at < run.StartedUtc ||
                    at > (run.EndedUtc ?? (run == previous ? current?.StartedUtc ?? now : now))) continue;
                if (start is null || (start.Value - run.StartedUtc).Duration() <= TimeSpan.FromSeconds(1)) return label;
            }
            return "未绑定主控实例";
        }
        // Crash-log and watchdog entries are direct PID+time evidence; Windows Application Error has the target PID in EventData.
        // System/Execution/@ProcessID is the event writer, and especially for .NET Runtime/WER is not an identity match.
        for (var i = 0; i < points.Count; i++)
        {
            var point = points[i];
            if (point.Source is "崩溃日志" or "外置看门狗" ||
                point.Label is "watchdog.crash-dump-saved" or "watchdog.hang-dump-saved")
                points[i] = point with { Source = point.Source + " / " + Scope(point.At, point.Pid) };
        }
        foreach (var ev in windows)
        {
            var scope = ev.App == "Yomori.exe" ? Scope(ev.At, ev.Pid, ev.StartedUtc) : "代理映像（未绑定实例）";
            var label = ev.Id switch
            {
                1000 when ev.Code == "0xE0434352" => "Windows 记录了 CLR 异常退出",
                1000 => "Windows 记录了应用程序错误",
                1002 => "Windows 记录了应用无响应",
                1026 => ".NET Runtime 异常线索（同映像；不单独确认进程）",
                _ => "Windows 错误报告线索（同映像；不单独确认进程）",
            };
            var detail = string.Join("；", new[] { ev.App, ev.Version is null ? null : "版本 " + ev.Version, ev.Module,
                ev.Code, ev.Offset is null ? null : "偏移 " + ev.Offset, ev.ManagedType }.Where(s => s is not null));
            points.Add(new(ev.At, "Windows " + ev.Id + " / " + scope, label, ev.Pid, detail));
        }

        // 故障转储：只收时间窗内的 .dmp。目录不存在、文件正在写或读取失败都不阻断整包导出。
        var dumps = new List<(string Path, DateTime Written)>();
        try
        {
            var folder = new DirectoryInfo(dumpDir ?? DefaultDumpDir);
            EnsureLocalPath(folder.FullName);
            foreach (var file in folder.EnumerateFiles("*.dmp",
                new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false }))
            {
                var written = file.LastWriteTimeUtc;
                if (written < earliest || written > now.AddSeconds(1)) continue;
                dumps.Add((file.FullName, written));
            }
        }
        catch (DirectoryNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.diagnostic-bundle.export.a95db2c5", handledRoute: true);
        }
        catch (FileNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.diagnostic-bundle.export.c54a12fa", handledRoute: true);
        }
        catch (Exception error) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.diagnostic-bundle.export.02c96dfd", handledRoute: true);
            RecordSourceFailure("小型转储目录", "diagnostic-bundle.list-dumps", error);
        }
        var selectedDumps = dumps.OrderByDescending(dump => dump.Written).ThenBy(dump => dump.Path, StringComparer.OrdinalIgnoreCase)
            .Take(MaxDumpCandidates).ToArray();
        if (dumps.Count > MaxDumpCandidates) sources.Add($"小型转储：最多检查最近 {MaxDumpCandidates} 份。");

        var report = new StringBuilder("Yomori 本地诊断包 / 2\n");
        report.AppendLine($"导出时间：{now:O}；时间线最近 48 小时（UTC）");
        report.AppendLine($"本次导出诊断编号：{correlation}");
        report.AppendLine("仅导出白名单字段及事件摘要，不含原文、完整配置、命令参数、截图或外部脚本日志；不会自动上传。");
        report.AppendLine("远程主机上的代理文件不可直接采集。旧代理日志只有账户分组，新结构化事件带代理 PID 和命令 ID；连接断开不等于进程崩溃。");
        report.AppendLine("旧业务和代理日志仅带时分秒，日期按文件最后写入及跨午夜顺序估算。");
        report.AppendLine("未找到事件不代表没有故障。最后一条业务记录也不等于根因。");
        report.AppendLine($"小型转储：时间窗内 {dumps.Count} 份，最多收录 {MaxDumps} 份可读取转储。转储可能含敏感内存片段。解析线程栈需同次构建的符号（CI 的 diagnostics-symbols-<版本>）。");
        report.AppendLine($"进程记录：当前 {markerStatus}；上一轮 {previousStatus}。\n");
        foreach (var (run, label) in new[] { (previous, "上一次主控"), (current, "当前主控") })
        {
            if (run is null) { report.AppendLine(label + "：没有可用的进程实例记录"); continue; }
            var tied = points.Where(p => p.Source.EndsWith(" / " + label, StringComparison.Ordinal)).ToArray();
            var state = run == current ? "运行中" : run.Exit switch
            {
                "normal" => "正常退出",
                "startup-failure" => "启动失败（程序显式记录）",
                _ when tied.Any(p => p.Label is "原生未处理异常" or "托管致命异常" or CrashDumpSaved or "watchdog.crash-dump-saved" || p.Source.StartsWith("Windows 1000 / ", StringComparison.Ordinal)) => "未正常退出，有关联的故障证据（不等于已找到根因）",
                _ => "未正常退出，原因未知（未取得足够的崩溃证据）",
            };
            report.AppendLine($"{label}：{state}；PID={run.Pid}；实例={run.Id:N}；版本={Version(run.Version) ?? "未知"}；启动={run.StartedUtc:O}；结束记录={run.EndedUtc:O}");
        }
        report.AppendLine($"\nWindows 应用程序事件：{system.Status}；范围内相关记录 {windows.Length} 条。");
        foreach (var source in sources) report.AppendLine("- " + source);

        const int RecentEventCount = 500;
        var ordered = points.OrderBy(point => point.At).ToArray();
        var olderCount = Math.Max(0, ordered.Length - RecentEventCount);
        if (points.Count == 0) report.AppendLine("\n没有可供关联的事件；请复现故障后重新导出。");
        if (olderCount > 0)
            report.AppendLine($"\ntimeline.tsv 保留最近 {RecentEventCount} 条。更早的 {olderCount} 条已采集事件见 timeline-older.tsv。");

        var temp = fullPath + "." + correlation + ".tmp";
        var stage = "create-temporary";
        var ownsTemporary = false;
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTemporary = true;
                stage = "write-zip";
                using var archive = new ZipArchive(file, ZipArchiveMode.Create);
                WriteTimeline(archive, "timeline.tsv", ordered.Skip(olderCount));
                if (olderCount > 0) WriteTimeline(archive, "timeline-older.tsv", ordered.Take(olderCount));
                var copiedDumps = 0;
                foreach (var (dump, _) in selectedDumps)
                {
                    if (copiedDumps == MaxDumps) break;
                    byte[] bytes;
                    try
                    {
                        // The watchdog publishes completed dumps by rename. Read the bounded source
                        // before creating an entry so source I/O failures never produce a partial dump entry.
                        using var input = OpenSource(dump);
                        var length = input.Length;
                        if (length is <= 0 or > MaxDumpBytes)
                        {
                            FailureLog.Write("diagnostic-bundle.dump-invalid-length", correlation: correlation,
                                code: (int)Math.Min(int.MaxValue, length), level: FailureLog.Level.Warning);
                            report.AppendLine("- 小型转储为空或超过 16 MiB，已跳过。");
                            continue;
                        }
                        bytes = new byte[(int)length];
                        input.ReadExactly(bytes);
                    }
                    catch (Exception error)
                    {
                        FailureLog.Write("diagnostic-bundle.read-dump", error, correlation);
                        report.AppendLine($"- 小型转储读取失败（HRESULT=0x{error.HResult:X8}），已跳过。");
                        continue;
                    }
                    using var output = archive.CreateEntry("dumps/" + Path.GetFileName(dump), CompressionLevel.Optimal).Open();
                    output.Write(bytes);
                    copiedDumps++;
                }
                if (dumps.Count > 0) report.AppendLine($"- 实际写入诊断包的小型转储：{copiedDumps} 份。");
                WriteEntry(archive, "summary.txt", report.ToString());
            }
            stage = "publish-zip";
            File.Move(temp, fullPath, overwrite: true);
            ownsTemporary = false;
        }
        catch (Exception error)
        {
            FailureLog.Write("diagnostic-bundle." + stage, error, correlation);
            throw;
        }
        finally
        {
            if (ownsTemporary)
            {
                try { File.Delete(temp); }
                catch (Exception error) { FailureLog.Write("diagnostic-bundle.delete-temporary", error, correlation); }
            }
        }
    }

    private static void WriteEntry(ZipArchive archive, string name, string content)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open(), new UTF8Encoding(true));
        writer.Write(content);
    }

    private static void WriteTimeline(ZipArchive archive, string name, IEnumerable<Point> points)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name, CompressionLevel.Optimal).Open(), new UTF8Encoding(false));
        writer.WriteLine("时间 (UTC)\t来源\tPID\t事件\t详情\t关联ID（命令或通道）");
        foreach (var p in points)
            writer.WriteLine($"{p.At.ToUniversalTime():O}\t{p.Source}\t{p.Pid}\t{p.Label}\t{p.Detail}\t{p.Correlation}");
    }

    private static void ReadMain(string[] lines, string label, RunStamp run, DateTimeOffset written, DateTimeOffset end, DateTimeOffset earliest, List<Point> points)
    {
        foreach (var line in lines)
            ReadTrace(line, label + "命令 / RDP", false, run.Pid, run.StartedUtc > earliest ? run.StartedUtc : earliest, end, points);
        foreach (var (at, body) in ReadClockTail(lines, written))
        {
            if (at < earliest || at < run.StartedUtc.AddSeconds(-1) || at > end.AddSeconds(1)) continue;
            foreach (var (prefix, description) in MainEvents)
            {
                var pos = body.IndexOf(prefix, StringComparison.Ordinal);
                if (pos == 0 || (pos > 0 && body[..pos].TrimEnd().EndsWith(']')))
                {
                    points.Add(new(at, label + "业务日志", description, run.Pid, SafeCode(body)));
                    break;
                }
            }
        }
    }

    private static void ReadAgent(string[] lines, string label, DateTime day, DateTimeOffset written, DateTimeOffset earliest, DateTimeOffset end, List<Point> points)
    {
        foreach (var line in lines)
        {
            if (ReadTrace(line, label + " / 结构化命令", true, null, earliest, end, points)) continue;
            var close = line.IndexOf(']');
            if (close is < 25 or > 40 || !line.StartsWith('[') ||
                !DateTimeOffset.TryParseExact(line.AsSpan(1, close - 1), "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ||
                at < earliest || at > end) continue;
            var body = line[(close + 1)..].TrimStart();
            if (body.StartsWith("[tail-failure-v1] ", StringComparison.Ordinal))
            {
                ReadTailFailure(body, at, label, points);
                continue;
            }
            if (body.StartsWith("[direct-gpu] ", StringComparison.Ordinal))
            {
                ReadDirectGpu(body, at, label, points);
                continue;
            }
            if (body.StartsWith("[window-wgc] ", StringComparison.Ordinal))
            {
                ReadWindowCheck(body, at, label, points);
                continue;
            }
            var recovery = AgentLogRecovery.Match(body);
            if (recovery.Success && int.TryParse(recovery.Groups["pid"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && pid > 0)
            {
                var detail = $"已补写={recovery.Groups["restored"].Value}；待补写={recovery.Groups["pending"].Value}；超限丢弃={recovery.Groups["dropped"].Value}";
                points.Add(new(at, label, "代理应急日志队列补写结果", pid, detail));
                continue;
            }
            var description = body switch
            {
                _ when body.StartsWith("agent.startup-failed pid=", StringComparison.Ordinal) => "Rust 代理启动失败",
                _ when body.StartsWith("agent.panic pid=", StringComparison.Ordinal) => "Rust 代理 panic",
                _ when body.StartsWith("agent-log.write-failed pid=", StringComparison.Ordinal) => "代理主日志写入失败（应急记录）",
                _ when body.StartsWith("agent-log.emergency-write-failed pid=", StringComparison.Ordinal) => "代理应急日志写入失败",
                _ when body.StartsWith("agent-log.write-slot-failed ", StringComparison.Ordinal) => "代理部署槽日志写入失败",
                _ when body.StartsWith("连接主控失败：", StringComparison.Ordinal) => "代理连接主控失败",
                _ when body.StartsWith("agent-stats.create-directory:", StringComparison.Ordinal) => "代理统计目录创建失败",
                _ when body.StartsWith("agent-stats.read-history:", StringComparison.Ordinal) => "代理读取统计历史失败",
                _ when body.StartsWith("agent-stats.parse-history:", StringComparison.Ordinal) => "代理统计历史格式错误",
                _ when body.StartsWith("agent-stats.serialize-history:", StringComparison.Ordinal) => "代理无法序列化统计历史",
                _ when body.StartsWith("agent-stats.write-history:", StringComparison.Ordinal) => "代理写入统计历史失败",
                _ when body.StartsWith("agent-stats.replace-history:", StringComparison.Ordinal) => "代理替换统计历史失败",
                _ when body.StartsWith("agent-stats.delete-temporary:", StringComparison.Ordinal) => "代理删除统计临时文件失败",
                _ when body.StartsWith("agent-stats.publish:", StringComparison.Ordinal) => "代理无法取出本轮统计",
                _ => null,
            };
            if (description is null)
            {
                ReadAgentClockEvent(body, at, label, points);
                continue;
            }
            var code = body.StartsWith("agent-log.", StringComparison.Ordinal) ? AgentLogWriteCode.Match(body).Groups["code"].Value : "";
            points.Add(new(at, label, description, MatchPid(WatchdogPid, body), code.Length == 0 ? null : "原始错误码=" + code));
        }
        foreach (var (at, body) in ReadClockTail(lines, written))
        {
            if (at.LocalDateTime.Date < day || at < earliest || at > end) continue;
            ReadAgentClockEvent(body, at, label, points);
        }
    }

    private static void ReadWindowCheck(string body, DateTimeOffset at, string source, List<Point> points)
    {
        var match = WindowGpuLine.Match(body.TrimEnd('\r'));
        if (!match.Success || !int.TryParse(match.Groups["pid"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0)
            return;

        var stage = match.Groups["stage"].Value;
        var check = WindowIdentityStage(stage);
        var operation = check ?? DirectGpuStage(stage);
        if (operation is null) return;

        var hresult = match.Groups["hresult"];
        var request = match.Groups["request"];
        var correlation = request.Success ? request.Value.ToLowerInvariant() : null;
        string detail;
        if (hresult.Success) detail = "HRESULT=0x" + hresult.Value.ToUpperInvariant();
        else if (uint.TryParse(match.Groups["win32"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var win32))
            detail = FormattableString.Invariant($"Win32={win32}");
        else if (check is not null && uint.TryParse(match.Groups["result"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var result))
        {
            var field = stage switch
            {
                "window_no_foreground" or "window_no_match" => "匹配窗口数",
                "window_ambiguous" => "匹配窗口数下限",
                "window_target_session_changed" => "实际会话 ID",
                "window_dpi_changed" => "当前 DPI",
                "window_process_wait_status" => "等待结果",
                "window_process_image_no_name" or "window_process_image_encoding" => "字符数",
                _ => "返回值",
            };
            detail = FormattableString.Invariant($"{field}={result}");
        }
        else return;
        points.Add(new(at, source + (check is null ? " / 窗口捕获" : " / 窗口核验"), operation, pid, detail, correlation));
    }

    private static string? WindowIdentityStage(string stage) => stage switch
    {
        "window_enum_windows" => "枚举代理会话窗口失败",
        "window_enum_owner" => "枚举窗口时无法取得进程或线程，已中止枚举",
        "window_verify_owner" => "复查窗口所属进程或线程失败",
        "window_enter_dpi_context" => "切换到物理像素 DPI 上下文失败",
        "window_restore_dpi_context" => "还原窗口线程 DPI 上下文失败",
        "window_query_dpi" => "读取窗口 DPI 失败",
        "window_dpi_changed" => "核验期间窗口 DPI 已改变",
        "window_query_dwm_bounds" => "读取 DWM 窗口边界失败（属性 9）",
        "window_query_dwm_cloaked" => "读取 DWM 窗口隐藏状态失败（属性 14）",
        "window_query_dwm_attribute" => "读取 DWM 窗口属性失败",
        "window_query_agent_session" => "无法查询代理所在 Windows 会话",
        "window_query_target_session" => "无法查询目标进程所在 Windows 会话",
        "window_target_session_changed" => "窗口进程不在代理所在的 Windows 会话",
        "window_open_candidate_process" => "打开候选窗口进程失败",
        "window_open_target_process" => "打开已选窗口进程失败",
        "window_close_process_handle" => "关闭窗口进程句柄失败",
        "window_query_process_times" => "读取窗口进程创建时间失败",
        "window_process_creation_unknown" => "窗口进程的创建时间不可用",
        "window_query_process_image" => "读取窗口进程映像失败",
        "window_process_image_encoding" => "窗口进程映像路径编码无效",
        "window_process_image_no_name" => "窗口进程映像路径中没有文件名",
        "window_wait_process" => "读取窗口进程存活状态失败",
        "window_process_wait_status" => "窗口进程存活检查未通过",
        "window_get_client_rect" => "读取窗口客户区失败",
        "window_client_top_left" => "转换窗口客户区左上角坐标失败",
        "window_client_bottom_right" => "转换窗口客户区右下角坐标失败",
        "window_install_event_hook" => "注册窗口事件监视失败",
        "window_remove_event_hook" => "移除窗口事件监视失败",
        "window_no_match" => "会话中没有匹配的可见窗口",
        "window_no_foreground" => "会话中没有前台窗口",
        "window_ambiguous" => "匹配的窗口不唯一",
        "window_foreground_mismatch" => "匹配窗口不在前台",
        "window_get_cursor_position" => "复查鼠标指针位置失败",
        "window_foreground_dispatch" => "Windows 未接受窗口前台请求",
        "window_restore_dispatch" => "Windows 未接受窗口还原请求",
        _ => null,
    };

    private static void ReadTailFailure(string body, DateTimeOffset at, string source, List<Point> points)
    {
        var match = TailFailureLine.Match(body);
        if (!match.Success ||
            !int.TryParse(match.Groups["pid"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0)
            return;

        var stage = match.Groups["stage"].Value;
        var operation = stage switch
        {
            "log-root-metadata" => "读取日志根目录属性",
            "FindFirstFileW" => "开始枚举日志文件",
            "FindNextFileW" => "继续枚举日志文件",
            "FindClose" => "关闭日志枚举句柄",
            "log-file-metadata" => "读取日志文件属性",
            "sort-log-file-metadata" => "读取排序所需的日志文件属性",
            "inspect-tracked-log-metadata" => "查询正在跟踪的日志文件",
            "retire-log-file-metadata" => "复查已读取的日志文件",
            "open-log-anchor" => "打开日志续读锚点",
            "seek-log-anchor" => "定位日志续读锚点",
            "read-log-anchor" => "读取日志续读锚点",
            "open-log-encoding" => "打开日志编码探测文件",
            "read-log-encoding" => "读取日志编码标记",
            "open-log-file" => "打开日志文件",
            "seek-log-file" => "定位日志读取位置",
            "read-log-file" => "读取日志文件",
            "verify-log-root-metadata" => "收尾时复查日志根目录属性",
            "verify-log-file-metadata" => "收尾时复查日志文件属性",
            "verify-log-anchor" => "收尾时复查日志续读锚点",
            _ => null,
        };
        if (operation is null) return;

        var state = match.Groups["state"].Value switch
        {
            "baseline" => "建立跟尾基线时失败",
            "first" => "失败",
            "repeated" => "持续失败",
            "cleared" => "未再观察到故障",
            _ => "采集结束时仍有故障",
        };
        var detail = $"日志采集令牌={match.Groups["token"].Value}；原始错误码={match.Groups["code"].Value}；次数={match.Groups["count"].Value}；耗时毫秒={match.Groups["ms"].Value}";
        points.Add(new(at, source + " / 外部日志", $"代理{operation}：{state}", pid, detail, match.Groups["id"].Value.ToLowerInvariant()));
    }

    private static void ReadAgentClockEvent(string body, DateTimeOffset at, string label, List<Point> points)
    {
        foreach (var (prefix, description) in AgentEvents)
        {
            if (!body.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var version = prefix == "代理启动：rust " ? Version(body[prefix.Length..].Split('，', 2)[0]) : null;
            points.Add(new(at, label, description, Detail: version is null ? null : "版本 " + version));
            break;
        }
    }

    private static void ReadDirectGpu(string body, DateTimeOffset at, string source, List<Point> points)
    {
        var match = DirectGpuLine.Match(body);
        if (!match.Success || !int.TryParse(match.Groups["pid"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0)
            return;
        var label = DirectGpuStage(match.Groups["stage"].Value);
        if (label is null) return;

        var detail = new StringBuilder($"会话={match.Groups["session"].Value}；目标={match.Groups["width"].Value}x{match.Groups["height"].Value}；帧序号={match.Groups["seq"].Value}");
        var fields = match.Groups["fields"].Value;
        var reason = fields.IndexOf("reason=", StringComparison.Ordinal);
        var metadata = reason < 0 ? fields : fields[..reason].TrimEnd();
        var hresult = DirectGpuCode.Match(fields);
        if (hresult.Success) detail.Append("；HRESULT=0x").Append(hresult.Groups["code"].Value.ToUpperInvariant());
        foreach (Match field in DirectGpuField.Matches(metadata))
        {
            var number = field.Groups["number"].Value;
            var token = field.Groups["token"].Value;
            var value = field.Groups["value"].Value;
            switch (number, field.Groups["text"].Value)
            {
                case ("attempt", _): detail.Append("；尝试=").Append(value); break;
                case ("repeated", _): detail.Append("；重复=").Append(value); break;
                case ("win32", _): detail.Append("；Win32=").Append(value); break;
                case (_, "next") when token is "continue" or "capture" or "rebuild_wgc" or "rebind" or "fatal" or "retry":
                    detail.Append("；处置=").Append(token); break;
                case (_, "after") when DirectGpuStage(token) is { } previous:
                    detail.Append("；此前=").Append(previous); break;
                case (_, "api") when token is "IDirect3D11CaptureFrame::get_ContentSize" or "IDirect3D11CaptureFramePool::Recreate" or "IDirect3D11CaptureFrame::Close":
                    detail.Append("；API=").Append(token); break;
            }
        }

        // Desktop probe error fields may be inside the local reason. Accept only known APIs and numeric codes.
        if (reason >= 0 && match.Groups["stage"].Value == "waiting_desktop")
        {
            var desktop = DirectGpuDesktopError.Match(fields[reason..]);
            if (desktop.Success) detail.Append("；API=").Append(desktop.Groups[1].Value).Append("；Win32=").Append(desktop.Groups[2].Value);
        }
        var request = match.Groups["request"];
        points.Add(new(at, source + " / 显存直传", label, pid, detail.ToString(), request.Success ? request.Value : null));
    }

    private static string? DirectGpuStage(string stage) => stage switch
    {
        "initialize_wgc" => "WGC 初始化失败",
        "attach_texture" or "rebind_texture" => "显存共享纹理挂载失败",
        "reblit_cached_frame" => "显存共享纹理补绘失败",
        "capture_frame" => "WGC 捕获帧失败",
        "frame_pool" => "WGC 帧池操作失败",
        "waiting_desktop" => "等待可捕获的交互桌面",
        "waiting_unlock" => "等待目标会话解锁",
        "monitor_probe_missing" => "代理未找到主显示器",
        "monitor_probe_get_info" => "代理读取主显示器信息失败",
        "monitor_probe_invalid_size" => "代理读取到无效的主显示器尺寸",
        "monitor_probe_recovered" => "代理恢复主显示器查询",
        "rebuilding_monitor_changed" => "显示器变更后重建捕获",
        "rebind_adapter" => "适配器变更后重建捕获",
        "reset_wgc" => "请求重建 WGC 捕获",
        "capture_resumed" => "WGC 捕获已恢复",
        "recovery_rebind" => "写入超时后已接收新共享纹理",
        "winrt_apartment_mode" => "WGC 线程沿用现有 WinRT 单元模式",
        "hardware_device_fallback" => "WGC 硬件设备创建失败，尝试 WARP",
        "get_adapter" => "WGC 查询 DXGI 适配器失败",
        "get_adapter_desc" => "WGC 读取 DXGI 适配器描述失败",
        "query_border_option" => "WGC 无法查询边框选项接口",
        "query_cursor_option" => "WGC 无法查询光标选项接口",
        "set_border_option" => "WGC 设置捕获边框失败",
        "set_cursor_option" => "WGC 设置光标采集失败",
        "remove_frame_arrived" => "WGC 解绑帧到达回调失败",
        "close_capture_session" => "WGC 关闭捕获会话失败",
        "close_frame_pool" => "WGC 关闭帧池失败",
        "initialize_winrt" or "export_initialize_winrt" or "readback_initialize_winrt" => "WGC 初始化 WinRT 失败",
        "create_activation_class_name" => "WGC 创建 WinRT 类名失败",
        "get_activation_factory" => "WGC 获取 WinRT 激活工厂失败",
        "create_capture_device" => "WGC 创建 D3D11 设备失败",
        "query_capture_dxgi_device" => "WGC 查询捕获设备的 DXGI 接口失败",
        "wrap_capture_device" or "query_capture_winrt_device" => "WGC 创建 WinRT 捕获设备失败",
        "create_capture_item" => "WGC 创建捕获目标失败",
        "get_capture_item_size" => "WGC 无法核验捕获目标尺寸",
        "create_frame_pool" => "WGC 创建帧池失败",
        "add_frame_arrived" => "WGC 注册帧到达回调失败",
        "create_capture_session" => "WGC 创建捕获会话失败",
        "start_capture_session" => "WGC 启动捕获会话失败",
        "shared_query_device1" => "WGC 查询共享纹理设备接口失败",
        "shared_open_texture" => "WGC 打开共享纹理失败",
        "export_source_time" => "WGC 读取帧源时间失败",
        "export_next_frame" or "readback_next_frame" => "WGC 获取下一帧失败",
        "export_content_size" or "readback_content_size" => "WGC 读取帧尺寸失败",
        "export_get_surface" or "readback_get_surface" => "WGC 获取帧表面失败",
        "export_query_texture_access" or "readback_query_texture_access" => "WGC 查询帧纹理接口失败",
        "export_get_texture" or "readback_get_texture" => "WGC 获取帧纹理失败",
        "export_query_mutex" => "WGC 查询导出纹理互斥锁失败",
        "export_acquire_mutex" => "WGC 获取导出纹理互斥锁失败",
        "export_release_mutex" => "WGC 归还导出纹理互斥锁失败",
        "readback_create_texture" => "WGC 创建回读纹理失败",
        "readback_map_texture" => "WGC 映射回读纹理失败",
        "close_export_frame" or "close_window_frame" => "WGC 关闭窗口帧失败",
        "open_writable_event" => "显存直呈打开纹理可写事件失败",
        "open_ready_event" => "显存直呈打开帧就绪事件失败",
        "close_writable_event" => "显存直呈释放纹理可写事件失败",
        "close_ready_event" => "显存直呈释放帧就绪事件失败",
        "wait_writable_event" => "显存直呈等待纹理可写失败",
        "signal_ready_event" => "显存直呈发送帧就绪信号失败",
        "rebind_state_lock" => "显存直传工作线程无法读取换绑请求",
        "rebind_reply_lost" => "显存直传工作线程未能交回换绑或重建结果",
        _ => DesktopProbeStage(stage),
    };

    private static string? DesktopProbeStage(string stage) => stage switch
    {
        "desktop_probe_open_input" => "代理打开输入桌面失败（Win32）",
        "desktop_probe_read_name" => "代理读取输入桌面名称失败（Win32）",
        "desktop_probe_close_input" => "代理关闭输入桌面句柄失败（Win32）",
        "desktop_probe_foreground_owner" => "代理查询前台窗口归属失败（Win32）",
        "desktop_probe_foreground_open" => "代理打开前台进程失败（Win32）",
        "desktop_probe_foreground_image" => "代理读取前台进程映像失败（Win32）",
        "desktop_probe_foreground_close" => "代理关闭前台进程句柄失败（Win32）",
        "desktop_probe_recovered" => "代理桌面查询恢复",
        "window_probe_session_query" => "代理读取目标会话连接状态失败（Win32）",
        "window_probe_session_size" => "代理取得的会话状态尺寸无效（值为字节数）",
        "window_probe_session_inactive" => "代理目标会话未活动（值为会话状态）",
        "window_probe_thread_desktop" => "代理读取窗口线程桌面失败（Win32）",
        "window_probe_target_disabled" => "代理目标窗口已禁用",
        "window_probe_input_desktop" => "代理核验窗口线程的输入桌面失败（Win32）",
        "window_probe_not_input_desktop" => "代理目标窗口位于非输入桌面",
        _ => null,
    };

    private static void ReadFailures(IEnumerable<string> lines, string expectedPid, string label, RunStamp? current, RunStamp? previous,
        DateTimeOffset earliest, DateTimeOffset end, List<Point> points)
    {
        foreach (var line in lines)
        {
            var row = FailureLine.Match(line);
            if (!row.Success || row.Groups["pid"].Value != expectedPid ||
                !int.TryParse(row.Groups["pid"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0 ||
                !DateTimeOffset.TryParseExact(row.Groups["at"].Value, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ||
                at < earliest || at > end) continue;
            var runId = row.Groups["run"].Value;
            var source = current is { } active && active.Pid == pid && active.Id.ToString("N") == runId && at >= active.StartedUtc
                ? label + " / 当前主控"
                : previous is { } old && old.Pid == pid && old.Id.ToString("N") == runId && at >= old.StartedUtc && at <= (old.EndedUtc ?? end)
                    ? label + " / 上一次主控" : label;
            var code = row.Groups["code"].Value;
            var id = row.Groups["id"].Value;
            var stage = row.Groups["stage"].Value;
            var detail = new StringBuilder($"线程={row.Groups["thread"].Value}");
            var (valueTitle, countTitle) = stage switch
            {
                "telemetry.profile.os-status" => ("NTSTATUS", "次数"),
                "telemetry.profile.memory-status" => ("Win32 错误码", "次数"),
                "telemetry.daily.events-http" or "telemetry.daily.attachment-http" or
                    "telemetry.daily.attachment-refused" => ("HTTP 状态码", "次数"),
                "telemetry.daily.events-mismatch" => ("回执总数", "发送条数"),
                "telemetry.daily.events-rejected" => ("值", "拒绝条数"),
                "telemetry.queue.evicted" => ("值", "淘汰条数"),
                "telemetry.queue.invalid-json" or "telemetry.queue.invalid-row" or
                    "telemetry.queue.oversized" => ("HRESULT", "记录条数"),
                "telemetry.sources.enumerate" => ("HRESULT", "来源数"),
                "telemetry.sources.snapshot" or "telemetry.sources.oversized" or "telemetry.sources.archive-oversized" or
                    "telemetry.daily.attachment-size" or "telemetry.daily.attachment-missing" or
                    "telemetry.daily.attachment-delete" => ("HRESULT", "文件数"),
                "log-model.worker-unexpected-exit" or "log-model.worker-stopped" => ("退出码", "工作进程 PID"),
                "log-model.worker-ready-marker" => ("实际就绪标记", "工作进程 PID"),
                "log-model.worker-ready-after-cancel" or "log-model.worker-stop-timeout" => ("工作进程 PID", "次数"),
                "log-model.worker-stderr-unrecognized" => ("工作进程 PID", "未识别的标准错误行数"),
                "log-model.worker-started" or "log-model.worker-ready" or "log-model.worker-ready-cancelled" or
                    "log-model.worker-ready-timeout" or "log-model.worker-confirm-ready-process" or "log-model.worker-read-ready" or
                    "log-model.worker-stderr-drain-timeout" or "log-model.worker-cleanup-after-start-failure" => ("PID 或 HRESULT", "次数"),
                "log-model.worker-unregistered-exit" => ("退出码", "工作进程 PID"),
                "log-model.exchange-after-cancel" or "log-model.exchange-stopped" => ("请求序号", "次数"),
                "log-model.response-sequence-value" => ("实际响应序号", "请求序号"),
                "log-model.response-label-value" => ("实际分类值", "请求序号"),
                "log-model.vulkan-queue-submit" or "log-model.vulkan-wait-fence" or "log-model.vulkan-reset-fence" => ("VkResult", "请求序号"),
                "log-model.llama-decode-result" => ("llama_decode 返回值", "请求序号"),
                "update.download-body-idle-timeout" => ("值", "已下载字节数"),
                "update.download-invalid-length" => ("声明字节数", "已下载字节数"),
                "runtime-stats.write-session-json" or "runtime-stats.write-session-csv" or "runtime-stats.merge-history" or
                    "runtime-stats.write-history" or "runtime-stats.write-summary" => ("HRESULT", "本轮记录数"),
                "rdp-bridge.read-stats" or "rdp-bridge.read-stats-retry" or "rdp-bridge.read-stats-recovered" or
                    "rdp-bridge.stats-missing-after-retry" => ("HRESULT", "读取尝试序号"),
                "runtime-stats.run-disappeared-after-enumeration" => ("来源（0=会话目录，1=代理桥）", "消失文件数"),
                "rdp-bridge.live-log-offset-reset" => ("原因（1=负偏移，2=超出当前文件长度）", "次数"),
                "rdp-bridge.invalid-live-log-encoding" or "rdp-bridge.invalid-live-log-rows" or
                    "rdp-bridge.empty-live-log-records" or "rdp-bridge.live-log-command-mismatch" => ("HRESULT", "行数"),
                "frame-pipe.copy-to-reader" => ("纹理槽序号", "次数"),
                "script-runner.subtask-started" or "gui-replay.started" or "script-runner.subtask-delay" or
                    "script-runner.subtask-pause" or "script-runner.subtask-start" or "script-runner.subtask-monitor" or
                    "script-runner.subtask-timeout" or "script-runner.subtask-delay-cancelled" or
                    "script-runner.subtask-pause-cancelled" or "script-runner.subtask-start-cancelled" or
                    "script-runner.subtask-monitor-cancelled" => ("PID 或 HRESULT", "子任务序号"),
                "script-runner.subtask-exit" or "script-runner.subtask-exit-after-stop" or "gui-replay.exited" =>
                    ("退出码", "子任务进程 PID"),
                "script-runner.subtask-terminate" or "script-runner.subtask-exit-unconfirmed" or
                    "script-runner.subtask-read-exit-after-stop" or "script-runner.subtask-dispose-process" or
                    "gui-replay.stderr-finish" => ("子任务进程 PID", "次数"),
                "mcp-frame.invalid-probe-reply" or "mcp-frame.invalid-capture-reply" or
                    "mcp-frame.invalid-confirmation-reply" => ("异常字段位掩码", "次数"),
                "process.command-stop-failed" or "process.command-root-exited" or "process.command-stop-timeout" or
                    "process.command-stop-wait-failed" or "process.timeout-cleanup" => ("辅助进程 PID", "次数"),
                "rdp-tool.invalid-process-id" or "rdp-tool.process-pid-only" or "rdp-tool.process-gone-on-query" or
                    "rdp-tool.process-pid-reused" or "rdp-tool.read-process-start-time" or "rdp-tool.record-started-process" or
                    "rdp-tool.transaction-process-recorded" or "rdp-tool.transaction-process-save-failed" => ("工具进程 PID", "次数"),
                "rdp-tool.process-descendants-unverified" => ("工具进程 PID", "归属待确认数"),
                "rdp-tool.process-tree-unverified" or "rdp-tool.process-snapshot-incomplete" => ("工具进程 PID", "已枚举进程数"),
                "rdp-tool.transaction-processes-unverified" => ("值", "状态待确认数"),
                "rdp-tool.transaction-process-record-invalid" => ("值", "无效记录数"),
                "rdp-tool.find-process" or "rdp-tool.find-process-dispose" or "rdp-tool.name-fallback-hit" =>
                    ("工具序号（1=RDPWInst，2=RDPW_Installer，3=RDPW_Uninstaller）", "匹配进程数"),
                "rdp-tool.name-scan-unverified" => ("值", "失败查询数"),
                "rdp-tool.exit" => ("退出码", "次数"),
                "rdp-tool.output-drain-timeout" or "rdp-tool.output-drain-cancelled" => ("退出码", "未完成输出流（1=stdout，2=stderr）"),
                "rdp-tool.started" or "rdp-tool.read-stdout" or "rdp-tool.read-stderr" or "rdp-tool.cancel-output-read" or
                    "rdp-tool.cancelled" or "rdp-tool.timed-out" => ("工具进程 PID", "次数"),
                "rdp-unlock.manual-ini-replace-retry" => ("Win32", "替换尝试序号"),
                "rdp-unlock.manual-ini-restart-failed" => ("已执行写入（0=否，1=是）", "次数"),
                "rdp-unlock.ini-source-attempt" => ("来源（1=CDN，2=加速前缀，3=官方直连）", "来源尝试序号"),
                "rdp-unlock.ini-source-download-failed" or "rdp-unlock.ini-source-read-failed" or
                    "rdp-unlock.ini-source-empty" or "rdp-unlock.ini-source-invalid-format" or "rdp-unlock.ini-source-no-matching-section" or
                    "rdp-unlock.ini-source-write-failed" or "rdp-unlock.ini-source-applied" => ("值", "来源尝试序号"),
                "rdp-session.query-wts-attribute" or "rdp-session.decode-wts-attribute" => ("会话 ID", "WTS 属性编号"),
                "rdp-session.wts-user-buffer-invalid" or "rdp-session.wts-domain-buffer-invalid" or
                    "rdp-session.wts-client-buffer-invalid" or "rdp-session.wts-protocol-buffer-invalid" => ("会话 ID", "缓冲字节数"),
                "uu-fix.load-outcome" => ("载荷装载结果", "服务进程 PID"),
                "uu-fix.payload-install-result" => ("载荷返回码", "服务进程 PID"),
                "uu-fix.open-service-process" or "uu-fix.allocate-path-buffer" or "uu-fix.write-path-buffer" or
                    "uu-fix.query-kernel-module" or "uu-fix.resolve-loader" or "uu-fix.load-local-payload" or
                    "uu-fix.resolve-payload-export" or "uu-fix.release-local-payload" or "uu-fix.release-path-buffer" or
                    "uu-fix.close-service-process" or "uu-fix.take-module-snapshot" or "uu-fix.read-first-module" or
                    "uu-fix.read-next-module" or "uu-fix.close-module-snapshot" or "uu-fix.load-local-payload-for-identity" or
                    "uu-fix.release-local-identity-payload" or "uu-fix.read-payload-identity" or "uu-fix.open-debug-token" or
                    "uu-fix.lookup-debug-privilege" or "uu-fix.adjust-debug-privilege" or "uu-fix.close-debug-token" or
                    "uu-fix.load-start-thread" or "uu-fix.load-read-thread-exit" or "uu-fix.load-wait-thread" or "uu-fix.load-close-thread" or
                    "uu-fix.install-start-thread" or "uu-fix.install-read-thread-exit" or "uu-fix.install-wait-thread" or
                    "uu-fix.install-close-thread" => ("Win32", "服务进程 PID"),
                "uu-fix.load-wait-unexpected" or "uu-fix.load-wait-timeout" or "uu-fix.install-wait-unexpected" or
                    "uu-fix.install-wait-timeout" => ("等待返回码", "服务进程 PID"),
                "uu-fix.payload-identity-short-read" => ("实际读取字节数", "服务进程 PID"),
                "uu-fix.load-cancelled-before-start" or "uu-fix.load-worker-failed" or "uu-fix.probe-debug-privilege" or
                    "uu-fix.load-unexpected" or "uu-fix.loaded-module-unconfirmed" or
                    "uu-fix.payload-identity-mismatch" or "uu-fix.payload-export-out-of-range" or "uu-fix.payload-identity-missing-module" or
                    "uu-fix.payload-invalid-dos-signature" or "uu-fix.payload-invalid-pe-offset" or "uu-fix.payload-invalid-pe-signature" or
                    "uu-fix.read-local-payload-identity" or "uu-fix.load-wait-cancelled" or "uu-fix.install-wait-cancelled" =>
                    ("HRESULT", "服务进程 PID"),
                "uu-fix.server-stop-requested" or "uu-fix.stop-server" => ("投屏进程 PID", "次数"),
                "uu-fix.wait-server-observed" or "uu-fix.server-already-in-console" or "uu-fix.server-console-confirmed" or
                    "uu-fix.server-console-unconfirmed" => ("会话 ID", "次数"),
                _ => ("值", "次数"),
            };
            if (code != "-") detail.Append('；').Append(valueTitle).Append('=').Append(code);
            foreach (var (field, title) in FailureDetailFields)
            {
                if (row.Groups[field].Success) detail.Append('；').Append(field == "count" ? countTitle : title).Append('=').Append(row.Groups[field].Value);
            }
            if (stage is "watchdog.crash-dump-saved" or "watchdog.hang-dump-saved")
            {
                if (!int.TryParse(code, NumberStyles.None, CultureInfo.InvariantCulture, out var targetPid) || targetPid <= 0)
                    continue;
                detail.Append("；看门狗 PID=").Append(pid);
                pid = targetPid;
                source = label;
            }
            points.Add(new(at, source, stage, pid, detail.ToString(), id == "-" ? null : id));
        }
    }

    // Legacy lines only carry local HH:mm:ss. Anchor to the last write; an unlogged gap of a day
    // cannot be reconstructed, so the report labels these times as estimates.
    private static IEnumerable<(DateTimeOffset At, string Body)> ReadClockTail(string[] lines, DateTimeOffset written)
    {
        var day = written.LocalDateTime.Date;
        var newer = written.LocalDateTime.TimeOfDay;
        foreach (var line in Enumerable.Reverse(lines))
        {
            if (!SplitStamp(line, day, out var at, out var body)) continue;
            var clock = at.LocalDateTime.TimeOfDay;
            if (clock - newer > TimeSpan.FromHours(12))
            {
                day = day.AddDays(-1);
                if (!SplitStamp(line, day, out at, out body)) continue;
            }
            newer = clock;
            yield return (at, body);
        }
    }

    private static string? ProjectAgentSlotLine(string line, string name)
    {
        if (!SplitStamp(line, DateTime.Today, out _, out var body)) return null;
        if (name == "crash.log") return body.StartsWith("panic: ", StringComparison.Ordinal) ? "Rust panic" : null;
        if (body.StartsWith("缺少 --agent 参数", StringComparison.Ordinal)) return "缺少代理启动模式参数";
        if (body.StartsWith("缺少 --connect:host:port 参数", StringComparison.Ordinal)) return "缺少主控地址参数";
        return body.Length == 0 ? null : "代理启动错误（原文不导出）";
    }

    private static void ReadCrash(string[] lines, DateTimeOffset from, DateTimeOffset to, List<Point> points)
    {
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].StartsWith(NativeDiagnosticPrefix, StringComparison.Ordinal))
            {
                ReadNativeCrashDiagnostic(lines[i].TrimEnd('\r'), from, to, points);
                continue;
            }
            var native = lines[i].TrimEnd('\r') == "==================== NATIVE CRASH ====================";
            if (native && ++i >= lines.Length) break;
            var body = string.Empty;
            DateTimeOffset at;
            if (native)
            {
                var stamp = lines[i].Trim();
                const string prefix = "time (UTC)  : ";
                if (!stamp.StartsWith(prefix, StringComparison.Ordinal) ||
                    !DateTimeOffset.TryParseExact(stamp[prefix.Length..], NativeCrashStamp, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out at)) continue;
            }
            else if (!SplitStamp(lines[i], null, out at, out body)) continue;
            if (at < from || at > to) continue;
            var kind = native ? "原生未处理异常" :
                body.StartsWith("托管异常（即将终止进程）", StringComparison.Ordinal) ? "托管致命异常" :
                body.StartsWith("UI 线程未处理异常", StringComparison.Ordinal) ? "UI 托管异常（已处理，不代表退出）" :
                body.StartsWith("未观察的 Task 异常", StringComparison.Ordinal) ? "未观察的 Task 异常（不代表退出）" :
                body.StartsWith("UI 线程无响应（卡死）", StringComparison.Ordinal) ? "UI 假死探测" :
                body.StartsWith("UI 线程无响应已恢复", StringComparison.Ordinal) ? "UI 已恢复" : null;
            if (kind is null) continue;
            int? pid = null;
            var facts = new List<string>();
            for (var j = i + 1; j < Math.Min(i + 45, lines.Length); j++)
            {
                var line = lines[j].Trim();
                if (line == UnreadableLine || line.StartsWith("=======", StringComparison.Ordinal) || line.StartsWith("-------", StringComparison.Ordinal)
                    || line.StartsWith(NativeDiagnosticPrefix, StringComparison.Ordinal)
                    || line.StartsWith("---- 业务日志末尾", StringComparison.Ordinal) || SplitStamp(line, null, out _, out _)) break;
                pid ??= MatchPid(PidLine, line);
                if (line.StartsWith("exception ", StringComparison.Ordinal) && SafeCode(line) is { } code) facts.Add(code);
                if (native && line.Split(':', 2, StringSplitOptions.TrimEntries) is [var field, var value])
                {
                    if (field == "module")
                    {
                        var module = value.Split('+', 2);
                        if (SafeModule.IsMatch(module[0]))
                        {
                            var offset = module.Length == 2 ? Hex(module[1]) : null;
                            facts.Add(offset is null ? module[0] : module[0] + "+" + offset);
                        }
                    }
                    else if (field == "access" && value is ("read" or "write" or "execute" or "unknown"))
                    {
                        facts.Add("访问方式=" + value);
                    }
                    else if (field is ("fault addr" or "access addr" or "page status") && Hex(value) is { } number)
                    {
                        facts.Add(field switch
                        {
                            "fault addr" => "指令地址=" + number,
                            "access addr" => "访问地址=" + number,
                            _ => "页错误状态=" + number,
                        });
                    }
                }
                var type = ExceptionType.Match(line);
                if (type.Success)
                {
                    facts.Add(type.Groups[1].Value);
                    if (SafeCode(line) is { } managedCode) facts.Add(managedCode);
                }
                var method = StackMethod.Match(line);
                if (method.Success && facts.Count < 14) facts.Add(method.Groups[1].Value);
            }
            points.Add(new(at, "崩溃日志", kind, pid, string.Join("；", facts.Distinct().Take(16))));
        }
    }

    private static void ReadNativeCrashDiagnostic(string line, DateTimeOffset from, DateTimeOffset to, List<Point> points)
    {
        var match = NativeCrashDiagnostic.Match(line);
        if (!match.Success || !long.TryParse(match.Groups["time"].Value, NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture, out var fileTime) || fileTime < 0 || fileTime > DateTimeOffset.MaxValue.ToFileTime() ||
            !int.TryParse(match.Groups["pid"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0) return;
        var at = DateTimeOffset.FromFileTime(fileTime);
        if (at < from || at > to) return;
        var stage = match.Groups["stage"].Value;
        var label = stage switch
        {
            "record-buffer-unavailable" => "原生崩溃记录缓冲不可用",
            "record-slots-busy" => "原生崩溃记录槽均被占用",
            "record-empty" => "原生崩溃记录为空",
            "record-exception" => "构造原生崩溃记录失败",
            "primary-unavailable" => "原生崩溃主日志未打开",
            "primary-write-failed" => "原生崩溃主日志写入失败",
            "primary-short-write" => "原生崩溃主日志短写",
            "emergency-unavailable" => "原生崩溃应急日志未打开",
            "emergency-write-failed" => "原生崩溃应急日志写入失败",
            "emergency-short-write" => "原生崩溃应急日志短写",
            "dump-get-exception-pointers-failed" => "转储交接无法读取托管异常指针",
            "dump-set-event-failed" => "转储请求信号发送失败",
            "dump-ack-timeout" => "等待转储助手确认超时",
            "dump-wait-failed" => "等待转储助手确认失败",
            "dump-unexpected-wait" => "转储助手确认返回未知等待状态",
            "dump-notify-exception" => "转储交接异常",
            "previous-filter-exception" => "原生崩溃的原有处理程序异常",
            _ => null,
        };
        if (label is null) return;
        var field = stage switch
        {
            "primary-short-write" or "emergency-short-write" => "实写字节数",
            "record-slots-busy" => "槽数",
            "primary-write-failed" or "emergency-write-failed" or "dump-set-event-failed" or "dump-wait-failed" => "Win32",
            "dump-ack-timeout" or "dump-unexpected-wait" => "等待状态",
            _ => "代码",
        };
        var code = match.Groups["code"].Value.ToUpperInvariant();
        var value = field is "实写字节数" or "槽数" or "Win32" or "等待状态" &&
                    uint.TryParse(code, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var number)
            ? number.ToString(CultureInfo.InvariantCulture) : "0x" + code;
        points.Add(new(at, "崩溃日志", label, pid, $"线程ID={match.Groups["tid"].Value}；{field}={value}"));
    }

    internal static FileStream OpenSource(string path)
    {
        EnsureLocalPath(path);
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    }

    private static void EnsureLocalPath(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\", StringComparison.Ordinal)) throw new IOException("不读取网络或设备路径。");
        var folder = Path.GetDirectoryName(full);
        while (folder is not null)
        {
            if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("不读取重解析目录。");
            folder = Path.GetDirectoryName(folder);
        }
        if (File.GetAttributes(full).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("不读取重解析文件。");
    }

    internal readonly record struct LogTail(string[] Lines, DateTimeOffset Written, long SkippedBytes, bool ShortRead,
        bool IncompleteLastLine, int InvalidLines, IOException? ReadError);

    private static LogTail Tail(string path)
    {
        using var file = OpenSource(path);
        return ReadLogTail(file, File.GetLastWriteTimeUtc(file.SafeFileHandle));
    }

    internal static LogTail ReadLogTail(Stream file, DateTimeOffset written)
    {
        var size = file.Length;
        var offset = Math.Max(0, size - MaxTailBytes);
        var atLineStart = true;
        if (offset > 0)
        {
            file.Position = offset - 1;
            atLineStart = file.ReadByte() == '\n';
        }
        file.Position = offset;
        var buffer = new byte[(int)Math.Min(size, MaxTailBytes)];
        var count = 0;
        IOException? readError = null;
        try
        {
            while (count < buffer.Length)
            {
                var read = file.Read(buffer, count, buffer.Length - count);
                if (read == 0) break;
                count += read;
            }
        }
        catch (IOException error) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.diagnostic-bundle.read-log-tail.63259894", handledRoute: true);
            readError = error;
        }
        var shortRead = count < buffer.Length;
        var incompleteLastLine = count > 0 && buffer[count - 1] != '\n';
        var end = incompleteLastLine ? Array.LastIndexOf(buffer, (byte)'\n', count - 1, count) + 1 : count;
        var start = atLineStart || end == 0 ? 0 : Array.IndexOf(buffer, (byte)'\n', 0, end) + 1;
        ReadOnlySpan<byte> evidence = end <= start || (!atLineStart && start == 0) ? [] : buffer.AsSpan(start, end - start);
        var lines = DecodeLogTail(evidence, out var invalidLines);
        return new(lines, written, offset + start, shortRead, incompleteLastLine, invalidLines, readError);
    }

    private static string[] DecodeLogTail(ReadOnlySpan<byte> evidence, out int invalidLines)
    {
        invalidLines = 0;
        if (evidence.IsEmpty) return [];
        if (Utf8.IsValid(evidence)) return Encoding.UTF8.GetString(evidence).TrimStart('\uFEFF').Split('\n');

        var lines = new List<string>();
        while (!evidence.IsEmpty)
        {
            var newline = evidence.IndexOf((byte)'\n');
            var line = evidence[..newline];
            if (Utf8.IsValid(line))
            {
                var text = Encoding.UTF8.GetString(line);
                lines.Add(lines.Count == 0 ? text.TrimStart('\uFEFF') : text);
            }
            else
            {
                invalidLines++;
                // Leave a boundary so crash properties cannot attach across a corrupted record.
                lines.Add(UnreadableLine);
            }
            evidence = evidence[(newline + 1)..];
        }
        return lines.ToArray();
    }

    private static bool SplitStamp(string line, DateTime? day, out DateTimeOffset at, out string body)
    {
        line = line.Trim();
        at = default;
        body = "";
        if (!line.StartsWith('[')) return false;
        var close = line.IndexOf(']');
        if (close is < 2 or > 27) return false;
        var text = line.AsSpan(1, close - 1);
        var style = DateTimeStyles.None;
        if (text.EndsWith("Z", StringComparison.Ordinal))
        {
            style = DateTimeStyles.AssumeUniversal;
            text = text[..^1];
        }
        if (!DateTimeOffset.TryParseExact(text, FullStamp, CultureInfo.InvariantCulture, style, out at))
        {
            if (day is null || !DateTime.TryParseExact(text, ClockStamp, CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault, out var clock)) return false;
            at = new DateTimeOffset(day.Value.Date + clock.TimeOfDay);
        }
        body = line[(close + 1)..].TrimStart();
        return true;
    }

    private static bool TryDay(string value, out DateTime day) => DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);
    private static int? MatchPid(Regex pattern, string text) => int.TryParse(pattern.Match(text).Groups[1].Value, CultureInfo.InvariantCulture, out var pid) && pid > 0 ? pid : null;
    private static string? SafeCode(string text) => CrashCode.Match(text) is { Success: true } match ? "0x" + match.Value[2..].ToUpperInvariant() : null;
    private static string? Version(string? text) => text is not null && BuildVersion.IsMatch(text) ? text : null;
    private static string? Hex(string? text) => text is not null && SafeHex.IsMatch(text) ? "0x" + (text.StartsWith("0x") ? text[2..] : text).ToUpperInvariant() : null;
    private static uint? HexPid(string? value) => Hex(value) is { } formatted && uint.TryParse(formatted.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var pid) ? pid : null;

    internal static IReadOnlyList<SystemEvent> ParseWindowsEvents(string xml)
    {
        var batch = ReadWindowsEventBatch(xml);
        if (batch.Error is { } error) throw error;
        return batch.Events;
    }

    private sealed record WindowsEventBatch(IReadOnlyList<SystemEvent> Events, int Candidates, XmlException? Error);

    private static WindowsEventBatch ReadWindowsEventBatch(string xml, string? correlation = null)
    {
        if (string.IsNullOrWhiteSpace(xml)) return new([], 0, null);
        using var input = new StringReader(xml);
        using var reader = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 2_000_000 });
        var result = new List<SystemEvent>();
        var candidates = 0;
        XNamespace ns = "http://schemas.microsoft.com/win/2004/08/events/event";
        try
        {
            reader.MoveToContent();
            var empty = reader.IsEmptyElement;
            reader.ReadStartElement("Events", string.Empty);
            if (!empty)
            {
                while (reader.MoveToContent() == XmlNodeType.Element)
                {
                    if (reader.LocalName != "Event" || reader.NamespaceURI != ns.NamespaceName)
                    {
                        reader.Skip();
                        continue;
                    }
                    // The node is returned only when the complete event was read. A truncated
                    // closing entry can never turn an EventData prefix into a valid record.
                    XElement item;
                    using (var subtree = reader.ReadSubtree()) item = XElement.Load(subtree);
                    candidates++;
                    if (ProjectWindowsEvent(item, ns, correlation) is { } projected) result.Add(projected);
                    reader.Read();
                }
                reader.ReadEndElement();
            }
            if (reader.MoveToContent() != XmlNodeType.None) throw new XmlException("Unexpected data after Events.");
            return new(result, candidates, null);
        }
        catch (XmlException error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.diagnostic-bundle.read-windows-event.275ff706", handledRoute: true);
            return new(result, candidates, error);
        }
    }

    private static SystemEvent? ProjectWindowsEvent(XElement item, XNamespace ns, string? correlation)
    {
        var sys = item.Element(ns + "System");
        var provider = (string?)sys?.Element(ns + "Provider")?.Attribute("Name");
        if (!int.TryParse(sys?.Element(ns + "EventID")?.Value, out var id) ||
            !DateTimeOffset.TryParse((string?)sys?.Element(ns + "TimeCreated")?.Attribute("SystemTime"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)) return null;
        var data = item.Element(ns + "EventData")?.Elements(ns + "Data").ToArray() ?? [];
        string? Field(string name) => data.FirstOrDefault(e => (string?)e.Attribute("Name") == name)?.Value;
        string? FirstLineApplication() => data.FirstOrDefault()?.Value.Split('\n').Select(s => s.Trim()).FirstOrDefault(s => s.StartsWith("Application: ", StringComparison.Ordinal))?[13..];
        var app = (id, provider) switch
        {
            (1000, "Application Error") => Field("AppName") ?? data.ElementAtOrDefault(0)?.Value,
            (1001, "Windows Error Reporting") when Field("EventName") is "APPCRASH" or "BEX64" or "BEX" or "AppHangB1" or "CLR20r3" => Field("P1"),
            (1002, "Application Hang") => Field("AppName") ?? data.ElementAtOrDefault(0)?.Value,
            (1026, ".NET Runtime") => FirstLineApplication(),
            _ => null,
        };
        app = app?.ToLowerInvariant() switch
        {
            "yomori.exe" => "Yomori.exe", "yomori.agent.exe" => "Yomori.Agent.exe", "yomori-agent.exe" => "yomori-agent.exe", _ => null,
        };
        if (app is null) return null;
        var module = id == 1000 ? Field("ModuleName") ?? data.ElementAtOrDefault(3)?.Value : null;
        var targetPid = id switch { 1000 => HexPid(Field("ProcessId") ?? data.ElementAtOrDefault(8)?.Value),
            1002 => HexPid(Field("ProcessId") ?? data.ElementAtOrDefault(2)?.Value), _ => null };
        var start = id switch { 1000 => Field("ProcessCreationTime") ?? data.ElementAtOrDefault(9)?.Value,
            1002 => Field("StartTime") ?? data.ElementAtOrDefault(3)?.Value, _ => null };
        DateTimeOffset? started = null;
        if (start is not null)
        {
            if (Hex(start) is not { } hex || !long.TryParse(hex.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var fileTime))
            {
                if (correlation is not null)
                    FailureLog.Write("diagnostic-bundle.event-start-time-format", correlation: correlation, code: id, level: FailureLog.Level.Warning);
            }
            else if (fileTime != 0)
            {
                try { started = DateTimeOffset.FromFileTime(fileTime).ToUniversalTime(); }
                catch (ArgumentOutOfRangeException error)
                {
                    if (correlation is not null)
                        FailureLog.Write("diagnostic-bundle.event-start-time-range", error, correlation, id, FailureLog.Level.Warning);
                }
            }
        }
        var code = id == 1000 ? Hex(Field("ExceptionCode") ?? data.ElementAtOrDefault(6)?.Value) : null;
        if (code?.Length != 10) code = null;
        var offset = id == 1000 ? Hex(Field("FaultingOffset") ?? data.ElementAtOrDefault(7)?.Value) : null;
        var version = id is 1000 or 1002 ? Version(Field("AppVersion") ?? data.ElementAtOrDefault(1)?.Value) : null;
        var managedType = id == 1026 ? data.FirstOrDefault()?.Value.Split('\n').Select(s => s.Trim().Replace("Exception Info: ", "", StringComparison.Ordinal))
            .Select(s => ExceptionType.Match(s)).FirstOrDefault(m => m.Success)?.Groups[1].Value : null;
        return new(id, at, app, targetPid is > 0 and <= int.MaxValue ? (int)targetPid.Value : null, started,
            version, module is not null && SafeModule.IsMatch(module) ? module : null, code, offset, managedType);
    }

    internal static SystemEvidence ProjectWindowsEventQuery(string xml, string? issue, string correlation)
    {
        var batch = ReadWindowsEventBatch(xml.TrimStart('\uFEFF'), correlation);
        if (batch.Error is { } error && issue is null)
        {
            FailureLog.Write("diagnostic-bundle.parse-event-query", error, correlation, observations: batch.Candidates);
            issue = $"事件 XML 不完整或无法解析（HRESULT=0x{error.HResult:X8}）";
        }

        var status = issue is null ? $"已查询 {batch.Candidates} 条系统候选记录"
            : $"{issue}，保留 {batch.Candidates} 条完整系统候选记录";
        if (batch.Candidates >= MaxWindowsEventCandidates)
            status += $"，已达到 {MaxWindowsEventCandidates} 条候选记录上限";
        return new(status, batch.Events);
    }

    internal static async Task<SystemEvidence> ReadWindowsEventsAsync(string? correlation = null)
    {
        if (!OperatingSystem.IsWindows()) return new("不是 Windows，未读取", []);
        correlation ??= Guid.NewGuid().ToString("N");
        try
        {
            using var process = new Process { StartInfo = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "wevtutil.exe"),
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            } };
            foreach (var arg in new[] { "qe", "Application", "/q:*[System[(EventID=1000 or EventID=1001 or EventID=1002 or EventID=1026) and TimeCreated[timediff(@SystemTime) <= 172800000]]]", $"/c:{MaxWindowsEventCandidates}", "/rd:true", "/f:xml", "/e:Events" })
                process.StartInfo.ArgumentList.Add(arg);
            if (!process.Start())
            {
                FailureLog.Write("diagnostic-bundle.start-event-query", correlation: correlation);
                return new("系统查询未启动", []);
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var stderr = CountEventQueryErrorsAsync(process.StandardError, timeout.Token, correlation);
            var output = new StringBuilder();
            string? issue = null;
            try
            {
                var buffer = new char[8192];
                int count;
                while ((count = await process.StandardOutput.ReadAsync(buffer.AsMemory(), timeout.Token).ConfigureAwait(false)) > 0)
                {
                    var remaining = MaxWindowsEventChars - output.Length;
                    if (count > remaining)
                    {
                        FailureLog.Write("diagnostic-bundle.event-query-size-limit", correlation: correlation, code: output.Length + count,
                            level: FailureLog.Level.Warning);
                        output.Append(buffer, 0, remaining);
                        issue = "事件数据超过采集上限";
                        break;
                    }
                    output.Append(buffer, 0, count);
                }
                if (issue is null)
                {
                    await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                    if (process.ExitCode != 0)
                    {
                        FailureLog.Write("diagnostic-bundle.event-query-exit", correlation: correlation, code: process.ExitCode);
                        issue = $"系统查询失败（退出码 {process.ExitCode}）";
                    }
                    await stderr.ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException error)
            {
                FailureLog.Write("diagnostic-bundle.event-query-timeout", error, correlation, elapsedMs: 8000);
                issue = "系统查询超时";
            }
            catch (Exception error)
            {
                FailureLog.Write("diagnostic-bundle.read-event-query", error, correlation);
                issue = $"系统事件读取失败（HRESULT=0x{error.HResult:X8}）";
            }
            finally
            {
                timeout.Cancel();
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill();
                        if (!process.WaitForExit(500))
                            FailureLog.Write("diagnostic-bundle.stop-event-query-unconfirmed", correlation: correlation, elapsedMs: 500);
                    }
                }
                catch (Exception error) { FailureLog.Write("diagnostic-bundle.stop-event-query", error, correlation); }
            }
            var (errorLength, errorComplete) = await stderr.ConfigureAwait(false);
            if (errorLength != 0 || !errorComplete)
                issue ??= errorComplete ? "系统查询产生错误输出" : "系统查询错误流未完整读取";
            return ProjectWindowsEventQuery(output.ToString(), issue, correlation);
        }
        catch (Exception error)
        {
            FailureLog.Write("diagnostic-bundle.start-event-query", error, correlation);
            return new($"系统事件查询无法启动（HRESULT=0x{error.HResult:X8}）", []);
        }
    }

    private static async Task<(int Length, bool Complete)> CountEventQueryErrorsAsync(StreamReader stderr, CancellationToken token, string correlation)
    {
        var buffer = new char[2048];
        var length = 0;
        var complete = false;
        try
        {
            while (true)
            {
                var count = await stderr.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                if (count == 0) break;
                length += Math.Min(count, int.MaxValue - length);
            }
            complete = true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.diagnostic-bundle.count-event-query-e.f0ca85e5", handledRoute: true);
        }
        catch (Exception error) { FailureLog.Write("diagnostic-bundle.read-event-query-stderr", error, correlation); }
        if (length != 0)
            FailureLog.Write("diagnostic-bundle.event-query-stderr", correlation: correlation, observations: length, level: FailureLog.Level.Warning);
        return (length, complete);
    }
}
