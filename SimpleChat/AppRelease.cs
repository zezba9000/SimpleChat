namespace SimpleChat;

internal static class AppRelease
{
    // The release tooling stamps MAJOR.MINOR.PATCH into the app assembly for every platform.
    internal static string Version { get; } = typeof(AppRelease).Assembly.GetName().Version!.ToString(3);
}
