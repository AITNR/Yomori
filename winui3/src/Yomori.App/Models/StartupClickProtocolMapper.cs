namespace Yomori.Models;

internal static class StartupClickProtocolMapper
{
    internal static StartupClickTargetData FromSettings(StartupClickSettings settings) => new()
    {
        Enabled = settings.Enabled,
        WindowTitle = settings.WindowTitle,
        ButtonName = settings.ButtonName,
        WindowProcessPath = settings.WindowProcessPath,
        WindowClass = settings.WindowClass,
        ButtonAutomationId = settings.ButtonAutomationId,
        ButtonControlType = settings.ButtonControlType,
        ButtonClass = settings.ButtonClass,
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
        WindowTitle = response.WindowTitle,
        WindowProcessPath = response.WindowProcessPath,
        WindowClass = response.WindowClass,
        ButtonName = response.ButtonName,
        ButtonAutomationId = response.ButtonAutomationId,
        ButtonControlType = response.ButtonControlType,
        ButtonClass = response.ButtonClass,
        ButtonPath = response.ButtonPath?.ConvertAll(part => new StartupClickPathPart
        {
            Type = part.Type,
            AutomationId = part.AutomationId,
            Name = part.Name,
            Class = part.Class,
        }) ?? new(),
        LocationX = response.LocationX,
        LocationY = response.LocationY,
        ClientWidth = response.ClientWidth,
        ClientHeight = response.ClientHeight,
        Dpi = response.Dpi,
    };
}
