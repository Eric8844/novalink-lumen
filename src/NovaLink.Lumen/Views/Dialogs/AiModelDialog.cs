using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NovaLink.Lumen.Services.Ai;
using System;
using System.Threading.Tasks;

namespace NovaLink.Lumen.Views.Dialogs;

/// <summary>添加/编辑用户自己的 AI 模型。Key 只写本机 ai.json，不显示在任何列表里。</summary>
public static class AiModelDialog
{
    public static async Task<AiModelProfile?> ShowAsync(AiModelProfile? existing)
    {
        var nameBox = Field(existing?.Name ?? "", "例如：我的 DeepSeek", "AiProfileName");
        var urlBox = Field(existing?.BaseUrl ?? "", "https://api.deepseek.com/v1", "AiProfileBaseUrl");
        var modelBox = Field(existing?.Model ?? "", "例如：deepseek-chat", "AiProfileModel");
        var keyBox = new PasswordBox
        {
            Password = existing?.ApiKey ?? "",
            PlaceholderText = "sk-...（本地无鉴权端点可以留空）",
            Height = 40,
            CornerRadius = new CornerRadius(10),
            Background = ThemeManager.Brush("BrushField", ThemeManager.ControlFill),
            BorderBrush = ThemeManager.Brush("BrushFieldBorder", ThemeManager.ControlBorder),
            Foreground = ThemeManager.BrushText
        };
        AutomationProperties.SetAutomationId(keyBox, "AiProfileKey");

        var error = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeManager.BrushDanger,
            Visibility = Visibility.Collapsed
        };

        var modal = GlassModal.Show(
            existing is null ? "添加我的模型" : "编辑我的模型",
            "填好之后会保存在本机，可以在设置的服务商下拉里一键切换。",
            520);

        modal.Body.Children.Add(Group("名称", nameBox, "只给你自己看，用来在列表里区分不同模型。"));
        modal.Body.Children.Add(Group("接口地址", urlBox, "填服务商文档里的 OpenAI 兼容地址，通常以 /v1 结尾。"));
        modal.Body.Children.Add(Group("模型名", modelBox, "例如 deepseek-chat、qwen-plus；要和该服务商文档一致。"));
        modal.Body.Children.Add(Group("API Key", keyBox, "只保存在本机 ai.json，不会显示在列表里，也不会写进日志。"));
        modal.Body.Children.Add(error);

        modal.PrimaryText = "保存";
        modal.SecondaryText = "取消";
        AiModelProfile? result = null;

        modal.PrimaryInvoked = () =>
        {
            var name = (nameBox.Text ?? "").Trim();
            var url = (urlBox.Text ?? "").Trim();
            var model = (modelBox.Text ?? "").Trim();
            var key = (keyBox.Password ?? "").Trim();

            if (name.Length == 0) { ShowError(error, "给这个模型起个名字，方便以后切换。"); return Task.CompletedTask; }
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                ShowError(error, "接口地址要以 http:// 或 https:// 开头。");
                return Task.CompletedTask;
            }
            if (model.Length == 0) { ShowError(error, "模型名不能为空，填服务商文档里的名称。"); return Task.CompletedTask; }

            result = new AiModelProfile
            {
                Id = existing?.Id ?? Guid.NewGuid().ToString("N"),
                Name = name,
                BaseUrl = url.TrimEnd('/'),
                Model = model,
                ApiKey = key
            };
            modal.Close();
            return Task.CompletedTask;
        };

        modal.Body.Loaded += (_, _) => nameBox.Focus(FocusState.Programmatic);
        await modal.WaitAsync();
        return result;
    }

    private static TextBox Field(string value, string placeholder, string automationId)
    {
        var box = new TextBox
        {
            Text = value,
            PlaceholderText = placeholder,
            Height = 40,
            CornerRadius = new CornerRadius(10),
            Background = ThemeManager.Brush("BrushField", ThemeManager.ControlFill),
            BorderBrush = ThemeManager.Brush("BrushFieldBorder", ThemeManager.ControlBorder),
            Foreground = ThemeManager.BrushText
        };
        AutomationProperties.SetAutomationId(box, automationId);
        return box;
    }

    private static StackPanel Group(string label, Control field, string hint)
    {
        var panel = new StackPanel { Spacing = 5 };
        panel.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = ThemeManager.BrushText
        });
        panel.Children.Add(field);
        panel.Children.Add(new TextBlock
        {
            Text = hint,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeManager.BrushTextSecondary
        });
        return panel;
    }

    private static void ShowError(TextBlock error, string message)
    {
        error.Text = message;
        error.Visibility = Visibility.Visible;
    }
}
