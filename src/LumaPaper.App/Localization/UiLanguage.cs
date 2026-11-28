using System.Globalization;
using LumaPaper.Core.Models;
using Microsoft.UI.Xaml.Markup;

namespace LumaPaper.App.Localization;

public static class UiLanguage
{
    public static bool IsChinese { get; private set; } = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh";
    public static string Tag => IsChinese ? "zh-CN" : "en-US";
    public static bool HotkeysAvailable { get; internal set; }
    public static event EventHandler? Changed;

    public static string T(string zh, string en) => IsChinese ? zh : en;

    public static void Initialize(string? tag)
    {
        if (tag is "zh-CN" or "en-US")
            IsChinese = tag == "zh-CN";
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(Tag);
    }

    public static void Toggle(object? origin = null)
    {
        Initialize(IsChinese ? "en-US" : "zh-CN");
        Changed?.Invoke(origin, EventArgs.Empty);
    }

    public static string PaperProfileName(PaperWhiteProfile profile) => profile.IsBuiltIn ? profile.Id switch
    {
        "prof-warm-lamp-01" => T("暖光台灯", "Warm desk lamp"),
        "prof-daylight-window-02" => T("窗边日光", "Daylight window"),
        "prof-evening-study-03" => T("晚间阅读", "Evening study"),
        _ => profile.Name
    } : profile.Name;
}

[MarkupExtensionReturnType(ReturnType = typeof(string))]
public sealed class TextExtension : MarkupExtension
{
    public string Zh { get; set; } = "";
    public string En { get; set; } = "";
    protected override object ProvideValue() => UiLanguage.T(Zh, En);
}
