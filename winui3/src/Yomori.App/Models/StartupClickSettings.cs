using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Yomori.Helpers;

namespace Yomori.Models;

/// <summary>每条脚本任务在启动后要点击的窗口与控件。</summary>
public sealed class StartupClickSettings : ObservableObject
{
    private bool _enabled;
    private string? _windowKeywords;
    private string? _legacyWindowTitle;
    private string _buttonName = string.Empty;
    private string _windowProcessPath = string.Empty;
    private string _windowClass = string.Empty;
    private string _buttonAutomationId = string.Empty;
    private string _buttonControlType = string.Empty;
    private string _buttonClass = string.Empty;
    private string _buttonFrameworkId = string.Empty;
    private List<StartupClickPathPart> _buttonPath = new();
    private double? _locationX;
    private double? _locationY;
    private int _clientWidth;
    private int _clientHeight;
    private uint _dpi;

    [JsonPropertyName("enabled")]
    public bool Enabled { get => _enabled; set => SetProperty(ref _enabled, value); }

    [JsonPropertyName("window_keywords")]
    public string WindowKeywords
    {
        get => _windowKeywords ?? StartupClickWindowTitle.Normalize(_legacyWindowTitle);
        set => SetProperty(ref _windowKeywords, value ?? string.Empty);
    }

    [JsonPropertyName("window_title")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyWindowTitle { get => null; set => _legacyWindowTitle = value; }

    [JsonPropertyName("button_name")]
    public string ButtonName { get => _buttonName; set => SetProperty(ref _buttonName, value ?? string.Empty); }

    [JsonPropertyName("window_process_path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string WindowProcessPath { get => _windowProcessPath; set => SetProperty(ref _windowProcessPath, value ?? string.Empty); }

    [JsonPropertyName("window_class")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string WindowClass { get => _windowClass; set => SetProperty(ref _windowClass, value ?? string.Empty); }

    [JsonPropertyName("button_automation_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string ButtonAutomationId { get => _buttonAutomationId; set => SetProperty(ref _buttonAutomationId, value ?? string.Empty); }

    [JsonPropertyName("button_control_type")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string ButtonControlType { get => _buttonControlType; set => SetProperty(ref _buttonControlType, value ?? string.Empty); }

    [JsonPropertyName("button_class")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string ButtonClass { get => _buttonClass; set => SetProperty(ref _buttonClass, value ?? string.Empty); }

    [JsonPropertyName("button_framework_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string ButtonFrameworkId { get => _buttonFrameworkId; set => SetProperty(ref _buttonFrameworkId, value ?? string.Empty); }

    [JsonPropertyName("button_path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<StartupClickPathPart> ButtonPath { get => _buttonPath; set => SetProperty(ref _buttonPath, value ?? new()); }

    /// <summary>客户端区域内归一化落点，0..1。两项必须同时有效。</summary>
    [JsonPropertyName("location_x")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? LocationX { get => _locationX; set => SetProperty(ref _locationX, value); }

    [JsonPropertyName("location_y")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? LocationY { get => _locationY; set => SetProperty(ref _locationY, value); }

    [JsonPropertyName("client_width")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int ClientWidth { get => _clientWidth; set => SetProperty(ref _clientWidth, value); }

    [JsonPropertyName("client_height")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int ClientHeight { get => _clientHeight; set => SetProperty(ref _clientHeight, value); }

    [JsonPropertyName("dpi")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public uint Dpi { get => _dpi; set => SetProperty(ref _dpi, value); }

    [JsonIgnore]
    public bool HasLocation => LocationX is >= 0 and <= 1 && LocationY is >= 0 and <= 1
        && ClientWidth > 0 && ClientHeight > 0;

    [JsonIgnore]
    public bool IsComplete => StartupClickWindowTitle.Normalize(WindowKeywords).Length > 0
        && (!string.IsNullOrWhiteSpace(ButtonName) || HasLocation);

    public StartupClickSettings Clone() => new()
    {
        Enabled = Enabled,
        WindowKeywords = WindowKeywords,
        ButtonName = ButtonName,
        WindowProcessPath = WindowProcessPath,
        WindowClass = WindowClass,
        ButtonAutomationId = ButtonAutomationId,
        ButtonControlType = ButtonControlType,
        ButtonClass = ButtonClass,
        ButtonFrameworkId = ButtonFrameworkId,
        ButtonPath = ButtonPath?.Select(part => part?.Clone() ?? new StartupClickPathPart()).ToList() ?? new(),
        LocationX = LocationX,
        LocationY = LocationY,
        ClientWidth = ClientWidth,
        ClientHeight = ClientHeight,
        Dpi = Dpi,
    };

    internal void Sanitize()
    {
        WindowKeywords = StartupClickWindowTitle.Normalize(WindowKeywords);
        _legacyWindowTitle = null;
        ButtonName = (ButtonName ?? string.Empty).Trim();
        WindowProcessPath = (WindowProcessPath ?? string.Empty).Trim();
        WindowClass = StartupClickWindowTitle.ClassKey(WindowClass);
        ButtonAutomationId = (ButtonAutomationId ?? string.Empty).Trim();
        ButtonControlType = (ButtonControlType ?? string.Empty).Trim();
        ButtonClass = ButtonClass.Trim();
        ButtonFrameworkId = ButtonFrameworkId.Trim();
        ButtonPath ??= new();
        for (var i = ButtonPath.Count - 1; i >= 0; i--)
        {
            if (i >= 24 || ButtonPath[i] is null) ButtonPath.RemoveAt(i);
        }
        ClientWidth = Math.Clamp(ClientWidth, 0, 32768);
        ClientHeight = Math.Clamp(ClientHeight, 0, 32768);
        if (!HasLocation)
        {
            LocationX = null;
            LocationY = null;
            ClientWidth = 0;
            ClientHeight = 0;
            Dpi = 0;
        }
        if (ButtonName.Length > 0 && ButtonPath.Count == 0)
        {
            ButtonAutomationId = string.Empty;
            ButtonControlType = string.Empty;
            ButtonClass = string.Empty;
            ButtonFrameworkId = string.Empty;
        }
    }

    internal void ClearWindowIdentity()
    {
        WindowProcessPath = string.Empty;
        WindowClass = string.Empty;
    }

    internal void ClearButtonIdentity()
    {
        ButtonAutomationId = string.Empty;
        ButtonControlType = string.Empty;
        ButtonClass = string.Empty;
        ButtonFrameworkId = string.Empty;
        ButtonPath = new();
        LocationX = null;
        LocationY = null;
        ClientWidth = 0;
        ClientHeight = 0;
        Dpi = 0;
    }
}

public sealed class StartupClickPathPart
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("automation_id")]
    public string AutomationId { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("class")]
    public string Class { get; set; } = string.Empty;

    public StartupClickPathPart Clone() => new()
    {
        Type = Type,
        AutomationId = AutomationId,
        Name = Name,
        Class = Class,
    };
}
