namespace KvmLink.Core;

public static class AppInfo
{
    /// <summary>Shown in the settings window and the tray menu.</summary>
    public const string Credit = "Made By LordMido, Using Claude";

    public static string Version { get; } = typeof(AppInfo).Assembly.GetName().Version?.ToString(3) ?? "";
}
