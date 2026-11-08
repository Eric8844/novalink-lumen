using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NovaLink.Lumen.Services.Ai;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace NovaLink.Lumen.Views.Dialogs;

/// <summary>添加/编辑用户自己的 AI 模型。密钥只写本机 ai.json，不显示在任何列表里。</summary>
public static class AiModelDialog
{
    public static async Task<AiModelProfile?> ShowAsync(AiModelProfile? existing)
    {
        var nameBox = Field(existing?.Name ?? "", "例如：我的 DeepSeek", "AiProfileName");
        var urlBox = Field(existing?.BaseUrl ?? "", "服务商给你的网址", "AiProfileBaseUrl");
        var modelBox = Field(existing?.Model ?? "", "例如：deepseek-chat", "AiProfileModel");
        var keyBox = new PasswordBox
        {
            Password = existing?.ApiKey ?? "",
            PlaceholderText = "服务商给你的密钥（本地模型可留空）",
            Height = 40,
            CornerRadius = new CornerRadius(10),
            Background = ThemeManager.Brush("BrushField", ThemeManager.ControlFill),
            BorderBrush = ThemeManager.Brush("BrushFieldBorder", ThemeManager.ControlBorder),
            Foreground = ThemeManager.BrushText
        };
        AutomationProperties.SetAutomationId(keyBox, "AiProfileKey");

        var presetBox = new ComboBox
        {
            Height = 40,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(10),
            Background = ThemeManager.Brush("BrushField", ThemeManager.ControlFill),
            BorderBrush = ThemeManager.Brush("BrushFieldBorder", ThemeManager.ControlBorder),
            Foreground = ThemeManager.BrushText
        };
        presetBox.Items.Add(new ComboBoxItem { Content = "自己填写", Tag = "" });
        foreach (var provider in AiProviders.All.Where(p => !p.IsBuiltin && !p.IsCustom))
            presetBox.Items.Add(new ComboBoxItem { Content = provider.Name, Tag = provider.Id });
        presetBox.SelectedIndex = 0;
        AutomationProperties.SetAutomationId(presetBox, "AiProfilePreset");
        presetBox.SelectionChanged += (_, _) =>
        {
            if (presetBox.SelectedItem is not ComboBoxItem { Tag: string id } || id.Length == 0) return;
            var provider = AiProviders.Resolve(id);
            urlBox.Text = provider.BaseUrl;
            modelBox.Text = provider.Model;
            if (string.IsNullOrWhiteSpace(nameBox.Text)) nameBox.Text = provider.Name;
        };

        var error = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeManager.BrushDanger,
            Visibility = Visibility.Collapsed
        };

        var modal = GlassModal.Show(
            existing is null ? "添加模型" : "编辑模型",
            "保存后会出现在模型列表里，点一下就能切换。",
            520);

        modal.Body.Children.Add(Group("常用服务（可选）", presetBox, "选一个后会自动填好网址和模型名，你只需要补上密钥。"));
        modal.Body.Children.Add(Group("名称", nameBox, "只给你自己看，比如「我的 DeepSeek」。"));
        modal.Body.Children.Add(Group("网址", urlBox, "服务商给你的网址，通常以 /v1 结尾。"));
        modal.Body.Children.Add(Group("模型名", modelBox, "服务商文档里写的名字，比如 deepseek-chat。"));
        modal.Body.Children.Add(Group("密钥", keyBox, "服务商给你的那串字母数字；本地模型可以留空。只保存在这台电脑上。"));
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

            if (name.Length == 0) { ShowError(error, "给这个模型起个名字吧，方便以后在列表里找到它。"); return Task.CompletedTask; }
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                ShowError(error, "网址要以 http:// 或 https:// 开头。");
                return Task.CompletedTask;
            }
            if (model.Length == 0) { ShowError(error, "模型名不能为空，服务商文档里能找到。"); return Task.CompletedTask; }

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
