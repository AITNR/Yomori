// -*- coding: utf-8 -*-
// 通用无状态本机回环 Streamable HTTP MCP 服务（对接默认 Rust 3.1+ 会话代理）。
// 默认关闭（mcp_enabled=false），在「设置 → 开发者」开启；本机免密直连，拒绝浏览器 Origin 请求。

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Yomori.Models;
using Yomori.ViewModels;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer : IDisposable
{
    public const int DefaultPort = 23100;
    private const string ServerInstructions =
        "Yomori 多会话远程桌面与日常任务队列控制服务。" +
        "仅单通道在线/配置时可省略 channel；截图默认返回 1:1 物理像素 PNG，yomori_input 坐标与截图一致；" +
        "按键支持直观键名（如 Esc、Enter、Space、F8、Up、Ctrl+C），输入文本使用 action=\"type\"。";

    private static readonly string[] SupportedProtocols = { "2025-06-18", "2025-03-26", "2024-11-05" };
    private static readonly JsonSerializerOptions JsonRead = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions JsonWrite = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private static readonly object[] ToolDefinitions =
    {
        Tool("yomori_status", "查询全局与通道状态",
            "查看日常任务队列进度、各远程通道连接/会话代理状态以及最新运行日志。",
            """{"type":"object","properties":{"channel":{"type":"string","description":"可选按通道名、用户名或 ID 筛选"},"log_lines":{"type":"integer","minimum":0,"maximum":100,"description":"返回最近日志行数，默认 15"},"view":{"enum":["full","summary"],"description":"默认 full；summary 只读摘要"},"limit":{"type":"integer","minimum":1,"maximum":50,"description":"summary 每页条数，默认 10"},"cursor":{"type":"string","minLength":1,"maxLength":96,"description":"仅传上页返回的 nextCursor"}},"additionalProperties":false}""",
            readOnly: true, destructive: false, idempotent: true),
        Tool("yomori_screenshot", "截取通道桌面画面",
            "截取目标通道整帧或 xywh 局部 PNG（支持通道名/用户名/ID，单通道在线时可省略 channel）。默认返回 1:1 原始像素。",
            """{"type":"object","properties":{"channel":{"type":"string","description":"通道名、用户名或 ID；单通道在线时可省略"},"xywh":{"type":"array","items":{"type":"integer"},"minItems":4,"maxItems":4,"description":"可选原图裁剪区域 [x, y, width, height]"},"max_width":{"type":"integer","minimum":64,"maximum":3840,"description":"可选最大输出宽度（2K/4K 省流量预览用；省略时保持 1:1 原生分辨率）"}},"additionalProperties":false}""",
            readOnly: true, destructive: false, idempotent: true),
        Tool("yomori_window_screenshot", "窗口客户区 PNG", "v2 指定 access 和 adapter_luid。observe 只读，control 需控制权限及前台。",
            """{"type":"object","properties":{"channel_id":{"type":"string"},"process_exe":{"type":"string"},"access":{"enum":["observe","control"]},"window_ref":{"type":"string"},"adapter_luid":{"type":"string"},"lease_id":{"type":"string"},"after_input_sequence":{"type":"integer","minimum":1}},"required":["channel_id","process_exe"],"additionalProperties":false}""",
            readOnly: false, destructive: false, idempotent: false),
        Tool("yomori_frame_stream", "本机只读双槽窗口流", "仅供同用户同会话的本机 D3D11 SDK 使用。open 传 window、client_pid；status/close 传 stream。握手信息仅交给读者进程，不要记录。",
            """{"type":"object","properties":{"action":{"enum":["open","status","close"]},"stream":{"type":"string"},"client_pid":{"type":"integer","minimum":1},"window":{"type":"object","properties":{"channel_id":{"type":"string"},"process_exe":{"type":"string"},"adapter_luid":{"type":"string"},"access":{"enum":["observe"]},"window_ref":{"type":"string"}},"required":["channel_id","process_exe","adapter_luid"],"additionalProperties":false}},"required":["action"],"additionalProperties":false}""",
            readOnly: false, destructive: false, idempotent: false),
        Tool("yomori_window_frames_open", "独立窗口流", "指定硬件 LUID。v2 显式选择访问模式，控制帧需前台；借还和关闭用 yomori_frames。",
            """{"type":"object","properties":{"channel_id":{"type":"string"},"process_exe":{"type":"string"},"adapter_luid":{"type":"string"},"access":{"enum":["observe","control"]},"window_ref":{"type":"string"},"format":{"enum":["d3d11","bgra8"]}},"required":["channel_id","process_exe","adapter_luid"],"additionalProperties":false}""",
            readOnly: false, destructive: false, idempotent: false),
        Tool("yomori_frames", "本机显存帧订阅", "仅支持本机 direct_gpu，默认只读 D3D11。按 yomori_status.frameAccess 判断是否需要 Bearer。AI 看图请使用 yomori_screenshot 的 xywh。",
            """{"type":"object","properties":{"action":{"enum":["open","acquire","release","close"]},"channel_id":{"type":"string"},"scope":{"enum":["channel","window"]},"process_exe":{"type":"string"},"format":{"enum":["d3d11","bgra8"]},"for_input":{"type":"boolean"},"stream":{"type":"string"},"after_seq":{"type":"integer","minimum":0},"after_input_sequence":{"type":"integer","minimum":1},"diagnostics":{"type":"boolean","description":"仅控制帧 acquire；需先协商 frame_diagnostics"},"source_seq":{"type":"integer","minimum":1},"timeout_ms":{"type":"integer","minimum":1,"maximum":5000}},"required":["action"],"additionalProperties":false}""",
            readOnly: false, destructive: false, idempotent: false),
        Tool("yomori_connect", "连接或断开远程通道",
            "发起或断开指定通道的远程桌面会话，连接后自动等待会话代理就绪。",
            """{"type":"object","properties":{"channel":{"type":"string","description":"通道名、用户名或 ID；单通道配置时可省略"},"disconnect":{"type":"boolean","description":"为 true 时断开通道，默认 false 连接通道"}},"additionalProperties":false}""",
            readOnly: false, destructive: false, idempotent: true),
        Tool("yomori_input", "执行无状态键鼠与文本输入",
            "向已连接通道执行原子桌面输入：click / double_click / move / drag / wheel / key / type。按键支持键名（Esc、Enter、F8、Ctrl+C）；文本输入用 action=\"type\" + text。",
            """{"type":"object","properties":{"channel":{"type":"string","description":"通道名、用户名或 ID；单通道在线时可省略"},"action":{"type":"string","enum":["click","double_click","move","drag","wheel","key","type"],"description":"输入类型"},"x":{"type":"integer","minimum":0,"description":"目标横坐标（鼠标类动作必填）"},"y":{"type":"integer","minimum":0,"description":"目标纵坐标（鼠标类动作必填）"},"end_x":{"type":"integer","minimum":0,"description":"拖拽终点横坐标（drag 必填）"},"end_y":{"type":"integer","minimum":0,"description":"拖拽终点纵坐标（drag 必填）"},"delta":{"type":"integer","minimum":-24,"maximum":24,"description":"滚轮格数（正数向上滚，负数向下滚）"},"key":{"type":"string","description":"键名或组合键，如 Esc、Enter、Space、F8、Up、Ctrl+C"},"text":{"type":"string","maxLength":2000,"description":"action=\"type\" 时输入的中英文文本"},"scancode":{"type":"integer","minimum":1,"maximum":255,"description":"可选硬件扫描码兜底"},"extended":{"type":"boolean","description":"扫描码扩展键标志"},"hold_ms":{"type":"integer","minimum":0,"maximum":6000,"description":"按住或拖拽持续毫秒数"},"button":{"type":"string","enum":["left","right","middle"],"description":"鼠标按键，默认 left"}},"required":["action"],"additionalProperties":false}""",
            readOnly: false, destructive: false, idempotent: false),
        Tool("yomori_windows_list", "枚举指定进程窗口", "返回短时选择引用，不授予输入。",
            """{"type":"object","properties":{"channel_id":{"type":"string"},"process_exe":{"type":"string"}},"required":["channel_id","process_exe"],"additionalProperties":false}""",
            readOnly: true, destructive: false, idempotent: false),
        Tool("yomori_window_pick", "核验点击位置", "需控制权限，返回客户区预览和一次性凭证，不点击。",
            """{"type":"object","properties":{"channel_id":{"type":"string"},"process_exe":{"type":"string"},"window_ref":{"type":"string"},"x":{"type":"integer","minimum":0},"y":{"type":"integer","minimum":0}},"required":["channel_id","process_exe","x","y"],"additionalProperties":false}""",
            readOnly: false, destructive: false, idempotent: false),
        Tool("yomori_window_activate", "显式激活窗口", "默认仅原生请求。restore 恢复；pointer 真实单击，可能触发业务动作，不可重放。",
            """{"type":"object","properties":{"channel_id":{"type":"string"},"process_exe":{"type":"string"},"window_ref":{"type":"string"},"method":{"enum":["foreground","restore","pointer"]},"ticket":{"type":"string"},"x":{"type":"integer","minimum":0},"y":{"type":"integer","minimum":0}},"required":["channel_id","process_exe"],"additionalProperties":false}""",
            readOnly: false, destructive: true, idempotent: false),
        Tool("yomori_window_input", "在绑定窗口中按下和松开键鼠",
            "capabilities 查询当前连接。acquire 取得 5 秒租约，renew 续约；move 后复核新帧，click 在原位按住并松开，不移动、不重试。保留独立按放；close 释放租约，stop 定向清理。",
            """{"type":"object","properties":{"channel_id":{"type":"string","minLength":1},"session_generation":{"type":"string","minLength":1},"action":{"type":"string","enum":["capabilities","click","acquire","renew","close","key_down","key_up","mouse_down","mouse_up","move","wheel","stop"]},"diagnostics":{"type":"boolean","description":"仅 move/click；需先协商 input_diagnostics"},"hold_ms":{"type":"integer","minimum":1,"maximum":1000,"default":60},"window_binding":{"type":"string"},"frame_seq":{"type":"integer","minimum":1},"lease_id":{"type":"string"},"key":{"type":"string","maxLength":64},"scancode":{"type":"integer","minimum":1,"maximum":255},"extended":{"type":"boolean"},"button":{"type":"string","enum":["left","right","middle"]},"x":{"type":"integer","minimum":0},"y":{"type":"integer","minimum":0},"delta":{"type":"integer","minimum":-24,"maximum":24}},"required":["channel_id","session_generation","action"],"additionalProperties":false}""",
            readOnly: false, destructive: false, idempotent: false),
        Tool("yomori_access_capabilities", "查询全屏观察和输入能力",
            "只读返回每个通道已协商的全屏观察、窗口检查和绑定输入能力，不返回凭据或路径。",
            """{"type":"object","properties":{},"additionalProperties":false}""",
            readOnly: true, destructive: false, idempotent: true),
        Tool("yomori_fullscreen_observe", "获取绑定凭据的完整屏幕",
            "返回完整副会话 PNG 和短期 frame_id/frame_digest。后续输入必须使用同一凭据；可选 region 为 [x,y,width,height]。",
            """{"type":"object","properties":{"channel_id":{"type":"string","minLength":1,"maxLength":128},"region":{"type":"array","minItems":4,"maxItems":4,"items":{"type":"integer","minimum":0}}},"required":["channel_id"],"additionalProperties":false}""",
            readOnly: true, destructive: false, idempotent: false),
        Tool("yomori_fullscreen_input", "执行绑定全屏帧的原子输入",
            "需要 frame_id、frame_digest、session_generation 和 confirm_input=true。屏幕摘要变化、代次变化或坐标越界时拒绝，不重放旧坐标。",
            """{"type":"object","properties":{"channel_id":{"type":"string","minLength":1,"maxLength":128},"frame_id":{"type":"string","minLength":1,"maxLength":64},"frame_digest":{"type":"string","minLength":16,"maxLength":80},"session_generation":{"type":"string","minLength":1,"maxLength":128},"action":{"enum":["click","double_click","key"]},"position":{"type":"array","minItems":2,"maxItems":2,"items":{"type":"integer","minimum":0}},"button":{"enum":["left","right","middle"]},"hold_ms":{"type":"integer","minimum":1,"maximum":1000},"key":{"type":"string","maxLength":64},"confirm_input":{"const":true}},"required":["channel_id","frame_id","frame_digest","session_generation","action","position","confirm_input"],"additionalProperties":false}""",
            readOnly: false, destructive: true, idempotent: false),
        Tool("yomori_window_inspect", "检查通道窗口结构",
            "只读枚举可核验窗口，可按进程文件名或短期引用筛选。未知控件不推断、不点击。",
            """{"type":"object","properties":{"channel_id":{"type":"string","minLength":1,"maxLength":128},"process_exe":{"type":"string","minLength":5,"maxLength":255},"window_ref":{"type":"string","pattern":"^[a-zA-Z0-9+/]{32}$"}},"required":["channel_id"],"additionalProperties":false}""",
            readOnly: true, destructive: false, idempotent: false),
        Tool("yomori_diagnostics", "查询运行能力与脚本诊断",
            "只读。可用 diagnosticId 查询本次启动期间的脱敏失败详情。",
            """{"type":"object","properties":{"diagnosticId":{"type":"string","maxLength":64}},"additionalProperties":false}""",
            readOnly: true, destructive: false, idempotent: true),
        Tool("yomori_scripts", "查询脚本目录、入口和进度",
            "catalog 查项目，installed 查已识别入口和脚本任务，inspect 需 operationId。不会下载或运行。",
            """{"type":"object","properties":{"action":{"type":"string","enum":["catalog","installed","inspect"]},"projectId":{"type":"string","minLength":1,"maxLength":256},"channelId":{"type":"string","minLength":1,"maxLength":256},"operationId":{"type":"string","minLength":1,"maxLength":256}},"required":["action"],"additionalProperties":false}""",
            readOnly: true, destructive: false, idempotent: true),
        Tool("yomori_script_package", "下载或更新目录脚本",
            "download 需 projectId，update 另需受管 entryId。先预览，用户确认后原样重发并附 confirmation；cancel 仅传 operationId。安装器不自动执行。",
            """{"type":"object","properties":{"action":{"type":"string","enum":["download","update","cancel","import_preview","import"]},"projectId":{"type":"string","minLength":1,"maxLength":256},"entryId":{"type":"string","minLength":1,"maxLength":256},"confirmation":{"type":"string","minLength":1,"maxLength":256},"operationId":{"type":"string","minLength":1,"maxLength":256}},"required":["action"],"additionalProperties":false}""",
            readOnly: false, destructive: true, idempotent: false, openWorld: true),
        Tool("yomori_script_task", "配置禁用的脚本任务",
            "create/update 需 projectId、channelId、entryId，有预设时需 presetId；update 另需 taskRef。预览后经用户确认再附 confirmation 重发。不启用、不启动。",
            """{"type":"object","properties":{"action":{"type":"string","enum":["create","update"]},"projectId":{"type":"string","minLength":1,"maxLength":256},"channelId":{"type":"string","minLength":1,"maxLength":256},"entryId":{"type":"string","minLength":1,"maxLength":256},"presetId":{"type":"string","minLength":1,"maxLength":256},"taskRef":{"type":"string","minLength":1,"maxLength":256},"confirmation":{"type":"string","minLength":1,"maxLength":256}},"required":["action"],"additionalProperties":false}""",
            readOnly: false, destructive: true, idempotent: false),
        Tool("yomori_tasks", "查询或控制日常任务队列",
            "查看任务清单（list），启动（start）或停止（stop）日常队列，或按名称/序号启用与禁用单个任务（enable/disable）。",
            """{"type":"object","properties":{"action":{"type":"string","enum":["list","start","stop","enable","disable"],"description":"默认 list 查看任务；start 启动队列；stop 停止队列；enable/disable 开关单个任务"},"channel":{"type":"string","description":"list 时可选按通道筛选"},"task":{"type":"string","description":"enable/disable 时的任务名称或 1 基序号"},"view":{"enum":["full","summary"],"description":"默认 full；summary 只读摘要"},"limit":{"type":"integer","minimum":1,"maximum":50,"description":"summary 每页条数，默认 10"},"cursor":{"type":"string","minLength":1,"maxLength":96,"description":"仅传上页返回的 nextCursor"}},"additionalProperties":false}""",
            readOnly: false, destructive: false, idempotent: false),
        Tool("yomori_config", "按范围读取公开配置",
            "settings/layout/appearance/notifications 查普通设置；materials 查已存在的本地标注素材 ID；channels 分页或读指定通道；tasks 需 channel_id，另传 task_id 查详情；subtasks 查指定任务的子任务页；script_settings 按 channel_id 分页，带 task_id、script_id、preset_id 查选项及生效范围。不返路径、密码或参数。",
            """{"type":"object","properties":{"section":{"enum":["settings","layout","appearance","notifications","materials","channels","tasks","subtasks","script_settings"]},"channel_id":{"type":"string","maxLength":128},"task_id":{"type":"string","maxLength":128},"script_id":{"type":"string","maxLength":128},"preset_id":{"type":"string","maxLength":128},"limit":{"type":"integer","minimum":1,"maximum":50},"cursor":{"type":"string","maxLength":96}},"required":["section"],"additionalProperties":false}""",
            readOnly: true, destructive: false, idempotent: true),
        Tool("yomori_config_edit", "按版本修改公开配置",
            "按查询 revision 修改普通设置/布局、通道占位、受管任务或子任务。移动、删除、素材绑定、重新启用先预览确认。移动另需目标 revision。脚本设置依据 script_settings.options 修改，按返回结果确认。不会启动、连接或调高权限。",
            """
            {"type":"object","properties":{"action":{"enum":["settings_update","layout_update","appearance_update","notifications_update","channel_create","channel_update","channel_remove","task_update","task_reorder","task_remove","task_move","subtask_create","subtask_update","subtask_reorder","subtask_remove","subtask_bind","subtask_enable","script_settings_update","script_settings_rollback"]},
              "expected_revision":{"$ref":"#/$defs/revision"},"target_revision":{"$ref":"#/$defs/revision"},"channel_id":{"$ref":"#/$defs/id"},"target_channel_id":{"$ref":"#/$defs/id"},"task_id":{"$ref":"#/$defs/id"},"subtask_id":{"$ref":"#/$defs/id"},"script_id":{"$ref":"#/$defs/id"},"preset_id":{"$ref":"#/$defs/id"},"material_id":{"type":"string","minLength":32,"maxLength":32},
              "patch":{"type":"object","maxProperties":10,"properties":{"show_embedded_rdp_fps":{"type":"boolean"},"event_line_limit":{"type":"integer","minimum":20,"maximum":5000},"trim_working_set_on_idle":{"type":"boolean"},"client_mode":{"enum":["mstsc","embedded","mstscax","mstscax_capture","direct_gpu"]},"decode_backend":{"enum":["auto","software"]},"render_backend":{"enum":["auto","software"]},"audio_enabled":{"type":"boolean"},"connect_timeout_seconds":{"type":"integer","minimum":15,"maximum":600},"gfx_enabled":{"type":"boolean"},"low_chroma_avc444":{"type":"boolean"},"name":{"type":"string","maxLength":64},"enabled":{"type":"boolean"},"desktop_width":{"type":"integer","minimum":640,"maximum":4096},"desktop_height":{"type":"integer","minimum":480,"maximum":4096},
              "mode":{"enum":["auto","grid","main","leftright","topbottom","free"]},"main_channel_id":{"$ref":"#/$defs/id"},"slot_order":{"type":"array","maxItems":128,"uniqueItems":true,"items":{"$ref":"#/$defs/id"}},"ratios":{"type":"object","propertyNames":{"pattern":"^(auto|grid|main|leftright|topbottom|free):(vertical|horizontal)$"},"additionalProperties":{"type":"number","minimum":0.05,"maximum":0.95}},
              "theme":{"enum":["system","light","dark"]},"backdrop":{"enum":["solid","acrylic","mica","mica_alt"]},"backdrop_opacity":{"type":"integer","minimum":0,"maximum":100},
              "notify_on_task_done":{"type":"boolean"},"notify_on_channel_done":{"type":"boolean"},"notify_on_all_done":{"type":"boolean"},"delay_seconds":{"type":"integer","minimum":0,"maximum":3600},__SCRIPT_FIELDS__},"additionalProperties":false},
              "task_ids":{"$ref":"#/$defs/order"},"subtask_ids":{"$ref":"#/$defs/order"},"confirmation":{"type":"string","maxLength":256}},"required":["action","expected_revision"],"additionalProperties":false,
              "$defs":{"id":{"type":"string","maxLength":128},"revision":{"type":"string","minLength":64,"maxLength":64},"order":{"type":"array","minItems":2,"maxItems":128,"uniqueItems":true,"items":{"$ref":"#/$defs/id"}}}}
            """.Replace("__SCRIPT_FIELDS__", ManagedScriptSettings.PatchSchema, StringComparison.Ordinal),
            readOnly: false, destructive: true, idempotent: false),
        Tool("yomori_channel_agent", "预检指定通道和部署产品代理",
            "check 只读。deploy 需控制权限（配置了令牌时需 Bearer）、预检 revision 和确认；只创建指定本机通道缺少的登录项，使用经校验的产品代理，不替换代理或任务，不立即启动。",
            """{"type":"object","properties":{"action":{"enum":["check","deploy"]},"channel_id":{"type":"string","maxLength":128},"expected_revision":{"type":"string","minLength":64,"maxLength":64},"confirmation":{"type":"string","maxLength":256}},"required":["action","channel_id"],"additionalProperties":false}""",
            readOnly: false, destructive: false, idempotent: true),
        Tool("yomori_stop", "紧急停止输入与队列",
            "立即中断目标通道正在执行的按住/拖拽动作并释放全部鼠标与修饰键，可选同时停止日常任务队列。",
            """{"type":"object","properties":{"channel":{"type":"string","description":"可选通道标识；省略时中止所有在线通道输入"},"stop_queue":{"type":"boolean","description":"为 true 时同时停止日常任务队列"}},"additionalProperties":false}""",
            readOnly: false, destructive: true, idempotent: true),
    };

    private static readonly object ConditionalQueueTool = Tool("yomori_conditional_queue", "预览、按版本启动、查询与取消队列",
            "单通道 snapshot/start；snapshot_selected 需 scope_channel 和 task_ids，start_selected 按快照有序 tasks 提交。group_snapshot/group_start 双通道；receipt/cancel 查停。prepare 可按通道保存任务 ID。重启后 recovery_list 列未决，recovery_inspect 核查三个 ID，recovery_resolve 需一次性凭据和主控人工确认。",
            """
            {"type":"object","properties":{"action":{"enum":["snapshot","snapshot_selected","prepare","identity","start","start_selected","receipt","cancel","group_snapshot","group_start","recovery_list","recovery_inspect","recovery_resolve"]},
             "expected_revision":{"type":"string","minLength":64,"maxLength":64},"confirmation":{"type":"string"},"confirm_resolution":{"const":true},
             "outcome":{"enum":["interrupted","outcome_unknown","reconcile_agent"]},"reason_code":{"enum":["dispatch_interrupted","terminal_evidence_lost","verified_agent_terminal"]},
             "task_ids":{"type":"array","minItems":1,"maxItems":128,"uniqueItems":true,"items":{"type":"string","minLength":1,"maxLength":128}},"contract":{"type":"string"},"controller_id":{"type":"string"},"operation_id":{"type":"string"},"scope_channel":{"$ref":"#/$defs/channel"},"scope_channels":{"type":"array","minItems":2,"maxItems":2,"uniqueItems":true,"items":{"$ref":"#/$defs/channel"}},"operations":{"type":"array","minItems":2,"maxItems":2,"items":{"$ref":"#/$defs/member"}},"run_id":{"type":["string","null"]},"revision":{"type":"string"},"finish_digest":{"type":"string"},"tasks":{"$ref":"#/$defs/tasks"}},"required":["action"],"additionalProperties":false,
             "$defs":{"channel":{"type":"string","minLength":1,"maxLength":128},
                       "tasks":{"type":"array","minItems":1,"maxItems":128,"items":{"type":"object","properties":{"task_id":{"type":"string"},"channel_id":{"type":"string"},"binding_digest":{"type":"string"}},"required":["task_id","channel_id","binding_digest"],"additionalProperties":false}},
                       "member":{"type":"object","properties":{"contract":{"type":"string"},"controller_id":{"type":"string"},"operation_id":{"type":"string"},"scope_channel":{"$ref":"#/$defs/channel"},"revision":{"type":"string"},"finish_digest":{"type":"string"},"tasks":{"$ref":"#/$defs/tasks"}},"required":["contract","controller_id","operation_id","scope_channel","revision","finish_digest","tasks"],"additionalProperties":false}}}
            """,
            readOnly: false, destructive: true, idempotent: true);

    private readonly MainViewModel _vm;
    private readonly DispatcherQueue _dispatcher;
    private readonly Action<string> _log;
    private readonly LocalMcpAccess _access;
    private readonly bool _envDisabled, _envEnabled;
    private readonly int? _envPort;
    private static string McpMaterialRoot => Path.Combine(AppPaths.BaseDir, "gui_profiles");
    private string PackageRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Yomori", "ScriptPackages");
    private readonly string _sessionId = Guid.NewGuid().ToString("N");
    private readonly object _lifecycleGate = new();
    private readonly SemaphoreSlim _inputGate = new(1, 1);

    private HttpListener? _listener;
    private CancellationTokenSource? _listenerCts;
    private bool _enabled;
    private int _port, _disposed;

    public YomoriMcpServer(MainViewModel vm, DispatcherQueue dispatcher, Action<string> log)
    {
        (_vm, _dispatcher, _log) = (vm, dispatcher, log);
        _access = new LocalMcpAccess(Environment.GetEnvironmentVariable("YOMORI_MCP_TOKEN"));
        _envDisabled = EnvFlag("YOMORI_MCP_DISABLE");
        _envEnabled = !_envDisabled && EnvFlag("YOMORI_MCP_ENABLE");
        _envPort = int.TryParse(Environment.GetEnvironmentVariable("YOMORI_MCP_PORT"), out var p) && p is >= 1024 and <= 65535 ? p : null;
        _enabled = !_envDisabled && (_envEnabled || vm.Config.McpEnabled);
        _port = _envPort ?? Math.Clamp(vm.Config.McpPort, 1024, 65535);
    }

    // Used by Windows verification hosts, never by JSON-RPC or application settings.
    internal YomoriMcpServer(MainViewModel vm, DispatcherQueue dispatcher, Action<string> log,
        string packageRoot, ScriptPackageTestTransport transport) : this(vm, dispatcher, log)
    {
        if (!ScriptSetup.LocalPath(packageRoot) || Path.Exists(packageRoot))
            throw new ArgumentException("The isolated package root must be a new local directory.", nameof(packageRoot));
        PackageRoot = packageRoot;
        _scriptPackageTestTransport = transport;
    }

    public string Endpoint => $"http://127.0.0.1:{_port}/mcp/";
    public bool IsEnabled => _enabled;
    public bool IsEnvOverridden => _envDisabled || _envEnabled;

    public void Start() => ApplyConfig(_vm.Config.McpEnabled, _vm.Config.McpPort);

    public void ApplyConfig(bool configEnabled, int configPort)
    {
        var wantEnabled = !_envDisabled && (_envEnabled || configEnabled);
        var wantPort = _envPort ?? Math.Clamp(configPort, 1024, 65535);
        lock (_lifecycleGate)
        {
            if (_disposed != 0) return;
            var wasListening = _listener is { IsListening: true };
            var portChanged = _port != wantPort;
            (_enabled, _port) = (wantEnabled, wantPort);
            if (!wantEnabled)
            {
                StopListenerUnsafe();
                if (wasListening) _log("[MCP] 已关闭本机 MCP 服务。");
                return;
            }
            if (wasListening && !portChanged) return;
            StopListenerUnsafe();
            try
            {
                var listener = StartLoopbackListener(_port);
                var cts = new CancellationTokenSource();
                (_listener, _listenerCts) = (listener, cts);
                _frameTimer = new System.Threading.Timer(_ => ReapFrames(), null, 1000, 1000);
                _ = Task.Run(() => AcceptLoopAsync(listener, cts.Token));
                _log($"[MCP] 已监听 {Endpoint}（{(_vm.Config.McpAllowControl ? "允许控制" : "只读模式")}）");
            }
            catch (Exception ex)
            {
                FailureLog.Write("mcp-server.start-listener", ex, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                _log($"[MCP] 监听 {Endpoint} 失败：{ex.Message}");
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lock (_lifecycleGate) { StopListenerUnsafe(); }
        _inputGate.Dispose();
    }

    private static HttpListener StartLoopbackListener(int port)
    {
        try
        {
            var dual = new HttpListener();
            dual.Prefixes.Add($"http://127.0.0.1:{port}/mcp/");
            dual.Prefixes.Add($"http://localhost:{port}/mcp/");
            dual.Start();
            return dual;
        }
        catch (Exception error)
        {
            FailureLog.Write("mcp-server.listen-fallback", error, level: FailureLog.Level.Info, localOnly: true, coalesce: true);
            var v4Only = new HttpListener();
            v4Only.Prefixes.Add($"http://127.0.0.1:{port}/mcp/");
            v4Only.Start();
            return v4Only;
        }
    }

    private void StopListenerUnsafe()
    {
        try { _listenerCts?.Cancel(); }
        catch (Exception error) { FailureLog.Write("mcp-server.cancel-listener", error); }
        _frameTimer?.Dispose(); _frameTimer = null;
        _fullscreenTickets.Clear();
        ReapFrames(all: true);
        try { _listener?.Stop(); _listener?.Close(); }
        catch (Exception error) { FailureLog.Write("mcp-server.close-listener", error); }
        _listenerCts?.Dispose();
        (_listenerCts, _listener) = (null, null);
    }

    private async Task AcceptLoopAsync(HttpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await listener.GetContextAsync().ConfigureAwait(false); }
            catch (Exception error)
            {
                if (!ct.IsCancellationRequested) FailureLog.Write("mcp-server.accept-request", error);
                break;
            }
            _ = Task.Run(() => HandleHttpAsync(ctx));
        }
    }

    private async Task HandleHttpAsync(HttpListenerContext ctx)
    {
        try
        {
            var request = ctx.Request;
            if (!LocalMcpAccess.Accept(request.LocalEndPoint, request.RemoteEndPoint, _port,
                request.Headers["Host"], request.Headers["Origin"]))
            {
                await WriteJsonAsync(ctx, 403, new { error = "仅接受无 Origin 且 Host 与端口匹配的本机回环请求" }).ConfigureAwait(false);
                return;
            }

            var verb = ctx.Request.HttpMethod.ToUpperInvariant();
            if (verb is "OPTIONS" or "DELETE")
            {
                if (verb == "OPTIONS") ctx.Response.Headers["Allow"] = "POST, DELETE, OPTIONS";
                ctx.Response.StatusCode = 204;
                return;
            }
            if (verb == "GET")
            {
                ctx.Response.Headers["Allow"] = "POST, DELETE, OPTIONS";
                ctx.Response.StatusCode = 405;
                return;
            }
            if (verb != "POST" || ctx.Request.ContentLength64 > 512_000)
            {
                await WriteJsonAsync(ctx, 400, new { error = "仅支持不超过 512 KB 的 JSON-RPC POST 请求" }).ConfigureAwait(false);
                return;
            }

            ctx.Response.Headers["Mcp-Session-Id"] = _sessionId;
            using var doc = await JsonDocument.ParseAsync(ctx.Request.InputStream).ConfigureAwait(false);
            var root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Array)
            {
                var replies = new List<object>();
                foreach (var item in root.EnumerateArray())
                {
                    var single = await ProcessRpcObjectAsync(item, ctx.Request).ConfigureAwait(false);
                    if (single is not null) replies.Add(single);
                }
                if (replies.Count == 0) { ctx.Response.StatusCode = 202; return; }
                await WriteJsonAsync(ctx, 200, replies).ConfigureAwait(false);
                return;
            }
            if (root.ValueKind != JsonValueKind.Object)
            {
                await WriteJsonAsync(ctx, 200, RpcErr(null, -32600, "JSON-RPC 请求体须为对象或数组")).ConfigureAwait(false);
                return;
            }

            var reply = await ProcessRpcObjectAsync(root, ctx.Request).ConfigureAwait(false);
            if (reply is null) { ctx.Response.StatusCode = 202; return; }
            await WriteJsonAsync(ctx, 200, reply).ConfigureAwait(false);
        }
        catch (JsonException jex)
        {
            FailureLog.Write("mcp-server.invalid-json", code: jex.HResult,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            await WriteJsonAsync(ctx, 200, RpcErr(null, -32700, $"JSON 解析失败：{jex.Message}")).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            FailureLog.Write("mcp-server.handle-request", ex);
            try { await WriteJsonAsync(ctx, 200, RpcErr(null, -32603, ex.Message)).ConfigureAwait(false); }
            catch (Exception error) { FailureLog.Write("mcp-server.write-error-reply", error); }
        }
        finally
        {
            try { ctx.Response.Close(); }
            catch (Exception error) { FailureLog.Write("mcp-server.close-response", error); }
        }
    }

    private async Task<object?> ProcessRpcObjectAsync(JsonElement req, HttpListenerRequest http)
    {
        var hasId = req.TryGetProperty("id", out var idProp) && idProp.ValueKind is not JsonValueKind.Undefined;
        var reqId = hasId ? (JsonElement?)idProp.Clone() : null;
        var method = req.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() ?? "" : "";
        if (!hasId || method.StartsWith("notifications/", StringComparison.Ordinal)) return null;
        if (method.Length == 0) return RpcErr(reqId, -32600, "缺少 method");

        try
        {
            object result = method switch
            {
                "initialize" => BuildInitializeResult(req),
                "ping" => new { },
                "tools/list" => new { tools = _vm.Config.ConditionalQueueEnabled
                    ? ToolDefinitions.Append(ConditionalQueueTool).ToArray() : ToolDefinitions },
                "resources/list" => new { resources = Array.Empty<object>() },
                "resources/templates/list" => new { resourceTemplates = Array.Empty<object>() },
                "prompts/list" => new { prompts = Array.Empty<object>() },
                "tools/call" => await DispatchToolAsync(req, http).ConfigureAwait(false),
                _ => throw new McpRpcException(-32601, $"未知方法：{method}"),
            };
            return new { jsonrpc = "2.0", id = reqId, result };
        }
        catch (McpRpcException rpc)
        {
            FailureLog.Write("mcp-server.rpc-rejected", code: rpc.Code, level: FailureLog.Level.Warning);
            return RpcErr(reqId, rpc.Code, rpc.Message);
        }
        catch (Exception ex)
        {
            FailureLog.Write("mcp-server.rpc-failed", ex, code: -32603);
            return RpcErr(reqId, -32603, ex.Message);
        }
    }

    private static object BuildInitializeResult(JsonElement req)
    {
        var requested = req.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object
            && p.TryGetProperty("protocolVersion", out var pv) && pv.ValueKind == JsonValueKind.String
            ? pv.GetString() ?? "" : "";
        var negotiated = SupportedProtocols.FirstOrDefault(v => string.Equals(v, requested, StringComparison.Ordinal)) ?? SupportedProtocols[1];
        return new
        {
            protocolVersion = negotiated,
            capabilities = new { tools = new { listChanged = false } },
            serverInfo = new { name = "yomori", version = UpdateService.CurrentVersion },
            instructions = ServerInstructions,
        };
    }

    private async Task<object> DispatchToolAsync(JsonElement root, HttpListenerRequest http)
    {
        if (!root.TryGetProperty("params", out var p) || p.ValueKind != JsonValueKind.Object) throw new McpRpcException(-32602, "缺少 params");
        var tool = p.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
        var hasArgs = p.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.Object;
        if (tool is "yomori_frames" or "yomori_window_frames_open" or "yomori_frame_stream")
        {
            if (!hasArgs) return Err("缺少帧操作参数");
            if (_access.TokenRequired && !_access.Authorized(http.Headers["Authorization"]))
                return Err("本机已配置 MCP 令牌，请发送有效的 Authorization: Bearer 令牌");
            if (tool == "yomori_frame_stream") return await FramePipeAsync(a).ConfigureAwait(false);
            if (tool == "yomori_window_frames_open")
            {
                if (!WindowFrameOpen.TryParse(a, out var request, "slot")) return Err("WINDOW_ARGUMENTS_INVALID");
                return await StartFrameAsync(request.Channel, request.Exe, "window", request.Format, request.Access == "control", request.Luid, request).ConfigureAwait(false);
            }
            return await FramesAsync(a).ConfigureAwait(false);
        }
        if (tool is "yomori_access_capabilities" or "yomori_fullscreen_observe" or "yomori_fullscreen_input" or "yomori_window_inspect")
        {
            if (!hasArgs && tool != "yomori_access_capabilities") return Err("缺少工具参数");
            if (_access.TokenRequired && !_access.Authorized(http.Headers["Authorization"])) return Err("需要有效 Bearer 令牌");
            if (tool == "yomori_fullscreen_input" && !_vm.Config.McpAllowControl) return AccessError("CONTROL_DISABLED");
            return await FullAccessAsync(tool, hasArgs ? a : default).ConfigureAwait(false);
        }
        if (tool == "yomori_diagnostics")
        {
            if (!_access.Authorized(http.Headers["Authorization"])) return Err("MCP_DIAGNOSTICS_BEARER_REQUIRED");
            return await OnUiAsync(() => RuntimeDiagnostics(a)).ConfigureAwait(false);
        }
        if (tool is "yomori_conditional_queue" or "yomori_channel_agent" or "yomori_config_edit")
        {
            if (_access.ControlError(tool, hasArgs, http.Headers["Authorization"]) is { } error) return Err(error);
            if (tool == "yomori_conditional_queue" && a.ValueKind == JsonValueKind.Object
                && a.EnumerateObject().Any(p => p.Name == "action" && p.Value.ValueKind == JsonValueKind.String
                    && p.Value.GetString()?.StartsWith("recovery_", StringComparison.Ordinal) == true))
            {
                var auth = http.Headers["Authorization"];
                try
                {
                    var value = await OnUiAsync(() => _vm.RecoverQueueAsync(a,
                        () => _enabled && _access.ControlError(tool, true, auth) is null)).Unwrap().ConfigureAwait(false);
                    return value is null ? Err("CONDITIONAL_QUEUE_RECOVERY_UNVERIFIED") : Ok(ConditionalQueueScope.WireValue(value));
                }
                catch (Exception ex)
                {
                    FailureLog.Write("mcp.conditional-queue.recovery", code: ex.HResult, localOnly: true);
                    return Err("CONDITIONAL_QUEUE_RECOVERY_UNAVAILABLE");
                }
            }
            return await (tool switch
            {
                "yomori_conditional_queue" => ConditionalQueueAsync(a),
                "yomori_channel_agent" => ChannelAgentAsync(a),
                _ => ConfigEditAsync(a),
            }).ConfigureAwait(false);
        }
        if (tool == "yomori_config")
            return hasArgs ? await ConfigReadAsync(a).ConfigureAwait(false) : Err("MCP_CONFIG_INVALID_ARGUMENTS");
        var args = hasArgs && tool is not ("yomori_window_screenshot" or "yomori_window_input"
            or "yomori_window_activate" or "yomori_window_pick" or "yomori_windows_list"
            or "yomori_scripts" or "yomori_script_package" or "yomori_script_task")
            ? a.Deserialize<ToolArgs>(JsonRead) ?? new ToolArgs() : new ToolArgs();

        var windowV2 = tool == "yomori_window_screenshot" && hasArgs && a.ValueKind == JsonValueKind.Object && a.TryGetProperty("access", out _);
        if ((windowV2 || tool is "yomori_windows_list" or "yomori_window_pick") &&
            _access.TokenRequired && !_access.Authorized(http.Headers["Authorization"])) return Err("需要有效 Bearer 令牌");
        var isReadOnly = tool is "yomori_scripts" or "yomori_status" or "yomori_screenshot" or "yomori_observe" or "yomori_windows_list"
            || tool == "yomori_window_screenshot" && (!windowV2 || a.GetProperty("access").ToString() == "observe")
            || (tool == "yomori_tasks" && (string.IsNullOrWhiteSpace(args.Action) || string.Equals(args.Action.Trim(), "list", StringComparison.OrdinalIgnoreCase)));
        if (!isReadOnly)
        {
            if (!_vm.Config.McpAllowControl) return Err("已在「设置 → 开发者」关闭 MCP 控制权限（当前仅允许只读观察）");
            if (_access.TokenRequired && !_access.Authorized(http.Headers["Authorization"],
                http.Headers["X-Yomori-Mcp-Token"] ?? http.QueryString["token"])) return Err("MCP 访问令牌无效");
        }

        return tool switch
        {
            "yomori_status" => await StatusAsync(args).ConfigureAwait(false),
            "yomori_screenshot" or "yomori_observe" => await ScreenshotAsync(args).ConfigureAwait(false),
            "yomori_window_screenshot" => await WindowScreenshotAsync(a).ConfigureAwait(false),
            "yomori_window_input" => await WindowInputAsync(a).ConfigureAwait(false),
            "yomori_window_activate" => await ActivateWindowAsync(a).ConfigureAwait(false),
            "yomori_windows_list" => await ActivateWindowAsync(a, "list").ConfigureAwait(false),
            "yomori_window_pick" => await ActivateWindowAsync(a, "pick").ConfigureAwait(false),
            "yomori_connect" => await ConnectAsync(args).ConfigureAwait(false),
            "yomori_input" => await InputAsync(args).ConfigureAwait(false),
            "yomori_scripts" or "yomori_script_package" or "yomori_script_task" =>
                await ScriptsAsync(tool, a).ConfigureAwait(false),
            "yomori_tasks" => await TasksAsync(args).ConfigureAwait(false),
            "yomori_stop" => await StopAsync(args).ConfigureAwait(false),
            _ => throw new McpRpcException(-32602, $"未知工具：{tool}"),
        };
    }

    private Task<object> StatusAsync(ToolArgs args) => OnUiAsync<object>(() =>
    {
        if (args.View is not (null or "full" or "summary")) return Err("view 需为 full 或 summary。");
        if (args.View != "summary" && (args.Limit is not null || args.Cursor is not null))
            return Err("分页只用于 summary 视图。");
        if (args.View == "summary" && args.LogLines is not (null or 0)) return Err("summary 不读取日志；请使用 full。");
        var list = ListRuntimesUnsafe(createAgent: false);
        string? filterId = null;
        if (!string.IsNullOrWhiteSpace(args.EffectiveChannel))
        {
            var m = MatchChannelUnsafe(list, args.EffectiveChannel, preferConnected: false);
            if (m.Channel is null) return Err(m.Error);
            list = new List<ChannelRt> { m.Channel };
            filterId = m.Channel.Id;
        }
        if (args.View == "summary")
            return BrowseReply(McpBrowse.Channels(filterId, list.Select(rt => new McpBrowse.ChannelRow(rt.Id,
                rt.ConfiguredName, rt.State, rt.AgentOnline, rt.McpReady)).ToArray(), BrowseTaskRows(),
                _vm.IsRunning, _vm.PanelHasAbnormal, _vm.Config.McpAllowControl, args.Limit, args.Cursor));
        var channels = list.Select(rt => new
        {
            id = rt.Id, name = rt.Name, user = rt.User, state = rt.State, clientMode = rt.Mode,
            agentOnline = rt.AgentOnline, agentImpl = rt.AgentImpl, agentVersion = rt.AgentVersion,
            agentIntegrity = rt.AgentIntegrity, mcpReady = rt.McpReady, width = rt.Width, height = rt.Height,
        }).ToList();
        var queue = new
        {
            isRunning = _vm.IsRunning, statusText = _vm.PanelStatusText, currentTask = _vm.PanelCurrentTask,
            progress = _vm.PanelProgressText, elapsed = _vm.PanelElapsedText,
            hasAbnormal = _vm.PanelHasAbnormal, abnormalReason = _vm.PanelAbnormalReason,
        };
        var takeLogs = Math.Clamp(args.LogLines ?? 15, 0, 100);
        var recentLogs = takeLogs > 0 ? _vm.LogLines.TakeLast(takeLogs).ToList() : new List<string>();
        return Ok(new { endpoint = Endpoint, clientMode = ClientModes.Normalize(_vm.RdpSettings.ClientMode),
            controlAllowed = _vm.Config.McpAllowControl, tokenRequired = _access.TokenRequired,
            frameProtocol = "direct_gpu_v1", frameAccess = _access.FrameAccess, frameFormats = new[] { "d3d11", "bgra8" },
            queue, channels, recentLogs });
    });

    private async Task<object> ScreenshotAsync(ToolArgs args)
    {
        var (ch, err) = await ResolveChannelAsync(args.EffectiveChannel, preferConnected: true).ConfigureAwait(false);
        if (ch is null) return Err(err);
        if (ch.Server is not { IsOnline: true }) return Err($"通道「{ch.Name}」未连接或会话代理离线（可先调用 yomori_connect）");
        if (!ch.Server.SupportsMcpDesktop) return Err($"通道「{ch.Name}」会话代理需升级至 Rust 3.1.0+（当前 {ch.AgentImpl} {ch.AgentVersion}），请在设置页重新部署会话代理");

        var call = new McpCallFrame { Op = "observe", MaxWidth = args.MaxWidth is > 0 ? Math.Clamp(args.MaxWidth.Value, 64, 3840) : 0 };
        if (args.Xywh is { Length: 4 } xywh) (call.X, call.Y, call.Width, call.Height) = (xywh[0], xywh[1], xywh[2], xywh[3]);
        McpReplyFrame reply;
        if (ClientModes.IsDirectGpu(ch.Mode))
        {
            try { reply = await CaptureDesktopSnapshotAsync(ch.Id, ch.Server, args.Xywh, call.MaxWidth).ConfigureAwait(false); }
            catch (InvalidOperationException error)
            {
                // Fail closed; do not return a cached screenshot, switch modes, or
                // require the user to activate the WinUI preview to satisfy this call.
                FailureLog.Write("mcp-desktop.snapshot", code: error.HResult, localOnly: true, coalesce: true);
                return Err(error.Message);
            }
            catch (OperationCanceledException error)
            {
                FailureLog.Write("mcp-desktop.snapshot-cancelled", code: error.HResult, localOnly: true, coalesce: true);
                return Err("MCP_DESKTOP_SNAPSHOT_CANCELLED");
            }
        }
        else
        {
            var bridge = await FrameBridgeAsync(ch.Id, ch.Server).ConfigureAwait(false);
            reply = bridge is not null
                ? (await CapturePngAsync(ch.Id, ch.Server, bridge, null, args.Xywh, call.MaxWidth, null).ConfigureAwait(false)).Reply
                : await ch.Server.CallMcpAsync(call, TimeSpan.FromSeconds(10), CancellationToken.None).ConfigureAwait(false);
            if (bridge is null && await FrameBridgeAsync(ch.Id, ch.Server).ConfigureAwait(false) is not null)
                return Err("截图时连接方式已改变");
        }
        if (reply.Ok && string.IsNullOrEmpty(reply.Data))
            FailureLog.Write("mcp-desktop.empty-screenshot", correlation: call.Id);
        if (!reply.Ok || string.IsNullOrEmpty(reply.Data)) return Err(string.IsNullOrEmpty(reply.Error) ? "未返回有效截图" : reply.Error);

        var cropW = args.Xywh is { Length: 4 } x4 ? x4[2] : reply.SourceWidth;
        double? scale = cropW > 0 && reply.Width > 0 && reply.Width != cropW ? Math.Round(reply.Width / (double)cropW, 4) : null;
        var meta = new
        {
            channelId = ch.Id, channelName = ch.Name, width = reply.Width, height = reply.Height,
            frameSize = (args.Xywh is { Length: 4 } || scale is not null) ? new[] { reply.SourceWidth, reply.SourceHeight } : null,
            xywh = args.Xywh, scale, frameSeq = reply.FrameSeq, capturedAtMs = reply.CapturedAtMs,
            capturedAt = DateTimeOffset.FromUnixTimeMilliseconds(reply.CapturedAtMs).ToString("O"),
            state = ch.State, clientMode = ch.Mode,
        };
        return new { content = new object[] { new { type = "image", data = reply.Data, mimeType = "image/png" }, new { type = "text", text = JsonSerializer.Serialize(meta, JsonWrite) } }, structuredContent = meta };
    }

    private async Task<object> WindowScreenshotAsync(JsonElement args)
    {
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("access", out _))
        {
            if (!WindowFrameOpen.TryParse(args, out var req, "png")) return Err("WINDOW_ARGUMENTS_INVALID");
            var (target, agent) = await ResolveExactChannelAsync(req.Channel).ConfigureAwait(false);
            if (target == null || agent == null) return Err("WINDOW_SESSION_CHANGED");
            var (r, gen) = await CapturePngAsync(req.Channel, agent, null, req.Exe, null, 0, req.Lease, req).ConfigureAwait(false);
            var data = new { channelId = req.Channel, sessionGeneration = gen, windowBinding = r.WindowBinding,
                width = r.Width, height = r.Height, frameSeq = r.FrameSeq, capturedAtMs = r.CapturedAtMs, access = req.Access, forInput = req.Access == "control" };
            return new { content = new object[] { new { type = "image", data = r.Data, mimeType = "image/png" },
                new { type = "text", text = JsonSerializer.Serialize(data, JsonWrite) } }, structuredContent = data };
        }
        long? after = null;
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("after_input_sequence", out var fence))
        {
            if (fence.ValueKind != JsonValueKind.Number || !fence.TryGetInt64(out var seq) || seq <= 0 ||
                !args.TryGetProperty("lease_id", out var owner) || owner.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(owner.GetString())) return Err("WINDOW_INPUT_FENCE_INVALID");
            after = seq;
        }
        if (args.ValueKind != JsonValueKind.Object || args.EnumerateObject().Count() != (args.TryGetProperty("lease_id", out var lease) ? 3 : 2) + (after.HasValue ? 1 : 0)
            || (lease.ValueKind != JsonValueKind.Undefined && lease.ValueKind != JsonValueKind.String)
            || !args.TryGetProperty("channel_id", out var channel) || channel.ValueKind != JsonValueKind.String
            || !args.TryGetProperty("process_exe", out var process) || process.ValueKind != JsonValueKind.String)
            return Err("窗口取帧需要 channel_id、process_exe 和可选的 lease_id");
        var channelId = channel.GetString()!.Trim();
        var processExe = process.GetString()!;
        if (channelId.Length == 0 || processExe.Length is < 5 or > 255 || processExe != processExe.Trim()
            || !processExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || processExe.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0)
            return Err("需提供确切通道 ID 与带 .exe 的进程文件名，不接受文件路径");

        var (ch, server) = await ResolveExactChannelAsync(channelId).ConfigureAwait(false);
        if (ch is null || server is null) return Err("找不到此通道 ID 或会话代理未连接");
        var bridge = await FrameBridgeAsync(ch.Id, server).ConfigureAwait(false);
        if (after.HasValue && bridge == null) return Err("WINDOW_INPUT_SYNC_UNSUPPORTED");
        var (reply, generation) = bridge is not null
            ? await CapturePngAsync(ch.Id, server, bridge, processExe, null, 0, lease.ValueKind == JsonValueKind.String ? lease.GetString() : null,
                afterInputSequence: after).ConfigureAwait(false)
            : await server.CaptureWindowAsync(processExe, CancellationToken.None).ConfigureAwait(false);
        if (!reply.Ok) return Err(reply.Error);
        var (current, currentServer) = await ResolveExactChannelAsync(channelId).ConfigureAwait(false);
        if (current is null || !ReferenceEquals(currentServer, server) || !server.IsCurrentGeneration(generation)
            || !ReferenceEquals(bridge, await FrameBridgeAsync(ch.Id, server).ConfigureAwait(false)))
            return Err("窗口取帧期间通道的代理连接已更换或已断开");
        if (string.IsNullOrEmpty(reply.WindowBinding) || string.IsNullOrEmpty(reply.Data)
            || reply.Width <= 0 || reply.Height <= 0 || (reply.Width, reply.Height) != (reply.SourceWidth, reply.SourceHeight)
            || reply.FrameSeq <= 0 || reply.CapturedAtMs <= 0)
            return Err("未返回有效的窗口绑定帧");
        var meta = new
        {
            channelId = current.Id, channelName = current.DisplayName, sessionGeneration = generation, windowBinding = reply.WindowBinding,
            width = reply.Width, height = reply.Height, frameSeq = reply.FrameSeq, capturedAtMs = reply.CapturedAtMs,
        };
        return new { content = new object[] { new { type = "image", data = reply.Data, mimeType = "image/png" }, new { type = "text", text = JsonSerializer.Serialize(meta, JsonWrite) } }, structuredContent = meta };
    }

    private async Task<object> WindowInputAsync(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object) return Err("缺少窗口输入参数");
        var names = input.EnumerateObject().Select(p => p.Name).ToArray();
        if (names.Distinct().Count() != names.Length) return Err("窗口输入字段重复");
        WindowInputArgs args;
        try { args = input.Deserialize<WindowInputArgs>()!; }
        catch (JsonException error)
        {
            FailureLog.Write("mcp-server.invalid-input-json", code: error.HResult,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            throw new McpRpcException(-32602, "窗口输入字段或类型无效");
        }
        var id = args.ChannelId?.Trim();
        var generation = args.Generation;
        var action = args.Action;
        if (string.IsNullOrWhiteSpace(id) || generation is null || !Guid.TryParseExact(generation, "N", out _))
            return Err("需要确切 channel_id 和窗口截图返回的 session_generation");
        if (action is not ("capabilities" or "click" or "acquire" or "renew" or "close" or "key_down" or "key_up" or "mouse_down" or "mouse_up" or "move" or "wheel" or "stop"))
            return Err("未知窗口输入动作");
        if (names.Contains("hold_ms") && (action != "click" || args.HoldMs is null or < 1 or > 1000))
            return Err("hold_ms 仅用于点击，范围为 1–1000 毫秒");
        if (names.Contains("diagnostics") && (action is not ("move" or "click") || args.Diagnostics == null))
            return Err("diagnostics 仅用于移动或点击，必须为布尔值");
        if (action == "capabilities" && names.Length != 3 || action == "click" &&
            names.Any(n => n is not ("action" or "channel_id" or "session_generation" or "lease_id" or "window_binding" or "frame_seq" or "x" or "y" or "button" or "hold_ms" or "diagnostics")))
            return Err("窗口输入动作包含无关字段");
        if (action is not ("capabilities" or "acquire" or "stop") && string.IsNullOrWhiteSpace(args.LeaseId))
            return Err("此动作需要有效 lease_id");
        if (action is not ("capabilities" or "key_up" or "mouse_up" or "close" or "stop") &&
            (string.IsNullOrWhiteSpace(args.WindowBinding) || args.FrameSeq is null or <= 0))
            return Err("此动作需要最新窗口截图的 window_binding 与 frame_seq");
        if ((action is "click" or "mouse_down" or "move" or "wheel") && (args.X is null or < 0 || args.Y is null or < 0))
            return Err("鼠标定位需要客户区内的 x 和 y");
        if ((action is "click" or "mouse_down" or "mouse_up") && args.Button is not ("left" or "right" or "middle"))
            return Err("需要 left、right 或 middle 鼠标键");
        if (action == "wheel" && args.Delta is null or < -24 or 0 or > 24)
            return Err("delta 必须是 -24 到 24 的非零整数");
        if (args.Scancode is < 1 or > 255) return Err("scancode 必须为 1–255");
        if ((action is "key_down" or "key_up") && (args.Key?.Length > 64 ||
            (string.IsNullOrWhiteSpace(args.Key) && args.Scancode is null or <= 0 or > 255)))
            return Err("需要一个键名或 1–255 的 scancode");
        var (channel, server) = await ResolveExactChannelAsync(id).ConfigureAwait(false);
        if (channel is null || server is null) return Err("找不到此通道 ID 或代理未连接");
        var call = new McpCallFrame
        {
            Op = action == "stop" ? "window_input_stop" : "window_input",
            HoldMs = action == "click" ? args.HoldMs ?? 60 : 0,
            Diagnostics = args.Diagnostics == true,
            WindowInput = action == "stop" ? null : new WindowInputFrame
            { Action = action, Binding = args.WindowBinding, FrameSeq = args.FrameSeq, LeaseId = args.LeaseId },
            X = args.X ?? 0, Y = args.Y ?? 0, Delta = args.Delta ?? 0, Button = args.Button ?? "",
            Key = args.Key ?? "", Scancode = args.Scancode ?? 0, Extended = args.Extended ?? false,
        };
        if (action is not ("capabilities" or "stop" or "close" or "key_up" or "mouse_up"))
        {
            if (server.IndependentInput(generation, args.WindowBinding))
            {
                if (!await WindowConnectedAsync(channel.Id, server).ConfigureAwait(false)) return Err("WINDOW_SESSION_CHANGED");
            }
            else _ = await FrameBridgeAsync(channel.Id, server).ConfigureAwait(false);
        }
        var reply = await server.WindowInputAsync(generation, call, CancellationToken.None).ConfigureAwait(false);
        if (reply.Ok && action == "capabilities")
        {
            var v2 = reply.Data == "window_input_v2";
            return Ok(new { channelId = channel.Id, sessionGeneration = generation, action, window_input_version = v2 ? 2 : 1,
                atomic_click = v2, pointer_feedback = v2, input_frame_sync = v2, max_hold_ms = v2 ? 1000 : 0,
                input_diagnostics = reply.Extensions.InputDiagnostics, move_frame_sync = reply.Extensions.MoveSync,
                frame_diagnostics = reply.Extensions.FrameDiagnostics,
                input_frame_paths = v2 ? new[] { "yomori_frames:control", "yomori_window_screenshot:gpu_control" } : Array.Empty<string>() });
        }
        if (action is "click" or "move" && AgentSessionServer.InputDetails(reply.Data) is { } details)
        {
            var result = new Dictionary<string, object?> { ["channelId"] = channel.Id, ["sessionGeneration"] = generation,
                ["action"] = action, ["leaseId"] = args.LeaseId };
            foreach (var pair in details)
                if (pair.Key is "requested_position" or "actual_position" or "position_verified" or "release_position" or
                    "moved_at_us" or "moved_at_100ns" or "move_sync_available" or
                    "input_sequence" or "pressed_at_us" or "released_at_us" or "released_at_100ns" or "hold_us" or "clock" or "interrupted")
                    result[pair.Key] = pair.Value;
            if (call.Diagnostics && details.TryGetValue("diagnostics", out var trace) && trace.ValueKind == JsonValueKind.Object)
            {
                var safe = new Dictionary<string, JsonElement>();
                foreach (var field in trace.EnumerateObject())
                {
                    var kind = field.Value.ValueKind;
                    var valid = field.Name switch
                    {
                        "capture_before" or "capture_after" => kind == JsonValueKind.String && field.Value.GetString() is "target" or "other" or "none_on_thread",
                        "sample_before_100ns" or "sample_after_100ns" or "queue_us" or "dispatch_us" or "pointer_drift_px" => kind == JsonValueKind.Number,
                        "position_verified_before" or "position_verified_after" or "foreground_verified_before" or "foreground_verified_after" or
                        "window_geometry_changed" or "down_dispatched" or "up_dispatched" or "move_dispatched" or "interrupted" => kind is JsonValueKind.True or JsonValueKind.False,
                        _ => (bool?)null,
                    };
                    if (valid == true || valid.HasValue && kind == JsonValueKind.Null) safe[field.Name] = field.Value;
                }
                result["diagnostics"] = safe;
            }
            if (reply.Ok) return Ok(result);
            result["delivery"] = reply.DeliveryUncertain ? "uncertain" : "rejected";
            result["cleanupConfirmed"] = reply.CleanupConfirmed;
            return new { isError = true, content = new[] { new { type = "text", text = reply.Error } }, structuredContent = result };
        }
        if (!reply.Ok) return new { isError = true, content = new[] { new { type = "text", text = reply.Error } },
            structuredContent = new { delivery = reply.DeliveryUncertain ? "uncertain" : "rejected",
                cleanupConfirmed = reply.CleanupConfirmed } };
        return Ok(new { channelId = channel.Id, sessionGeneration = generation, action,
            leaseId = action == "acquire" ? reply.Data : null, leaseMs = action is "acquire" or "renew" ? (int?)5000 : null });
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record WindowInputArgs
    {
        [JsonPropertyName("channel_id")] public string? ChannelId { get; init; }
        [JsonPropertyName("session_generation")] public string? Generation { get; init; }
        [JsonPropertyName("diagnostics")] public bool? Diagnostics { get; init; }
        [JsonPropertyName("hold_ms")] public int? HoldMs { get; init; }
        [JsonPropertyName("action")] public string? Action { get; init; }
        [JsonPropertyName("window_binding")] public string? WindowBinding { get; init; }
        [JsonPropertyName("frame_seq")] public long? FrameSeq { get; init; }
        [JsonPropertyName("lease_id")] public string? LeaseId { get; init; }
        [JsonPropertyName("x")] public int? X { get; init; }
        [JsonPropertyName("y")] public int? Y { get; init; }
        [JsonPropertyName("delta")] public int? Delta { get; init; }
        [JsonPropertyName("button")] public string? Button { get; init; }
        [JsonPropertyName("key")] public string? Key { get; init; }
        [JsonPropertyName("scancode")] public int? Scancode { get; init; }
        [JsonPropertyName("extended")] public bool? Extended { get; init; }
    }

    private Task<(RdpChannel? Channel, AgentSessionServer? Server)> ResolveExactChannelAsync(string channelId) =>
        OnUiAsync<(RdpChannel?, AgentSessionServer?)>(() =>
            _vm.Config.Rdp.Channels.Where(ch => ch is not null && string.Equals(ch.Id, channelId, StringComparison.OrdinalIgnoreCase))
                .Take(2).ToArray() is [RdpChannel unique] ? (unique, _vm.FindExistingAgentServer(unique)) : (null, null));

    private async Task<object> ConnectAsync(ToolArgs args)
    {
        var (ch, err) = await ResolveChannelAsync(args.EffectiveChannel, preferConnected: false).ConfigureAwait(false);
        if (ch is null) return Err(err);
        if (args.Disconnect == true)
        {
            if (ch.Server is { IsOnline: true, SupportsMcpDesktop: true } srv)
                await srv.CallMcpAsync(new McpCallFrame { Op = "release_all" }, TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false);
            await OnUiAsync(() => { _vm.CloseMstscaxChannel(ch.Id); _vm.DisposeSurface(ch.Id); return true; }).ConfigureAwait(false);
            return Ok(new { channelId = ch.Id, name = ch.Name, state = "Disconnected" });
        }

        var (targetId, targetName) = (ch.Id, ch.Name);
        var (started, startErr) = await _vm.ConnectChannelFromMcpAsync(targetId).ConfigureAwait(false);
        if (!started) return Err($"通道「{targetName}」发起连接失败：{startErr}");

        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while (DateTimeOffset.UtcNow < deadline)
        {
            (ch, _) = await ResolveChannelAsync(targetId, preferConnected: false).ConfigureAwait(false);
            if (ch is { State: "Connected", AgentOnline: true }) break;
            await Task.Delay(250).ConfigureAwait(false);
        }
        return ch is { State: "Connected" }
            ? Ok(new { channelId = ch.Id, name = ch.Name, state = ch.State, clientMode = ch.Mode, agentOnline = ch.AgentOnline, agentImpl = ch.AgentImpl, agentVersion = ch.AgentVersion, mcpReady = ch.McpReady, width = ch.Width, height = ch.Height })
            : Err($"通道「{targetName}」未在 15 秒内连接就绪（state={ch?.State ?? "未知"}）");
    }

    private async Task<object> InputAsync(ToolArgs args)
    {
        var action = (args.Action ?? string.Empty).Trim().ToLowerInvariant();
        if (action == "key_press") action = "key";
        if (action is not ("click" or "double_click" or "move" or "drag" or "wheel" or "key" or "type"))
            return Err($"不支持的输入动作：{args.Action}");

        var (endX, endY) = (args.EndX ?? args.ToX, args.EndY ?? args.ToY);
        if (action is "click" or "double_click" or "move" or "drag" or "wheel")
        {
            if (args.X is null || args.Y is null) return Err($"{action} 需要提供目标像素坐标 x 和 y");
            if (action == "drag" && (endX is null || endY is null)) return Err("drag 需要提供终点像素坐标 end_x 和 end_y");
            if (action == "wheel" && (args.Delta is null or 0 || Math.Abs(args.Delta.Value) > 24))
                return Err("wheel 需要提供 [-24, 24] 内的非零整数 delta（正数向上滚，负数向下滚）");
        }
        else if (action == "key" && string.IsNullOrWhiteSpace(args.Key) && (args.Scancode is null or <= 0 or > 255))
            return Err("key 需要提供键名（如 Esc/Enter/F8/Ctrl+C）或 1–255 的 scancode");
        else if (action == "type" && string.IsNullOrEmpty(args.Text))
            return Err("type 需要提供非空文本参数 text");

        var (ch, err) = await ResolveChannelAsync(args.EffectiveChannel, preferConnected: true).ConfigureAwait(false);
        if (ch is null) return Err(err);
        if (ch.Server is not { IsOnline: true }) return Err($"通道「{ch.Name}」未连接或会话代理离线");
        if (!ch.Server.SupportsMcpDesktop) return Err($"通道「{ch.Name}」会话代理需升级至 Rust 3.1.0+（当前 {ch.AgentImpl} {ch.AgentVersion}），请在设置页重新部署会话代理");

        await _inputGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var call = new McpCallFrame
            {
                Op = action, X = args.X ?? 0, Y = args.Y ?? 0, EndX = endX ?? 0, EndY = endY ?? 0,
                Delta = args.Delta ?? 0, Key = args.Key ?? "", Text = args.Text ?? "",
                Scancode = args.Scancode ?? 0, Extended = args.Extended ?? false,
                HoldMs = args.HoldMs ?? 0, Button = args.Button ?? "left",
            };
            var timeoutMs = Math.Clamp(call.HoldMs, 0, 6000) + (action == "type" ? Math.Min(15_000, call.Text.Length * 15 + 5000) : 5000);
            var reply = await ch.Server.CallMcpAsync(call, TimeSpan.FromMilliseconds(timeoutMs), CancellationToken.None).ConfigureAwait(false);
            return reply.Ok
                ? Ok(new { channelId = ch.Id, channelName = ch.Name, action, dispatched = true, desktopSize = new[] { reply.SourceWidth, reply.SourceHeight }, executedAtMs = reply.CapturedAtMs })
                : Err(string.IsNullOrEmpty(reply.Error) ? $"输入失败：{action}" : reply.Error);
        }
        finally { _inputGate.Release(); }
    }

    private Task<object> ConditionalQueueAsync(JsonElement args) => OnUiAsync<object>(() =>
    {
        if (!_vm.Config.McpAllowControl) return Err("CONDITIONAL_QUEUE_CONTROL_DISABLED");
        if (!args.TryGetProperty("action", out var field) || field.ValueKind != JsonValueKind.String)
            return Err("CONDITIONAL_QUEUE_INVALID_REQUEST");
        static string Text(JsonElement data, string name) => data.TryGetProperty(name, out var prop)
            && prop.ValueKind == JsonValueKind.String ? prop.GetString() ?? "" : "";
        var action = field.GetString();
        if (!LocalMcpAccess.QueueActionAllowed(_vm.Config.ConditionalQueueEnabled, action))
            return Err("CONDITIONAL_QUEUE_DISABLED");
        string? scope = null;
        if (args.TryGetProperty("scope_channel", out var scopeField))
        {
            if (action is not ("snapshot" or "start" or "prepare" or "snapshot_selected" or "start_selected") || scopeField.ValueKind != JsonValueKind.String ||
                !ConditionalQueueJournal.Token(scopeField.GetString())) return Err("CONDITIONAL_QUEUE_INVALID_SCOPE");
            scope = scopeField.GetString();
        }
        if (action is "snapshot_selected" or "start_selected" && scope is null) return Err("CONDITIONAL_QUEUE_INVALID_SCOPE");
        if (action != "snapshot_selected" && args.TryGetProperty("task_ids", out _)) return Err("CONDITIONAL_QUEUE_INVALID_SELECTION");
        var controller = Text(args, "controller_id");
        var operation = Text(args, "operation_id");
        string? run = null;
        if (action is "receipt" or "cancel" && args.TryGetProperty("run_id", out var runField) && runField.ValueKind != JsonValueKind.Null)
        {
            run = Text(args, "run_id");
            if (!ConditionalQueueJournal.Token(run)) return Err("CONDITIONAL_QUEUE_INVALID_IDENTITY");
        }
        if (action is not ("snapshot" or "snapshot_selected" or "prepare" or "identity" or "group_snapshot" or "group_start")
            && (!ConditionalQueueJournal.Token(controller) || !ConditionalQueueJournal.Token(operation)))
            return Err("CONDITIONAL_QUEUE_INVALID_IDENTITY");
        try
        {
            object? value = action switch
            {
                "snapshot" => _vm.ConditionalSnapshot(scopeChannel: scope),
                "snapshot_selected" => McpConfiguration.Fields(args, "action", "scope_channel", "task_ids")
                    && args.TryGetProperty("task_ids", out var ids) && ids.ValueKind == JsonValueKind.Array
                    && ids.GetArrayLength() is >= 1 and <= 128 && ids.EnumerateArray().All(i => i.ValueKind == JsonValueKind.String)
                    ? _vm.ConditionalSnapshot(scopeChannel: scope, selected: ids.Deserialize<string[]>()) : null,
                "prepare" => _vm.ConditionalSnapshot(prepare: true, scopeChannel: scope),
                "identity" => _vm.ConditionalIdentity(),
                "start" or "start_selected" => args.Deserialize<MainViewModel.QueueRequest>(JsonRead) is { } request
                    ? _vm.ConditionalStart(request, action == "start_selected") : null,
                "group_snapshot" => McpConfiguration.Fields(args, "action", "scope_channels")
                    && args.TryGetProperty("scope_channels", out var channels) && channels.ValueKind == JsonValueKind.Array
                    && channels.GetArrayLength() == ConditionalQueueJournal.GroupChannels
                    ? _vm.ConditionalGroupSnapshot(channels.EnumerateArray().Select(c => c.ValueKind == JsonValueKind.String
                        ? c.GetString() : null).ToArray()) : null,
                "group_start" => McpConfiguration.Fields(args, "action", "operations") &&
                    args.TryGetProperty("operations", out var members) && members.ValueKind == JsonValueKind.Array
                    && members.GetArrayLength() == ConditionalQueueJournal.GroupChannels && members.EnumerateArray().All(ValidGroupMember)
                    && members.Deserialize<MainViewModel.QueueRequest[]>(JsonRead) is { } requests
                    ? _vm.ConditionalGroupStart(requests) : null,
                "receipt" => _vm.ConditionalReceipt(controller, operation, run),
                "cancel" => _vm.ConditionalCancel(controller, operation, run),
                _ => null,
            };
            return value is not null ? Ok(ConditionalQueueScope.WireValue(value)) : Err("CONDITIONAL_QUEUE_UNVERIFIED");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            FailureLog.Write("mcp.conditional-queue.request", code: ex.HResult,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            return Err("CONDITIONAL_QUEUE_STORAGE_OR_REQUEST_UNAVAILABLE");
        }
    });

    private static bool ValidGroupMember(JsonElement member)
        => McpConfiguration.Fields(member, "contract", "controller_id", "operation_id", "scope_channel", "revision", "finish_digest", "tasks")
        && member.TryGetProperty("tasks", out var tasks) && tasks.ValueKind == JsonValueKind.Array
        && tasks.GetArrayLength() is >= 1 and <= 128
        && tasks.EnumerateArray().All(row => McpConfiguration.Fields(row, "task_id", "channel_id", "binding_digest"));

    private Task<object> TasksAsync(ToolArgs args) => OnUiAsync<object>(() =>
    {
        var act = (args.Action ?? "list").Trim().ToLowerInvariant();
        if (act != "list" && (args.View is not null || args.Limit is not null || args.Cursor is not null))
            return Err("view、limit、cursor 只用于 list，不会启动或修改队列。");
        if (act == "start")
        {
            if (ScriptTransferGate.BlocksStart) return Err("脚本正在下载或更新，请稍后再启动");
            if (_vm.IsRunning) return Ok(new { started = false, isRunning = true, message = "任务队列已在运行中" });
            _vm.Start();
            return Ok(new { started = true, isRunning = _vm.IsRunning, statusText = _vm.PanelStatusText });
        }
        if (act == "stop")
        {
            var wasRunning = _vm.IsRunning;
            if (wasRunning) _vm.Stop();
            return Ok(new { stopped = wasRunning, isRunning = _vm.IsRunning });
        }
        if (act is "enable" or "disable")
        {
            var q = (args.Task ?? string.Empty).Trim();
            if (q.Length == 0) return Err($"{act} 需要提供任务名称或 1 基序号（task）");
            var candidates = _vm.Config.Tasks.Where(t => t is not null && !string.Equals(t.TaskKind, TaskKinds.Finish, StringComparison.OrdinalIgnoreCase)).ToList();
            TaskConfig? hit = int.TryParse(q, out var idx) && idx >= 1 && idx <= candidates.Count
                ? candidates[idx - 1]
                : candidates.FirstOrDefault(t => string.Equals(t!.DisplayName, q, StringComparison.OrdinalIgnoreCase) || string.Equals(t.Name, q, StringComparison.OrdinalIgnoreCase));
            if (hit is null) return Err($"找不到任务「{q}」");
            hit.Enabled = act == "enable";
            _vm.FlushAutoSave();
            return Ok(new { name = hit.DisplayName, enabled = hit.Enabled, channel = hit.ChannelDisplay });
        }
        if (act != "list") return Err($"未知 tasks 动作：{act}");
        if (args.View is not (null or "full" or "summary")) return Err("view 需为 full 或 summary。");
        if (args.View != "summary" && (args.Limit is not null || args.Cursor is not null))
            return Err("分页只用于 summary 视图。");

        string? filterId = null;
        if (!string.IsNullOrWhiteSpace(args.EffectiveChannel))
        {
            var matched = MatchChannelUnsafe(ListRuntimesUnsafe(), args.EffectiveChannel, preferConnected: false);
            if (matched.Channel is null) return Err(matched.Error);
            filterId = matched.Channel.Id;
        }
        if (args.View == "summary")
        {
            if (string.IsNullOrEmpty(filterId)) return Err("任务摘要需指定一个通道。");
            return BrowseReply(McpBrowse.Tasks(filterId, BrowseTaskRows(), _vm.IsRunning, args.Limit, args.Cursor));
        }
        var tasks = QueueBrowseTasks()
            .Select((t, i) => new { index = i + 1, name = t!.DisplayName, enabled = t.Enabled, kind = t.TaskKind, channelId = t.ChannelId, channel = t.ChannelDisplay, badge = t.BadgeText })
            .Where(t => filterId is null || string.Equals(t.channelId, filterId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return Ok(new { isRunning = _vm.IsRunning, currentTask = _vm.PanelCurrentTask, progress = _vm.PanelProgressText, tasks });
    });

    private IEnumerable<TaskConfig> QueueBrowseTasks() => _vm.Config.Tasks
        .Where(t => t is not null && !string.Equals(t.TaskKind, TaskKinds.Finish, StringComparison.OrdinalIgnoreCase));

    private McpBrowse.TaskRow[] BrowseTaskRows() => QueueBrowseTasks()
        .Select((t, i) => new McpBrowse.TaskRow(i + 1, t.ChannelId, t.DisplayName, t.Enabled, t.TaskKind)).ToArray();

    private static object BrowseReply(McpBrowse.Result result) => result.Error is string error ? Err(error) : Ok(result.Data!);

    private async Task<object> StopAsync(ToolArgs args)
    {
        var targets = await OnUiAsync(() =>
        {
            if (args.StopQueue == true && _vm.IsRunning) _vm.Stop();
            var all = ListRuntimesUnsafe();
            if (string.IsNullOrWhiteSpace(args.EffectiveChannel)) return all.Where(x => x.Server is { IsOnline: true, SupportsMcpDesktop: true }).ToList();
            var m = MatchChannelUnsafe(all, args.EffectiveChannel, preferConnected: false);
            return m.Channel?.Server is { IsOnline: true, SupportsMcpDesktop: true } ? new List<ChannelRt> { m.Channel } : new List<ChannelRt>();
        }).ConfigureAwait(false);

        foreach (var target in targets) target.Server!.RevokeCaptures();
        var failed = new List<string>();
        foreach (var ch in targets)
        {
            var reply = await ch.Server!.CallMcpAsync(new McpCallFrame { Op = "release_all" }, TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false);
            if (!reply.Ok) failed.Add($"{ch.Name}（请求 {reply.Id}）");
        }
        if (failed.Count != 0) return Err($"未能确认以下通道已松开输入：{string.Join("、", failed)}。请按请求 ID 查看主控与会话代理日志。");
        return Ok(new { stopped = true, channels = targets.Select(x => x.Name).ToArray(), queueStopped = args.StopQueue == true });
    }

    private Task<(ChannelRt? Channel, string Error)> ResolveChannelAsync(string? query, bool preferConnected) =>
        OnUiAsync(() => MatchChannelUnsafe(ListRuntimesUnsafe(), query, preferConnected));

    private static (ChannelRt? Channel, string Error) MatchChannelUnsafe(List<ChannelRt> all, string? query, bool preferConnected)
    {
        if (all.Count == 0) return (null, "当前未配置任何远程通道");
        var q = (query ?? string.Empty).Trim();
        if (q.Length == 0)
        {
            if (preferConnected)
            {
                var ready = all.Where(x => x.State == "Connected" || x.AgentOnline).ToList();
                if (ready.Count == 1) return (ready[0], string.Empty);
                if (ready.Count > 1) return (null, $"当前有 {ready.Count} 个通道在线（{string.Join("、", ready.Select(x => x.Name))}），请指定 channel");
            }
            return all.Count == 1 ? (all[0], string.Empty) : (null, $"请指定 channel（可选：{string.Join("、", all.Select(x => x.Name))}）");
        }
        var hit = all.FirstOrDefault(x => string.Equals(x.Id, q, StringComparison.OrdinalIgnoreCase))
               ?? all.FirstOrDefault(x => string.Equals(x.Name, q, StringComparison.OrdinalIgnoreCase))
               ?? all.FirstOrDefault(x => string.Equals(x.User, q, StringComparison.OrdinalIgnoreCase));
        return hit is not null ? (hit, string.Empty) : (null, $"找不到通道「{q}」（可选：{string.Join("、", all.Select(x => x.Name))}）");
    }

    private List<ChannelRt> ListRuntimesUnsafe(bool createAgent = true)
    {
        var mode = ClientModes.Normalize(_vm.RdpSettings.ClientMode);
        return _vm.Config.Rdp.Channels.Where(c => c is not null).Select(c => BuildRuntime(c!, mode, createAgent)).ToList();
    }

    private ChannelRt BuildRuntime(RdpChannel c, string mode, bool createAgent = true)
    {
        var srv = createAgent ? _vm.GetAgentServer(c) : _vm.FindExistingAgentServer(c);
        var state = _vm.MstscaxState(c.Id) switch
        {
            MstscaxSurfaceState.Connected => "Connected",
            MstscaxSurfaceState.Connecting => "Connecting",
            _ => _vm.GetSurfaceClient(c.Id)?.State switch
            {
                RdpClientState.Connected => "Connected",
                RdpClientState.Connecting => "Connecting",
                _ => RdpSessionService.IsSessionActive(c.User) ? "Connected" : "Disconnected",
            },
        };
        return new ChannelRt(c.Id, c.DisplayName, c.User, state, mode, srv?.IsOnline == true, srv?.Implementation ?? "", srv?.AgentVersion ?? "", srv?.Integrity ?? "", srv?.SupportsMcpDesktop == true, c.DesktopWidth, c.DesktopHeight, srv, c.Name);
    }

    private Task<T> OnUiAsync<T>(Func<T> fn)
    {
        if (_dispatcher.HasThreadAccess) return Task.FromResult(fn());
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_dispatcher.TryEnqueue(() => { try { tcs.SetResult(fn()); } catch (Exception ex) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.yomori-mcp-server.on-ui-async.7229f0fc", handledRoute: true);
            tcs.SetException(ex);
        } }))
            tcs.SetException(new InvalidOperationException("UI 线程不可用"));
        return tcs.Task;
    }

    private static async Task WriteJsonAsync(HttpListenerContext ctx, int status, object body)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(body, JsonWrite);
        await ctx.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
    }

    private static bool EnvFlag(string name) => string.Equals((Environment.GetEnvironmentVariable(name) ?? "").Trim(), "1", StringComparison.Ordinal);
    private static object Tool(string name, string title, string description, string schema, bool readOnly, bool destructive, bool idempotent, bool openWorld = false) =>
        new { name, description, inputSchema = JsonDocument.Parse(schema).RootElement.Clone(), annotations = new { title, readOnlyHint = readOnly, destructiveHint = destructive, idempotentHint = idempotent, openWorldHint = openWorld } };
    private static object RpcErr(JsonElement? id, int code, string message) => new { jsonrpc = "2.0", id, error = new { code, message } };
    private static object Ok(object data) => new { content = new[] { new { type = "text", text = JsonSerializer.Serialize(data, JsonWrite) } }, structuredContent = data };
    private static object Err(string message) => new { isError = true, content = new[] { new { type = "text", text = message } } };

    private sealed record ChannelRt(string Id, string Name, string User, string State, string Mode, bool AgentOnline, string AgentImpl, string AgentVersion, string AgentIntegrity, bool McpReady, int Width, int Height, AgentSessionServer? Server, string ConfiguredName);
    private sealed record ToolArgs
    {
        [JsonPropertyName("channel")] public string? Channel { get; init; }
        [JsonPropertyName("channel_id")] public string? ChannelId { get; init; }
        [JsonPropertyName("task")] public string? Task { get; init; }
        [JsonPropertyName("view")] public string? View { get; init; }
        [JsonPropertyName("limit")] public int? Limit { get; init; }
        [JsonPropertyName("cursor")] public string? Cursor { get; init; }
        [JsonPropertyName("log_lines")] public int? LogLines { get; init; }
        [JsonPropertyName("disconnect")] public bool? Disconnect { get; init; }
        [JsonPropertyName("stop_queue")] public bool? StopQueue { get; init; }
        [JsonPropertyName("xywh")] public int[]? Xywh { get; init; }
        [JsonPropertyName("max_width")] public int? MaxWidth { get; init; }
        [JsonPropertyName("action")] public string? Action { get; init; }
        [JsonPropertyName("x")] public int? X { get; init; }
        [JsonPropertyName("y")] public int? Y { get; init; }
        [JsonPropertyName("end_x")] public int? EndX { get; init; }
        [JsonPropertyName("end_y")] public int? EndY { get; init; }
        [JsonPropertyName("to_x")] public int? ToX { get; init; }
        [JsonPropertyName("to_y")] public int? ToY { get; init; }
        [JsonPropertyName("delta")] public int? Delta { get; init; }
        [JsonPropertyName("key")] public string? Key { get; init; }
        [JsonPropertyName("text")] public string? Text { get; init; }
        [JsonPropertyName("scancode")] public int? Scancode { get; init; }
        [JsonPropertyName("extended")] public bool? Extended { get; init; }
        [JsonPropertyName("hold_ms")] public int? HoldMs { get; init; }
        [JsonPropertyName("button")] public string? Button { get; init; }
        [JsonIgnore] public string? EffectiveChannel => !string.IsNullOrWhiteSpace(Channel) ? Channel : ChannelId;
    }

    private sealed class McpRpcException(int code, string message) : Exception(message) { public int Code { get; } = code; }
}
