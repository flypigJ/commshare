using System.Text.Json;
using HwCommShare.Independent;

namespace CommShare.Desktop;

internal sealed class CommShareSettings
{
    private static string SettingsPath => Path.Combine(ProductStorage.Root, "settings.json");

    internal AutoConnectMode ConnectionMode { get; private set; }
    internal bool ConnectAtLogin { get; private set; }
    // null disables the option. "auto" is an explicit choice, even when the phone carries traffic.
    internal string? RememberedRoute { get; private set; }

    internal CommShareSettings()
    {
        JsonElement? json;
        try { json = ProductStorage.ReadJson(SettingsPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { json = null; }
        ConnectionMode = ReadMode(json);
        ConnectAtLogin = ReadLoginConsent(json);
        if (json is { ValueKind: JsonValueKind.Object } root &&
            root.TryGetProperty("rememberedRoute", out var saved) && saved.ValueKind == JsonValueKind.String)
        {
            string? route = saved.GetString();
            if (IsRoute(route)) RememberedRoute = route;
        }
    }

    internal static AutoConnectMode ReadMode(JsonElement? json) =>
        json is { ValueKind: JsonValueKind.Object } root &&
        root.TryGetProperty("autoConnectWhenOffline", out var offline) && offline.ValueKind == JsonValueKind.True
            ? AutoConnectMode.Offline : AutoConnectMode.Off;

    // A legacy Run entry could mean "start and wait". Only carry forward an
    // unconditional connection when the old settings explicitly selected it.
    internal static bool ReadLoginConsent(JsonElement? json)
    {
        if (json is not { ValueKind: JsonValueKind.Object } root || ReadMode(root) != AutoConnectMode.Off)
            return false;
        if (root.TryGetProperty("connectAtLogin", out var login)) return login.ValueKind == JsonValueKind.True;
        return root.TryGetProperty("autoConnectWhenOffline", out var offline) && offline.ValueKind == JsonValueKind.False &&
            root.TryGetProperty("autoConnectSameAccount", out var legacy) && legacy.ValueKind == JsonValueKind.False;
    }

    internal bool TryEnableLoginConnection() => TrySave(ConnectionMode, RememberedRoute, ConnectionMode == AutoConnectMode.Off);

    internal bool TrySetMode(AutoConnectMode mode) => TrySave(mode, RememberedRoute, mode == ConnectionMode && ConnectAtLogin);

    private static bool IsRoute(string? route) => route is "auto" or "wifi" or "phone";

    internal bool TrySetRememberedRoute(string? route) =>
        (route == null || IsRoute(route)) && TrySave(ConnectionMode, route, ConnectAtLogin);

    private bool TrySave(AutoConnectMode mode, string? route, bool connectAtLogin)
    {
        if (ConnectionMode == mode && RememberedRoute == route && ConnectAtLogin == connectAtLogin) return true;
        try
        {
            ProductStorage.WriteJson(SettingsPath, new
            {
                connectAtLogin,
                autoConnectWhenOffline = mode == AutoConnectMode.Offline,
                rememberedRoute = route
            });
            ConnectionMode = mode;
            ConnectAtLogin = connectAtLogin;
            RememberedRoute = route;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
