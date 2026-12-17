using System.Globalization;

namespace Yomori.Services;

internal static class ScriptStandaloneSettings
{
    private static readonly ScriptSettingChoice[] Appearance = [new("system", "跟随系统"), new("light", "浅色"), new("dark", "深色")];
    private static readonly ScriptSettingChoice[] Ocr = [new("system", "默认"), new("directml", "DirectML"), new("cpu", "CPU")];

    internal static IReadOnlyList<ScriptSettingField> Project(string project, string relative, IReadOnlyList<ScriptSettingField> fields)
    {
        if (project == "lalc" && Path.GetFileName(relative).Equals("application-settings.json", StringComparison.OrdinalIgnoreCase))
            return fields.Select(f => f.Id switch
            {
                "/appearance" => f with { Label = "界面外观", Choices = Appearance },
                "/ocr_backend" => f with { Label = "OCR 后端", Choices = Ocr },
                "/input_idle_seconds" => f with { Label = "自动恢复等待（秒）", Verify = value =>
                    int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds is >= 1 and <= 120 },
                _ => null,
            }).OfType<ScriptSettingField>().ToArray();

        if (project is "azurpilot" or "nikkeautoscript")
            return fields.Where(f => !f.Path.Any(s => s is "Storage" or "RunStatus" or "Statistics" ||
                s.Equals("next_run", StringComparison.OrdinalIgnoreCase))).ToArray();

        // The portable configuration editor does not expose independent credentials or runtime caches.
        return fields;
    }
}
