using System;
using Yomori.Services;
using Yomori.UseCases.Configuration;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    ConfigAutoSaver IConfigSaveHost.AutoSaver => _autoSaver;

    void IConfigSaveHost.RunOnConfigThread(Action action, string? correlation)
    {
        if (_dispatcher.HasThreadAccess)
        {
            action();
            return;
        }

        // 已开始的写入必须等到取得真实结果。RunSync 超时返回时写入可能仍在执行，
        // 此时向调用者返回失败会使其回拨实际上已落盘的改动。
        RunOnUiThreadAsync(action, correlation, "save-config").GetAwaiter().GetResult();
    }
}
