namespace Yomori.Models;

internal static class StartupClickProtocolMapper
{
    internal static StartupClickTargetData FromSettings(StartupClickSettings settings) => new()
    {
        Enabled = settings.Enabled,
        WindowKeywords = StartupClickWindowTitle.Normalize(settings.WindowKeywords),
        ButtonName = settings.ButtonName,
        WindowProcessPath = settings.WindowProcessPath,
        WindowClass = settings.WindowClass,
        ButtonAutomationId = settings.ButtonAutomationId,
        ButtonControlType = settings.ButtonControlType,
        ButtonClass = settings.ButtonClass,
        ButtonFrameworkId = settings.ButtonFrameworkId,
        ButtonPath = settings.ButtonPath?.ConvertAll(part => new StartupClickPathPartData
        {
            Type = part.Type,
            AutomationId = part.AutomationId,
            Name = part.Name,
            Class = part.Class,
        }) ?? new(),
        LocationX = settings.LocationX,
        LocationY = settings.LocationY,
        ClientWidth = settings.ClientWidth,
        ClientHeight = settings.ClientHeight,
        Dpi = settings.Dpi,
    };

    internal static StartupClickSettings ToSettings(StartupClickResponse response) => new()
    {
        WindowKeywords = response.WindowTitle,
        WindowProcessPath = response.WindowProcessPath,
        WindowClass = response.WindowClass,
        ButtonName = response.ButtonName,
        ButtonAutomationId = response.ButtonAutomationId,
        ButtonControlType = response.ButtonControlType,
        ButtonClass = response.ButtonClass,
        ButtonFrameworkId = response.ButtonFrameworkId,
        ButtonPath = response.ButtonPath?.ConvertAll(part => new StartupClickPathPart
        {
            Type = part.Type,
            AutomationId = part.AutomationId,
            Name = part.Name,
            Class = part.Class,
        }) ?? new(),
    };
}
