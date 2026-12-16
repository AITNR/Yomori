using System;
using System.IO;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Services;

namespace Yomori.Views;

internal static class PrivacyPolicyView
{
    public static StackPanel CreateContent(out bool loaded, string? correlation = null)
    {
        var panel = new StackPanel { Spacing = 8 };
        try
        {
            using var stream = typeof(PrivacyPolicyView).Assembly.GetManifestResourceStream("Yomori.PrivacyPolicy.md")
                ?? throw new InvalidDataException("找不到内嵌的隐私政策。");
            using var reader = new StreamReader(stream);

            while (reader.ReadLine() is { } line)
            {
                line = line.Trim();
                if (line.Length == 0) continue;

                var heading = line.StartsWith('#');
                var text = line.TrimStart('#', ' ').Replace("**", string.Empty, StringComparison.Ordinal);
                if (text.StartsWith("- ", StringComparison.Ordinal)) text = "• " + text[2..];
                panel.Children.Add(new TextBlock
                {
                    Text = text,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true,
                    FontWeight = heading ? FontWeights.SemiBold : FontWeights.Normal,
                });
            }

            if (panel.Children.Count == 0) throw new InvalidDataException("内嵌的隐私政策为空。");
            loaded = true;
        }
        catch (Exception error)
        {
            correlation ??= Guid.NewGuid().ToString("N")[..12];
            FailureLog.Write("privacy-policy.load", error, correlation, level: FailureLog.Level.Warning);
            panel.Children.Clear();
            panel.Children.Add(new TextBlock
            {
                Text = $"无法读取本地隐私政策。诊断编号 {correlation}",
                TextWrapping = TextWrapping.Wrap,
            });
            panel.Children.Add(new HyperlinkButton
            {
                Content = "在线查看隐私政策",
                NavigateUri = new Uri("https://github.com/AITNR/Yomori/blob/main/PRIVACY.md"),
            });
            loaded = false;
        }

        return panel;
    }
}
