# Keep all agent Cargo invocations ordered; never race tests and release in the same target directory.
$ErrorActionPreference = 'Stop'
$manifest = 'winui3/agent-rs/Cargo.toml'

function Test-AgentSuite([string]$Filter, [switch]$Exact, [int]$Expected = 0) {
    $options = @()
    if ($Exact) { $options = @('--', '--exact') }
    Write-Host "cargo test: $Filter"
    $output = $null
    cargo test --locked --manifest-path $manifest --lib $Filter @options | Tee-Object -Variable output | Out-Host
    $result = if ($Expected -gt 0) { "test result: ok\. $Expected passed;" } else { 'test result: ok\. [1-9][0-9]* passed' }
    if ($LASTEXITCODE -ne 0 -or -not ($output -match $result)) {
        throw "Rust 会话代理测试失败或未命中预期用例：$Filter"
    }
    return $output
}

foreach ($filter in @(
    'stall::tests', 'proc::stall_job::tests',
    'window_capture::tests', 'window_capture::video::tests', 'window_capture::video::publisher::tests',
    'window_capture::video::foreground::tests', 'window_capture::activation::tests',
    'window_capture::selection::foreground_round_trip_invalidates_queued_pixels',
    'window_capture::selection::destruction_retires_even_reused_handles',
    'window_capture::selection::activation_preserves_only_live_selectors_without_renewal',
    'window_input::tests::foreground_retires_fences_but_stop_and_disconnect_also_revoke_video',
    'desktop::tests::releasing_input_reports_failure_and_still_attempts_every_release',
    'window_capture::gpu::pending_frame_keeps_source_until_confirmation_deadline',
    'window_capture::gpu::desktop_snapshot_is_read_only_and_never_accepts_an_arbitrary_writer',
    'gpu_direct_capture::gpu_cadence::busy_is_not_an_empty_pool_or_a_publication',
    'input_commands::contract::', 'window_input::automation::tests::',
    'window_capture::shell_surface::',
    'window_capture::diagnostics::supervised_edit_class_and_style_are_both_required',
    'wgc_capture::export::first_snapshot_frame_on_static_source_without_preview_must_be_new',
    'window_capture::gpu::sky_frames::tests::', 'wgc_capture::export::snapshot_waits_bounded_and_rejects_a_frame_after_cancel_or_timeout',
    'window_capture::gpu::sky_scope::', 'window_capture::gpu::sky_monitor::', 'window_input::sky_action::',
    'wgc_capture::export::clock::tests', 'wgc_capture::export::slot::tests', 'window_input::tests',
    'proto::tests::window_mcp_wire_contract', 'gpu_direct_capture::tests::', 'wgc_capture::tests::',
    'log::tests::', 'logtail::tests::', 'winfs::tests::', 'proc::tests::', 'integrity::tests::',
    'stats::tests::', 'monitor::tests::', 'wts::tests::', 'desktop::tests::', 'gui_replay::tests::',
    'runner::handoff::', 'runner::tests::script_only_stop_tracks_mode_and_escalates_on_full_stop',
    'shot::tests::', 'session::tests::', 'runner::tests::log_pump_', 'runner::tests::process_poll_'
)) {
    if ($filter -eq 'window_capture::shell_surface::') {
        $suite = Test-AgentSuite $filter
        foreach ($name in @('click_stack_and_first_activation_do_not_retarget', 'local_navigation_stays_in_its_own_shell', 'desktop_launch_options_and_same_item_only', 'shell_navigation_never_grants_chords_or_unverified_search')) {
            if (-not ($suite -match "::$name \.\.\. ok")) { throw "Missing shell input test: $name" }
        }
    } elseif ($filter -eq 'window_input::automation::tests::') {
        $suite = Test-AgentSuite $filter
        foreach ($name in @('local_plan_preserves_axes_holds_and_release', 'local_control_requires_matching_source_and_progress')) {
            if (-not ($suite -match "::$name \.\.\. ok")) { throw "Missing local input test: $name" }
        }
    } else { Test-AgentSuite $filter | Out-Null }
}
Test-AgentSuite 'wgc_capture::export::measured_span_preserves_result_and_reports_failure_cost' -Expected 1 | Out-Null
foreach ($case in @('recovery::stale_pid_and_child_are_both_vetoes', 'runner::missing_entry_is_not_access_denied_or_a_successful_task')) {
    Test-AgentSuite $case -Exact -Expected 1 | Out-Null
}

$compatSuites = @{
    'proto::tests::' = @(
        'hello_does_not_advertise_mas_capability',
        'legacy_mas_frames_are_recognized_for_wire_compatibility_only'
    )
    'task::tests::' = @(
        'each_non_empty_legacy_mas_field_rejects_enabled_task_without_logging_payload',
        'legacy_mas_guard_rejects_non_string_non_empty_values',
        'empty_legacy_mas_fields_do_not_reject_normal_script',
        'whitespace_only_legacy_mas_fields_remain_non_empty',
        'enabled_legacy_mas_task_rejects_whole_batch',
        'disabled_legacy_mas_task_does_not_block_normal_script_in_same_batch',
        'legacy_mas_guard_uses_compat_fields_not_script_path_or_task_name',
        'finish_task_is_always_effective_and_rejects_legacy_mas_fields',
        'legacy_mas_command_payload_shape_is_detected_after_frame_parse'
    )
}
foreach ($suite in $compatSuites.Keys) {
    $output = Test-AgentSuite $suite
    foreach ($name in $compatSuites[$suite]) {
        if (-not ($output -match [regex]::Escape("${suite}${name} ... ok"))) {
            throw "Rust 兼容握手/旧任务拒绝回归未命中用例：${suite}${name}"
        }
    }
}

Write-Host '构建 Rust 会话代理'
cargo build --locked --release --manifest-path $manifest
if ($LASTEXITCODE -ne 0) { throw 'Rust 代理构建失败' }
