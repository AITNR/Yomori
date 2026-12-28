using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Yomori.Helpers;
using Yomori.Modules.Extensions;
using static Yomori.Modules.Extensions.ExtensionPreflightProjection;
using Yomori.Modules.ScriptAdapters;
using Yomori.Services;

namespace Yomori.Views;

public sealed partial class SettingsPage
{
    // The UI owns the source. Workers hold only its token and an immutable input snapshot.
    // A retired page may still be inside a synchronous OS read. New scans
    // await its exit on a cancellable worker gate, never on the UI thread.
    private static readonly SemaphoreSlim s_extensionScanGate = new(1, 1);
    private CancellationTokenSource? _extensionPreflightScanCancellation;
    private string? _extensionPreflightDisplayedRoot;
    private ExtensionRegistrySnapshot? _extensionPreflightDisplayedSnapshot;
    private long _extensionPreflightScanSequence;
    private bool _extensionPreflightBusy;

    private void OnPickExtensionDirectory(object sender, RoutedEventArgs e) =>
        _ = PickExtensionDirectoryAsync();

    private void OnRescanExtensionPreflight(object sender, RoutedEventArgs e) =>
        _ = RescanExtensionPreflightAsync();

    private async Task PickExtensionDirectoryAsync()
    {
        if (_unloaded || _extensionPreflightBusy) return;

        var generation = _loadGeneration;
        RunOnUi(DispatcherQueue, () =>
        {
            if (IsCurrentLoad(generation)) SetExtensionPreflightBusy(true, scanning: false);
        });

        string? directory = null;
        try
        {
            directory = await DialogHelper.PickFolderAsync();
        }
        catch (Exception error)
        {
            var correlation = Guid.NewGuid().ToString("N")[..12];
            FailureLog.Write("settings.extension-preflight-picker", error, correlation);
            RunOnUi(DispatcherQueue, () =>
            {
                if (!IsCurrentLoad(generation)) return;
                SetExtensionPreflightBusy(false, scanning: false);
                ShowExtensionPreflightDiagnostic(correlation);
            });
            return;
        }

        RunOnUi(DispatcherQueue, () =>
        {
            if (!IsCurrentLoad(generation)) return;
            if (string.IsNullOrWhiteSpace(directory))
            {
                SetExtensionPreflightBusy(false, scanning: false);
                return;
            }

            _ = ScanExtensionPreflightAsync(directory);
        });
    }

    private Task RescanExtensionPreflightAsync()
    {
        if (_unloaded) return Task.CompletedTask;
        if (_extensionPreflightBusy)
        {
            if (_extensionPreflightScanCancellation is not null)
            {
                ++_extensionPreflightScanSequence;
                EndExtensionPreflightScan(cancel: true);
                SetExtensionPreflightBusy(false, scanning: false);
            }
            return Task.CompletedTask;
        }

        var root = _extensionPreflightDisplayedRoot;
        if (string.IsNullOrWhiteSpace(root))
        {
            var generation = _loadGeneration;
            RunOnUi(DispatcherQueue, () =>
            {
                if (IsCurrentLoad(generation))
                    RenderExtensionPreflightUnselected("请先选择扩展目录，再开始只读检查。");
            });
            return Task.CompletedTask;
        }

        return ScanExtensionPreflightAsync(root);
    }

    private async Task ScanExtensionPreflightAsync(string root)
    {
        var generation = _loadGeneration;
        var sequence = ++_extensionPreflightScanSequence;
        var scanRoot = NormalizeExtensionPreflightRoot(root);
        if (string.IsNullOrWhiteSpace(scanRoot)) return;

        EndExtensionPreflightScan(cancel: true);
        _extensionPreflightScanCancellation = new CancellationTokenSource();
        var scanToken = _extensionPreflightScanCancellation.Token;
        var previous = SameExtensionRoot(_extensionPreflightDisplayedRoot, scanRoot)
            ? _extensionPreflightDisplayedSnapshot : null;

        RunOnUi(DispatcherQueue, () =>
        {
            if (!IsCurrentLoad(generation) || sequence != _extensionPreflightScanSequence) return;
            SetExtensionPreflightBusy(true, scanning: true);
        });

        try
        {
            var result = await Task.Run(async () =>
            {
                await s_extensionScanGate.WaitAsync(scanToken).ConfigureAwait(false);
                try
                {
                    scanToken.ThrowIfCancellationRequested();
                    var trace = CreateExtensionTraceSink();
                    var registry = new ExtensionCandidateRegistry(
                        new ExtensionPackageReader(scanRoot, CreateExtensionManifestValidator(), trace), previous);
                    return registry.Scan(scanToken);
                }
                finally { s_extensionScanGate.Release(); }
            }).ConfigureAwait(false);

            RunOnUi(DispatcherQueue, () =>
            {
                if (!IsCurrentLoad(generation) || sequence != _extensionPreflightScanSequence) return;
                EndExtensionPreflightScan(cancel: false);
                _extensionPreflightDisplayedRoot = scanRoot;
                _extensionPreflightDisplayedSnapshot = result;
                SetExtensionPreflightBusy(false, scanning: false);
                RenderExtensionPreflightSnapshot(scanRoot, result);
            });
        }
        catch (OperationCanceledException) when (scanToken.IsCancellationRequested)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.settings-extension.scan-cancel.badbd800", handledRoute: true);
            // The UI already invalidated this sequence and retained the last displayed result.
        }
        catch (Exception error)
        {
            var correlation = Guid.NewGuid().ToString("N")[..12];
            FailureLog.Write("settings.extension-preflight-scan", error, correlation);
            RunOnUi(DispatcherQueue, () =>
            {
                if (!IsCurrentLoad(generation) || sequence != _extensionPreflightScanSequence) return;
                EndExtensionPreflightScan(cancel: false);
                SetExtensionPreflightBusy(false, scanning: false);
                ShowExtensionPreflightDiagnostic(correlation);
            });
        }
    }

    private void SyncExtensionPreflightView()
    {
        if (_unloaded) return;

        _extensionPreflightScanSequence++;
        EndExtensionPreflightScan(cancel: true);
        _extensionPreflightBusy = false;
        SetExtensionPreflightBusy(false, scanning: false);

        if (_extensionPreflightDisplayedSnapshot is { } snapshot &&
            !string.IsNullOrWhiteSpace(_extensionPreflightDisplayedRoot))
        {
            RenderExtensionPreflightSnapshot(_extensionPreflightDisplayedRoot, snapshot);
            return;
        }

        RenderExtensionPreflightUnselected("请选择包含数据型扩展包的目录进行只读检查。");
    }

    private void ResetExtensionPreflightOnUnload()
    {
        _extensionPreflightScanSequence++;
        EndExtensionPreflightScan(cancel: true);
        _extensionPreflightBusy = false;
    }

    private void EndExtensionPreflightScan(bool cancel)
    {
        var source = _extensionPreflightScanCancellation;
        _extensionPreflightScanCancellation = null;
        if (source is null) return;
        if (cancel) source.Cancel();
        source.Dispose();
    }

    private void SetExtensionPreflightBusy(bool busy, bool scanning)
    {
        _extensionPreflightBusy = busy;
        ExtensionPickFolderButton.IsEnabled = !busy;
        ExtensionRescanButton.Content = busy && scanning ? "取消扫描" : "重新扫描";
        ExtensionRescanButton.IsEnabled = !busy || scanning;
        ExtensionPreflightProgress.IsActive = busy && scanning;
        ExtensionPreflightProgress.Visibility = busy && scanning ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowExtensionPreflightDiagnostic(string correlation)
    {
        if (_unloaded) return;
        ExtensionPreflightBar.Severity = InfoBarSeverity.Error;
        ExtensionPreflightBar.Title = "扩展预检失败";
        ExtensionPreflightBar.Message = $"扫描过程中出现异常。诊断编号 {correlation}。";
        ExtensionPreflightBar.IsOpen = true;
    }

    private void RenderExtensionPreflightUnselected(string message)
    {
        if (_unloaded) return;
        ExtensionPreflightRootText.Text = "尚未选择扩展目录";
        ExtensionPreflightBar.Severity = InfoBarSeverity.Informational;
        ExtensionPreflightBar.Title = "扩展预检";
        ExtensionPreflightBar.Message = message;
        ExtensionPreflightBar.IsOpen = true;
        ExtensionPreflightList.Children.Clear();
    }

    private void RenderExtensionPreflightSnapshot(string root, ExtensionRegistrySnapshot snapshot)
    {
        if (_unloaded) return;

        var hostVersion = ReadExtensionHostVersion();
        var view = BuildExtensionPreflightView(snapshot, hostVersion);
        ExtensionPreflightRootText.Text = $"当前目录：{root}";
        ExtensionPreflightBar.Severity = view.Status switch
        {
            ExtensionPreflightViewStatus.Passed => InfoBarSeverity.Success,
            ExtensionPreflightViewStatus.Empty or ExtensionPreflightViewStatus.Unselected => InfoBarSeverity.Informational,
            ExtensionPreflightViewStatus.Warning => InfoBarSeverity.Warning,
            _ => InfoBarSeverity.Error,
        };
        ExtensionPreflightBar.Title = view.Title;
        ExtensionPreflightBar.Message = view.Message;
        ExtensionPreflightBar.IsOpen = true;

        var list = ExtensionPreflightList;
        list.Children.Clear();
        foreach (var row in view.Rows)
            list.Children.Add(BuildExtensionPreflightRow(row));
    }

    private FrameworkElement BuildExtensionPreflightRow(ExtensionPreflightRowView row)
    {
        var panel = new StackPanel { Spacing = 3 };
        panel.Children.Add(new TextBlock
        {
            Text = row.Id,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        });
        panel.Children.Add(new TextBlock
        {
            Text = DescribeExtensionPreflightStatus(row.Status),
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = StatusBrush(row.Status),
            TextWrapping = TextWrapping.Wrap,
        });

        if (row.PackageDirectories.Count > 0)
            AddExtensionPreflightDetail(panel, "目录", string.Join("、", row.PackageDirectories));
        if (!string.IsNullOrWhiteSpace(row.RetainedPackageDirectory))
            AddExtensionPreflightDetail(panel, "旧快照目录", row.RetainedPackageDirectory);
        if (row.PackageVersion is not null)
            AddExtensionPreflightDetail(panel, "版本", row.PackageVersion.ToString());
        if (row.MinimumHostVersion is not null)
            AddExtensionPreflightDetail(panel, "宿主", $"最低 {row.MinimumHostVersion} · 当前 {row.HostVersion}");
        if (row.RequiredCapabilities is not null)
            AddExtensionPreflightDetail(
                panel,
                "能力",
                $"必需：{row.RequiredCapabilities}；可选：{row.OptionalCapabilities ?? "无"}");
        if (row.ResourcePaths.Count > 0)
            AddExtensionPreflightDetail(
                panel,
                "资源",
                $"{row.ResourcePaths.Count} 项 · {string.Join("、", row.ResourcePaths)}");
        foreach (var resource in row.ResourceDetails)
            AddExtensionPreflightDetail(
                panel,
                "资源内容",
                $"{resource.Path} · 别名：{resource.Aliases} · 字段：{resource.Fields}");
        if (!string.IsNullOrWhiteSpace(row.Failure))
            AddExtensionPreflightDetail(panel, "原因", row.Failure);

        var card = new Border
        {
            Padding = new Thickness(12, 10, 12, 10),
            CornerRadius = new CornerRadius(10),
            Background = ResourceBrush("YomoriSurface2Brush"),
            BorderBrush = ResourceBrush("YomoriSemanticBorderBrush"),
            BorderThickness = new Thickness(1),
        };
        card.Child = panel;
        return card;
    }

    private static void AddExtensionPreflightDetail(StackPanel panel, string label, string value)
    {
        panel.Children.Add(new TextBlock
        {
            Text = $"{label}：{value}",
            FontSize = 12,
            Foreground = ResourceBrush("YomoriTextSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        });
    }

    private static string DescribeExtensionPreflightStatus(ExtensionPreflightRowStatus status) =>
        status switch
        {
            ExtensionPreflightRowStatus.Passed => "本次通过",
            ExtensionPreflightRowStatus.FailedWithRetainedSnapshot => "未通过 · 保留同 ID 旧快照",
            ExtensionPreflightRowStatus.Unrecognized => "无法识别",
            _ => "未通过",
        };

    private static Brush StatusBrush(ExtensionPreflightRowStatus status) =>
        ResourceBrush(status switch
        {
            ExtensionPreflightRowStatus.Passed => "YomoriSuccessBrush",
            ExtensionPreflightRowStatus.FailedWithRetainedSnapshot => "YomoriWarningBrush",
            _ => "YomoriDangerSemanticBrush",
        });

    private static Brush ResourceBrush(string key) =>
        (Brush)Application.Current.Resources[key];

    private static ExtensionTraceSink? CreateExtensionTraceSink() =>
        FailureLog.HandledRouteTraceEnabled ? new ExtensionTraceSink(WriteExtensionTrace) : null;

    private static void WriteExtensionTrace(ExtensionTraceStage stage)
    {
        switch (stage)
        {
            case ExtensionTraceStage.OpenRoot:
                FailureLog.Write("catch-route.forwarded.extension-fs.open.afce6fcd", handledRoute: true);
                break;
            case ExtensionTraceStage.OpenDirectory:
                FailureLog.Write("catch-route.forwarded.extension-fs.open-directory.b976f52e", handledRoute: true);
                break;
            case ExtensionTraceStage.ReadManifestCandidate:
                FailureLog.Write("catch-route.forwarded.extension-manifest.read-candidate.996bbf61", handledRoute: true);
                break;
            case ExtensionTraceStage.ReadJson:
                FailureLog.Write("catch-route.forwarded.extension-manifest.read-json.c5f90293", handledRoute: true);
                break;
            case ExtensionTraceStage.CaptureIdentifier:
                FailureLog.Write("catch-route.normal.extension-manifest.capture-id.ae4a0d9b", handledRoute: true);
                break;
            case ExtensionTraceStage.Discover:
                FailureLog.Write("catch-route.forwarded.extension-reader.discover.cb97b732", handledRoute: true);
                break;
            case ExtensionTraceStage.Check:
                FailureLog.Write("catch-route.forwarded.extension-reader.check.7d4d38fc", handledRoute: true);
                break;
            case ExtensionTraceStage.ReadCandidate:
                FailureLog.Write("catch-route.forwarded.extension-reader.read-candidate.48cec53b", handledRoute: true);
                break;
            default: return;
        }
    }

    private static ExtensionManifestValidator CreateExtensionManifestValidator()
    {
        var hostVersion = ReadExtensionHostVersion();
        var builtIns = new List<ExtensionManifest>();
        foreach (var descriptor in BuiltInCatalog.Default.Descriptions)
        {
            builtIns.Add(new ExtensionManifest(
                ExtensionKind.BuiltIn,
                descriptor.AdapterId,
                hostVersion,
                ExtensionContract.Major,
                hostVersion,
                ["log.adapter"],
                [],
                []));
        }

        return new ExtensionManifestValidator(hostVersion, builtIns);
    }

    private static Version ReadExtensionHostVersion()
    {
        var version = typeof(SettingsPage).Assembly.GetName().Version;
        return new Version(
            Math.Max(version?.Major ?? 0, 0),
            Math.Max(version?.Minor ?? 0, 0),
            Math.Max(version?.Build ?? 0, 0));
    }

    private static string NormalizeExtensionPreflightRoot(string root)
    {
        var trimmed = root.Trim();
        return trimmed.Length == 0 ? trimmed : Path.TrimEndingDirectorySeparator(trimmed);
    }

    private static bool SameExtensionRoot(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        return string.Equals(
            NormalizeExtensionPreflightRoot(left),
            NormalizeExtensionPreflightRoot(right),
            StringComparison.OrdinalIgnoreCase);
    }
}
